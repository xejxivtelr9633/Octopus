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
/// Terminal-surface regressions for report ownership: a contributor cannot reopen a completed lead task, and an
/// omitted or attributed end-turn report wakes the caller whose delivery it settles.
/// </summary>
public sealed class CollabReportsTerminalTests
{
    private sealed class PtyPair : IDisposable
    {
        public required Project Project { get; init; }
        public required ProjectItem Parent { get; init; }
        public required ProjectItem Contributor { get; init; }
        public required ProjectItem Worker { get; init; }
        public required CollabReportsFixture.RecordingBridge ParentBridge { get; init; }
        public required CollabReportsFixture.RecordingBridge ContributorBridge { get; init; }
        public required CollabCoordinator Coordinator { get; init; }
        public required FakeTerminalConnectionFactory Factory { get; init; }

        public string Written => string.Concat(Factory.Connections.Last().Written);

        public void Dispose() => Coordinator.Dispose();
    }

    private static async Task<PtyPair> CreatePtyPairAsync(string prefix)
    {
        await Task.Yield();
        var dir = Directory.CreateTempSubdirectory(prefix).FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Lead", Surface = AgentSurface.Gui };
        var contributor = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Contributor", Surface = AgentSurface.Gui };
        var worker = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Worker", Surface = AgentSurface.Terminal };
        projects.AddItem(project, parent);
        projects.AddItem(project, contributor, activate: false);
        projects.AddItem(project, worker, activate: false);
        var coordinator = new CollabCoordinator(
            projects,
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            signals: AppHost.Get<ISignalHub>(),
            terminalSessions: AppHost.Get<TerminalSessionRegistry>());
        Assert.True(coordinator.Server.Start());
        var parentBridge = new CollabReportsFixture.RecordingBridge(parent.Id, "claude", parent.Title, dir);
        var contributorBridge = new CollabReportsFixture.RecordingBridge(contributor.Id, "claude", contributor.Title, dir);
        coordinator.RegisterGuiSession(parentBridge);
        coordinator.RegisterGuiSession(contributorBridge);
        var factory = AppHost.Get<FakeTerminalConnectionFactory>();
        AppHost.Get<TerminalSessionRegistry>().GetOrStart(
            worker.Id,
            AppHost.Get<IItemLaunchService>().Plan(project, worker),
            factory,
            new TKCode.Terminal.Core.TerminalSize(80, 24, 0, 0),
            TerminalPalettes.Dark,
            TKCode.Terminal.Core.ColorScheme.Dark,
            1000,
            out _);
        return new PtyPair
        {
            Project = project,
            Parent = parent,
            Contributor = contributor,
            Worker = worker,
            ParentBridge = parentBridge,
            ContributorBridge = contributorBridge,
            Coordinator = coordinator,
            Factory = factory,
        };
    }

    private static async Task WaitWrittenAsync(PtyPair pair, string marker)
    {
        for (var i = 0; i < 120 && !pair.Written.Contains(marker, StringComparison.Ordinal); i++)
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }
        Assert.Contains(marker, pair.Written, StringComparison.Ordinal);
    }

    private static async Task WaitPromptsAsync(CollabReportsFixture.RecordingBridge bridge, int count)
    {
        for (var i = 0; i < 80 && bridge.Prompts.Count < count; i++)
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }
        Assert.True(bridge.Prompts.Count >= count);
    }

    private static async Task<(string TaskId, string ThreadId, string DeliveryId)> DelegateAsync(PtyPair pair, string goal)
    {
        var delegated = CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = pair.Worker.Id, ["title"] = "Task", ["goal"] = goal },
            TestContext.Current.CancellationToken));
        return (
            delegated["task_id"]!.GetValue<string>(),
            delegated["thread_id"]!.GetValue<string>(),
            delegated["delivery_id"]!.GetValue<string>());
    }

    private static async Task InviteAndAskAsync(PtyPair pair, string threadId)
    {
        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = pair.Contributor.Id, ["thread_id"] = threadId, ["message"] = "join this review", ["expect_reply"] = false },
            TestContext.Current.CancellationToken));
        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Contributor.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = pair.Worker.Id, ["thread_id"] = threadId, ["message"] = "separate request from contributor" },
            TestContext.Current.CancellationToken));
        await WaitWrittenAsync(pair, "separate request from contributor");
    }

    private static async Task<JsonNode> ReadTaskAsync(PtyPair pair, string taskId, string threadId)
    {
        var read = CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "await_events",
            new JsonObject { ["ids"] = new JsonArray(taskId, threadId), ["timeout_seconds"] = 2 },
            TestContext.Current.CancellationToken));
        return read["tasks"]!.AsArray().Single(t => t!["task_id"]!.GetValue<string>() == taskId)!;
    }

    [AvaloniaFact, FreshApp]
    public async Task Contributor_request_does_not_reopen_a_completed_terminal_task()
    {
        var ct = TestContext.Current.CancellationToken;
        using var pair = await CreatePtyPairAsync("octopus-reports-terminal-completed-");
        var (taskId, threadId, deliveryId) = await DelegateAsync(pair, "lead request");
        await WaitWrittenAsync(pair, "lead request");

        var final = CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "lead job done", ["outcome"] = "agreed", ["summary"] = "Lead job done", ["delivery_id"] = deliveryId },
            ct));
        Assert.Equal(pair.Parent.Id, final["delivered_to"]!.GetValue<string>());
        var completed = await ReadTaskAsync(pair, taskId, threadId);
        Assert.Equal("completed", completed["status"]!.GetValue<string>());
        Assert.Equal("Agreed & completed", completed["latest_activity"]!.GetValue<string>());

        await InviteAndAskAsync(pair, threadId);
        var after = await ReadTaskAsync(pair, taskId, threadId);
        Assert.Equal("completed", after["status"]!.GetValue<string>());
        Assert.Equal("agreed", after["outcome"]!.GetValue<string>());
        Assert.Equal(deliveryId, after["result_delivery_id"]!.GetValue<string>());
        Assert.Equal("Agreed & completed", after["latest_activity"]!.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Omitted_report_on_a_terminal_wakes_its_settled_caller()
    {
        var ct = TestContext.Current.CancellationToken;
        using var pair = await CreatePtyPairAsync("octopus-reports-terminal-omitted-");
        var (taskId, threadId, deliveryId) = await DelegateAsync(pair, "lead request");
        await WaitWrittenAsync(pair, "lead request");
        await InviteAndAskAsync(pair, threadId);

        var leadPrompts = pair.ParentBridge.Prompts.Count;
        var contributorPrompts = pair.ContributorBridge.Prompts.Count;
        var report = CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "lead job response", ["outcome"] = "needs_input", ["summary"] = "Need lead input" },
            ct));
        Assert.Equal(deliveryId, report["delivery_id"]!.GetValue<string>());
        Assert.Equal(pair.Parent.Id, report["delivered_to"]!.GetValue<string>());

        await WaitPromptsAsync(pair.ParentBridge, leadPrompts + 1);
        var task = await ReadTaskAsync(pair, taskId, threadId);
        Assert.Equal("running", task["status"]!.GetValue<string>());
        Assert.Equal("needs_input", task["outcome"]!.GetValue<string>());
        Assert.Equal(deliveryId, task["result_delivery_id"]!.GetValue<string>());
        Assert.Equal(pair.Parent.Id, pair.Coordinator.FindThread(threadId)!.Messages.Last().ToItemId);
        Assert.Equal(leadPrompts + 1, pair.ParentBridge.Prompts.Count);
        Assert.Equal(contributorPrompts, pair.ContributorBridge.Prompts.Count);
    }

    [AvaloniaFact, FreshApp]
    public async Task Attributed_terminal_end_turn_wakes_its_settled_caller()
    {
        var ct = TestContext.Current.CancellationToken;
        using var pair = await CreatePtyPairAsync("octopus-reports-terminal-stop-");
        var (taskId, threadId, deliveryId) = await DelegateAsync(pair, "lead request");
        await WaitWrittenAsync(pair, "lead request");
        await InviteAndAskAsync(pair, threadId);

        var leadPrompts = pair.ParentBridge.Prompts.Count;
        var contributorPrompts = pair.ContributorBridge.Prompts.Count;
        pair.Coordinator.NotifyTurnCompleted(pair.Worker.Id, "lead job response", new CollabTurnRef(threadId, taskId, deliveryId));

        await WaitPromptsAsync(pair.ParentBridge, leadPrompts + 1);
        JsonNode? task = null;
        for (var i = 0; i < 80; i++)
        {
            task = await ReadTaskAsync(pair, taskId, threadId);
            if (task["status"]!.GetValue<string>() == "completed") break;
            await Task.Delay(25, ct);
        }
        Assert.NotNull(task);
        Assert.Equal("completed", task["status"]!.GetValue<string>());
        Assert.Null(task["outcome"]);
        Assert.Equal(deliveryId, task["result_delivery_id"]!.GetValue<string>());
        Assert.Equal(pair.Parent.Id, pair.Coordinator.FindThread(threadId)!.Messages.Last().ToItemId);
        Assert.Equal(leadPrompts + 1, pair.ParentBridge.Prompts.Count);
        Assert.Equal(contributorPrompts, pair.ContributorBridge.Prompts.Count);
    }
}
