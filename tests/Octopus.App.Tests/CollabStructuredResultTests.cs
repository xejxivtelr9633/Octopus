using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.Agents.Signals;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Storage;
using Octopus.Terminal.Avalonia;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// PRIM-03: reply_thread carries a typed result (outcome, summary, artifacts, modified files, exit reason) and the
/// delegator reads it back through await_events, across a restart, without losing the legacy status/message fields.
/// </summary>
public sealed class CollabStructuredResultTests
{
    private sealed class RecordingBridge(string itemId, string agentId, string title, string cwd) : ICollabSessionBridge
    {
        private readonly object _gate = new();
        public string ItemId => itemId;
        public string AgentId => agentId;
        public string DisplayTitle => title;
        public string WorkingDirectory => cwd;
        public bool IsBusy { get; set; }
        public bool IsConnected { get; set; } = true;
        public string? CurrentStatusDetail { get; set; }
        public List<string> Prompts { get; } = [];
        public bool SupportsExactDeliveryWithdrawal => true;

        public Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default)
        {
            lock (_gate) Prompts.Add(promptText);
            return Task.FromResult(true);
        }

        public string ReadRecentSummary(int maxTurns = 5) => "(fake summary)";
    }

    private static JsonObject Body(JsonObject toolResult) =>
        JsonNode.Parse(toolResult["content"]![0]!["text"]!.GetValue<string>())!.AsObject();

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        for (var i = 0; i < 80 && !condition(); i++) await Task.Delay(25, ct);
        Assert.True(condition());
    }

    private sealed record Pair(Project Project, ProjectItem Parent, RecordingBridge ParentBridge, ProjectItem Worker, RecordingBridge WorkerBridge, CollabCoordinator Coordinator) : IDisposable
    {
        public void Dispose() => Coordinator.Dispose();
    }

    private static async Task<Pair> SetUpPairAsync(string prefix)
    {
        await Task.Yield();
        var dir = Directory.CreateTempSubdirectory(prefix).FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Lead", Surface = AgentSurface.Gui };
        var worker = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Worker", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);
        projects.AddItem(project, worker, activate: false);
        var coordinator = new CollabCoordinator(
            projects,
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            store: AppHost.Get<CollabStateStore>());
        coordinator.Server.Start();
        var parentBridge = new RecordingBridge(parent.Id, "claude", parent.Title, dir);
        var workerBridge = new RecordingBridge(worker.Id, "codex", worker.Title, dir);
        coordinator.RegisterGuiSession(parentBridge);
        coordinator.RegisterGuiSession(workerBridge);
        return new Pair(project, parent, parentBridge, worker, workerBridge, coordinator);
    }

    [AvaloniaFact, FreshApp]
    public async Task Reply_thread_reports_typed_result_and_await_events_reads_it_back()
    {
        var ct = TestContext.Current.CancellationToken;
        using var pair = await SetUpPairAsync("octopus-prim03-");
        var delegated = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = "codex", ["title"] = "Implement", ["goal"] = "Implement the change.", ["surface"] = "gui" },
            ct));
        var childId = delegated["session_id"]!.GetValue<string>();
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var deliveryId = delegated["delivery_id"]!.GetValue<string>();

        var reply = Body(await pair.Coordinator.CallToolAsync(
            childId,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Implemented the change.",
                ["outcome"] = "agreed",
                ["summary"] = "All tests pass; report attached.",
                ["artifacts"] = new JsonArray("reports/unit.xml", "https://example.test/artifacts/1"),
                ["modified_files"] = new JsonArray("src/Feature.cs"),
                ["delivery_id"] = deliveryId,
            },
            ct));

        Assert.Null(reply["isError"]);
        Assert.True(reply["recorded"]!.GetValue<bool>());
        Assert.Equal("delivered", reply["delivery"]!.GetValue<string>());
        Assert.Equal(pair.Parent.Id, reply["delivered_to"]!.GetValue<string>());
        Assert.Equal("agreed", reply["status"]!.GetValue<string>());
        Assert.Equal("agreed", reply["outcome"]!.GetValue<string>());
        Assert.Equal("agreed", reply["exit_reason"]!.GetValue<string>());
        Assert.Equal("All tests pass; report attached.", reply["summary"]!.GetValue<string>());
        Assert.Equal(deliveryId, reply["delivery_id"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(reply["reply_id"]!.GetValue<string>()));
        Assert.False(reply.ContainsKey("deduplicated"));
        var structured = reply["structured_result"]!.AsObject();
        Assert.Equal("agreed", structured["outcome"]!.GetValue<string>());
        Assert.Equal("All tests pass; report attached.", structured["summary"]!.GetValue<string>());
        Assert.Equal(2, structured["artifacts"]!.AsArray().Count);
        Assert.Equal("src/Feature.cs", Assert.Single(structured["modified_files"]!.AsArray())!.GetValue<string>());

        var read = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "await_events",
            new JsonObject { ["ids"] = new JsonArray(taskId, threadId), ["timeout_seconds"] = 2 },
            ct));
        var task = read["tasks"]!.AsArray().Single(t => t!["task_id"]!.GetValue<string>() == taskId)!;
        Assert.Equal("agreed", task["exit_reason"]!.GetValue<string>());
        Assert.Equal(deliveryId, task["delivery_id"]!.GetValue<string>());
        Assert.Equal("agreed", task["structured_result"]!["outcome"]!.GetValue<string>());
        Assert.Equal("All tests pass; report attached.", task["structured_result"]!["summary"]!.GetValue<string>());

        var thread = read["threads"]!.AsArray().Single(t => t!["thread_id"]!.GetValue<string>() == threadId)!;
        Assert.Equal("agreed", thread["status"]!.GetValue<string>());
        Assert.Equal("Implemented the change.", thread["latest_message"]!.GetValue<string>());
        Assert.Equal("agreed", thread["exit_reason"]!.GetValue<string>());
        Assert.Equal(deliveryId, thread["delivery_id"]!.GetValue<string>());
        Assert.Equal("src/Feature.cs", Assert.Single(thread["structured_result"]!["modified_files"]!.AsArray())!.GetValue<string>());

        // The ledger keeps the references verbatim and reads no reported path: no file exists at either location.
        Assert.False(File.Exists(Path.Combine(pair.Project.Path, "reports/unit.xml")));
    }

    [AvaloniaFact, FreshApp]
    public async Task Structured_result_read_survives_restart()
    {
        var ct = TestContext.Current.CancellationToken;
        var pair = await SetUpPairAsync("octopus-prim03-restart-");
        var delegated = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = "codex", ["title"] = "Audit", ["goal"] = "Audit the change.", ["surface"] = "gui" },
            ct));
        var childId = delegated["session_id"]!.GetValue<string>();
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();

        var reply = Body(await pair.Coordinator.CallToolAsync(
            childId,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Audit complete.",
                ["outcome"] = "agreed",
                ["summary"] = "No findings.",
                ["artifacts"] = new JsonArray("reports/audit.json"),
                ["modified_files"] = new JsonArray("src/Audited.cs"),
            },
            ct));
        Assert.Null(reply["isError"]);
        var messageCount = pair.Coordinator.FindThread(threadId)!.Messages.Count;

        var store = AppHost.Get<CollabStateStore>();
        pair.Coordinator.Dispose(); // flushes the ledger
        Assert.True(File.Exists(store.FilePath));
        using var restored = new CollabCoordinator(
            AppHost.Get<IProjectService>(),
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            store: store);
        Assert.Equal(messageCount, restored.FindThread(threadId)!.Messages.Count);

        var read = Body(await restored.CallToolAsync(
            pair.Parent.Id,
            "await_events",
            new JsonObject { ["ids"] = new JsonArray(taskId, threadId), ["timeout_seconds"] = 2 },
            ct));
        var thread = read["threads"]!.AsArray().Single(t => t!["thread_id"]!.GetValue<string>() == threadId)!;
        Assert.Equal("No findings.", thread["structured_result"]!["summary"]!.GetValue<string>());
        Assert.Equal("agreed", thread["exit_reason"]!.GetValue<string>());
        Assert.Equal("src/Audited.cs", Assert.Single(thread["structured_result"]!["modified_files"]!.AsArray())!.GetValue<string>());
        Assert.Equal(taskId, read["tasks"]!.AsArray().Single()!["task_id"]!.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Reply_thread_rejects_a_delivery_id_that_is_not_an_open_turn()
    {
        var ct = TestContext.Current.CancellationToken;
        using var pair = await SetUpPairAsync("octopus-prim03-binding-");
        var delegated = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = "codex", ["title"] = "Binding", ["goal"] = "Bind the reply.", ["surface"] = "gui" },
            ct));
        var childId = delegated["session_id"]!.GetValue<string>();
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var deliveryId = delegated["delivery_id"]!.GetValue<string>();
        var messagesBefore = pair.Coordinator.FindThread(threadId)!.Messages.Count;

        var rejected = await pair.Coordinator.CallToolAsync(
            childId,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "This must not be recorded.",
                ["outcome"] = "agreed",
                ["delivery_id"] = "dlv_not_an_open_turn",
            },
            ct);
        Assert.True(rejected["isError"]?.GetValue<bool>());
        Assert.Contains("delivery_id", rejected["content"]![0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(messagesBefore, pair.Coordinator.FindThread(threadId)!.Messages.Count);
        Assert.Equal(CollabTaskStatus.Running, pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single().Status);

        // A foreign thread's delivery id is no more valid than a made-up one.
        var other = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = "codex", ["title"] = "Other", ["goal"] = "Another task.", ["surface"] = "gui" },
            ct));
        var foreignDeliveryId = other["delivery_id"]!.GetValue<string>();
        var wrongThread = await pair.Coordinator.CallToolAsync(
            childId,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Wrong thread.",
                ["outcome"] = "agreed",
                ["delivery_id"] = foreignDeliveryId,
            },
            ct);
        Assert.True(wrongThread["isError"]?.GetValue<bool>());
        Assert.Equal(messagesBefore, pair.Coordinator.FindThread(threadId)!.Messages.Count);

        // The actual open delivery still works.
        var accepted = Body(await pair.Coordinator.CallToolAsync(
            childId,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Bound correctly.",
                ["outcome"] = "agreed",
                ["delivery_id"] = deliveryId,
            },
            ct));
        Assert.Null(accepted["isError"]);
        Assert.Equal(deliveryId, accepted["delivery_id"]!.GetValue<string>());
        Assert.Equal(taskId, pair.Coordinator.GetTasksForItem(pair.Parent.Id).First(t => t.TaskId == taskId).TaskId);
    }

    [Fact]
    public void Reply_contract_exposes_delivery_id_opt_in_idempotency_key_and_cursor_read()
    {
        var tool = new Octopus.App.Collab.Tools.ReplyThreadTool();
        Assert.True(tool.InputSchema["properties"]!.AsObject().ContainsKey("idempotency_key"));
        Assert.Contains("idempotency_key", tool.Description, StringComparison.Ordinal);
        Assert.True(tool.InputSchema["properties"]!.AsObject().ContainsKey("delivery_id"));
        var awaitTool = new Octopus.App.Collab.Tools.AwaitEventsTool();
        Assert.True(awaitTool.InputSchema["properties"]!.AsObject().ContainsKey("after_seq"));
        Assert.Contains("after_seq", awaitTool.Description, StringComparison.Ordinal);
        Assert.Contains("exact ids filter shape", awaitTool.Description, StringComparison.Ordinal);
        Assert.Contains("bounded and global", awaitTool.Description, StringComparison.Ordinal);
        Assert.Contains("only retained events", awaitTool.Description, StringComparison.Ordinal);
        Assert.Contains("does not prove", awaitTool.Description, StringComparison.Ordinal);
        var afterSeqDescription = awaitTool.InputSchema["properties"]!["after_seq"]!["description"]!.GetValue<string>();
        Assert.Contains("exact ids filter shape", afterSeqDescription, StringComparison.Ordinal);
        Assert.Contains("bounded and global", afterSeqDescription, StringComparison.Ordinal);
        Assert.Contains("only retained events", afterSeqDescription, StringComparison.Ordinal);
        Assert.Contains("does not prove", afterSeqDescription, StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task Reply_thread_needs_input_keeps_the_task_open_and_reports_the_exit_reason()
    {
        var ct = TestContext.Current.CancellationToken;
        using var pair = await SetUpPairAsync("octopus-prim03-input-");
        var delegated = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = pair.Worker.Id, ["title"] = "Migrate", ["goal"] = "Migrate the schema." },
            ct));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();

        var reply = Body(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Which database should I target?",
                ["outcome"] = "needs_input",
                ["summary"] = "Blocked on the database choice.",
            },
            ct));
        Assert.Equal("needs_input", reply["outcome"]!.GetValue<string>());
        Assert.Equal("needs_input", reply["exit_reason"]!.GetValue<string>());
        Assert.Equal("continue", reply["status"]!.GetValue<string>());
        Assert.Equal(CollabTaskStatus.Running, pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single().Status);

        var read = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "await_events",
            new JsonObject { ["ids"] = new JsonArray(taskId, threadId), ["timeout_seconds"] = 2 },
            ct));
        var task = read["tasks"]!.AsArray().Single(t => t!["task_id"]!.GetValue<string>() == taskId)!;
        Assert.Equal("running", task["status"]!.GetValue<string>());
        Assert.Equal("needs_input", task["exit_reason"]!.GetValue<string>());
        Assert.Equal("needs_input", task["structured_result"]!["outcome"]!.GetValue<string>());

        // The parent can answer on the same thread; the next explicit report settles the still-running task.
        var answer = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = pair.Worker.Id, ["thread_id"] = threadId, ["message"] = "Use SQLite." },
            ct));
        Assert.Null(answer["isError"]);

        var followUp = Body(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Done with SQLite.",
                ["outcome"] = "agreed",
                ["summary"] = "Schema migrated to SQLite.",
            },
            ct));
        Assert.Null(followUp["isError"]);
        Assert.Equal("agreed", followUp["outcome"]!.GetValue<string>());

        var completed = pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single();
        Assert.Equal(CollabTaskStatus.Completed, completed.Status);
        Assert.Equal("agreed", completed.Outcome);
        Assert.Equal("agreed", completed.ExitReason);
        Assert.Equal("agreed", pair.Coordinator.FindThread(threadId)!.Messages.Last().Outcome);
    }

    [AvaloniaFact, FreshApp]
    public async Task Implicit_end_of_turn_result_is_tentative_and_keeps_the_legacy_agreed_status()
    {
        var ct = TestContext.Current.CancellationToken;
        using var pair = await SetUpPairAsync("octopus-prim03-implicit-");
        var delegated = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = pair.Worker.Id, ["title"] = "Check", ["goal"] = "Check the build." },
            ct));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();

        // The worker ends its turn without calling reply_thread: a reported outcome we did not get from the tool.
        pair.Coordinator.NotifyTurnCompleted(pair.Worker.Id, "I believe the build is green.");
        await WaitUntilAsync(() => pair.Coordinator.FindThread(threadId)!.Messages.Last().FromItemId == pair.Worker.Id, ct);

        var read = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "await_events",
            new JsonObject { ["ids"] = new JsonArray(taskId, threadId), ["timeout_seconds"] = 2 },
            ct));
        var thread = read["threads"]!.AsArray().Single(t => t!["thread_id"]!.GetValue<string>() == threadId)!;
        Assert.Equal("agreed", thread["status"]!.GetValue<string>()); // legacy behaviour
        Assert.Equal("I believe the build is green.", thread["latest_message"]!.GetValue<string>());
        Assert.Equal("tentative_implicit_report", thread["exit_reason"]!.GetValue<string>());
        Assert.Null(thread["structured_result"]?["outcome"]?.GetValue<string>());

        var task = read["tasks"]!.AsArray().Single(t => t!["task_id"]!.GetValue<string>() == taskId)!;
        Assert.Equal("completed", task["status"]!.GetValue<string>());
        Assert.Equal("tentative_implicit_report", task["exit_reason"]!.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Uncorrelated_terminal_result_is_ambiguous_rather_than_a_definite_outcome()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-prim03-pty-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Lead", Surface = AgentSurface.Gui };
        var cli = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "CLI", Surface = AgentSurface.Terminal };
        projects.AddItem(project, parent);
        projects.AddItem(project, cli, activate: false);
        using var coordinator = new CollabCoordinator(
            projects,
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            signals: AppHost.Get<ISignalHub>(),
            terminalSessions: AppHost.Get<TerminalSessionRegistry>());
        coordinator.Server.Start();
        var parentBridge = new RecordingBridge(parent.Id, "claude", parent.Title, dir);
        coordinator.RegisterGuiSession(parentBridge);

        var factory = AppHost.Get<FakeTerminalConnectionFactory>();
        AppHost.Get<TerminalSessionRegistry>().GetOrStart(
            cli.Id, AppHost.Get<IItemLaunchService>().Plan(project, cli), factory,
            new TKCode.Terminal.Core.TerminalSize(80, 24, 0, 0),
            TerminalPalettes.Dark, TKCode.Terminal.Core.ColorScheme.Dark, 1000, out _);
        var pty = factory.Connections.Last();
        string Written() => string.Concat(pty.Written);

        var delegated = Body(await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = cli.Id, ["title"] = "Run", ["goal"] = "Run the suite." },
            ct));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        await WaitUntilAsync(() => Written().Contains("Run the suite.", StringComparison.Ordinal), ct);

        AppHost.Get<ISignalHub>().Publish(new AgentSignal("claude", "stop", cli.Id, "", 0, 0, "{}"));
        await WaitUntilAsync(() => coordinator.FindThread(threadId)!.Messages.Last().FromItemId == cli.Id, ct);

        var read = Body(await coordinator.CallToolAsync(
            parent.Id,
            "await_events",
            new JsonObject { ["ids"] = new JsonArray(taskId, threadId), ["timeout_seconds"] = 2 },
            ct));
        var thread = read["threads"]!.AsArray().Single(t => t!["thread_id"]!.GetValue<string>() == threadId)!;
        Assert.Equal("ambiguous_terminal_output", thread["exit_reason"]!.GetValue<string>());
        Assert.Null(thread["structured_result"]?["outcome"]?.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(thread["latest_message"]!.GetValue<string>()));

        var task = read["tasks"]!.AsArray().Single(t => t!["task_id"]!.GetValue<string>() == taskId)!;
        Assert.Equal("completed", task["status"]!.GetValue<string>());
        Assert.Equal("ambiguous_terminal_output", task["exit_reason"]!.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Task_only_waiter_gets_needs_input_promptly_and_the_answer_updates_activity()
    {
        var ct = TestContext.Current.CancellationToken;
        using var pair = await SetUpPairAsync("octopus-prim03-task-wait-");
        var delegated = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = pair.Worker.Id, ["title"] = "Wait", ["goal"] = "Wait for input." },
            ct));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();

        var wait = pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "await_events",
            new JsonObject { ["ids"] = new JsonArray(taskId), ["timeout_seconds"] = 3 },
            ct);
        await WaitUntilAsync(() => pair.Coordinator.PendingAwaitCount == 1, ct);

        var started = DateTimeOffset.UtcNow;
        var reply = Body(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Which target?",
                ["outcome"] = "needs_input",
                ["summary"] = "Waiting for the target.",
            },
            ct));
        var read = Body(await wait);
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(2));
        Assert.Equal("delivered_via_await", reply["delivery"]!.GetValue<string>());
        var task = read["tasks"]!.AsArray().Single(t => t!["task_id"]!.GetValue<string>() == taskId)!;
        Assert.Equal("needs_input", task["outcome"]!.GetValue<string>());
        Assert.Equal("Waiting for caller input", task["latest_activity"]!.GetValue<string>());

        var answer = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = pair.Worker.Id, ["thread_id"] = threadId, ["message"] = "Use staging." },
            ct));
        Assert.Null(answer["isError"]);
        var answered = pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single(t => t.TaskId == taskId);
        Assert.Contains("answered", answered.LatestActivity, StringComparison.OrdinalIgnoreCase);
    }

    [AvaloniaFact, FreshApp]
    public async Task Continue_stays_running_and_parent_reply_then_final_agreed_updates_task_and_thread()
    {
        var ct = TestContext.Current.CancellationToken;
        using var pair = await SetUpPairAsync("octopus-prim03-continue-");
        var delegated = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = pair.Worker.Id, ["title"] = "Continue", ["goal"] = "Continue the work." },
            ct));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var initialDeliveryId = delegated["delivery_id"]!.GetValue<string>();

        var first = Body(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "First half.", ["outcome"] = "continue", ["summary"] = "First half." },
            ct));
        Assert.Equal("continue", first["outcome"]!.GetValue<string>());
        var continuing = pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single();
        Assert.Equal(CollabTaskStatus.Running, continuing.Status);
        Assert.Equal("Continuing", continuing.LatestActivity);

        var answer = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Please continue.", ["status"] = "continue" },
            ct));
        Assert.Equal("delivered", answer["delivery"]!.GetValue<string>());
        Assert.Equal(CollabTaskStatus.Running, pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single().Status);

        var final = Body(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Finished.", ["outcome"] = "agreed", ["summary"] = "Final result." },
            ct));
        Assert.False(string.IsNullOrWhiteSpace(final["delivery_id"]?.GetValue<string>()));
        var task = pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single(t => t.TaskId == taskId);
        Assert.Equal(CollabTaskStatus.Completed, task.Status);
        Assert.Equal("agreed", task.Outcome);
        Assert.Equal("agreed", task.ExitReason);

        var read = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "await_events",
            new JsonObject { ["ids"] = new JsonArray(taskId, threadId), ["timeout_seconds"] = 2 },
            ct));
        var taskJson = read["tasks"]!.AsArray().Single(t => t!["task_id"]!.GetValue<string>() == taskId)!;
        var threadJson = read["threads"]!.AsArray().Single(t => t!["thread_id"]!.GetValue<string>() == threadId)!;
        Assert.Equal("agreed", taskJson["structured_result"]!["outcome"]!.GetValue<string>());
        Assert.Equal("agreed", threadJson["structured_result"]!["outcome"]!.GetValue<string>());
        Assert.Equal(final["delivery_id"]!.GetValue<string>(), taskJson["result_delivery_id"]?.GetValue<string>());
        Assert.Equal(threadJson["delivery_id"]?.GetValue<string>(), taskJson["result_delivery_id"]?.GetValue<string>());
        Assert.NotEqual(initialDeliveryId, taskJson["result_delivery_id"]?.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Reused_delegation_exposes_its_delivery_id_and_follow_up_updates_the_result_id()
    {
        var ct = TestContext.Current.CancellationToken;
        using var pair = await SetUpPairAsync("octopus-prim03-reuse-");
        var delegated = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = pair.Worker.Id, ["title"] = "Reuse", ["goal"] = "Reuse this session." },
            ct));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var initialDeliveryId = delegated["delivery_id"]?.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(initialDeliveryId));
        Assert.Equal(initialDeliveryId, pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single().DeliveryId);

        var first = Body(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "First half.", ["outcome"] = "continue", ["summary"] = "First half." },
            ct));
        Assert.Equal(initialDeliveryId, first["delivery_id"]!.GetValue<string>());

        var follow = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = pair.Worker.Id, ["thread_id"] = threadId, ["message"] = "Continue." },
            ct));
        Assert.Null(follow["isError"]);
        var final = Body(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Finished.", ["outcome"] = "agreed", ["summary"] = "Final." },
            ct));
        var finalDeliveryId = final["delivery_id"]!.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(finalDeliveryId));
        Assert.NotEqual(initialDeliveryId, finalDeliveryId);

        var read = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "await_events",
            new JsonObject { ["ids"] = new JsonArray(taskId, threadId), ["timeout_seconds"] = 2 },
            ct));
        var task = read["tasks"]!.AsArray().Single(t => t!["task_id"]!.GetValue<string>() == taskId)!;
        var thread = read["threads"]!.AsArray().Single(t => t!["thread_id"]!.GetValue<string>() == threadId)!;
        Assert.Equal(initialDeliveryId, task["delivery_id"]!.GetValue<string>());
        Assert.Equal(finalDeliveryId, task["result_delivery_id"]!.GetValue<string>());
        Assert.Equal(finalDeliveryId, thread["delivery_id"]!.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Reply_thread_continue_keeps_the_task_open_until_a_later_agreed_report()
    {
        var ct = TestContext.Current.CancellationToken;
        using var pair = await SetUpPairAsync("octopus-prim03-continue-open-");
        var delegated = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = pair.Worker.Id, ["title"] = "Inspect", ["goal"] = "Inspect the repository." },
            ct));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();

        var reply = Body(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Still inspecting.",
                ["outcome"] = "continue",
                ["summary"] = "First pass done; continuing.",
            },
            ct));
        Assert.Equal("continue", reply["outcome"]!.GetValue<string>());
        Assert.Equal("continue", reply["status"]!.GetValue<string>());
        Assert.Equal(CollabTaskStatus.Running, pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single().Status);

        var read = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "await_events",
            new JsonObject { ["ids"] = new JsonArray(taskId, threadId), ["timeout_seconds"] = 2 },
            ct));
        var task = read["tasks"]!.AsArray().Single(t => t!["task_id"]!.GetValue<string>() == taskId)!;
        Assert.Equal("running", task["status"]!.GetValue<string>());
        Assert.Equal("continue", task["structured_result"]!["outcome"]!.GetValue<string>());

        var final = Body(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Inspection complete.",
                ["outcome"] = "agreed",
                ["summary"] = "Repository inspected.",
            },
            ct));
        Assert.Equal("agreed", final["outcome"]!.GetValue<string>());
        var completed = pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single();
        Assert.Equal(CollabTaskStatus.Completed, completed.Status);
        Assert.Equal("agreed", completed.Outcome);
    }

    [AvaloniaFact, FreshApp]
    public async Task Parent_reply_thread_answer_clears_the_needs_input_activity()
    {
        var ct = TestContext.Current.CancellationToken;
        using var pair = await SetUpPairAsync("octopus-prim03-input-reply-");
        var delegated = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = pair.Worker.Id, ["title"] = "Ask", ["goal"] = "Ask before continuing." },
            ct));
        var threadId = delegated["thread_id"]!.GetValue<string>();

        var question = Body(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Which target?", ["outcome"] = "needs_input", ["summary"] = "Waiting for the target." },
            ct));
        Assert.Equal("needs_input", question["outcome"]!.GetValue<string>());
        var waiting = pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single();
        Assert.Equal("Waiting for caller input", waiting.LatestActivity);

        var answer = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Use staging.", ["status"] = "continue" },
            ct));
        Assert.Equal("delivered", answer["delivery"]!.GetValue<string>());
        var answered = pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single();
        Assert.Equal(CollabTaskStatus.Running, answered.Status);
        Assert.DoesNotContain("waiting for caller input", answered.LatestActivity, StringComparison.OrdinalIgnoreCase);
        Assert.False(string.IsNullOrWhiteSpace(answered.LatestActivity));

        var final = Body(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Done with staging.", ["outcome"] = "agreed", ["summary"] = "Staging configured." },
            ct));
        Assert.Equal("agreed", final["outcome"]!.GetValue<string>());
        Assert.Equal(CollabTaskStatus.Completed, pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single().Status);
    }

    [AvaloniaFact, FreshApp]
    public async Task Over_limit_references_are_refused_before_mutation_and_accepted_values_are_exact()
    {
        var ct = TestContext.Current.CancellationToken;
        using var pair = await SetUpPairAsync("octopus-prim03-refs-");
        var delegated = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = pair.Worker.Id, ["title"] = "Refs", ["goal"] = "Check references." },
            ct));
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var firstPath = string.Join("/", Enumerable.Repeat("ordinary-reports-build-results", 18)) + "/unit.xml";
        var secondPath = string.Join("/", Enumerable.Repeat("ordinary-reports-build-results", 18)) + "/lint.xml";
        Assert.True(firstPath.Length > 512 && secondPath.Length > 512);
        var messagesBefore = pair.Coordinator.FindThread(threadId)!.Messages.Count;

        var refused = await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Too long.",
                ["outcome"] = "agreed",
                ["artifacts"] = new JsonArray(firstPath, secondPath),
            },
            ct);
        Assert.True(refused["isError"]?.GetValue<bool>());
        Assert.Contains("512", refused["content"]![0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(messagesBefore, pair.Coordinator.FindThread(threadId)!.Messages.Count);

        var exactA = "  reports/with space #1.json  ";
        var exactB = "urn:example:report#case";
        var accepted = Body(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Exact reports.",
                ["outcome"] = "agreed",
                ["artifacts"] = new JsonArray(exactA, exactB, exactA),
                ["modified_files"] = new JsonArray(exactA),
            },
            ct));
        Assert.Null(accepted["isError"]);
        var artifacts = accepted["structured_result"]!["artifacts"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Equal(new[] { exactA, exactB, exactA }, artifacts);
        Assert.Equal(exactA, Assert.Single(accepted["structured_result"]!["modified_files"]!.AsArray())!.GetValue<string>());

        var read = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "await_events",
            new JsonObject { ["ids"] = new JsonArray(threadId), ["timeout_seconds"] = 2 },
            ct));
        var thread = read["threads"]!.AsArray().Single(t => t!["thread_id"]!.GetValue<string>() == threadId)!;
        Assert.Equal(new[] { exactA, exactB, exactA }, thread["structured_result"]!["artifacts"]!.AsArray().Select(n => n!.GetValue<string>()).ToList());
    }

    [AvaloniaFact, FreshApp]
    public async Task Explicit_blank_delivery_id_is_rejected_while_omission_infers_the_open_turn()
    {
        var ct = TestContext.Current.CancellationToken;
        using var pair = await SetUpPairAsync("octopus-prim03-blank-");
        var delegated = Body(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = pair.Worker.Id, ["title"] = "Blank", ["goal"] = "Blank delivery check." },
            ct));
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var messagesBefore = pair.Coordinator.FindThread(threadId)!.Messages.Count;

        var blank = await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Blank id.", ["outcome"] = "agreed", ["delivery_id"] = "" },
            ct);
        Assert.True(blank["isError"]?.GetValue<bool>());
        Assert.Contains("delivery_id", blank["content"]![0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(messagesBefore, pair.Coordinator.FindThread(threadId)!.Messages.Count);

        var omitted = Body(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Omitted id.", ["outcome"] = "agreed" },
            ct));
        Assert.Null(omitted["isError"]);
        Assert.False(string.IsNullOrWhiteSpace(omitted["delivery_id"]!.GetValue<string>()));
    }
}
