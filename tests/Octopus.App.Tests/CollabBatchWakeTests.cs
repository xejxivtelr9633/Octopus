using System.Reflection;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.Collab;
using Octopus.App.Collab.Ledger;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;
using Octopus.Terminal.Avalonia;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// The first public batch slice: an opt-in <c>all</c> + <c>idle_only</c> batch opened by one session, joined through
/// <c>delegate_task</c>, and sealed. Member reports settle the batch silently; exactly one aggregate wake reaches the
/// owner when the last member settles, queued until a busy owner is idle. Ownership, failed durable writes, restarts,
/// retries and a plain non-batch delegation are the controls.
/// </summary>
public sealed class CollabBatchWakeTests
{
    private sealed class RecordingBridge(string itemId, string agentId, string title, string cwd) : ICollabSessionBridge
    {
        private readonly object _gate = new();
        private readonly List<string> _queuedWhileBusy = [];
        private int _deliveryAttempts;

        public string ItemId => itemId;
        public string AgentId => agentId;
        public string DisplayTitle => title;
        public string WorkingDirectory => cwd;
        public bool IsBusy { get; set; }
        public bool IsConnected { get; set; } = true;
        public string? CurrentStatusDetail { get; set; }
        public bool Accept { get; set; } = true;
        public bool ThrowOnDelivery { get; set; }
        public List<string> DeliveredPrompts { get; } = [];
        public List<string> QueuedPrompts { get; } = [];
        public int DeliveryAttempts => Volatile.Read(ref _deliveryAttempts);

        public Task<bool> DeliverCollabPromptAsync(CollabDeliveryRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _deliveryAttempts);
            if (ThrowOnDelivery) throw new IOException("fixture bridge failed");
            if (!Accept) return Task.FromResult(false);
            lock (_gate)
            {
                if (IsBusy)
                {
                    _queuedWhileBusy.Add(request.PromptText);
                    QueuedPrompts.Add(request.PromptText);
                    return Task.FromResult(true);
                }
                DeliveredPrompts.Add(request.PromptText);
            }
            return Task.FromResult(true);
        }

        public Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default) =>
            DeliverCollabPromptAsync(new CollabDeliveryRequest(promptText, threadId, taskId), cancellationToken);

        /// <summary>Finishes the owner's current turn: queued prompts become real prompts in order.</summary>
        public void BecomeIdle()
        {
            lock (_gate)
            {
                IsBusy = false;
                foreach (var prompt in _queuedWhileBusy)
                {
                    QueuedPrompts.Remove(prompt);
                    DeliveredPrompts.Add(prompt);
                }
                _queuedWhileBusy.Clear();
            }
        }

        public int CancelQueuedCollabPrompts(string? threadId = null, string? taskId = null) => 0;
        public string ReadRecentSummary(int maxTurns = 5) => "Summary";
    }

    private sealed class TempPaths(string root) : IAppPaths, IDisposable
    {
        public string DataDirectory { get; set; } = Path.Combine(root, "data");
        public string CacheDirectory => Path.Combine(root, "cache");

        public void Dispose()
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    private static JsonObject Body(JsonObject toolResult)
    {
        var text = toolResult["content"]![0]!["text"]!.GetValue<string>();
        try
        {
            return JsonNode.Parse(text)!.AsObject();
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"Tool result is not a JSON object: {text}", ex);
        }
    }

    private static string Message(JsonObject result) =>
        result["content"]![0]!["text"]!.GetValue<string>();

    private sealed record Fixture(
        Project Project,
        ProjectItem Parent,
        RecordingBridge ParentBridge,
        ProjectItem[] Workers,
        RecordingBridge[] WorkerBridges,
        CollabCoordinator Coordinator,
        CollabStateStore Store);

    private static async Task<Fixture> CreateAsync(int workerCount, CollabStateStore? store = null)
    {
        await Task.Yield();
        var dir = Directory.CreateTempSubdirectory("octopus-0c-batch-wake-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Parent", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);
        var workers = new ProjectItem[workerCount];
        var bridges = new RecordingBridge[workerCount];
        for (var i = 0; i < workerCount; i++)
        {
            workers[i] = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = $"Worker {i + 1}", Surface = AgentSurface.Gui };
            projects.AddItem(project, workers[i], activate: false);
            bridges[i] = new RecordingBridge(workers[i].Id, "codex", workers[i].Title, dir);
        }
        var effectiveStore = store ?? AppHost.Get<CollabStateStore>();
        var coordinator = store is null
            ? (CollabCoordinator)AppHost.Get<ICollabCoordinator>()
            : new CollabCoordinator(
                projects,
                AppHost.Get<IAgentCatalog>(),
                AppHost.Get<IAgentScanner>(),
                AppHost.Get<ISettingsStore>(),
                new CollabMcpServer(),
                store: store);
        coordinator.Server.Start();
        var parentBridge = new RecordingBridge(parent.Id, "claude", parent.Title, dir);
        coordinator.RegisterGuiSession(parentBridge);
        foreach (var bridge in bridges) coordinator.RegisterGuiSession(bridge);
        return new Fixture(project, parent, parentBridge, workers, bridges, coordinator, effectiveStore);
    }

    private static CollabBatchRecord? ReadBatch(CollabStateStore store, string batchId)
    {
        using var ledger = new CollabLedger(store);
        ledger.Restore();
        return ledger.FindBatch(batchId);
    }

    private static ProjectItem AddTerminalParent(Project project, string title)
    {
        var parent = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = title,
            Surface = AgentSurface.Terminal,
        };
        AppHost.Get<IProjectService>().AddItem(project, parent, activate: false);
        return parent;
    }

    private static FakeTerminalConnection StartTerminal(Project project, ProjectItem parent)
    {
        var factory = AppHost.Get<FakeTerminalConnectionFactory>();
        AppHost.Get<TerminalSessionRegistry>().GetOrStart(
            parent.Id,
            AppHost.Get<IItemLaunchService>().Plan(project, parent),
            factory,
            new TKCode.Terminal.Core.TerminalSize(80, 24, 0, 0),
            TerminalPalettes.Dark,
            TKCode.Terminal.Core.ColorScheme.Dark,
            1000,
            out _);
        return factory.Connections[^1];
    }

    private static string TerminalText(FakeTerminalConnection connection) => string.Concat(connection.Written);

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) throw new TimeoutException("Condition was not met in time.");
            await Task.Delay(20, ct);
        }
    }

    private static async Task<bool> PollUntilAsync(Func<bool> condition, CancellationToken ct, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) return false;
            await Task.Delay(20, ct);
        }
        return true;
    }

    private static async Task<string> OpenBatchAsync(CollabCoordinator coordinator, ProjectItem parent, CancellationToken ct, string? key = null)
    {
        var opened = Body(await coordinator.CallToolAsync(
            parent.Id,
            "batch_open",
            new JsonObject
            {
                ["title"] = "Wave one",
                ["join_policy"] = "all",
                ["wake_policy"] = "idle_only",
                ["idempotency_key"] = key,
            },
            ct));
        return opened["batch_id"]!.GetValue<string>();
    }

    private static Task<JsonObject> DelegateAsync(
        CollabCoordinator coordinator, ProjectItem parent, ProjectItem worker, string goal, string? batchId, CancellationToken ct) =>
        coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject
            {
                ["target"] = worker.Id,
                ["goal"] = goal,
                ["batch_id"] = batchId,
            },
            ct);

    private static Task<JsonObject> ReportAsync(
        CollabCoordinator coordinator, ProjectItem worker, string threadId, string message, CancellationToken ct, string? key = null)
    {
        var args = new JsonObject
        {
            ["thread_id"] = threadId,
            ["message"] = message,
            ["status"] = "agreed",
        };
        if (key is not null) args["idempotency_key"] = key;
        return coordinator.CallToolAsync(worker.Id, "reply_thread", args, ct);
    }

    private static async Task<string> ArrangeDeferredTerminalWakeAsync(
        Fixture f,
        ProjectItem parent,
        string message,
        CancellationToken ct)
    {
        var batchId = await OpenBatchAsync(f.Coordinator, parent, ct);
        var task = Body(await DelegateAsync(f.Coordinator, parent, f.Workers[0], "Work.", batchId, ct));
        await f.Coordinator.CallToolAsync(parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct);
        var reported = Body(await ReportAsync(f.Coordinator, f.Workers[0], task["thread_id"]!.GetValue<string>(), message, ct));
        Assert.Equal("queued_for_idle", reported["delivery"]!.GetValue<string>());
        Assert.Equal("queued_for_idle", ReadBatch(f.Store, batchId)?.WakeDeliveryState);
        return batchId;
    }

    private static void WriteBatchWakeStateForTests(CollabCoordinator coordinator, string batchId, string state)
    {
        var ledger = (CollabLedger)typeof(CollabCoordinator)
            .GetField("_ledger", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(coordinator)!;
        CollabBatchRecord batch;
        lock (ledger.Gate)
        {
            batch = ledger.FindBatch(batchId)!;
        }
        typeof(CollabCoordinator)
            .GetMethod("SetBatchWakeState", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(coordinator, [batch, state]);
    }

    private static void ReplayInitialQueuedWakeWrite(CollabCoordinator coordinator, string batchId) =>
        WriteBatchWakeStateForTests(coordinator, batchId, "queued_for_idle");

    [AvaloniaFact, FreshApp]
    public async Task Three_workers_reporting_out_of_order_wake_the_parent_exactly_once_at_the_threshold()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(3);
        using var _ = f.Coordinator;
        var batchId = await OpenBatchAsync(f.Coordinator, f.Parent, ct);

        var tasks = new List<JsonObject>();
        foreach (var worker in f.Workers)
        {
            var response = Body(await DelegateAsync(f.Coordinator, f.Parent, worker, "Do your part.", batchId, ct));
            Assert.Equal(batchId, response["batch_id"]!.GetValue<string>());
            tasks.Add(response);
        }
        // Each worker got its own delegation prompt; the parent got none.
        Assert.All(f.WorkerBridges, b => Assert.Single(b.DeliveredPrompts));
        Assert.Empty(f.ParentBridge.DeliveredPrompts);

        var sealedResult = Body(await f.Coordinator.CallToolAsync(
            f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId, ["expected_count"] = 3 }, ct));
        Assert.Equal("sealed", sealedResult["state"]!.GetValue<string>());
        Assert.False(sealedResult["triggered"]!.GetValue<bool>());

        // Out of order: 3, then 1, then 2. No parent prompt or await_events call before the threshold.
        var first = Body(await ReportAsync(f.Coordinator, f.Workers[2], tasks[2]["thread_id"]!.GetValue<string>(), "Three done.", ct));
        Assert.Equal("batched_pending_seal", first["delivery"]!.GetValue<string>());
        var second = Body(await ReportAsync(f.Coordinator, f.Workers[0], tasks[0]["thread_id"]!.GetValue<string>(), "One done.", ct));
        Assert.Equal("batched_pending_seal", second["delivery"]!.GetValue<string>());
        Assert.Empty(f.ParentBridge.DeliveredPrompts);
        Assert.Equal(0, f.Coordinator.PendingAwaitCount);

        var last = Body(await ReportAsync(f.Coordinator, f.Workers[1], tasks[1]["thread_id"]!.GetValue<string>(), "Two done.", ct));
        Assert.Equal("delivered", last["delivery"]!.GetValue<string>());
        Assert.Equal(f.Parent.Id, last["delivered_to"]!.GetValue<string>());

        var prompt = Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.StartsWith("[Octopus Collab Batch", prompt, StringComparison.Ordinal);
        Assert.Contains(batchId, prompt, StringComparison.Ordinal);
        Assert.Contains("Three done.", prompt, StringComparison.Ordinal);
        Assert.Contains("One done.", prompt, StringComparison.Ordinal);
        Assert.Contains("Two done.", prompt, StringComparison.Ordinal);
        Assert.Contains("3/3", prompt, StringComparison.Ordinal);
        Assert.Equal(0, f.Coordinator.PendingAwaitCount);

        // The sealed batch is settled and can never trigger a second wake.
        var batch = ReadBatch(f.Store, batchId)!;
        Assert.True(batch.Triggered);
        Assert.Equal(CollabBatchState.Settled, batch.State);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_member_finishing_before_seal_is_collected_once_when_the_last_report_arrives()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(2);
        using var _ = f.Coordinator;
        var batchId = await OpenBatchAsync(f.Coordinator, f.Parent, ct);
        var a = Body(await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "First half.", batchId, ct));
        var b = Body(await DelegateAsync(f.Coordinator, f.Parent, f.Workers[1], "Second half.", batchId, ct));

        var early = Body(await ReportAsync(f.Coordinator, f.Workers[0], a["thread_id"]!.GetValue<string>(), "Early result.", ct));
        Assert.Equal("batched_pending_seal", early["delivery"]!.GetValue<string>());
        Assert.Empty(f.ParentBridge.DeliveredPrompts);

        var sealedResult = Body(await f.Coordinator.CallToolAsync(
            f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct));
        // One member is still running, so sealing collects the early report without waking.
        Assert.Equal("sealed", sealedResult["state"]!.GetValue<string>());
        Assert.False(sealedResult["triggered"]!.GetValue<bool>());
        Assert.Equal(1, sealedResult["settled_count"]!.GetValue<int>());
        Assert.Equal(1, sealedResult["running_count"]!.GetValue<int>());
        Assert.Empty(f.ParentBridge.DeliveredPrompts);

        await ReportAsync(f.Coordinator, f.Workers[1], b["thread_id"]!.GetValue<string>(), "Late result.", ct);
        var prompt = Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.Contains("Early result.", prompt, StringComparison.Ordinal);
        Assert.Contains("Late result.", prompt, StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_busy_parent_gets_the_one_settlement_when_its_turn_ends()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(2);
        using var _ = f.Coordinator;
        var batchId = await OpenBatchAsync(f.Coordinator, f.Parent, ct);
        f.ParentBridge.IsBusy = true;
        var a = Body(await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Alpha.", batchId, ct));
        var b = Body(await DelegateAsync(f.Coordinator, f.Parent, f.Workers[1], "Beta.", batchId, ct));
        await f.Coordinator.CallToolAsync(f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct);

        await ReportAsync(f.Coordinator, f.Workers[0], a["thread_id"]!.GetValue<string>(), "Alpha done.", ct);
        await ReportAsync(f.Coordinator, f.Workers[1], b["thread_id"]!.GetValue<string>(), "Beta done.", ct);
        Assert.Empty(f.ParentBridge.DeliveredPrompts);
        Assert.Single(f.ParentBridge.QueuedPrompts);

        f.ParentBridge.BecomeIdle();
        var prompt = Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.Contains("Alpha done.", prompt, StringComparison.Ordinal);
        Assert.Contains("Beta done.", prompt, StringComparison.Ordinal);
        Assert.Empty(f.ParentBridge.QueuedPrompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_retried_report_and_a_repeated_seal_never_wake_twice()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var batchId = await OpenBatchAsync(f.Coordinator, f.Parent, ct, key: "open-1");
        var duplicateOpen = Body(await f.Coordinator.CallToolAsync(
            f.Parent.Id,
            "batch_open",
            new JsonObject { ["title"] = "Wave one", ["join_policy"] = "all", ["wake_policy"] = "idle_only", ["idempotency_key"] = "open-1" },
            ct));
        Assert.True(duplicateOpen["deduplicated"]!.GetValue<bool>());
        Assert.Equal(batchId, duplicateOpen["batch_id"]!.GetValue<string>());

        var task = Body(await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Only task.", batchId, ct));
        var threadId = task["thread_id"]!.GetValue<string>();
        var sealedFirst = Body(await f.Coordinator.CallToolAsync(
            f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId, ["idempotency_key"] = "seal-1" }, ct));
        Assert.Equal("sealed", sealedFirst["state"]!.GetValue<string>());
        Assert.False(sealedFirst["deduplicated"]!.GetValue<bool>());

        var sealedAgainBeforeSettlement = Body(await f.Coordinator.CallToolAsync(
            f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId, ["idempotency_key"] = "seal-1" }, ct));
        Assert.True(sealedAgainBeforeSettlement["deduplicated"]!.GetValue<bool>());
        Assert.False(sealedAgainBeforeSettlement["triggered"]!.GetValue<bool>());
        Assert.Equal("sealed", sealedAgainBeforeSettlement["state"]!.GetValue<string>());

        var reported = Body(await ReportAsync(f.Coordinator, f.Workers[0], threadId, "Done once.", ct, key: "report-1"));
        Assert.Equal("delivered", reported["delivery"]!.GetValue<string>());
        Assert.Single(f.ParentBridge.DeliveredPrompts);
        var retried = Body(await ReportAsync(f.Coordinator, f.Workers[0], threadId, "Done once.", ct, key: "report-1"));
        Assert.True(retried["deduplicated"]!.GetValue<bool>());
        Assert.Single(f.ParentBridge.DeliveredPrompts);

        var sealedAgain = Body(await f.Coordinator.CallToolAsync(
            f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId, ["idempotency_key"] = "seal-1" }, ct));
        Assert.True(sealedAgain["deduplicated"]!.GetValue<bool>());
        Assert.True(sealedAgain["triggered"]!.GetValue<bool>());
        Assert.Single(f.ParentBridge.DeliveredPrompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_foreign_or_unknown_batch_id_gets_the_same_answer()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var batchId = await OpenBatchAsync(f.Coordinator, f.Parent, ct);

        // A second parent in the same project, registered as its own session.
        var stranger = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Stranger", Surface = AgentSurface.Gui };
        AppHost.Get<IProjectService>().AddItem(f.Project, stranger, activate: false);
        f.Coordinator.RegisterGuiSession(new RecordingBridge(stranger.Id, "claude", stranger.Title, f.Project.Path));

        var foreign = await f.Coordinator.CallToolAsync(stranger.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct);
        var unknown = await f.Coordinator.CallToolAsync(stranger.Id, "batch_seal", new JsonObject { ["batch_id"] = "batch_999_none" }, ct);
        var foreignDelegate = await f.Coordinator.CallToolAsync(
            stranger.Id, "delegate_task", new JsonObject { ["target"] = f.Workers[0].Id, ["goal"] = "join", ["batch_id"] = batchId }, ct);
        var unknownDelegate = await f.Coordinator.CallToolAsync(
            stranger.Id, "delegate_task", new JsonObject { ["target"] = f.Workers[0].Id, ["goal"] = "join", ["batch_id"] = "batch_999_none" }, ct);

        Assert.True(foreign["isError"]!.GetValue<bool>());
        Assert.StartsWith("Unknown batch '", Message(foreign), StringComparison.Ordinal);
        Assert.Equal(
            Message(foreign).Replace(batchId, "<id>", StringComparison.Ordinal),
            Message(unknown).Replace("batch_999_none", "<id>", StringComparison.Ordinal));
        Assert.True(foreignDelegate["isError"]!.GetValue<bool>());
        Assert.Equal(
            Message(foreignDelegate).Replace(batchId, "<id>", StringComparison.Ordinal),
            Message(unknownDelegate).Replace("batch_999_none", "<id>", StringComparison.Ordinal));
        // The real owner still seals it.
        var ownedDelegation = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Own work.", batchId, ct);
        Assert.False(ownedDelegation.ContainsKey("isError"));
        var owned = Body(await f.Coordinator.CallToolAsync(
            f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct));
        Assert.False(owned.ContainsKey("isError"));
        Assert.Equal("sealed", owned["state"]!.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task A_failed_durable_save_never_acknowledges_the_batch_or_its_seal()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-0c-batch-store-").FullName);
        var store = new CollabStateStore(paths);
        var f = await CreateAsync(1, store);
        using var _ = f.Coordinator;
        var realData = paths.DataDirectory;

        // A file where the collab directory belongs makes the production writer fail.
        var openBlocked = Path.Combine(realData, "blocked-open");
        Directory.CreateDirectory(openBlocked);
        File.WriteAllText(Path.Combine(openBlocked, "collab"), "not a directory");
        paths.DataDirectory = openBlocked;

        var failedOpen = await f.Coordinator.CallToolAsync(
            f.Parent.Id,
            "batch_open",
            new JsonObject { ["title"] = "Unsaved", ["join_policy"] = "all", ["idempotency_key"] = "open-1" },
            ct);
        Assert.True(failedOpen["isError"]?.GetValue<bool>());
        using (var empty = new CollabLedger(store))
        {
            empty.Restore();
            Assert.Empty(empty.Batches);
        }

        paths.DataDirectory = realData;
        var opened = Body(await f.Coordinator.CallToolAsync(
            f.Parent.Id,
            "batch_open",
            new JsonObject { ["title"] = "Saved", ["join_policy"] = "all", ["idempotency_key"] = "open-1" },
            ct));
        var batchId = opened["batch_id"]!.GetValue<string>();
        var task = Body(await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Work.", batchId, ct));

        var sealBlocked = Path.Combine(realData, "blocked-seal");
        Directory.CreateDirectory(sealBlocked);
        File.WriteAllText(Path.Combine(sealBlocked, "collab"), "not a directory");
        paths.DataDirectory = sealBlocked;
        var failedSeal = await f.Coordinator.CallToolAsync(
            f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct);
        Assert.True(failedSeal["isError"]?.GetValue<bool>());
        paths.DataDirectory = realData;
        Assert.Equal(CollabBatchState.Open, ReadBatch(store, batchId)!.State);

        var sealedOk = Body(await f.Coordinator.CallToolAsync(
            f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct));
        Assert.Equal("sealed", sealedOk["state"]!.GetValue<string>());
        await ReportAsync(f.Coordinator, f.Workers[0], task["thread_id"]!.GetValue<string>(), "Finished after recovery.", ct);
        Assert.Single(f.ParentBridge.DeliveredPrompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_restarted_batch_never_replays_its_settlement_wake()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-0c-batch-restart-").FullName);
        var store = new CollabStateStore(paths);
        var f = await CreateAsync(1, store);
        var batchId = await OpenBatchAsync(f.Coordinator, f.Parent, ct);
        var task = Body(await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Survive restart.", batchId, ct));
        await f.Coordinator.CallToolAsync(f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct);
        await ReportAsync(f.Coordinator, f.Workers[0], task["thread_id"]!.GetValue<string>(), "Before restart.", ct);
        Assert.Single(f.ParentBridge.DeliveredPrompts);
        f.Coordinator.Dispose();

        // Same project and items, fresh coordinator on the same store: a restart, not a new workspace.
        var reopenedCoordinator = new CollabCoordinator(
            AppHost.Get<IProjectService>(),
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            store: store);
        reopenedCoordinator.Server.Start();
        using var _ = reopenedCoordinator;
        var fresh = new RecordingBridge(f.Parent.Id, "claude", f.Parent.Title, f.Project.Path);
        reopenedCoordinator.RegisterGuiSession(fresh);
        Assert.Single(reopenedCoordinator.GetTasksForItem(f.Parent.Id));
        Assert.Empty(fresh.DeliveredPrompts);
        var restored = ReadBatch(store, batchId)!;
        Assert.True(restored.Triggered);
        Assert.Equal(CollabBatchState.Settled, restored.State);
    }

    [AvaloniaFact, FreshApp]
    public async Task Durable_ids_survive_restart_and_the_replayed_final_report_never_wakes_again()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-batch-durable-ids-").FullName);
        var store = new CollabStateStore(paths);
        var f = await CreateAsync(3, store);

        var opened = Body(await f.Coordinator.CallToolAsync(
            f.Parent.Id,
            "batch_open",
            new JsonObject { ["title"] = "Durable wave", ["join_policy"] = "all", ["wake_policy"] = "idle_only", ["idempotency_key"] = "open-durable" },
            ct));
        var batchId = opened["batch_id"]!.GetValue<string>();

        var delegations = new List<JsonObject>();
        for (var i = 0; i < 3; i++)
        {
            delegations.Add(Body(await DelegateAsync(f.Coordinator, f.Parent, f.Workers[i], $"Part {i}.", batchId, ct)));
        }

        var reports = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        reports["report-one"] = Body(await ReportAsync(
            f.Coordinator,
            f.Workers[0],
            delegations[0]["thread_id"]!.GetValue<string>(),
            "One before seal.",
            ct,
            key: "report-one"));
        Assert.Equal("batched_pending_seal", reports["report-one"]["delivery"]!.GetValue<string>());

        var sealedResult = Body(await f.Coordinator.CallToolAsync(
            f.Parent.Id,
            "batch_seal",
            new JsonObject { ["batch_id"] = batchId, ["expected_count"] = 3, ["idempotency_key"] = "seal-durable" },
            ct));
        Assert.Equal("sealed", sealedResult["state"]!.GetValue<string>());

        reports["report-three"] = Body(await ReportAsync(
            f.Coordinator,
            f.Workers[2],
            delegations[2]["thread_id"]!.GetValue<string>(),
            "Three after seal.",
            ct,
            key: "report-three"));
        Assert.Equal("batched_pending_seal", reports["report-three"]["delivery"]!.GetValue<string>());
        Assert.Empty(f.ParentBridge.DeliveredPrompts);

        reports["report-two"] = Body(await ReportAsync(
            f.Coordinator,
            f.Workers[1],
            delegations[1]["thread_id"]!.GetValue<string>(),
            "Two finishes the wave.",
            ct,
            key: "report-two"));
        Assert.Equal("delivered", reports["report-two"]["delivery"]!.GetValue<string>());
        Assert.Single(f.ParentBridge.DeliveredPrompts);

        var settledSeal = Body(await f.Coordinator.CallToolAsync(
            f.Parent.Id,
            "batch_seal",
            new JsonObject { ["batch_id"] = batchId, ["idempotency_key"] = "seal-durable" },
            ct));
        var wakeDeliveryId = settledSeal["wake_delivery"]!.GetValue<string>();
        Assert.StartsWith("bwake_", wakeDeliveryId, StringComparison.Ordinal);
        f.Coordinator.Dispose();

        using (var restored = new CollabLedger(store))
        {
            restored.Restore();
            var batch = restored.FindBatch(batchId)!;
            Assert.Equal("open-durable", batch.OpenKey);
            Assert.Equal("seal-durable", batch.SealKey);
            Assert.Equal(wakeDeliveryId, batch.WakeDeliveryId);
            Assert.True(batch.Triggered);
            Assert.Equal(CollabBatchState.Settled, batch.State);
            Assert.Equal(3, batch.ExpectedMemberCount);

            for (var i = 0; i < 3; i++)
            {
                var taskId = delegations[i]["task_id"]!.GetValue<string>();
                var member = Assert.Single(batch.Members, m => m.TaskId == taskId);
                Assert.Equal(f.Workers[i].Id, member.SessionId);
                Assert.Equal(delegations[i]["session_id"]!.GetValue<string>(), member.SessionId);
                Assert.Equal(delegations[i]["thread_id"]!.GetValue<string>(), member.ThreadId);
                Assert.True(member.Reported);

                var task = restored.Tasks[taskId];
                Assert.Equal(f.Parent.Id, task.CallerItemId);
                Assert.Equal(f.Workers[i].Id, task.TargetItemId);
                Assert.Equal(delegations[i]["thread_id"]!.GetValue<string>(), task.ThreadId);
                Assert.Equal(delegations[i]["delivery_id"]!.GetValue<string>(), task.DeliveryId);
                Assert.Equal(delegations[i]["delivery_id"]!.GetValue<string>(), task.ResultDeliveryId);
                Assert.Equal(CollabTaskStatus.Completed, task.Status);
            }

            var durableEvents = restored.Inbox.Where(e => e.Kind == "report").OrderBy(e => e.Seq).ToArray();
            Assert.Equal(3, durableEvents.Length);
            foreach (var key in new[] { "report-one", "report-two", "report-three" })
            {
                var receipt = reports[key];
                var durable = Assert.Single(durableEvents, e => e.EventId == receipt["event_id"]!.GetValue<string>());
                Assert.Equal(receipt["seq"]!.GetValue<long>(), durable.Seq);
                Assert.Equal(receipt["thread_id"]!.GetValue<string>(), durable.ThreadId);
                var payload = JsonNode.Parse(durable.Payload!)!.AsObject();
                Assert.Equal(receipt["reply_id"]!.GetValue<string>(), payload["message_id"]!.GetValue<string>());
                Assert.Equal(receipt["round"]!.GetValue<int>(), payload["round"]!.GetValue<int>());
            }
        }

        var raw = JsonNode.Parse(File.ReadAllText(store.FilePath))!.AsObject();
        var keys = raw["idempotency"]!.AsArray();
        foreach (var key in new[] { "report-one", "report-two", "report-three" })
        {
            var row = Assert.Single(keys, node =>
                node!["key"]!.GetValue<string>() == key
                && node["tool"]!.GetValue<string>() == "reply_thread");
            Assert.Equal(reports[key]!["event_id"]!.GetValue<string>(), row!["event_id"]!.GetValue<string>());
        }

        var reopenedCoordinator = new CollabCoordinator(
            AppHost.Get<IProjectService>(),
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            store: store);
        reopenedCoordinator.Server.Start();
        using var _ = reopenedCoordinator;
        var freshParent = new RecordingBridge(f.Parent.Id, "claude", f.Parent.Title, f.Project.Path);
        reopenedCoordinator.RegisterGuiSession(freshParent);

        var reopenedOpen = Body(await reopenedCoordinator.CallToolAsync(
            f.Parent.Id,
            "batch_open",
            new JsonObject { ["title"] = "Durable wave", ["join_policy"] = "all", ["wake_policy"] = "idle_only", ["idempotency_key"] = "open-durable" },
            ct));
        Assert.True(reopenedOpen["deduplicated"]!.GetValue<bool>());
        Assert.Equal(batchId, reopenedOpen["batch_id"]!.GetValue<string>());
        var reopenedSeal = Body(await reopenedCoordinator.CallToolAsync(
            f.Parent.Id,
            "batch_seal",
            new JsonObject { ["batch_id"] = batchId, ["idempotency_key"] = "seal-durable" },
            ct));
        Assert.True(reopenedSeal["deduplicated"]!.GetValue<bool>());
        Assert.Equal(wakeDeliveryId, reopenedSeal["wake_delivery"]!.GetValue<string>());
        Assert.Empty(freshParent.DeliveredPrompts);

        var replayed = Body(await ReportAsync(
            reopenedCoordinator,
            f.Workers[1],
            delegations[1]["thread_id"]!.GetValue<string>(),
            "Two finishes the wave.",
            ct,
            key: "report-two"));
        Assert.True(replayed["deduplicated"]!.GetValue<bool>());
        Assert.Equal(reports["report-two"]["event_id"]!.GetValue<string>(), replayed["event_id"]!.GetValue<string>());
        Assert.Equal(reports["report-two"]["seq"]!.GetValue<long>(), replayed["seq"]!.GetValue<long>());
        Assert.Equal(reports["report-two"]["reply_id"]!.GetValue<string>(), replayed["reply_id"]!.GetValue<string>());
        Assert.Equal(reports["report-two"]["delivery_id"]!.GetValue<string>(), replayed["delivery_id"]!.GetValue<string>());
        Assert.Equal(reports["report-two"]["round"]!.GetValue<int>(), replayed["round"]!.GetValue<int>());
        Assert.Equal("delivered", replayed["delivery"]!.GetValue<string>());
        Assert.Empty(freshParent.DeliveredPrompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_busy_terminal_owner_gets_the_aggregate_only_after_it_is_idle()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var parent = AddTerminalParent(f.Project, "CLI Parent");
        var pty = StartTerminal(f.Project, parent);
        var activity = AppHost.Get<IItemActivityService>();
        activity.ReportStatus(parent.Id, ItemActivity.Working);

        var batchId = await OpenBatchAsync(f.Coordinator, parent, ct);
        var task = Body(await DelegateAsync(f.Coordinator, parent, f.Workers[0], "Work.", batchId, ct));
        await f.Coordinator.CallToolAsync(parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct);

        var reported = Body(await ReportAsync(f.Coordinator, f.Workers[0], task["thread_id"]!.GetValue<string>(), "terminal result", ct, key: "terminal-report"));
        Assert.Equal("queued_for_idle", reported["delivery"]!.GetValue<string>());
        var replayed = Body(await ReportAsync(f.Coordinator, f.Workers[0], task["thread_id"]!.GetValue<string>(), "terminal result", ct, key: "terminal-report"));
        Assert.True(replayed["deduplicated"]!.GetValue<bool>());
        Assert.Equal(reported["event_id"]!.GetValue<string>(), replayed["event_id"]!.GetValue<string>());
        Assert.Equal(reported["seq"]!.GetValue<long>(), replayed["seq"]!.GetValue<long>());
        Assert.Equal(reported["reply_id"]!.GetValue<string>(), replayed["reply_id"]!.GetValue<string>());
        Assert.Equal("queued_for_idle", replayed["delivery"]!.GetValue<string>());
        Assert.DoesNotContain("[Octopus Collab Batch", TerminalText(pty), StringComparison.Ordinal);
        Assert.Equal(ItemActivity.Working, activity.Of(parent.Id));

        activity.ReportStatus(parent.Id, ItemActivity.Idle);
        await WaitUntilAsync(() => TerminalText(pty).Contains("[Octopus Collab Batch", StringComparison.Ordinal), ct);
        Assert.Contains("1/1", TerminalText(pty), StringComparison.Ordinal);
        Assert.Contains("terminal result", TerminalText(pty), StringComparison.Ordinal);
        Assert.EndsWith("\r", TerminalText(pty), StringComparison.Ordinal);
        await WaitUntilAsync(() => ReadBatch(f.Store, batchId)?.WakeDeliveryState == "delivered", ct);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_rejected_deferred_terminal_wake_is_recorded_as_failed_and_not_retried()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var parent = AddTerminalParent(f.Project, "CLI Parent");
        StartTerminal(f.Project, parent);
        var activity = AppHost.Get<IItemActivityService>();
        activity.ReportStatus(parent.Id, ItemActivity.Working);
        var batchId = await ArrangeDeferredTerminalWakeAsync(f, parent, "deferred rejection", ct);

        var rejecting = new RecordingBridge(parent.Id, "claude", parent.Title, f.Project.Path) { Accept = false };
        f.Coordinator.RegisterGuiSession(rejecting);
        activity.ReportStatus(parent.Id, ItemActivity.Idle);

        await WaitUntilAsync(() => ReadBatch(f.Store, batchId)?.WakeDeliveryState == "failed", ct);
        Assert.Equal(1, rejecting.DeliveryAttempts);
        Assert.Empty(rejecting.DeliveredPrompts);

        activity.ReportStatus(parent.Id, ItemActivity.Working);
        activity.ReportStatus(parent.Id, ItemActivity.Idle);
        await Task.Delay(120, ct);
        Assert.Equal(1, rejecting.DeliveryAttempts);
        Assert.Equal("failed", ReadBatch(f.Store, batchId)?.WakeDeliveryState);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_throwing_deferred_terminal_wake_is_recorded_as_uncertain_and_not_retried()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var parent = AddTerminalParent(f.Project, "CLI Parent");
        StartTerminal(f.Project, parent);
        var activity = AppHost.Get<IItemActivityService>();
        activity.ReportStatus(parent.Id, ItemActivity.Working);
        var batchId = await ArrangeDeferredTerminalWakeAsync(f, parent, "deferred throw", ct);

        var throwing = new RecordingBridge(parent.Id, "claude", parent.Title, f.Project.Path) { ThrowOnDelivery = true };
        f.Coordinator.RegisterGuiSession(throwing);
        activity.ReportStatus(parent.Id, ItemActivity.Idle);

        await WaitUntilAsync(() => throwing.DeliveryAttempts > 0, ct);
        await PollUntilAsync(() => ReadBatch(f.Store, batchId)?.WakeDeliveryState == "ambiguous", ct, timeoutMs: 1000);
        Assert.Equal("ambiguous", ReadBatch(f.Store, batchId)?.WakeDeliveryState);
        Assert.Equal(1, throwing.DeliveryAttempts);
        Assert.Empty(throwing.DeliveredPrompts);

        activity.ReportStatus(parent.Id, ItemActivity.Working);
        activity.ReportStatus(parent.Id, ItemActivity.Idle);
        await Task.Delay(120, ct);
        Assert.Equal(1, throwing.DeliveryAttempts);
        Assert.Equal("ambiguous", ReadBatch(f.Store, batchId)?.WakeDeliveryState);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_stale_initial_queue_write_cannot_rewind_a_consumed_deferred_wake()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        var store = f.Store;
        var parent = AddTerminalParent(f.Project, "CLI Parent");
        StartTerminal(f.Project, parent);
        var activity = AppHost.Get<IItemActivityService>();
        activity.ReportStatus(parent.Id, ItemActivity.Working);

        var opened = Body(await f.Coordinator.CallToolAsync(
            parent.Id,
            "batch_open",
            new JsonObject { ["title"] = "Manual terminal wave", ["join_policy"] = "manual", ["wake_policy"] = "idle_only" },
            ct));
        var batchId = opened["batch_id"]!.GetValue<string>();
        var task = Body(await DelegateAsync(f.Coordinator, parent, f.Workers[0], "Work.", batchId, ct));
        await f.Coordinator.CallToolAsync(parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct);
        await ReportAsync(f.Coordinator, f.Workers[0], task["thread_id"]!.GetValue<string>(), "consumed deferred overwrite", ct);

        var initial = Body(await f.Coordinator.CallToolAsync(
            parent.Id,
            "batch_resume",
            new JsonObject { ["batch_id"] = batchId },
            ct));
        Assert.Equal("queued_for_idle", initial["delivery"]!.GetValue<string>());
        Assert.Equal("queued_for_idle", ReadBatch(store, batchId)?.WakeDeliveryState);

        var throwing = new RecordingBridge(parent.Id, "claude", parent.Title, f.Project.Path) { ThrowOnDelivery = true };
        f.Coordinator.RegisterGuiSession(throwing);
        activity.ReportStatus(parent.Id, ItemActivity.Idle);
        await WaitUntilAsync(() => ReadBatch(store, batchId)?.WakeDeliveryState == "ambiguous", ct);
        Assert.Equal(1, throwing.DeliveryAttempts);

        ReplayInitialQueuedWakeWrite(f.Coordinator, batchId);

        Assert.Equal("ambiguous", ReadBatch(store, batchId)?.WakeDeliveryState);
        var receipt = Body(await f.Coordinator.CallToolAsync(
            parent.Id,
            "batch_resume",
            new JsonObject { ["batch_id"] = batchId },
            ct));
        Assert.True(receipt["deduplicated"]!.GetValue<bool>());
        Assert.Equal("ambiguous", receipt["delivery"]!.GetValue<string>());
        Assert.Equal("ambiguous", receipt["wake_delivery_state"]!.GetValue<string>());

        f.Coordinator.Dispose();
        Assert.Equal("ambiguous", ReadBatch(store, batchId)?.WakeDeliveryState);
        var reopened = new CollabCoordinator(
            AppHost.Get<IProjectService>(),
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            store: store);
        reopened.Server.Start();
        using var _ = reopened;
        var restoredReceipt = Body(await reopened.CallToolAsync(
            parent.Id,
            "batch_resume",
            new JsonObject { ["batch_id"] = batchId },
            ct));
        Assert.True(restoredReceipt["deduplicated"]!.GetValue<bool>());
        Assert.Equal("ambiguous", restoredReceipt["delivery"]!.GetValue<string>());
        Assert.Equal("ambiguous", restoredReceipt["wake_delivery_state"]!.GetValue<string>());
        Assert.Equal(1, throwing.DeliveryAttempts);
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("delivered")]
    [InlineData("failed")]
    [InlineData("ambiguous")]
    public async Task A_stale_initial_queue_write_cannot_rewind_a_terminal_wake_state(string terminalState)
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var batchId = await OpenBatchAsync(f.Coordinator, f.Parent, ct);
        var task = Body(await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Work.", batchId, ct));
        await f.Coordinator.CallToolAsync(f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct);
        await ReportAsync(f.Coordinator, f.Workers[0], task["thread_id"]!.GetValue<string>(), "terminal overwrite control", ct);
        var wakeDeliveryId = ReadBatch(f.Store, batchId)?.WakeDeliveryId;
        Assert.NotNull(wakeDeliveryId);
        Assert.Equal("delivered", ReadBatch(f.Store, batchId)?.WakeDeliveryState);

        WriteBatchWakeStateForTests(f.Coordinator, batchId, terminalState);
        Assert.Equal(terminalState, ReadBatch(f.Store, batchId)?.WakeDeliveryState);
        ReplayInitialQueuedWakeWrite(f.Coordinator, batchId);

        var batch = ReadBatch(f.Store, batchId);
        Assert.Equal(wakeDeliveryId, batch?.WakeDeliveryId);
        Assert.Equal(terminalState, batch?.WakeDeliveryState);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_replaced_terminal_link_never_receives_the_queued_aggregate()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var parent = AddTerminalParent(f.Project, "CLI Parent");
        var oldPty = StartTerminal(f.Project, parent);
        var activity = AppHost.Get<IItemActivityService>();
        activity.ReportStatus(parent.Id, ItemActivity.Working);

        var batchId = await OpenBatchAsync(f.Coordinator, parent, ct);
        var task = Body(await DelegateAsync(f.Coordinator, parent, f.Workers[0], "Work.", batchId, ct));
        await f.Coordinator.CallToolAsync(parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct);
        var reported = Body(await ReportAsync(f.Coordinator, f.Workers[0], task["thread_id"]!.GetValue<string>(), "retired result", ct));
        Assert.Equal("queued_for_idle", reported["delivery"]!.GetValue<string>());

        await AppHost.Get<TerminalSessionRegistry>().CloseAsync(parent.Id);
        var replacementPty = StartTerminal(f.Project, parent);
        activity.ReportStatus(parent.Id, ItemActivity.Idle);
        await Task.Delay(120, ct);

        Assert.DoesNotContain("[Octopus Collab Batch", TerminalText(replacementPty), StringComparison.Ordinal);
        Assert.DoesNotContain("retired result", TerminalText(replacementPty), StringComparison.Ordinal);
        Assert.DoesNotContain("[Octopus Collab Batch", TerminalText(oldPty), StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_cancelled_member_counts_as_terminal_and_the_batch_wakes_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(2);
        using var _ = f.Coordinator;
        var batchId = await OpenBatchAsync(f.Coordinator, f.Parent, ct);
        var first = Body(await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Finish normally.", batchId, ct));
        var second = Body(await DelegateAsync(f.Coordinator, f.Parent, f.Workers[1], "Be cancelled.", batchId, ct));
        await f.Coordinator.CallToolAsync(f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct);

        await ReportAsync(f.Coordinator, f.Workers[0], first["thread_id"]!.GetValue<string>(), "Finished.", ct);
        Assert.Empty(f.ParentBridge.DeliveredPrompts);
        var cancelled = Body(await f.Coordinator.CallToolAsync(
            f.Parent.Id,
            "cancel_task",
            new JsonObject { ["task_id"] = second["task_id"]!.GetValue<string>(), ["reason"] = "No longer needed." },
            ct));
        Assert.Equal("cancelled", cancelled["status"]!.GetValue<string>());

        await WaitUntilAsync(() => f.ParentBridge.DeliveredPrompts.Count == 1, ct);
        var prompt = Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.Contains("1/2 tasks settled (1 failed or stopped).", prompt, StringComparison.Ordinal);
        Assert.Contains("Finished.", prompt, StringComparison.Ordinal);
        Assert.Contains("cancelled", prompt, StringComparison.Ordinal);
        var batch = ReadBatch(f.Store, batchId)!;
        Assert.True(batch.Triggered);
        Assert.Equal(CollabBatchState.Settled, batch.State);
    }

    [AvaloniaFact, FreshApp]
    public async Task Member_progress_then_final_report_stays_silent_until_seal_and_uses_the_final_text()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var batchId = await OpenBatchAsync(f.Coordinator, f.Parent, ct);
        var task = Body(await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Ask then finish.", batchId, ct));
        var threadId = task["thread_id"]!.GetValue<string>();

        var progress = Body(await f.Coordinator.CallToolAsync(
            f.Workers[0].Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Need confirmation", ["status"] = "continue", ["idempotency_key"] = "first" },
            ct));
        Assert.Equal("batched_pending_seal", progress["delivery"]!.GetValue<string>());
        var replayedProgress = Body(await f.Coordinator.CallToolAsync(
            f.Workers[0].Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Need confirmation", ["status"] = "continue", ["idempotency_key"] = "first" },
            ct));
        Assert.True(replayedProgress["deduplicated"]!.GetValue<bool>());
        Assert.Equal(progress["event_id"]!.GetValue<string>(), replayedProgress["event_id"]!.GetValue<string>());
        Assert.Equal(progress["seq"]!.GetValue<long>(), replayedProgress["seq"]!.GetValue<long>());
        Assert.Equal(progress["reply_id"]!.GetValue<string>(), replayedProgress["reply_id"]!.GetValue<string>());
        Assert.Equal("batched_pending_seal", replayedProgress["delivery"]!.GetValue<string>());
        Assert.Empty(f.ParentBridge.DeliveredPrompts);

        var final = Body(await ReportAsync(f.Coordinator, f.Workers[0], threadId, "Finished", ct, key: "second"));
        Assert.Equal("batched_pending_seal", final["delivery"]!.GetValue<string>());
        Assert.Empty(f.ParentBridge.DeliveredPrompts);

        var sealedResult = Body(await f.Coordinator.CallToolAsync(
            f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct));
        Assert.True(sealedResult["triggered"]!.GetValue<bool>());
        var prompt = Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.Contains("Finished", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("Need confirmation", prompt, StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task An_implicit_turn_end_is_tentative_and_does_not_settle_an_all_batch()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-batch-implicit-").FullName);
        var store = new CollabStateStore(paths);
        var f = await CreateAsync(1, store);
        using var _ = f.Coordinator;
        var batchId = await OpenBatchAsync(f.Coordinator, f.Parent, ct);
        var task = Body(await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Work explicitly.", batchId, ct));
        var threadId = task["thread_id"]!.GetValue<string>();
        await f.Coordinator.CallToolAsync(f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct);

        f.Coordinator.NotifyTurnCompleted(f.Workers[0].Id, "I think this is done.");
        await WaitUntilAsync(() => f.Coordinator.FindThread(threadId)!.Messages.Count == 2, ct);

        Assert.Equal(CollabTaskStatus.Running, f.Coordinator.GetTasksForItem(f.Parent.Id).Single().Status);
        await WaitUntilAsync(
            () => ReadBatch(store, batchId)?.Members.SingleOrDefault()?.TentativeReported == true,
            ct);
        var tentativeBatch = ReadBatch(store, batchId)!;
        Assert.False(tentativeBatch.Triggered);
        Assert.Equal(CollabBatchState.Sealed, tentativeBatch.State);
        var tentativeMember = Assert.Single(tentativeBatch.Members);
        Assert.True(tentativeMember.TentativeReported);
        Assert.False(tentativeMember.Reported);
        Assert.Empty(f.ParentBridge.DeliveredPrompts);

        var final = Body(await ReportAsync(f.Coordinator, f.Workers[0], threadId, "Explicitly finished.", ct, key: "explicit-final"));
        Assert.Equal("delivered", final["delivery"]!.GetValue<string>());
        var prompt = Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.Contains("Explicitly finished.", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("turn ended without reply_thread", prompt, StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_newly_spawned_local_child_is_recorded_as_a_batch_member()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-batch-spawn-").FullName);
        var store = new CollabStateStore(paths);
        var f = await CreateAsync(0, store);
        using var _ = f.Coordinator;
        var batchId = await OpenBatchAsync(f.Coordinator, f.Parent, ct);

        var spawned = Body(await f.Coordinator.CallToolAsync(
            f.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = "codex", ["goal"] = "Spawned batch work.", ["batch_id"] = batchId },
            ct));
        Assert.Equal(batchId, spawned["batch_id"]!.GetValue<string>());

        var batch = ReadBatch(store, batchId)!;
        var member = Assert.Single(batch.Members);
        Assert.Equal(spawned["task_id"]!.GetValue<string>(), member.TaskId);
        Assert.Equal(spawned["session_id"]!.GetValue<string>(), member.SessionId);
        Assert.Equal(spawned["thread_id"]!.GetValue<string>(), member.ThreadId);
        var child = AppHost.Get<IProjectService>().FindItem(member.SessionId);
        Assert.NotNull(child);
        Assert.Equal(f.Parent.Id, child!.ParentItemId);
    }

    [AvaloniaFact, FreshApp]
    public async Task Failed_membership_save_never_delivers_the_worker_prompt_or_claims_a_member()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-0c-batch-member-").FullName);
        var store = new CollabStateStore(paths);
        var f = await CreateAsync(1, store);
        using var _ = f.Coordinator;
        var batchId = await OpenBatchAsync(f.Coordinator, f.Parent, ct);

        var realData = paths.DataDirectory;
        var blocked = Path.Combine(realData, "blocked");
        Directory.CreateDirectory(blocked);
        File.WriteAllText(Path.Combine(blocked, "collab"), "not a directory");
        paths.DataDirectory = blocked;

        var failed = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Work.", batchId, ct);
        Assert.True(failed["isError"]?.GetValue<bool>());
        Assert.Empty(f.WorkerBridges[0].DeliveredPrompts);

        paths.DataDirectory = realData;
        Assert.Empty(ReadBatch(store, batchId)!.Members);

        var delivered = await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Work.", batchId, ct);
        Assert.False(delivered["isError"]?.GetValue<bool>() ?? false);
        Assert.Single(f.WorkerBridges[0].DeliveredPrompts);
        Assert.Single(ReadBatch(store, batchId)!.Members);
    }

    [AvaloniaFact, FreshApp]
    public async Task Reusing_a_task_from_another_batch_does_not_add_a_false_member()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var firstBatch = await OpenBatchAsync(f.Coordinator, f.Parent, ct);
        var secondBatch = await OpenBatchAsync(f.Coordinator, f.Parent, ct);

        await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Same goal.", firstBatch, ct);
        var reused = await f.Coordinator.CallToolAsync(
            f.Parent.Id,
            "delegate_task",
            new JsonObject
            {
                ["target"] = "codex",
                ["goal"] = "Same goal.",
                ["batch_id"] = secondBatch,
                ["isolation"] = "shared",
                ["surface"] = "gui",
            },
            ct);
        Assert.True(reused["isError"]?.GetValue<bool>());

        var secondSeal = await f.Coordinator.CallToolAsync(
            f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = secondBatch }, ct);
        Assert.True(secondSeal["isError"]?.GetValue<bool>());
        Assert.Contains("no members", Message(secondSeal), StringComparison.Ordinal);

        var firstSeal = Body(await f.Coordinator.CallToolAsync(
            f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = firstBatch }, ct));
        Assert.Equal("sealed", firstSeal["state"]!.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task An_unkeyed_report_that_cannot_be_saved_is_truthful_and_a_later_reseal_recovers_once()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-0c-batch-outage-").FullName);
        var store = new CollabStateStore(paths);
        var f = await CreateAsync(1, store);
        using var _ = f.Coordinator;
        var batchId = await OpenBatchAsync(f.Coordinator, f.Parent, ct);
        var task = Body(await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Work.", batchId, ct));
        await f.Coordinator.CallToolAsync(f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct);

        var realData = paths.DataDirectory;
        var blocked = Path.Combine(realData, "blocked");
        Directory.CreateDirectory(blocked);
        File.WriteAllText(Path.Combine(blocked, "collab"), "not a directory");
        paths.DataDirectory = blocked;

        var reported = Body(await ReportAsync(f.Coordinator, f.Workers[0], task["thread_id"]!.GetValue<string>(), "finished", ct));
        Assert.False(reported["recorded"]!.GetValue<bool>());
        Assert.Equal("failed", reported["delivery"]!.GetValue<string>());
        Assert.Equal("storage_not_saved", reported["delivery_error"]!.GetValue<string>());
        Assert.Empty(f.ParentBridge.DeliveredPrompts);

        paths.DataDirectory = realData;
        var recovered = Body(await f.Coordinator.CallToolAsync(
            f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct));
        Assert.True(recovered["triggered"]!.GetValue<bool>());
        Assert.Equal("delivered", recovered["delivery"]!.GetValue<string>());
        var prompt = Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.Contains("finished", prompt, StringComparison.Ordinal);

        await f.Coordinator.CallToolAsync(f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct);
        Assert.Single(f.ParentBridge.DeliveredPrompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task The_public_first_slice_rejects_wake_and_join_policies_it_does_not_implement()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;

        foreach (var policy in new[] { "immediate", "none" })
        {
            var result = await f.Coordinator.CallToolAsync(
                f.Parent.Id,
                "batch_open",
                new JsonObject { ["wake_policy"] = policy },
                ct);
            Assert.True(result["isError"]?.GetValue<bool>());
            Assert.Contains("idle_only", Message(result), StringComparison.Ordinal);
        }

        foreach (var policy in new[] { "all", "any", "milestone", "manual" })
        {
            var extra = new JsonObject { ["join_policy"] = policy };
            if (policy == "milestone") extra["milestone_count"] = 1;
            var supportedJoin = await f.Coordinator.CallToolAsync(f.Parent.Id, "batch_open", extra, ct);
            Assert.False(supportedJoin["isError"]?.GetValue<bool>() == true, Message(supportedJoin));
            Assert.Equal(policy, Body(supportedJoin)["join_policy"]!.GetValue<string>());
        }

        var unsupportedJoin = await f.Coordinator.CallToolAsync(
            f.Parent.Id,
            "batch_open",
            new JsonObject { ["join_policy"] = "bogus" },
            ct);
        Assert.True(unsupportedJoin["isError"]?.GetValue<bool>());
        Assert.Contains("manual", Message(unsupportedJoin), StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_single_non_batch_delegation_still_wakes_on_its_own_report()
    {
        var ct = TestContext.Current.CancellationToken;
        var f = await CreateAsync(1);
        using var _ = f.Coordinator;
        var task = Body(await DelegateAsync(f.Coordinator, f.Parent, f.Workers[0], "Plain control.", batchId: null, ct));
        Assert.False(task.ContainsKey("batch_id"));
        await ReportAsync(f.Coordinator, f.Workers[0], task["thread_id"]!.GetValue<string>(), "Plain done.", ct);
        var prompt = Assert.Single(f.ParentBridge.DeliveredPrompts);
        Assert.Contains("[Octopus Collab Reply", prompt, StringComparison.Ordinal);
        Assert.Contains("Plain done.", prompt, StringComparison.Ordinal);
    }
}
