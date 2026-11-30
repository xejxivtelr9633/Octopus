using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.App.Collab;
using Octopus.App.Collab.Ledger;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Opt-in durable keyed report writes through <c>reply_thread(idempotency_key)</c> on top of main's additive inbox
/// persistence (#83) and structured reporting (#88): flush-before-ack, rollback on write failure, idempotent retries
/// across live and restarted coordinators, reserving/dispatching recovery, store preservation and input fidelity.
/// </summary>
public sealed class CollabKeyedReportWriteTests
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
        public bool TracksActiveDelivery { get; set; }
        public string? ActiveTurnDeliveryId { get; set; }
        public List<string> DeliveredPrompts { get; } = [];
        public List<string?> Deliveries { get; } = [];
        public string Summary { get; set; } = "Recent summary from fake GUI bridge.";

        public Task<bool> DeliverCollabPromptAsync(CollabDeliveryRequest request, CancellationToken cancellationToken = default)
        {
            Deliveries.Add(request.DeliveryId);
            return DeliverCollabPromptAsync(request.PromptText, request.ThreadId, request.TaskId, cancellationToken);
        }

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
        private string _dataDirectory = Path.Combine(root, "data");
        private int _blockNext;
        private int _failOnRead;
        private int _reads;

        public ManualResetEventSlim BlockEntered { get; } = new(false);
        public ManualResetEventSlim BlockRelease { get; } = new(false);

        public string DataDirectory
        {
            get
            {
                var read = Interlocked.Increment(ref _reads);
                if (Interlocked.CompareExchange(ref _failOnRead, 0, read) == read)
                {
                    throw new IOException("injected store failure");
                }
                if (Interlocked.CompareExchange(ref _blockNext, 0, read) == read)
                {
                    BlockEntered.Set();
                    BlockRelease.Wait(TimeSpan.FromSeconds(15));
                }
                return _dataDirectory;
            }
            set => _dataDirectory = value;
        }

        public string CacheDirectory => Path.Combine(root, "cache");

        public void Arm() => Interlocked.Exchange(ref _reads, 0);

        public void BlockNextSave(int number = 1)
        {
            BlockEntered.Reset();
            BlockRelease.Reset();
            Arm();
            Interlocked.Exchange(ref _blockNext, number);
        }

        public void FailOnSave(int number) => Interlocked.Exchange(ref _failOnRead, number);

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

    private static (ProjectItem Parent, ProjectItem Worker, FakeBridge ParentBridge, FakeBridge WorkerBridge) CreatePair(string dir)
    {
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Parent", Surface = AgentSurface.Gui };
        var worker = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Worker", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);
        projects.AddItem(project, worker, activate: false);
        return (
            parent,
            worker,
            new FakeBridge(parent.Id, "claude", parent.Title, dir),
            new FakeBridge(worker.Id, "codex", worker.Title, dir));
    }

    private static CollabCoordinator NewCoordinator(CollabStateStore? store) =>
        new(
            AppHost.Get<IProjectService>(),
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            store: store);

    private static async Task<string> OpenThreadAsync(CollabCoordinator coordinator, ProjectItem parent, ProjectItem worker, CancellationToken ct)
    {
        var sent = Body(await coordinator.CallToolAsync(
            parent.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = worker.Id, ["message"] = "Check the diff" },
            ct));
        return sent["thread_id"]!.GetValue<string>();
    }

    [AvaloniaFact, FreshApp]
    public async Task A_keyed_report_is_on_disk_before_the_ack_and_a_retry_appends_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-keyed-write-").FullName;
        var (parent, worker, parentBridge, workerBridge) = CreatePair(dir);
        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        coordinator.Server.Start();
        coordinator.RegisterGuiSession(parentBridge);
        coordinator.RegisterGuiSession(workerBridge);
        var threadId = await OpenThreadAsync(coordinator, parent, worker, ct);

        var added = Body(await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "The change is in.",
                ["status"] = "agreed",
                ["idempotency_key"] = "worker-run-1",
            },
            ct));

        Assert.True(added["recorded"]!.GetValue<bool>());
        Assert.False(added["deduplicated"]!.GetValue<bool>());
        Assert.Equal("delivered", added["delivery"]!.GetValue<string>());
        var eventId = added["event_id"]!.GetValue<string>();
        var seq = added["seq"]!.GetValue<long>();
        Assert.StartsWith("evt_", eventId, StringComparison.Ordinal);
        Assert.True(seq > 0);
        Assert.Single(parentBridge.DeliveredPrompts);

        // No dispose, no debounce: the production store already has the event in main's additive v1 format.
        var store = AppHost.Get<CollabStateStore>();
        Assert.Equal(1, JsonNode.Parse(File.ReadAllText(store.FilePath))!["version"]!.GetValue<int>());
        using (var stored = new CollabLedger(store))
        {
            stored.Restore();
            CollabInboxEvent durable;
            lock (stored.Gate) durable = Assert.Single(stored.Inbox);
            Assert.Equal(eventId, durable.EventId);
            Assert.Equal(seq, durable.Seq);
            Assert.Equal(parent.Id, durable.OwnerItemId);
            Assert.Equal("delivered", durable.State);
            Assert.Contains("The change is in.", durable.Payload, StringComparison.Ordinal);
            Assert.NotNull(stored.FindIdempotentEvent(worker.Id, "reply_thread", "worker-run-1"));
        }

        var parentPrompts = parentBridge.DeliveredPrompts.Count;
        var retried = Body(await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Changed retry body.",
                ["status"] = "blocked",
                ["idempotency_key"] = "worker-run-1",
            },
            ct));

        Assert.True(retried["deduplicated"]!.GetValue<bool>());
        Assert.Equal(eventId, retried["event_id"]!.GetValue<string>());
        Assert.Equal(seq, retried["seq"]!.GetValue<long>());
        Assert.Equal("agreed", retried["status"]!.GetValue<string>());
        Assert.Equal("The change is in.", retried["summary"]!.GetValue<string>());
        Assert.Single(coordinator.FindThread(threadId)!.Messages, m => m.FromItemId == worker.Id);
        Assert.Equal(parentPrompts, parentBridge.DeliveredPrompts.Count);

        // The key is scoped to the caller: the parent may reuse the same key for a new report.
        var fromParent = Body(await coordinator.CallToolAsync(
            parent.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Thanks.",
                ["status"] = "agreed",
                ["idempotency_key"] = "worker-run-1",
            },
            ct));
        Assert.False(fromParent["deduplicated"]!.GetValue<bool>());
        Assert.NotEqual(eventId, fromParent["event_id"]!.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task A_legacy_reply_without_a_key_writes_no_inbox_event_and_keeps_its_contract()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-keyed-legacy-").FullName;
        var (parent, worker, parentBridge, workerBridge) = CreatePair(dir);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-keyed-legacy-store-").FullName);
        var store = new CollabStateStore(paths);
        using var coordinator = NewCoordinator(store);
        coordinator.RegisterGuiSession(parentBridge);
        coordinator.RegisterGuiSession(workerBridge);
        var threadId = await OpenThreadAsync(coordinator, parent, worker, ct);

        var reply = Body(await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Plain unkeyed reply.", ["status"] = "agreed" },
            ct));

        Assert.True(reply["recorded"]!.GetValue<bool>());
        Assert.Null(reply["event_id"]);
        Assert.Null(reply["seq"]);
        Assert.Null(reply["deduplicated"]);
        coordinator.Dispose();

        using var restored = new CollabLedger(store);
        restored.Restore();
        lock (restored.Gate) Assert.Empty(restored.Inbox);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_failed_durable_write_reports_an_error_and_releases_key_and_delivery_for_retry()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-keyed-fail-").FullName;
        var (parent, worker, parentBridge, workerBridge) = CreatePair(dir);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-keyed-fail-store-").FullName);
        var store = new CollabStateStore(paths);
        using var coordinator = NewCoordinator(store);
        coordinator.RegisterGuiSession(parentBridge);
        coordinator.RegisterGuiSession(workerBridge);

        var delegated = Body(await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["goal"] = "Inspect failure rollback." },
            ct));
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var deliveryId = delegated["delivery_id"]!.GetValue<string>();
        await Task.Delay(550, ct);
        var snapshotBefore = File.ReadAllText(store.FilePath);
        var messagesBefore = coordinator.FindThread(threadId)!.Messages.Count;

        paths.Arm();
        paths.FailOnSave(1);
        var failed = await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Should not be acknowledged.",
                ["outcome"] = "blocked",
                ["delivery_id"] = deliveryId,
                ["idempotency_key"] = "rollback-key",
            },
            ct);

        Assert.Contains("Could not save", ErrorText(failed), StringComparison.Ordinal);
        Assert.Equal(snapshotBefore, File.ReadAllText(store.FilePath));
        Assert.Equal(messagesBefore, coordinator.FindThread(threadId)!.Messages.Count);
        Assert.Empty(parentBridge.DeliveredPrompts);
        Assert.Equal(CollabTaskStatus.Running, coordinator.GetTasksForItem(parent.Id).Single().Status);

        var recovered = Body(await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Recovered cleanly.",
                ["outcome"] = "agreed",
                ["delivery_id"] = deliveryId,
                ["idempotency_key"] = "rollback-key",
            },
            ct));

        Assert.False(recovered["deduplicated"]!.GetValue<bool>());
        Assert.Equal(deliveryId, recovered["delivery_id"]!.GetValue<string>());
        Assert.Equal("agreed", recovered["outcome"]!.GetValue<string>());
        Assert.Single(parentBridge.DeliveredPrompts);
        Assert.Equal(CollabTaskStatus.Completed, coordinator.GetTasksForItem(parent.Id).Single().Status);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_report_left_in_the_dispatch_window_is_marked_ambiguous_and_never_resent()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-keyed-ambig-").FullName;
        var (parent, worker, parentBridge, _) = CreatePair(dir);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-keyed-ambig-store-").FullName);
        var store = new CollabStateStore(paths);
        Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath)!);

        var payload = """{"message":"In flight when the app stopped.","status":"agreed","round":1,"message_id":"msg_1_ambig","recipient":"__PARENT__","outcome":"agreed","summary":"In flight when the app stopped."}"""
            .Replace("__PARENT__", parent.Id, StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);
        File.WriteAllText(store.FilePath, $$"""
            {
              "version": 2,
              "id_seq": 1,
              "event_seq": 5,
              "tasks": [],
              "threads": [
                {
                  "thread_id": "thr_1_ambig",
                  "title": "In flight",
                  "initiator": "{{parent.Id}}",
                  "participants": ["{{parent.Id}}", "{{worker.Id}}"],
                  "hops": 0,
                  "max_hops": 6,
                  "status": "agreed",
                  "updated": "2026-11-29T10:00:00+00:00",
                  "seq": 4,
                  "messages": []
                }
              ],
              "seen": {},
              "inbox": [
                {
                  "event_id": "evt_5_ambig",
                  "seq": 5,
                  "owner": "{{parent.Id}}",
                  "actor": "{{worker.Id}}",
                  "kind": "report",
                  "thread_id": "thr_1_ambig",
                  "state": "dispatching",
                  "payload": "{{payload}}",
                  "at": "2026-11-29T10:00:00+00:00"
                }
              ],
              "idempotency": [
                { "caller": "{{worker.Id}}", "tool": "reply_thread", "key": "worker-run-1", "event_id": "evt_5_ambig", "seq": 5 }
              ]
            }
            """);

        using var coordinator = NewCoordinator(store);
        coordinator.RegisterGuiSession(parentBridge);
        Assert.Contains("\"ambiguous\"", File.ReadAllText(store.FilePath), StringComparison.Ordinal);

        var retried = Body(await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = "thr_1_ambig",
                ["message"] = "Different text.",
                ["status"] = "blocked",
                ["idempotency_key"] = "worker-run-1",
            },
            ct));

        Assert.True(retried["deduplicated"]!.GetValue<bool>());
        Assert.Equal("evt_5_ambig", retried["event_id"]!.GetValue<string>());
        Assert.Equal("ambiguous", retried["delivery"]!.GetValue<string>());
        Assert.Null(retried["delivered_to"]);
        Assert.Equal("agreed", retried["status"]!.GetValue<string>());
        Assert.Empty(parentBridge.DeliveredPrompts);
        Assert.Single(coordinator.FindThread("thr_1_ambig")!.Messages);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_reserving_report_restores_as_recorded_and_replays_its_projection_without_waking()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-keyed-reserving-").FullName;
        var (parent, worker, parentBridge, workerBridge) = CreatePair(dir);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-keyed-reserving-store-").FullName);
        var store = new CollabStateStore(paths);

        string firstWriteSnapshot;
        string threadId;
        string eventId;
        string deliveryId;
        using (var live = NewCoordinator(store))
        {
            live.RegisterGuiSession(parentBridge);
            live.RegisterGuiSession(workerBridge);
            var delegated = Body(await live.CallToolAsync(
                parent.Id,
                "delegate_task",
                new JsonObject { ["target"] = worker.Id, ["goal"] = "Crash-window test." },
                ct));
            threadId = delegated["thread_id"]!.GetValue<string>();
            deliveryId = delegated["delivery_id"]!.GetValue<string>();
            await Task.Delay(550, ct);

            // Pause on save #2 (dispatching marker) so we can snapshot disk immediately after save #1 (reserving).
            paths.BlockNextSave(2);
            var inFlight = Task.Run(() => live.CallToolAsync(
                worker.Id,
                "reply_thread",
                new JsonObject
                {
                    ["thread_id"] = threadId,
                    ["message"] = "Terminal snapshot.",
                    ["outcome"] = "agreed",
                    ["summary"] = "Terminal snapshot summary.",
                    ["delivery_id"] = deliveryId,
                    ["idempotency_key"] = "crash-key",
                },
                ct));
            try
            {
                Assert.True(await Task.Run(() => paths.BlockEntered.Wait(TimeSpan.FromSeconds(5))));
                firstWriteSnapshot = File.ReadAllText(store.FilePath);
            }
            finally
            {
                paths.BlockRelease.Set();
            }
            var ack = Body(await inFlight);
            eventId = ack["event_id"]!.GetValue<string>();
        }

        // The snapshot captured after save #1 has the event in "reserving" state before thread projection.
        Assert.Equal("reserving", JsonNode.Parse(firstWriteSnapshot)!["inbox"]![0]!["state"]!.GetValue<string>());

        using var crashPaths = new TempPaths(Directory.CreateTempSubdirectory("octopus-keyed-crash-").FullName);
        var crashStore = new CollabStateStore(crashPaths);
        Directory.CreateDirectory(Path.GetDirectoryName(crashStore.FilePath)!);
        File.WriteAllText(crashStore.FilePath, firstWriteSnapshot);

        var freshParentBridge = new FakeBridge(parent.Id, "claude", parent.Title, dir);
        using var recovered = NewCoordinator(crashStore);
        recovered.RegisterGuiSession(freshParentBridge);

        using (var check = new CollabLedger(crashStore))
        {
            check.Restore();
            lock (check.Gate) Assert.Equal("recorded", Assert.Single(check.Inbox).State);
        }

        var replay = Body(await recovered.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Changed after crash.",
                ["outcome"] = "blocked",
                ["idempotency_key"] = "crash-key",
            },
            ct));

        Assert.True(replay["deduplicated"]!.GetValue<bool>());
        Assert.Equal(eventId, replay["event_id"]!.GetValue<string>());
        Assert.Equal("skipped", replay["delivery"]!.GetValue<string>());
        Assert.Equal("agreed", replay["outcome"]!.GetValue<string>());
        Assert.Equal("Terminal snapshot summary.", replay["summary"]!.GetValue<string>());
        Assert.Equal(deliveryId, replay["delivery_id"]!.GetValue<string>());
        Assert.Empty(freshParentBridge.DeliveredPrompts);
        Assert.Equal("Terminal snapshot.", recovered.FindThread(threadId)!.Messages.Last().Text);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_newer_corrupt_or_inaccessible_store_is_never_overwritten_by_a_keyed_report()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-keyed-preserve-").FullName;
        var (parent, worker, parentBridge, workerBridge) = CreatePair(dir);

        var samples = new[]
        {
            """{"version":9,"tasks":[{"task_id":"future","artifacts":[{"uri":"future-data"}]}],"threads":[],"seen":{}}""",
            "{broken-json",
            """{"data":"missing-version"}""",
        };
        foreach (var sample in samples)
        {
            using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-keyed-preserve-store-").FullName);
            var store = new CollabStateStore(paths);
            Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath)!);
            File.WriteAllText(store.FilePath, sample);

            using (var coordinator = NewCoordinator(store))
            {
                coordinator.RegisterGuiSession(parentBridge);
                coordinator.RegisterGuiSession(workerBridge);
                var threadId = await OpenThreadAsync(coordinator, parent, worker, ct);
                var reply = await coordinator.CallToolAsync(
                    worker.Id,
                    "reply_thread",
                    new JsonObject
                    {
                        ["thread_id"] = threadId,
                        ["message"] = "Must not overwrite.",
                        ["outcome"] = "agreed",
                        ["idempotency_key"] = "preserve-key",
                    },
                    ct);
                Assert.True(reply["isError"]?.GetValue<bool>() == true);
                Assert.Single(coordinator.FindThread(threadId)!.Messages);
            }
            Assert.Equal(sample, File.ReadAllText(store.FilePath));
        }

        if (!OperatingSystem.IsWindows())
        {
            const string sentinel = """{"version":42,"keep":"original"}""";
            using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-keyed-unreadable-").FullName);
            var store = new CollabStateStore(paths);
            var collabDir = Path.GetDirectoryName(store.FilePath)!;
            Directory.CreateDirectory(collabDir);
            File.WriteAllText(store.FilePath, sentinel);

            var mode = File.GetUnixFileMode(collabDir);
            CollabCoordinator coordinator;
            try
            {
                File.SetUnixFileMode(collabDir, UnixFileMode.None);
                coordinator = NewCoordinator(store);
            }
            finally
            {
                File.SetUnixFileMode(collabDir, mode);
            }

            using (coordinator)
            {
                coordinator.RegisterGuiSession(parentBridge);
                coordinator.RegisterGuiSession(workerBridge);
                var threadId = await OpenThreadAsync(coordinator, parent, worker, ct);
                var reply = await coordinator.CallToolAsync(
                    worker.Id,
                    "reply_thread",
                    new JsonObject
                    {
                        ["thread_id"] = threadId,
                        ["message"] = "Must not overwrite unreadable dir.",
                        ["outcome"] = "agreed",
                        ["idempotency_key"] = "unreadable-key",
                    },
                    ct);
                Assert.True(reply["isError"]?.GetValue<bool>() == true);
            }
            Assert.Equal(sentinel, File.ReadAllText(store.FilePath));
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task An_overlapping_retry_cannot_acknowledge_a_report_whose_save_is_still_pending()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-keyed-overlap-").FullName;
        var (parent, worker, parentBridge, workerBridge) = CreatePair(dir);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-keyed-overlap-store-").FullName);
        var store = new CollabStateStore(paths);
        using var coordinator = NewCoordinator(store);
        coordinator.RegisterGuiSession(parentBridge);
        coordinator.RegisterGuiSession(workerBridge);
        var threadId = await OpenThreadAsync(coordinator, parent, worker, ct);
        var messagesBefore = coordinator.FindThread(threadId)!.Messages.Count;

        await Task.Delay(550, ct);
        var blocked = Path.Combine(paths.DataDirectory, "blocked");
        Directory.CreateDirectory(blocked);
        File.WriteAllText(Path.Combine(blocked, "collab"), "not a directory");
        paths.DataDirectory = blocked;
        paths.BlockNextSave();

        var first = Task.Run(() => coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Slow save.",
                ["status"] = "agreed",
                ["idempotency_key"] = "worker-run-1",
            },
            ct));
        Assert.True(paths.BlockEntered.Wait(TimeSpan.FromSeconds(5)));

        var overlapping = await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Slow save.",
                ["status"] = "agreed",
                ["idempotency_key"] = "worker-run-1",
            },
            ct);
        Assert.Contains("still being saved", ErrorText(overlapping), StringComparison.Ordinal);

        paths.BlockRelease.Set();
        Assert.True((await first)["isError"]?.GetValue<bool>() == true);
        Assert.Equal(messagesBefore, coordinator.FindThread(threadId)!.Messages.Count);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_reused_key_cannot_project_the_original_report_into_another_thread()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-keyed-two-threads-").FullName;
        var (parent, worker, parentBridge, workerBridge) = CreatePair(dir);
        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        coordinator.Server.Start();
        coordinator.RegisterGuiSession(parentBridge);
        coordinator.RegisterGuiSession(workerBridge);
        var threadA = await OpenThreadAsync(coordinator, parent, worker, ct);
        var threadB = await OpenThreadAsync(coordinator, parent, worker, ct);

        var first = Body(await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadA,
                ["message"] = "Answer for A.",
                ["status"] = "agreed",
                ["idempotency_key"] = "worker-run-1",
            },
            ct));
        Assert.True(first["recorded"]!.GetValue<bool>());

        var reused = await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadB,
                ["message"] = "Should not land in B.",
                ["status"] = "agreed",
                ["idempotency_key"] = "worker-run-1",
            },
            ct);

        Assert.Contains("already used for thread", ErrorText(reused), StringComparison.Ordinal);
        Assert.Single(coordinator.FindThread(threadA)!.Messages, m => m.FromItemId == worker.Id);
        Assert.Single(coordinator.FindThread(threadB)!.Messages);
    }

    [AvaloniaFact, FreshApp]
    public async Task A_wakeup_is_not_sent_when_its_dispatch_marker_cannot_be_saved()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-keyed-marker-").FullName;
        var (parent, worker, parentBridge, workerBridge) = CreatePair(dir);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-keyed-marker-store-").FullName);
        var store = new CollabStateStore(paths);
        using var coordinator = NewCoordinator(store);
        coordinator.RegisterGuiSession(parentBridge);
        coordinator.RegisterGuiSession(workerBridge);
        var threadId = await OpenThreadAsync(coordinator, parent, worker, ct);

        await Task.Delay(550, ct);
        paths.Arm();
        paths.FailOnSave(2); // 1: reserving report, 2: dispatching marker, 3: final state.

        var reply = Body(await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Recorded, wake marker failed.",
                ["status"] = "agreed",
                ["idempotency_key"] = "worker-run-1",
            },
            ct));

        Assert.True(reply["recorded"]!.GetValue<bool>());
        Assert.Equal("skipped", reply["delivery"]!.GetValue<string>());
        Assert.Contains("dispatch marker", reply["note"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(parentBridge.DeliveredPrompts);

        using var stored = new CollabLedger(store);
        stored.Restore();
        CollabInboxEvent durable;
        lock (stored.Gate) durable = Assert.Single(stored.Inbox);
        Assert.Equal("skipped", durable.State);
    }

    [AvaloniaFact, FreshApp]
    public async Task Keyed_structured_report_keeps_canonical_bounded_summary_and_exact_references_across_restart()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-keyed-structured-").FullName;
        var (parent, worker, parentBridge, workerBridge) = CreatePair(dir);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-keyed-structured-store-").FullName);
        var store = new CollabStateStore(paths);

        string taskId;
        string threadId;
        string deliveryId;
        string eventId;
        string canonicalSummary;
        using (var coordinator = NewCoordinator(store))
        {
            coordinator.RegisterGuiSession(parentBridge);
            coordinator.RegisterGuiSession(workerBridge);
            var delegated = Body(await coordinator.CallToolAsync(
                parent.Id,
                "delegate_task",
                new JsonObject { ["target"] = worker.Id, ["goal"] = "Produce structured artifacts." },
                ct));
            taskId = delegated["task_id"]!.GetValue<string>();
            threadId = delegated["thread_id"]!.GetValue<string>();
            deliveryId = delegated["delivery_id"]!.GetValue<string>();

            var longSummary = new string('e', 3500) + " terminal detail";
            var reply = Body(await coordinator.CallToolAsync(
                worker.Id,
                "reply_thread",
                new JsonObject
                {
                    ["thread_id"] = threadId,
                    ["message"] = "Finished work.",
                    ["outcome"] = "agreed",
                    ["summary"] = longSummary,
                    ["artifacts"] = new JsonArray("  r é  ", "  r é  "),
                    ["modified_files"] = new JsonArray("src/∆"),
                    ["delivery_id"] = deliveryId,
                    ["idempotency_key"] = "struct-key",
                },
                ct));

            eventId = reply["event_id"]!.GetValue<string>();
            canonicalSummary = reply["summary"]!.GetValue<string>();
            Assert.True(canonicalSummary.Length < longSummary.Length);
            Assert.EndsWith("(truncated)", canonicalSummary, StringComparison.Ordinal);
            Assert.Equal(deliveryId, reply["delivery_id"]!.GetValue<string>());
            Assert.Equal(new[] { "  r é  ", "  r é  " }, reply["artifacts"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
            Assert.Equal(new[] { "src/∆" }, reply["modified_files"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());

            var liveView = Body(await coordinator.CallToolAsync(
                parent.Id,
                "await_events",
                new JsonObject { ["ids"] = new JsonArray(taskId, threadId), ["timeout_seconds"] = 1 },
                ct));
            Assert.Equal(canonicalSummary, liveView["tasks"]![0]!["structured_result"]!["summary"]!.GetValue<string>());
            Assert.Equal(canonicalSummary, liveView["threads"]![0]!["structured_result"]!["summary"]!.GetValue<string>());
        }

        using var restarted = NewCoordinator(store);
        restarted.RegisterGuiSession(parentBridge);
        restarted.RegisterGuiSession(workerBridge);
        var wakesBefore = parentBridge.DeliveredPrompts.Count;

        var replay = Body(await restarted.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Mutated retry.",
                ["outcome"] = "blocked",
                ["idempotency_key"] = "struct-key",
            },
            ct));

        Assert.True(replay["deduplicated"]!.GetValue<bool>());
        Assert.Equal(eventId, replay["event_id"]!.GetValue<string>());
        Assert.Equal(deliveryId, replay["delivery_id"]!.GetValue<string>());
        Assert.Equal("agreed", replay["outcome"]!.GetValue<string>());
        Assert.Equal(canonicalSummary, replay["summary"]!.GetValue<string>());
        Assert.Equal(new[] { "  r é  ", "  r é  " }, replay["artifacts"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.Equal(wakesBefore, parentBridge.DeliveredPrompts.Count);

        var restoredView = Body(await restarted.CallToolAsync(
            parent.Id,
            "await_events",
            new JsonObject { ["ids"] = new JsonArray(taskId, threadId), ["timeout_seconds"] = 1 },
            ct));
        Assert.Equal(canonicalSummary, restoredView["tasks"]![0]!["structured_result"]!["summary"]!.GetValue<string>());
        Assert.Equal(deliveryId, restoredView["tasks"]![0]!["result_delivery_id"]!.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Legacy_keyed_payload_without_summary_replays_the_original_message()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-keyed-legacy-payload-").FullName;
        var (parent, worker, parentBridge, _) = CreatePair(dir);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-keyed-legacy-payload-store-").FullName);
        var store = new CollabStateStore(paths);
        Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath)!);

        var payload = """{"message":"actual parent native unicode 古","status":"agreed","round":2,"message_id":"msg_2_old","recipient":"__PARENT__"}"""
            .Replace("__PARENT__", parent.Id, StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);
        File.WriteAllText(store.FilePath, $$"""
            {
              "version": 1,
              "id_seq": 5,
              "event_seq": 5,
              "tasks": [],
              "threads": [
                {
                  "thread_id": "t_legacy",
                  "title": "Legacy",
                  "initiator": "{{parent.Id}}",
                  "participants": ["{{parent.Id}}", "{{worker.Id}}"],
                  "hops": 2,
                  "max_hops": 6,
                  "status": "agreed",
                  "updated": "2026-11-29T10:00:00+00:00",
                  "seq": 4,
                  "messages": [
                    { "id": "msg_2_old", "from": "{{worker.Id}}", "from_label": "Worker", "to": "{{parent.Id}}", "round": 2, "text": "actual parent native unicode 古", "status": "agreed" }
                  ]
                }
              ],
              "seen": {},
              "inbox": [
                {
                  "event_id": "evt_5_old",
                  "seq": 5,
                  "owner": "{{parent.Id}}",
                  "actor": "{{worker.Id}}",
                  "tool": "reply_thread",
                  "kind": "report",
                  "thread_id": "t_legacy",
                  "state": "delivered",
                  "payload": "{{payload}}"
                }
              ],
              "idempotency": [
                { "caller": "{{worker.Id}}", "tool": "reply_thread", "key": "old-key", "event_id": "evt_5_old" }
              ]
            }
            """);

        using var coordinator = NewCoordinator(store);
        coordinator.RegisterGuiSession(parentBridge);

        var retry = Body(await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = "t_legacy",
                ["message"] = "replacement",
                ["outcome"] = "blocked",
                ["idempotency_key"] = "old-key",
            },
            ct));

        Assert.True(retry["deduplicated"]!.GetValue<bool>());
        Assert.Equal("evt_5_old", retry["event_id"]!.GetValue<string>());
        Assert.Null(retry["outcome"]);
        Assert.Equal("actual parent native unicode 古", retry["summary"]!.GetValue<string>());
        Assert.Empty(parentBridge.DeliveredPrompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task Keyed_continue_and_needs_input_stay_open_across_retries_and_settle_on_final()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-keyed-followup-").FullName;
        var (parent, worker, parentBridge, workerBridge) = CreatePair(dir);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-keyed-followup-store-").FullName);
        var store = new CollabStateStore(paths);
        using var coordinator = NewCoordinator(store);
        coordinator.RegisterGuiSession(parentBridge);
        coordinator.RegisterGuiSession(workerBridge);

        var delegated = Body(await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["goal"] = "Multi-step task." },
            ct));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var deliveryId = delegated["delivery_id"]!.GetValue<string>();

        var question = Body(await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Which manifest?",
                ["outcome"] = "needs_input",
                ["summary"] = "Need manifest label",
                ["delivery_id"] = deliveryId,
                ["idempotency_key"] = "q-1",
            },
            ct));
        Assert.Equal("needs_input", question["outcome"]!.GetValue<string>());
        Assert.Equal(deliveryId, question["delivery_id"]!.GetValue<string>());
        Assert.Equal("Waiting for caller input", coordinator.GetTasksForItem(parent.Id).Single().LatestActivity);

        // Retrying the same key returns the original question with no duplicate wake.
        var wakesBeforeRetry = parentBridge.DeliveredPrompts.Count;
        var qRetry = Body(await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Mutated retry.",
                ["outcome"] = "blocked",
                ["idempotency_key"] = "q-1",
            },
            ct));
        Assert.True(qRetry["deduplicated"]!.GetValue<bool>());
        Assert.Equal(question["event_id"]!.GetValue<string>(), qRetry["event_id"]!.GetValue<string>());
        Assert.Equal(wakesBeforeRetry, parentBridge.DeliveredPrompts.Count);

        // Worker waits inline; parent answers with a keyed reply -> delivered_via_await and clears stale needs_input (#88).
        var workerWait = coordinator.CallToolAsync(
            worker.Id,
            "await_events",
            new JsonObject { ["ids"] = new JsonArray(taskId, threadId), ["timeout_seconds"] = 5 },
            ct);
        for (var i = 0; i < 80 && coordinator.PendingAwaitCount == 0; i++) await Task.Delay(25, ct);
        Assert.True(coordinator.PendingAwaitCount > 0);

        var answer = Body(await coordinator.CallToolAsync(
            parent.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Use blue.",
                ["outcome"] = "continue",
                ["idempotency_key"] = "ans-1",
            },
            ct));
        Assert.Equal("delivered_via_await", answer["delivery"]!.GetValue<string>());
        var seen = Body(await workerWait);
        Assert.Equal("Use blue.", seen["threads"]![0]!["latest_message"]!.GetValue<string>());

        var answeredTask = coordinator.GetTasksForItem(parent.Id).Single();
        Assert.Equal(CollabTaskStatus.Running, answeredTask.Status);
        Assert.Null(answeredTask.Outcome);
        Assert.Equal(deliveryId, answeredTask.ResultDeliveryId);
        Assert.Contains("answered", answeredTask.LatestActivity, StringComparison.OrdinalIgnoreCase);

        // Worker finishes with omitted delivery_id -> anchors to original turn deliveryId (#88) and settles durably.
        var final = Body(await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Blue manifest applied.",
                ["outcome"] = "agreed",
                ["summary"] = "Applied blue manifest.",
                ["idempotency_key"] = "final-1",
            },
            ct));
        Assert.Equal(deliveryId, final["delivery_id"]!.GetValue<string>());
        var doneTask = coordinator.GetTasksForItem(parent.Id).Single();
        Assert.Equal(CollabTaskStatus.Completed, doneTask.Status);
        Assert.Equal("agreed", doneTask.Outcome);
        Assert.Equal(deliveryId, doneTask.ResultDeliveryId);
    }

    [AvaloniaFact, FreshApp]
    public async Task Keyed_report_rejects_malformed_blank_and_unknown_inputs_without_spending_the_key()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-keyed-validation-").FullName;
        var (parent, worker, parentBridge, workerBridge) = CreatePair(dir);
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-keyed-validation-store-").FullName);
        var store = new CollabStateStore(paths);
        using var coordinator = NewCoordinator(store);
        coordinator.RegisterGuiSession(parentBridge);
        coordinator.RegisterGuiSession(workerBridge);

        var delegated = Body(await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["goal"] = "Validate inputs." },
            ct));
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var deliveryId = delegated["delivery_id"]!.GetValue<string>();

        // Malformed JSON types for each field including idempotency_key.
        foreach (var field in new[] { "delivery_id", "artifacts", "modified_files", "summary", "outcome", "status", "idempotency_key" })
        {
            var raw = new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Malformed " + field,
                ["delivery_id"] = deliveryId,
                ["idempotency_key"] = "val-key",
            };
            raw[field] = field switch
            {
                "artifacts" => new JsonArray("good", 42),
                "modified_files" => new JsonArray("   "),
                "summary" => null,
                _ => JsonValue.Create(42),
            };
            var rejected = await coordinator.CallToolAsync(worker.Id, "reply_thread", raw, ct);
            Assert.True(rejected["isError"]?.GetValue<bool>() == true, $"Expected error for malformed '{field}'");
        }

        // Explicitly blank idempotency_key, explicitly blank delivery_id, and unknown delivery_id.
        var blankKey = await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Blank key.", ["outcome"] = "agreed", ["idempotency_key"] = "   " },
            ct);
        Assert.Contains("idempotency_key", ErrorText(blankKey), StringComparison.Ordinal);

        var blankDelivery = await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Blank delivery.", ["outcome"] = "agreed", ["delivery_id"] = " ", ["idempotency_key"] = "val-key" },
            ct);
        Assert.Contains("delivery_id", ErrorText(blankDelivery), StringComparison.Ordinal);

        var unknownDelivery = await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Unknown delivery.", ["outcome"] = "agreed", ["delivery_id"] = "dlv_missing", ["idempotency_key"] = "val-key" },
            ct);
        Assert.Contains("not an open delivery", ErrorText(unknownDelivery), StringComparison.Ordinal);

        // None of those failures spent "val-key" or settled the open delivery.
        var valid = Body(await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Valid report.",
                ["outcome"] = "agreed",
                ["delivery_id"] = deliveryId,
                ["idempotency_key"] = "val-key",
            },
            ct));
        Assert.False(valid["deduplicated"]!.GetValue<bool>());
        Assert.Equal(deliveryId, valid["delivery_id"]!.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Keyed_report_on_active_delivery_bridge_enforces_admitted_turn_and_still_replays_after_close()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-keyed-admitted-").FullName;
        var (parent, worker, parentBridge, workerBridge) = CreatePair(dir);
        workerBridge.TracksActiveDelivery = true;
        using var paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-keyed-admitted-store-").FullName);
        var store = new CollabStateStore(paths);
        using var coordinator = NewCoordinator(store);
        coordinator.RegisterGuiSession(parentBridge);
        coordinator.RegisterGuiSession(workerBridge);

        var delegated = Body(await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["goal"] = "Admitted turn test." },
            ct));
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var deliveryId = delegated["delivery_id"]!.GetValue<string>();

        // No admitted delivery yet -> keyed report refused before reserving.
        var closedBeforeAdmit = await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Too early.", ["outcome"] = "agreed", ["idempotency_key"] = "admit-1" },
            ct);
        Assert.Contains("already closed", ErrorText(closedBeforeAdmit), StringComparison.Ordinal);

        // Admit the turn -> keyed final succeeds.
        workerBridge.ActiveTurnDeliveryId = deliveryId;
        var first = Body(await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Done.", ["outcome"] = "agreed", ["idempotency_key"] = "admit-1" },
            ct));
        Assert.False(first["deduplicated"]!.GetValue<bool>());
        Assert.Equal(deliveryId, first["delivery_id"]!.GetValue<string>());

        // A new key after the turn closed is refused (#88), while retrying the original key still deduplicates!
        var secondKey = await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Repeat.", ["outcome"] = "agreed", ["idempotency_key"] = "admit-2" },
            ct);
        Assert.Contains("already closed", ErrorText(secondKey), StringComparison.Ordinal);

        workerBridge.ActiveTurnDeliveryId = null;
        var replay = Body(await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Mutated replay.", ["outcome"] = "blocked", ["idempotency_key"] = "admit-1" },
            ct));
        Assert.True(replay["deduplicated"]!.GetValue<bool>());
        Assert.Equal(first["event_id"]!.GetValue<string>(), replay["event_id"]!.GetValue<string>());
        Assert.Equal("agreed", replay["outcome"]!.GetValue<string>());
    }
}
