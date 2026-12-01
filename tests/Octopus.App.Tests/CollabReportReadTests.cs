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
/// The opt-in cursor read of <c>await_events(after_seq)</c>: only the caller's own durable events, monotonic cursor
/// advance (including with filtered <c>ids</c>), no change to legacy seen state or pending wakeups, isolation of
/// uncommitted <c>reserving</c> writes, v1 compatibility, and explicit errors on preserved/newer stores.
/// </summary>
public sealed class CollabReportReadTests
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
        public int CancelledPromptCount { get; private set; }
        public Func<CollabDeliveryRequest, Task<bool>>? OnDeliver { get; set; }
        public string Summary { get; set; } = "Recent summary from fake GUI bridge.";

        public Task<bool> DeliverCollabPromptAsync(CollabDeliveryRequest request, CancellationToken cancellationToken = default)
        {
            if (OnDeliver is not null) return OnDeliver(request);
            return DeliverCollabPromptAsync(request.PromptText, request.ThreadId, request.TaskId, cancellationToken);
        }

        public Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default)
        {
            lock (DeliveredPrompts) DeliveredPrompts.Add(promptText);
            return Task.FromResult(true);
        }

        public int CancelQueuedCollabPrompts(string? threadId = null, string? taskId = null)
        {
            CancelledPromptCount++;
            return 0;
        }

        public int CancelQueuedCollabPrompts(CollabTurnRef target)
        {
            CancelledPromptCount++;
            return 0;
        }

        public string ReadRecentSummary(int maxTurns = 5) => Summary;
    }

    private sealed class TempPaths(string root) : IAppPaths, IDisposable
    {
        private readonly string _dataDirectory = Path.Combine(root, "data");
        private int _blockNext;
        private int _reads;

        public bool ThrowFromBarrier { get; set; }
        public ManualResetEventSlim BlockEntered { get; } = new(false);
        public ManualResetEventSlim BlockRelease { get; } = new(false);

        public string DataDirectory
        {
            get
            {
                var read = Interlocked.Increment(ref _reads);
                if (Interlocked.CompareExchange(ref _blockNext, 0, read) == read)
                {
                    BlockEntered.Set();
                    BlockRelease.Wait(TimeSpan.FromSeconds(15));
                    if (ThrowFromBarrier) throw new IOException("injected store failure");
                }
                return _dataDirectory;
            }
        }

        public string CacheDirectory => Path.Combine(root, "cache");

        public void BlockNextSave(int number = 1)
        {
            BlockEntered.Reset();
            BlockRelease.Reset();
            Interlocked.Exchange(ref _reads, 0);
            Interlocked.Exchange(ref _blockNext, number);
        }

        public void Dispose()
        {
            BlockRelease.Set();
            BlockEntered.Dispose();
            BlockRelease.Dispose();
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    private static JsonObject Body(JsonObject toolResult) =>
        JsonNode.Parse(toolResult["content"]![0]!["text"]!.GetValue<string>())!.AsObject();

    private static string ErrorText(JsonObject toolResult)
    {
        Assert.True(toolResult["isError"]?.GetValue<bool>() == true);
        return toolResult["content"]![0]!["text"]!.GetValue<string>();
    }

    private static CollabCoordinator NewCoordinator(CollabStateStore? store) =>
        new(
            AppHost.Get<IProjectService>(),
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            store: store);

    private static Task<JsonObject> AwaitAtAsync(CollabCoordinator coordinator, string callerId, long afterSeq, CancellationToken ct, params string[] ids)
    {
        var args = new JsonObject { ["timeout_seconds"] = 1, ["after_seq"] = afterSeq };
        if (ids.Length > 0) args["ids"] = new JsonArray(ids.Select(i => (JsonNode)JsonValue.Create(i)!).ToArray());
        return coordinator.CallToolAsync(callerId, "await_events", args, ct);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_cursor_read_returns_only_the_callers_events_and_leaves_the_default_view_unchanged()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-0c-read-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parentA = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "A", Surface = AgentSurface.Gui };
        var parentB = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "B", Surface = AgentSurface.Gui };
        var worker = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Worker", Surface = AgentSurface.Gui };
        projects.AddItem(project, parentA);
        projects.AddItem(project, parentB, activate: false);
        projects.AddItem(project, worker, activate: false);
        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        coordinator.Server.Start();
        var bridgeA = new FakeBridge(parentA.Id, "claude", parentA.Title, dir);
        var bridgeB = new FakeBridge(parentB.Id, "claude", parentB.Title, dir);
        var bridgeW = new FakeBridge(worker.Id, "codex", worker.Title, dir);
        coordinator.RegisterGuiSession(bridgeA);
        coordinator.RegisterGuiSession(bridgeB);
        coordinator.RegisterGuiSession(bridgeW);

        var delegated = Body(await coordinator.CallToolAsync(
            parentA.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["goal"] = "Report twice" },
            ct));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();

        var first = Body(await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "One.", ["status"] = "continue", ["idempotency_key"] = "run-1" },
            ct));
        var second = Body(await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Two.", ["status"] = "agreed", ["idempotency_key"] = "run-2" },
            ct));

        var mine = Body(await AwaitAtAsync(coordinator, parentA.Id, 0, ct));
        var events = mine["events"]!.AsArray();
        Assert.Equal(2, events.Count);
        Assert.Equal(first["event_id"]!.GetValue<string>(), events[0]!["event_id"]!.GetValue<string>());
        Assert.Equal(second["event_id"]!.GetValue<string>(), events[1]!["event_id"]!.GetValue<string>());
        Assert.True(events[0]!["seq"]!.GetValue<long>() < events[1]!["seq"]!.GetValue<long>());
        Assert.Equal("report", events[0]!["kind"]!.GetValue<string>());
        Assert.Equal("Two.", events[1]!["payload"]!["message"]!.GetValue<string>());
        var cursor = mine["cursor"]!.GetValue<long>();
        Assert.Equal(second["seq"]!.GetValue<long>(), cursor);
        Assert.False(mine.ContainsKey("tasks"));
        Assert.False(mine.ContainsKey("threads"));
        Assert.Equal(0, bridgeA.CancelledPromptCount);

        var afterCursor = Body(await AwaitAtAsync(coordinator, parentA.Id, cursor, ct));
        Assert.Empty(afterCursor["events"]!.AsArray());
        Assert.Equal(cursor, afterCursor["cursor"]!.GetValue<long>());

        // Worker is the actor, not the inbox owner: it never sees Parent A's owned events.
        var workerView = Body(await AwaitAtAsync(coordinator, worker.Id, 0, ct));
        Assert.Empty(workerView["events"]!.AsArray());
        Assert.Equal(0L, workerView["cursor"]!.GetValue<long>());

        // Parent B owns no events; A's thread and task are both unknown ids to B (no existence leak).
        var other = Body(await AwaitAtAsync(coordinator, parentB.Id, 0, ct, threadId, taskId));
        Assert.Empty(other["events"]!.AsArray());
        var otherUnknown = other["unknown_ids"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Contains(threadId, otherUnknown);
        Assert.Contains(taskId, otherUnknown);
        Assert.Equal(0L, other["cursor"]!.GetValue<long>());

        // The cursor read did not consume the legacy view: A's first ordinary await still reports both task and thread as new.
        var legacy = Body(await coordinator.CallToolAsync(
            parentA.Id,
            "await_events",
            new JsonObject { ["timeout_seconds"] = 1 },
            ct));
        Assert.False(legacy.ContainsKey("events"));
        var task = Assert.Single(legacy["tasks"]!.AsArray());
        Assert.Equal(taskId, task!["task_id"]!.GetValue<string>());
        Assert.True(task["new"]!.GetValue<bool>());
        var thread = Assert.Single(legacy["threads"]!.AsArray());
        Assert.Equal(threadId, thread!["thread_id"]!.GetValue<string>());
        Assert.True(thread["new"]!.GetValue<bool>());

        var legacyAgain = Body(await coordinator.CallToolAsync(
            parentA.Id,
            "await_events",
            new JsonObject { ["timeout_seconds"] = 1 },
            ct));
        Assert.Empty(legacyAgain["tasks"]!.AsArray());
        Assert.Empty(legacyAgain["threads"]!.AsArray());
    }

    [AvaloniaFact, FreshApp]
    public async Task A_cursor_read_never_consumes_pending_wakeups_or_registers_a_waiter()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-0c-wake-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Parent", Surface = AgentSurface.Gui };
        var worker = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Worker", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);
        projects.AddItem(project, worker, activate: false);

        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-0c-wake-store-").FullName);
        using var coordinator = NewCoordinator(new CollabStateStore(paths));
        coordinator.Server.Start();

        var deliverGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deliverStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var parentBridge = new FakeBridge(parent.Id, "claude", parent.Title, dir)
        {
            OnDeliver = async req =>
            {
                deliverStarted.TrySetResult(true);
                await deliverGate.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                lock (req.PromptText) { }
                return true;
            },
        };
        var workerBridge = new FakeBridge(worker.Id, "codex", worker.Title, dir);
        coordinator.RegisterGuiSession(parentBridge);
        coordinator.RegisterGuiSession(workerBridge);

        var sent = Body(await coordinator.CallToolAsync(
            parent.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = worker.Id, ["message"] = "Hold wake" },
            ct));
        var threadId = sent["thread_id"]!.GetValue<string>();

        // Start a keyed reply whose wakeup is in flight (not yet completed).
        var replyTask = coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Wake in flight",
                ["status"] = "agreed",
                ["idempotency_key"] = "wake-1",
            },
            ct);
        await deliverStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // A cursor read returns immediately without waiting, cancelling, consuming, or publishing the mutable in-flight receipt.
        var cursorRead = Body(await AwaitAtAsync(coordinator, parent.Id, 0, ct));
        Assert.Equal(0, coordinator.PendingAwaitCount);
        Assert.Equal(0, parentBridge.CancelledPromptCount);
        Assert.Empty(cursorRead["events"]!.AsArray());
        Assert.Equal(0L, cursorRead["cursor"]!.GetValue<long>());

        // Release wakeup: it still finishes as delivered (was NOT aborted/consumed by the cursor read), and only then
        // the original event id/seq becomes cursor-visible with its final delivery state and payload.
        deliverGate.TrySetResult(true);
        var reply = Body(await replyTask);
        Assert.Equal("delivered", reply["delivery"]!.GetValue<string>());
        Assert.Equal(0, parentBridge.CancelledPromptCount);
        var eventId = reply["event_id"]!.GetValue<string>();
        var seq = reply["seq"]!.GetValue<long>();

        var settledRead = Body(await AwaitAtAsync(coordinator, parent.Id, cursorRead["cursor"]!.GetValue<long>(), ct));
        var ev = Assert.Single(settledRead["events"]!.AsArray())!;
        Assert.Equal(eventId, ev["event_id"]!.GetValue<string>());
        Assert.Equal(seq, ev["seq"]!.GetValue<long>());
        Assert.Equal("delivered", ev["state"]!.GetValue<string>());
        Assert.Equal("delivered", ev["payload"]!["delivery"]!.GetValue<string>());
        Assert.Equal("Wake in flight", ev["payload"]!["message"]!.GetValue<string>());
        Assert.Equal(seq, settledRead["cursor"]!.GetValue<long>());

        var continuation = Body(await AwaitAtAsync(coordinator, parent.Id, seq, ct));
        Assert.Empty(continuation["events"]!.AsArray());
        Assert.Equal(seq, continuation["cursor"]!.GetValue<long>());
    }

    [AvaloniaFact, FreshApp]
    public async Task A_deferred_in_flight_receipt_is_a_barrier_to_later_matching_stable_events()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-0c-barrier-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Parent", Surface = AgentSurface.Gui };
        var worker = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Worker", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);
        projects.AddItem(project, worker, activate: false);

        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-0c-barrier-store-").FullName);
        using var coordinator = NewCoordinator(new CollabStateStore(paths));
        coordinator.Server.Start();

        var firstDeliveryStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstDeliveryGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deliveryCount = 0;
        var parentBridge = new FakeBridge(parent.Id, "claude", parent.Title, dir)
        {
            OnDeliver = async _ =>
            {
                if (Interlocked.Increment(ref deliveryCount) == 1)
                {
                    firstDeliveryStarted.TrySetResult(true);
                    await firstDeliveryGate.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                }
                return true;
            },
        };
        coordinator.RegisterGuiSession(parentBridge);
        coordinator.RegisterGuiSession(new FakeBridge(worker.Id, "codex", worker.Title, dir));

        var firstThreadId = Body(await coordinator.CallToolAsync(
            parent.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = worker.Id, ["message"] = "First thread" },
            ct))["thread_id"]!.GetValue<string>();
        var secondThreadId = Body(await coordinator.CallToolAsync(
            parent.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = worker.Id, ["message"] = "Second thread" },
            ct))["thread_id"]!.GetValue<string>();

        var firstReplyTask = coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = firstThreadId,
                ["message"] = "First report",
                ["status"] = "agreed",
                ["idempotency_key"] = "barrier-1",
            },
            ct);
        await firstDeliveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // The later matching receipt can fully settle while the earlier one is still mutable in flight.
        var secondReply = Body(await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = secondThreadId,
                ["message"] = "Second report",
                ["status"] = "agreed",
                ["idempotency_key"] = "barrier-2",
            },
            ct));
        Assert.Equal("delivered", secondReply["delivery"]!.GetValue<string>());

        // The deferred earlier receipt must not be skipped: the later stable event cannot advance this filtered cursor past it.
        var blockedRead = Body(await AwaitAtAsync(coordinator, parent.Id, 0, ct, firstThreadId, secondThreadId));
        Assert.Empty(blockedRead["events"]!.AsArray());
        Assert.Equal(0L, blockedRead["cursor"]!.GetValue<long>());

        firstDeliveryGate.TrySetResult(true);
        var firstReply = Body(await firstReplyTask);
        Assert.Equal("delivered", firstReply["delivery"]!.GetValue<string>());
        Assert.True(firstReply["seq"]!.GetValue<long>() < secondReply["seq"]!.GetValue<long>());

        var settledRead = Body(await AwaitAtAsync(coordinator, parent.Id, 0, ct, firstThreadId, secondThreadId));
        var events = settledRead["events"]!.AsArray();
        Assert.Equal(2, events.Count);
        Assert.Equal(firstReply["event_id"]!.GetValue<string>(), events[0]!["event_id"]!.GetValue<string>());
        Assert.Equal(secondReply["event_id"]!.GetValue<string>(), events[1]!["event_id"]!.GetValue<string>());
        Assert.Equal(firstReply["seq"]!.GetValue<long>(), events[0]!["seq"]!.GetValue<long>());
        Assert.Equal(secondReply["seq"]!.GetValue<long>(), events[1]!["seq"]!.GetValue<long>());
        Assert.Equal("delivered", events[0]!["state"]!.GetValue<string>());
        Assert.Equal("delivered", events[1]!["state"]!.GetValue<string>());
        Assert.Equal(secondReply["seq"]!.GetValue<long>(), settledRead["cursor"]!.GetValue<long>());

        var continuation = Body(await AwaitAtAsync(
            coordinator,
            parent.Id,
            settledRead["cursor"]!.GetValue<long>(),
            ct,
            firstThreadId,
            secondThreadId));
        Assert.Empty(continuation["events"]!.AsArray());
        Assert.Equal(settledRead["cursor"]!.GetValue<long>(), continuation["cursor"]!.GetValue<long>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Restarted_recorded_and_ambiguous_receipts_remain_readable_without_stalling_the_inbox()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-0c-restored-states-").FullName);
        var store = new CollabStateStore(paths);
        Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath)!);
        File.WriteAllText(store.FilePath, """
            {
              "version": 1,
              "id_seq": 1,
              "event_seq": 2,
              "tasks": [],
              "threads": [],
              "seen": {},
              "inbox": [
                {
                  "event_id": "evt_recorded",
                  "seq": 1,
                  "owner": "parent-restored",
                  "actor": "worker-restored",
                  "tool": "reply_thread",
                  "kind": "report",
                  "thread_id": "thr_recorded",
                  "state": "recorded",
                  "payload": "{\"message\":\"recorded before restart\"}"
                },
                {
                  "event_id": "evt_dispatching",
                  "seq": 2,
                  "owner": "parent-restored",
                  "actor": "worker-restored",
                  "tool": "reply_thread",
                  "kind": "report",
                  "thread_id": "thr_dispatching",
                  "state": "dispatching",
                  "payload": "{\"message\":\"dispatching before restart\"}"
                }
              ],
              "idempotency": []
            }
            """);

        using var coordinator = NewCoordinator(store);
        var restoredRead = Body(await AwaitAtAsync(coordinator, "parent-restored", 0, ct));
        var events = restoredRead["events"]!.AsArray();
        Assert.Equal(2, events.Count);
        Assert.Equal("evt_recorded", events[0]!["event_id"]!.GetValue<string>());
        Assert.Equal("recorded", events[0]!["state"]!.GetValue<string>());
        Assert.Equal("evt_dispatching", events[1]!["event_id"]!.GetValue<string>());
        Assert.Equal("ambiguous", events[1]!["state"]!.GetValue<string>());
        Assert.Equal(2L, restoredRead["cursor"]!.GetValue<long>());

        var continuation = Body(await AwaitAtAsync(coordinator, "parent-restored", 2, ct));
        Assert.Empty(continuation["events"]!.AsArray());
        Assert.Equal(2L, continuation["cursor"]!.GetValue<long>());
    }

    [AvaloniaFact, FreshApp]
    public async Task A_v1_ledger_still_serves_the_default_view_and_reports_no_events()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-0c-v1-").FullName);
        var store = new CollabStateStore(paths);
        Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath)!);
        File.WriteAllText(store.FilePath, """
            {
              "version": 1,
              "id_seq": 3,
              "event_seq": 4,
              "tasks": [],
              "threads": [
                {
                  "thread_id": "thr_v1",
                  "title": "Old thread",
                  "initiator": "v1-parent",
                  "participants": ["v1-parent", "v1-worker"],
                  "hops": 1,
                  "max_hops": 6,
                  "status": "agreed",
                  "updated": "2026-11-28T10:00:00+00:00",
                  "seq": 4,
                  "messages": [
                    { "id": "msg_v1", "from": "v1-worker", "from_label": "Worker", "round": 1, "text": "Old answer", "status": "agreed" }
                  ]
                }
              ],
              "seen": {}
            }
            """);

        using var coordinator = NewCoordinator(store);

        var cursorRead = Body(await AwaitAtAsync(coordinator, "v1-parent", 0, ct));
        Assert.Empty(cursorRead["events"]!.AsArray());
        Assert.Equal(0L, cursorRead["cursor"]!.GetValue<long>());

        var legacy = Body(await coordinator.CallToolAsync(
            "v1-parent",
            "await_events",
            new JsonObject { ["timeout_seconds"] = 1 },
            ct));
        Assert.False(legacy.ContainsKey("events"));
        var thread = Assert.Single(legacy["threads"]!.AsArray());
        Assert.Equal("thr_v1", thread!["thread_id"]!.GetValue<string>());
        Assert.True(thread["new"]!.GetValue<bool>());
    }

    [AvaloniaFact, FreshApp]
    public async Task A_cursor_read_with_ids_returns_only_events_for_those_items_and_advances_cursor_accurately()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-0c-read-ids-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Parent", Surface = AgentSurface.Gui };
        var worker = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Worker", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);
        projects.AddItem(project, worker, activate: false);
        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        coordinator.Server.Start();
        coordinator.RegisterGuiSession(new FakeBridge(parent.Id, "claude", parent.Title, dir));
        coordinator.RegisterGuiSession(new FakeBridge(worker.Id, "codex", worker.Title, dir));

        var threadA = Body(await coordinator.CallToolAsync(
            parent.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = worker.Id, ["message"] = "First" },
            ct))["thread_id"]!.GetValue<string>();
        var a1 = Body(await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadA, ["message"] = "A1", ["status"] = "continue", ["idempotency_key"] = "run-a1" },
            ct));
        var threadB = Body(await coordinator.CallToolAsync(
            parent.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = worker.Id, ["message"] = "Second" },
            ct))["thread_id"]!.GetValue<string>();
        var b1 = Body(await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadB, ["message"] = "B1", ["status"] = "continue", ["idempotency_key"] = "run-b1" },
            ct));
        var a2 = Body(await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadA, ["message"] = "A2", ["status"] = "agreed", ["idempotency_key"] = "run-a2" },
            ct));
        var b2 = Body(await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadB, ["message"] = "B2", ["status"] = "agreed", ["idempotency_key"] = "run-b2" },
            ct));

        // Filtered read for A stops at A's max seq (a2), never jumping ahead to b2's higher seq.
        var onlyA = Body(await AwaitAtAsync(coordinator, parent.Id, 0, ct, threadA));
        var eventsA = onlyA["events"]!.AsArray();
        Assert.Equal(2, eventsA.Count);
        Assert.Equal(a1["event_id"]!.GetValue<string>(), eventsA[0]!["event_id"]!.GetValue<string>());
        Assert.Equal(a2["event_id"]!.GetValue<string>(), eventsA[1]!["event_id"]!.GetValue<string>());
        Assert.Equal(a2["seq"]!.GetValue<long>(), onlyA["cursor"]!.GetValue<long>());

        // Polling A again at a2.seq returns empty and keeps cursor at a2.seq (even though b2 > a2 exists).
        var onlyAAfter = Body(await AwaitAtAsync(coordinator, parent.Id, a2["seq"]!.GetValue<long>(), ct, threadA));
        Assert.Empty(onlyAAfter["events"]!.AsArray());
        Assert.Equal(a2["seq"]!.GetValue<long>(), onlyAAfter["cursor"]!.GetValue<long>());

        // Starting from a1.seq with ids=[threadB] returns both b1 and b2 and advances to b2.seq.
        var bAfterA1 = Body(await AwaitAtAsync(coordinator, parent.Id, a1["seq"]!.GetValue<long>(), ct, threadB));
        var eventsB = bAfterA1["events"]!.AsArray();
        Assert.Equal(2, eventsB.Count);
        Assert.Equal(b1["event_id"]!.GetValue<string>(), eventsB[0]!["event_id"]!.GetValue<string>());
        Assert.Equal(b2["event_id"]!.GetValue<string>(), eventsB[1]!["event_id"]!.GetValue<string>());
        Assert.Equal(b2["seq"]!.GetValue<long>(), bAfterA1["cursor"]!.GetValue<long>());

        // Mixed known + missing returns known events, advances cursor to them, and reports the missing id.
        var mixed = Body(await AwaitAtAsync(coordinator, parent.Id, 0, ct, threadA, "thr_missing"));
        Assert.Equal(2, mixed["events"]!.AsArray().Count);
        Assert.Equal(a2["seq"]!.GetValue<long>(), mixed["cursor"]!.GetValue<long>());
        Assert.Equal("thr_missing", Assert.Single(mixed["unknown_ids"]!.AsArray())!.GetValue<string>());

        // Missing-only with non-zero after_seq keeps the caller's cursor without rewinding.
        var missing = Body(await AwaitAtAsync(coordinator, parent.Id, a2["seq"]!.GetValue<long>(), ct, "thr_missing"));
        Assert.Empty(missing["events"]!.AsArray());
        Assert.Contains("thr_missing", missing["unknown_ids"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(a2["seq"]!.GetValue<long>(), missing["cursor"]!.GetValue<long>());

        // Explicit empty ids array acts as unfiltered.
        var emptyIds = Body(await coordinator.CallToolAsync(
            parent.Id,
            "await_events",
            new JsonObject { ["after_seq"] = 0, ["ids"] = new JsonArray() },
            ct));
        Assert.Equal(4, emptyIds["events"]!.AsArray().Count);
        Assert.Equal(b2["seq"]!.GetValue<long>(), emptyIds["cursor"]!.GetValue<long>());
    }

    [AvaloniaFact, FreshApp]
    public async Task A_newer_store_returns_an_explicit_read_error()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-0c-read-v3-").FullName);
        var store = new CollabStateStore(paths);
        Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath)!);
        const string future = """{"version":3,"future_field":{"keep":"me"},"tasks":[],"threads":[],"seen":{},"inbox":[]}""";
        File.WriteAllText(store.FilePath, future);

        using var coordinator = NewCoordinator(store);
        var read = await AwaitAtAsync(coordinator, "any-parent", 0, ct);

        var message = ErrorText(read);
        Assert.Contains("newer app version", message, StringComparison.Ordinal);
        Assert.Contains("unavailable, not empty", message, StringComparison.Ordinal);
        Assert.Equal(future, File.ReadAllText(store.FilePath));
    }

    [AvaloniaFact, FreshApp]
    public async Task A_preserved_unreadable_or_unknown_shape_store_returns_an_explicit_read_error()
    {
        var ct = TestContext.Current.CancellationToken;
        string[] preservedDocs =
        [
            "{not valid json",
            """{"version":1,"unknown_extension":true,"tasks":[],"threads":[],"seen":{}}""",
        ];
        foreach (var content in preservedDocs)
        {
            using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-0c-read-preserved-").FullName);
            var store = new CollabStateStore(paths);
            Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath)!);
            File.WriteAllText(store.FilePath, content);

            using var coordinator = NewCoordinator(store);
            var read = await AwaitAtAsync(coordinator, "any-parent", 0, ct);

            var message = ErrorText(read);
            Assert.Contains("unavailable, not empty", message, StringComparison.Ordinal);
            Assert.Equal(content, File.ReadAllText(store.FilePath));
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task A_cursor_read_hides_uncommitted_reserving_events_and_recovers_after_rollback_or_commit()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-0c-reserving-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Parent", Surface = AgentSurface.Gui };
        var worker = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Worker", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);
        projects.AddItem(project, worker, activate: false);

        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-0c-reserving-store-").FullName);
        using var coordinator = NewCoordinator(new CollabStateStore(paths));
        coordinator.Server.Start();
        coordinator.RegisterGuiSession(new FakeBridge(parent.Id, "claude", parent.Title, dir));
        coordinator.RegisterGuiSession(new FakeBridge(worker.Id, "codex", worker.Title, dir));

        var sent = Body(await coordinator.CallToolAsync(
            parent.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = worker.Id, ["message"] = "Flush check" },
            ct));
        var threadId = sent["thread_id"]!.GetValue<string>();
        await Task.Delay(550, ct);

        // Pause the first keyed write while its reserving event is in memory but not yet flushed; then fail the flush.
        paths.ThrowFromBarrier = true;
        paths.BlockNextSave();
        var failingWrite = coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Rolled back.",
                ["status"] = "agreed",
                ["idempotency_key"] = "flush-key",
            },
            ct);
        Assert.True(await Task.Run(() => paths.BlockEntered.Wait(TimeSpan.FromSeconds(5)), ct));

        JsonObject duringFlush;
        try
        {
            duringFlush = Body(await AwaitAtAsync(coordinator, parent.Id, 0, ct));
        }
        finally
        {
            paths.BlockRelease.Set();
        }
        var failed = await failingWrite;
        Assert.True(failed["isError"]?.GetValue<bool>() == true);
        Assert.Empty(duringFlush["events"]!.AsArray());
        Assert.Equal(0L, duringFlush["cursor"]!.GetValue<long>());

        // After rollback, nothing leaked.
        var afterRollback = Body(await AwaitAtAsync(coordinator, parent.Id, 0, ct));
        Assert.Empty(afterRollback["events"]!.AsArray());
        Assert.Equal(0L, afterRollback["cursor"]!.GetValue<long>());

        // Retry with the same key when flush succeeds: now the committed durable event is visible.
        paths.ThrowFromBarrier = false;
        var committed = Body(await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Committed.",
                ["status"] = "agreed",
                ["idempotency_key"] = "flush-key",
            },
            ct));
        var afterCommit = Body(await AwaitAtAsync(coordinator, parent.Id, 0, ct));
        var ev = Assert.Single(afterCommit["events"]!.AsArray())!;
        Assert.Equal(committed["event_id"]!.GetValue<string>(), ev["event_id"]!.GetValue<string>());
        Assert.Equal("Committed.", ev["payload"]!["message"]!.GetValue<string>());
        Assert.Equal(committed["seq"]!.GetValue<long>(), afterCommit["cursor"]!.GetValue<long>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Malformed_after_seq_or_ids_return_errors_without_consuming_ordinary_await()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-0c-malformed-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Parent", Surface = AgentSurface.Gui };
        var worker = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Worker", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);
        projects.AddItem(project, worker, activate: false);
        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        coordinator.Server.Start();
        coordinator.RegisterGuiSession(new FakeBridge(parent.Id, "claude", parent.Title, dir));
        coordinator.RegisterGuiSession(new FakeBridge(worker.Id, "codex", worker.Title, dir));

        var threadId = Body(await coordinator.CallToolAsync(
            parent.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = worker.Id, ["message"] = "Validate" },
            ct))["thread_id"]!.GetValue<string>();
        await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Done", ["status"] = "agreed", ["idempotency_key"] = "v-1" },
            ct);

        JsonNode?[] badCursors = [null, JsonValue.Create("0"), JsonValue.Create(true), JsonValue.Create(1.5), JsonValue.Create(-1), new JsonArray(), new JsonObject()];
        foreach (var bad in badCursors)
        {
            var res = await coordinator.CallToolAsync(
                parent.Id,
                "await_events",
                new JsonObject { ["after_seq"] = bad, ["timeout_seconds"] = 1 },
                ct);
            Assert.Contains("after_seq", ErrorText(res), StringComparison.Ordinal);
        }

        JsonNode?[] badIds = [null, JsonValue.Create(threadId), new JsonArray(42), new JsonArray("   ")];
        foreach (var bad in badIds)
        {
            var res = await coordinator.CallToolAsync(
                parent.Id,
                "await_events",
                new JsonObject { ["after_seq"] = 0, ["ids"] = bad },
                ct);
            Assert.Contains("ids", ErrorText(res), StringComparison.Ordinal);
        }

        // None of the rejected calls consumed the legacy seen view.
        var legacy = Body(await coordinator.CallToolAsync(
            parent.Id,
            "await_events",
            new JsonObject { ["timeout_seconds"] = 1 },
            ct));
        var thread = Assert.Single(legacy["threads"]!.AsArray())!;
        Assert.True(thread["new"]!.GetValue<bool>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Mcp_http_tools_call_supports_cursor_read_and_rejects_malformed_after_seq()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-0c-mcp-http-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Parent", Surface = AgentSurface.Gui };
        var worker = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Worker", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);
        projects.AddItem(project, worker, activate: false);
        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        coordinator.Server.Start();
        coordinator.RegisterGuiSession(new FakeBridge(parent.Id, "claude", parent.Title, dir));
        coordinator.RegisterGuiSession(new FakeBridge(worker.Id, "codex", worker.Title, dir));

        var threadId = Body(await coordinator.CallToolAsync(
            parent.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = worker.Id, ["message"] = "Over HTTP" },
            ct))["thread_id"]!.GetValue<string>();
        var reply = Body(await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Wire answer", ["status"] = "agreed", ["idempotency_key"] = "http-1" },
            ct));

        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        async Task<JsonObject> PostAsync(string itemId, string jsonBody)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, coordinator.Server.EndpointUrl);
            req.Headers.Authorization = new("Bearer", coordinator.Server.IssueToken(itemId));
            req.Content = new StringContent(jsonBody, System.Text.Encoding.UTF8, "application/json");
            using var res = await http.SendAsync(req, ct);
            res.EnsureSuccessStatusCode();
            return JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))!.AsObject()["result"]!.AsObject();
        }

        // Valid JSON-RPC call over HTTP with integer after_seq: 0.
        var okBody = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "await_events",
                ["arguments"] = new JsonObject
                {
                    ["after_seq"] = 0,
                    ["ids"] = new JsonArray(threadId),
                },
            },
        }.ToJsonString();
        var ok = Body(await PostAsync(parent.Id, okBody));
        var ev = Assert.Single(ok["events"]!.AsArray())!;
        Assert.Equal(reply["event_id"]!.GetValue<string>(), ev["event_id"]!.GetValue<string>());
        Assert.Equal("Wire answer", ev["payload"]!["message"]!.GetValue<string>());
        Assert.Equal(reply["seq"]!.GetValue<long>(), ok["cursor"]!.GetValue<long>());

        // Malformed fractional after_seq over HTTP is rejected instead of falling back to blocking await.
        var bad = await PostAsync(
            parent.Id,
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"await_events","arguments":{"after_seq":1.5,"timeout_seconds":25}}}""");
        Assert.Contains("after_seq", ErrorText(bad), StringComparison.Ordinal);
    }
}
