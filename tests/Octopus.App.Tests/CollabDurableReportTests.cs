using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Durable explicit reports across restart: a reply recorded with an idempotency key is on disk before it is
/// acknowledged, can be paged after a restart with <c>await_events(after_seq)</c>, and a same-key retry neither appends
/// a second thread message nor sends a second wakeup.
/// </summary>
public sealed class CollabDurableReportTests
{
    private sealed class FakeBridge(string itemId, string agentId, string title, string cwd) : ICollabSessionBridge
    {
        public string ItemId => itemId;
        public string AgentId => agentId;
        public string DisplayTitle => title;
        public string WorkingDirectory => cwd;
        public bool IsBusy { get; set; }
        public bool IsConnected { get; set; } = true;
        public string? CurrentStatusDetail { get; set; }
        public List<string> DeliveredPrompts { get; } = [];
        public string Summary { get; set; } = "Recent summary from fake GUI bridge.";

        public Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default)
        {
            lock (DeliveredPrompts) DeliveredPrompts.Add(promptText);
            return Task.FromResult(true);
        }

        public int CancelQueuedCollabPrompts(string? threadId = null, string? taskId = null) => 0;
        public string ReadRecentSummary(int maxTurns = 5) => Summary;
    }

    private sealed class TempPaths(string root) : IAppPaths, IDisposable
    {
        public string DataDirectory => Path.Combine(root, "data");
        public string CacheDirectory => Path.Combine(root, "cache");

        public void Dispose()
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    private static JsonObject Body(JsonObject toolResult) =>
        JsonNode.Parse(toolResult["content"]![0]!["text"]!.GetValue<string>())!.AsObject();

    private static async Task<(ProjectItem Parent, ProjectItem Worker, FakeBridge ParentBridge, FakeBridge WorkerBridge, CollabCoordinator Coordinator, string Dir)>
        SetUpPairAsync(string prefix)
    {
        await Task.Yield();
        var dir = Directory.CreateTempSubdirectory(prefix).FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Parent", Surface = AgentSurface.Gui };
        var worker = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Worker", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);
        projects.AddItem(project, worker, activate: false);
        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        coordinator.Server.Start();
        var parentBridge = new FakeBridge(parent.Id, "claude", parent.Title, dir);
        var workerBridge = new FakeBridge(worker.Id, "codex", worker.Title, dir);
        coordinator.RegisterGuiSession(parentBridge);
        coordinator.RegisterGuiSession(workerBridge);
        return (parent, worker, parentBridge, workerBridge, coordinator, dir);
    }

    private static CollabCoordinator NewCoordinator(CollabStateStore store) =>
        new(
            AppHost.Get<IProjectService>(),
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            store: store);

    private static CollabCoordinator NewCoordinatorFromSameStore() =>
        // A fresh store service instance over the same data directory: only a synchronous write can be visible.
        NewCoordinator(new CollabStateStore(AppHost.Get<IAppPaths>()));

    private static Task<JsonObject> AwaitEventsAtAsync(
        CollabCoordinator coordinator,
        string callerId,
        long afterSeq,
        CancellationToken ct,
        params string[] ids)
    {
        var args = new JsonObject { ["timeout_seconds"] = 1, ["after_seq"] = afterSeq };
        if (ids.Length > 0) args["ids"] = new JsonArray(ids.Select(i => (JsonNode)JsonValue.Create(i)!).ToArray());
        return coordinator.CallToolAsync(callerId, "await_events", args, ct);
    }

    [AvaloniaFact, FreshApp]
    public async Task Durable_worker_report_is_read_after_restart_and_a_same_key_retry_does_not_redispatch()
    {
        var ct = TestContext.Current.CancellationToken;
        var (parent, worker, parentBridge, _, coordinator, dir) = await SetUpPairAsync("octopus-0c-report-");

        // A parent asks a worker something; the worker answers with an explicit, idempotent report.
        var sent = Body(await coordinator.CallToolAsync(
            parent.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = worker.Id, ["message"] = "How is the ledger?" },
            ct));
        var threadId = sent["thread_id"]!.GetValue<string>();

        var reply = Body(await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Ledger write is durable.",
                ["status"] = "agreed",
                ["idempotency_key"] = "worker-run-1",
            },
            ct));
        Assert.True(reply["recorded"]!.GetValue<bool>());
        var eventId = reply["event_id"]?.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(eventId), "A durable report returns its stable event_id.");
        var seq = reply["seq"]!.GetValue<long>();
        Assert.True(seq > 0);
        var parentPromptsBeforeRestart = parentBridge.DeliveredPrompts.Count;

        // "Restart" without disposing the first coordinator: only a synchronous durable write can be visible.
        using var reopened = NewCoordinatorFromSameStore();
        var reopenedParentBridge = new FakeBridge(parent.Id, "claude", parent.Title, dir);
        reopened.RegisterGuiSession(reopenedParentBridge);

        var first = Body(await AwaitEventsAtAsync(reopened, parent.Id, afterSeq: 0, ct));
        Assert.True(first.ContainsKey("events"), "await_events(after_seq) must return durable events after a restart.");
        var events = first["events"]!.AsArray();
        var restored = Assert.Single(events)!;
        Assert.Equal(eventId, restored["event_id"]!.GetValue<string>());
        Assert.Equal(seq, restored["seq"]!.GetValue<long>());
        Assert.Equal("report", restored["kind"]!.GetValue<string>());
        Assert.Equal("Ledger write is durable.", restored["payload"]!["message"]!.GetValue<string>());
        var cursor = first["cursor"]!.GetValue<long>();
        Assert.Equal(seq, cursor);

        var next = Body(await AwaitEventsAtAsync(reopened, parent.Id, cursor, ct));
        Assert.Empty(next["events"]!.AsArray());

        // Same key, same worker: no second thread message and no second wakeup.
        var retried = Body(await reopened.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Ledger write is durable.",
                ["status"] = "agreed",
                ["idempotency_key"] = "worker-run-1",
            },
            ct));
        Assert.True(retried["deduplicated"]!.GetValue<bool>());
        Assert.Equal(eventId, retried["event_id"]!.GetValue<string>());
        Assert.Single(reopened.FindThread(threadId)!.Messages, m => m.FromItemId == worker.Id);
        Assert.Empty(reopenedParentBridge.DeliveredPrompts);
        Assert.Equal(parentPromptsBeforeRestart, parentBridge.DeliveredPrompts.Count);

        var afterRetry = Body(await AwaitEventsAtAsync(reopened, parent.Id, afterSeq: 0, ct));
        Assert.Single(afterRetry["events"]!.AsArray());
    }

    [AvaloniaFact, FreshApp]
    public async Task Durable_delegated_task_report_recovers_structured_payload_by_task_id_after_restart()
    {
        var ct = TestContext.Current.CancellationToken;
        var (parent, worker, _, _, coordinator, dir) = await SetUpPairAsync("octopus-0c-task-report-");

        var delegated = Body(await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["goal"] = "Audit cursor read." },
            ct));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var deliveryId = delegated["delivery_id"]!.GetValue<string>();

        var reply = Body(await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Audit complete.",
                ["outcome"] = "agreed",
                ["summary"] = "Cursor read verified.",
                ["artifacts"] = new JsonArray("  docs/report.md  "),
                ["modified_files"] = new JsonArray("src/Collab.cs"),
                ["delivery_id"] = deliveryId,
                ["idempotency_key"] = "audit-1",
            },
            ct));
        var eventId = reply["event_id"]!.GetValue<string>();
        var seq = reply["seq"]!.GetValue<long>();

        using var reopened = NewCoordinatorFromSameStore();
        reopened.RegisterGuiSession(new FakeBridge(parent.Id, "claude", parent.Title, dir));

        var byTask = Body(await AwaitEventsAtAsync(reopened, parent.Id, afterSeq: 0, ct, taskId));
        Assert.False(byTask.ContainsKey("unknown_ids"));
        var ev = Assert.Single(byTask["events"]!.AsArray())!.AsObject();
        Assert.Equal(eventId, ev["event_id"]!.GetValue<string>());
        Assert.Equal(seq, ev["seq"]!.GetValue<long>());
        Assert.Equal(taskId, ev["task_id"]!.GetValue<string>());
        Assert.Equal(threadId, ev["thread_id"]!.GetValue<string>());
        Assert.Equal(deliveryId, ev["delivery_id"]!.GetValue<string>());
        Assert.Equal(parent.Id, ev["owner_session_id"]!.GetValue<string>());
        Assert.Equal(worker.Id, ev["actor_session_id"]!.GetValue<string>());

        var payload = ev["payload"]!.AsObject();
        Assert.Equal("Audit complete.", payload["message"]!.GetValue<string>());
        Assert.Equal("agreed", payload["outcome"]!.GetValue<string>());
        Assert.Equal("Cursor read verified.", payload["summary"]!.GetValue<string>());
        Assert.Equal("  docs/report.md  ", Assert.Single(payload["artifacts"]!.AsArray())!.GetValue<string>());
        Assert.Equal("src/Collab.cs", Assert.Single(payload["modified_files"]!.AsArray())!.GetValue<string>());
        Assert.Equal(deliveryId, payload["delivery_id"]!.GetValue<string>());
        // Internal replay bookkeeping must not leak into the public event payload.
        Assert.False(payload.ContainsKey("task_owner"));
        Assert.False(payload.ContainsKey("task_owner_task"));
        Assert.False(payload.ContainsKey("task_projection_blocked"));
        Assert.Equal(seq, byTask["cursor"]!.GetValue<long>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Cursor_read_pages_more_than_one_batch_across_restart_without_gaps_or_duplicates()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-0c-page-").FullName);
        var store = new CollabStateStore(paths);
        Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath)!);

        const int totalEvents = 205;
        var inbox = new JsonArray();
        for (var i = 1; i <= totalEvents; i++)
        {
            inbox.Add((JsonNode)new JsonObject
            {
                ["event_id"] = $"evt_{i}",
                ["seq"] = i,
                ["owner"] = "parent-1",
                ["actor"] = "worker-1",
                ["tool"] = "reply_thread",
                ["kind"] = "report",
                ["thread_id"] = i % 2 == 0 ? "thr_even" : "thr_odd",
                ["state"] = "delivered",
                ["payload"] = new JsonObject { ["message"] = $"msg-{i}" }.ToJsonString(),
                ["at"] = DateTimeOffset.UtcNow,
            });
        }
        // Mix in another owner's events to ensure pagination counts only caller-owned events.
        inbox.Add((JsonNode)new JsonObject
        {
            ["event_id"] = "evt_other",
            ["seq"] = totalEvents + 1,
            ["owner"] = "parent-2",
            ["actor"] = "worker-2",
            ["tool"] = "reply_thread",
            ["kind"] = "report",
            ["thread_id"] = "thr_other",
            ["state"] = "delivered",
            ["payload"] = new JsonObject { ["message"] = "secret" }.ToJsonString(),
            ["at"] = DateTimeOffset.UtcNow,
        });

        var doc = new JsonObject
        {
            ["version"] = 1,
            ["id_seq"] = 10,
            ["event_seq"] = totalEvents + 1,
            ["tasks"] = new JsonArray(),
            ["threads"] = new JsonArray(),
            ["seen"] = new JsonObject(),
            ["inbox"] = inbox,
            ["idempotency"] = new JsonArray(),
        };
        File.WriteAllText(store.FilePath, doc.ToJsonString());

        using var reopened = NewCoordinator(store);
        var page1 = Body(await AwaitEventsAtAsync(reopened, "parent-1", afterSeq: 0, ct));
        var events1 = page1["events"]!.AsArray();
        Assert.Equal(200, events1.Count);
        Assert.Equal(1L, events1[0]!["seq"]!.GetValue<long>());
        Assert.Equal(200L, events1[^1]!["seq"]!.GetValue<long>());
        Assert.Equal(200L, page1["cursor"]!.GetValue<long>());

        var page2 = Body(await AwaitEventsAtAsync(reopened, "parent-1", afterSeq: 200, ct));
        var events2 = page2["events"]!.AsArray();
        Assert.Equal(5, events2.Count);
        Assert.Equal(201L, events2[0]!["seq"]!.GetValue<long>());
        Assert.Equal(205L, events2[^1]!["seq"]!.GetValue<long>());
        Assert.Equal(205L, page2["cursor"]!.GetValue<long>());

        var page3 = Body(await AwaitEventsAtAsync(reopened, "parent-1", afterSeq: 205, ct));
        Assert.Empty(page3["events"]!.AsArray());
        Assert.Equal(205L, page3["cursor"]!.GetValue<long>());

        // Maximum cursor never overflows or wraps.
        var atMax = Body(await AwaitEventsAtAsync(reopened, "parent-1", afterSeq: long.MaxValue, ct));
        Assert.Empty(atMax["events"]!.AsArray());
        Assert.Equal(long.MaxValue, atMax["cursor"]!.GetValue<long>());
    }
}
