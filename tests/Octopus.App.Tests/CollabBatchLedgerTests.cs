using System.Text.Json.Nodes;
using Octopus.App.Collab;
using Octopus.App.Collab.Ledger;
using Octopus.Core.Agents;
using Octopus.Platform;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// The durable batch half of the ledger: batch records and their members survive a save/reopen with stable ids, an old
/// v1 document loads with no batches, a v2 document written before batches existed loads with none, and a document from
/// a newer app version is never overwritten. Everything goes through the production <see cref="CollabStateStore"/>.
/// </summary>
public sealed class CollabBatchLedgerTests
{
    private sealed class TempPaths(string root) : IAppPaths, IDisposable
    {
        public string DataDirectory { get; set; } = Path.Combine(root, "data");
        public string CacheDirectory => Path.Combine(root, "cache");

        public void Dispose()
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    private static TempPaths NewPaths() =>
        new(Directory.CreateTempSubdirectory("octopus-0c-batch-ledger-").FullName);

    private const string V1Document = """
        {
          "version": 1,
          "id_seq": 3,
          "event_seq": 2,
          "tasks": [],
          "threads": [],
          "seen": {}
        }
        """;

    private const string V2DocumentWithoutBatches = """
        {
          "version": 2,
          "id_seq": 4,
          "event_seq": 6,
          "tasks": [],
          "threads": [],
          "seen": {},
          "inbox": [],
          "idempotency": []
        }
        """;

    private static void WriteDocument(CollabStateStore store, string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(store.FilePath)!);
        File.WriteAllText(store.FilePath, json);
    }

    private static CollabBatchRecord NewBatch(string id = "batch_1_abcd") => new()
    {
        BatchId = id,
        CallerItemId = "parent-item",
        Title = "Wave one",
        JoinPolicy = CollabBatchJoinPolicy.All,
        WakePolicy = CollabBatchWakePolicy.IdleOnly,
        MilestoneTasks = ["task_2_efgh"],
        MilestoneStage = "review",
        MilestoneCount = 2,
        MilestoneRatio = 0.5,
        OpenKey = "open-test",
    };

    private static CollabBatchMember NewMember(string taskId, string sessionId, string? stage = null) => new()
    {
        TaskId = taskId,
        SessionId = sessionId,
        ThreadId = $"thr_{taskId}",
        Stage = stage,
    };

    private static CollabTaskRecord NewTask(string taskId, string caller, string target) => new()
    {
        TaskId = taskId,
        CallerItemId = caller,
        TargetItemId = target,
        TargetAgentId = "codex",
        Title = taskId,
        Goal = taskId,
        Isolation = CollabIsolationMode.Shared,
        Status = CollabTaskStatus.Running,
    };

    [Fact]
    public void A_v1_document_loads_with_no_batches()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        WriteDocument(store, V1Document);

        using var ledger = new CollabLedger(store);
        ledger.Restore();

        Assert.Empty(ledger.Batches);
        Assert.False(ledger.IsStorePreserved);
        Assert.Equal(CollabBatchState.Open, NewBatch().State);
    }

    [Fact]
    public void A_v2_document_written_before_batches_loads_with_none()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        WriteDocument(store, V2DocumentWithoutBatches);

        using var ledger = new CollabLedger(store);
        ledger.Restore();

        Assert.Empty(ledger.Batches);
        Assert.False(ledger.IsStorePreserved);
    }

    [Fact]
    public void A_supported_v2_batch_document_loads_its_batch_and_member_facts()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        WriteDocument(store, """
            {
              "version": 2,
              "id_seq": 8,
              "event_seq": 20,
              "tasks": [],
              "threads": [],
              "seen": {},
              "inbox": [],
              "idempotency": [],
              "batches": [
                {
                  "batch_id": "batch-v2",
                  "caller": "owner-item",
                  "title": "Imported wave",
                  "join_policy": "milestone",
                  "wake_policy": "none",
                  "state": "sealed",
                  "milestone_count": 1,
                  "milestone_ratio": 0.25,
                  "milestone_tasks": ["task-v2"],
                  "milestone_stage": "review",
                  "exceptional_rules": [
                    { "on": "error", "policy": "wake_immediately" }
                  ],
                  "members": [
                    {
                      "task_id": "task-v2",
                      "session_id": "worker-v2",
                      "thread_id": "thread-v2",
                      "stage": "review",
                      "reported": true,
                      "tentative_reported": false,
                      "report_status": "agreed",
                      "report_text": "Imported report text.",
                      "reported_at": "2026-11-29T12:00:00+00:00"
                    }
                  ],
                  "expected_member_count": 1,
                  "created": "2026-11-29T11:00:00+00:00",
                  "sealed": "2026-11-29T11:05:00+00:00",
                  "triggered": false,
                  "open_key": "open-v2",
                  "seal_key": "seal-v2",
                  "seq": 20
                }
              ]
            }
            """);

        using var ledger = new CollabLedger(store);
        ledger.Restore();

        var batch = Assert.Single(ledger.Batches.Values);
        Assert.Equal("batch-v2", batch.BatchId);
        Assert.Equal("owner-item", batch.CallerItemId);
        Assert.Equal(CollabBatchJoinPolicy.Milestone, batch.JoinPolicy);
        Assert.Equal(CollabBatchWakePolicy.None, batch.WakePolicy);
        Assert.Equal(CollabBatchState.Sealed, batch.State);
        Assert.Equal(1, batch.ExpectedMemberCount);
        Assert.Equal(CollabBatchExceptionPolicy.WakeImmediately, batch.ExceptionalRules[CollabBatchExceptionKind.Error]);
        Assert.Equal("open-v2", batch.OpenKey);
        Assert.Equal("seal-v2", batch.SealKey);
        Assert.Same(batch, ledger.FindBatchByOpenKey("owner-item", "open-v2"));
        Assert.Same(batch, ledger.FindBatchBySealKey("owner-item", "seal-v2"));
        Assert.Null(ledger.FindBatchByOpenKey("stranger", "open-v2"));
        var member = Assert.Single(batch.Members);
        Assert.Equal("task-v2", member.TaskId);
        Assert.Equal("worker-v2", member.SessionId);
        Assert.Equal("thread-v2", member.ThreadId);
        Assert.True(member.Reported);
        Assert.Equal("agreed", member.ReportStatus);
        Assert.Equal("Imported report text.", member.ReportText);
        Assert.Same(batch, ledger.FindBatchForTask("task-v2"));
        Assert.False(ledger.IsStorePreserved);
    }

    [Fact]
    public void A_batch_and_its_members_round_trip_with_stable_ids_and_report_facts()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        var reportedAt = new DateTimeOffset(2026, 11, 29, 12, 30, 0, TimeSpan.Zero);

        string batchId;
        using (var ledger = new CollabLedger(store))
        {
            ledger.Restore();
            var batch = NewBatch();
            batchId = batch.BatchId;
            batch.ExceptionalRules[CollabBatchExceptionKind.Error] = CollabBatchExceptionPolicy.WakeImmediately;
            batch.SealKey = "seal-test";
            var reported = NewMember("task_2_efgh", "worker-a");
            reported.Reported = true;
            reported.ReportStatus = "agreed";
            reported.ReportText = "Persisted report text.";
            reported.ReportedAt = reportedAt;
            var tentative = NewMember("task_3_ijkl", "worker-b", stage: "review");
            tentative.TentativeReported = true;
            tentative.ReportStatus = "completed";
            lock (ledger.Gate)
            {
                ledger.AddBatch(batch);
                Assert.True(ledger.AddBatchMember(batch, reported));
                Assert.True(ledger.AddBatchMember(batch, tentative));
                ledger.SealBatch(batch, expectedMemberCount: 2);
            }
            Assert.True(ledger.Flush());

            Assert.Same(batch, ledger.FindBatch(batchId));
            Assert.Same(batch, ledger.FindBatchForTask("task_3_ijkl"));
        }

        using (var reopened = new CollabLedger(store))
        {
            reopened.Restore();
            var batch = Assert.Single(reopened.Batches.Values);
            Assert.Equal(batchId, batch.BatchId);
            Assert.Equal("parent-item", batch.CallerItemId);
            Assert.Equal(CollabBatchJoinPolicy.All, batch.JoinPolicy);
            Assert.Equal(CollabBatchWakePolicy.IdleOnly, batch.WakePolicy);
            Assert.Equal(CollabBatchState.Sealed, batch.State);
            Assert.Equal(2, batch.ExpectedMemberCount);
            Assert.NotNull(batch.SealedAt);
            Assert.Equal("open-test", batch.OpenKey);
            Assert.Equal("seal-test", batch.SealKey);
            Assert.Same(batch, reopened.FindBatchByOpenKey("parent-item", "open-test"));
            Assert.Same(batch, reopened.FindBatchBySealKey("parent-item", "seal-test"));
            Assert.Null(reopened.FindBatchByOpenKey("stranger", "open-test"));
            Assert.Equal(2, batch.Members.Count);

            var first = Assert.Single(batch.Members, m => m.TaskId == "task_2_efgh");
            Assert.Equal("worker-a", first.SessionId);
            Assert.Equal("thr_task_2_efgh", first.ThreadId);
            Assert.True(first.Reported);
            Assert.False(first.TentativeReported);
            Assert.Equal("agreed", first.ReportStatus);
            Assert.Equal("Persisted report text.", first.ReportText);
            Assert.Equal(reportedAt, first.ReportedAt);

            var second = Assert.Single(batch.Members, m => m.TaskId == "task_3_ijkl");
            Assert.Equal("worker-b", second.SessionId);
            Assert.Equal("review", second.Stage);
            Assert.False(second.Reported);
            Assert.True(second.TentativeReported);
            Assert.Equal("completed", second.ReportStatus);

            Assert.Same(batch, reopened.FindBatchForTask("task_2_efgh"));
            Assert.Equal(2, batch.MilestoneCount);
            Assert.Equal(0.5, batch.MilestoneRatio);
            Assert.Equal("task_2_efgh", Assert.Single(batch.MilestoneTasks));
            Assert.Equal("review", batch.MilestoneStage);
            Assert.Equal(CollabBatchExceptionPolicy.WakeImmediately, batch.ExceptionalRules[CollabBatchExceptionKind.Error]);
        }
    }

    [Fact]
    public void An_ambiguous_wake_state_round_trips_and_an_omitted_state_remains_valid()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        WriteDocument(store, """
            {
              "version": 2,
              "id_seq": 8,
              "event_seq": 21,
              "tasks": [],
              "threads": [],
              "seen": {},
              "inbox": [],
              "idempotency": [],
              "batches": [
                {
                  "batch_id": "batch-ambiguous",
                  "caller": "owner-item",
                  "title": "Uncertain wave",
                  "join_policy": "manual",
                  "wake_policy": "idle_only",
                  "state": "settled",
                  "members": [],
                  "expected_member_count": 1,
                  "triggered": true,
                  "wake_delivery_id": "wake-ambiguous",
                  "wake_delivery_state": "ambiguous",
                  "seq": 20
                },
                {
                  "batch_id": "batch-legacy",
                  "caller": "owner-item",
                  "title": "Legacy wave",
                  "join_policy": "manual",
                  "wake_policy": "idle_only",
                  "state": "settled",
                  "members": [],
                  "expected_member_count": 1,
                  "triggered": true,
                  "wake_delivery_id": "wake-legacy",
                  "seq": 21
                }
              ]
            }
            """);

        using (var ledger = new CollabLedger(store))
        {
            ledger.Restore();
            Assert.False(ledger.IsStorePreserved);
            Assert.Equal(2, ledger.Batches.Count);
            Assert.Equal("ambiguous", ledger.FindBatch("batch-ambiguous")?.WakeDeliveryState);
            Assert.Null(ledger.FindBatch("batch-legacy")?.WakeDeliveryState);
            Assert.True(ledger.Flush());
        }

        var json = JsonNode.Parse(File.ReadAllText(store.FilePath))!.AsObject();
        var rows = json["batches"]!.AsArray();
        var ambiguous = Assert.Single(rows, row => row!["batch_id"]!.GetValue<string>() == "batch-ambiguous");
        var legacy = Assert.Single(rows, row => row!["batch_id"]!.GetValue<string>() == "batch-legacy");
        Assert.Equal("ambiguous", ambiguous!["wake_delivery_state"]!.GetValue<string>());
        Assert.Null(legacy!["wake_delivery_state"]);

        using var reopened = new CollabLedger(store);
        reopened.Restore();
        Assert.False(reopened.IsStorePreserved);
        Assert.Equal("ambiguous", reopened.FindBatch("batch-ambiguous")?.WakeDeliveryState);
        Assert.Null(reopened.FindBatch("batch-legacy")?.WakeDeliveryState);
    }

    [Fact]
    public void Open_batches_accept_unique_members_and_a_task_has_at_most_one_batch()
    {
        using var ledger = new CollabLedger(store: null);
        var first = NewBatch("batch-first");
        var second = NewBatch("batch-second");
        lock (ledger.Gate)
        {
            ledger.AddBatch(first);
            ledger.AddBatch(second);

            Assert.True(ledger.AddBatchMember(first, NewMember("shared-task", "worker-a")));
            Assert.False(ledger.AddBatchMember(first, NewMember("shared-task", "worker-a-copy")));
            Assert.False(ledger.AddBatchMember(second, NewMember("shared-task", "worker-b")));
            Assert.True(ledger.AddBatchMember(second, NewMember("other-task", "worker-c")));

            Assert.Single(first.Members);
            Assert.Single(second.Members);
            Assert.Same(first, ledger.FindBatchForTask("shared-task"));
            Assert.Same(second, ledger.FindBatchForTask("other-task"));
        }
    }

    [Fact]
    public void Removing_the_batch_or_an_open_member_task_prunes_membership_but_keeps_the_surviving_batch()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);

        using var ledger = new CollabLedger(store);
        ledger.Restore();
        var kept = NewBatch("batch_1_keep");
        var removed = NewBatch("batch_2_drop");
        lock (ledger.Gate)
        {
            ledger.AddBatch(kept);
            ledger.AddBatchMember(kept, NewMember("task_1_keep", "worker-a"));
            ledger.AddBatchMember(kept, NewMember("task_2_gone", "worker-b"));
            ledger.AddBatchMember(kept, NewMember("task_3_direct", "worker-c"));
            ledger.AddBatch(removed);
            ledger.AddBatchMember(removed, NewMember("task_4_drop", "worker-d"));
            ledger.Add(NewTask("task_2_gone", kept.CallerItemId, "worker-b"));

            Assert.True(ledger.RemoveBatch("batch_2_drop"));
            Assert.Null(ledger.FindBatchForTask("task_4_drop"));
            Assert.Same(kept, ledger.FindBatchForTask("task_1_keep"));

            Assert.True(ledger.RemoveTask("task_2_gone"));
            Assert.Null(ledger.FindBatchForTask("task_2_gone"));
            Assert.DoesNotContain(kept.Members, m => m.TaskId == "task_2_gone");

            Assert.True(ledger.RemoveBatchMember("task_3_direct"));
            Assert.Null(ledger.FindBatchForTask("task_3_direct"));
            Assert.Single(kept.Members);
            Assert.Equal("task_1_keep", kept.Members[0].TaskId);
        }
    }

    [Fact]
    public void Sealed_membership_survives_task_cleanup_late_admission_removal_reseal_and_restart()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        var batch = NewBatch();
        var reportedAt = new DateTimeOffset(2026, 11, 29, 13, 0, 0, TimeSpan.Zero);
        DateTimeOffset? firstSeal;
        using (var ledger = new CollabLedger(store))
        {
            ledger.AddBatch(batch);
            var memberA = NewMember("task-a", "worker-a");
            memberA.Reported = true;
            memberA.ReportStatus = "agreed";
            memberA.ReportedAt = reportedAt;
            var memberB = NewMember("task-b", "worker-b");
            ledger.Add(NewTask(memberA.TaskId, batch.CallerItemId, memberA.SessionId));
            ledger.AddBatchMember(batch, memberA);
            ledger.AddBatchMember(batch, memberB);
            ledger.SealBatch(batch, 2);
            firstSeal = batch.SealedAt;

            Assert.True(ledger.RemoveTask(memberA.TaskId));
            Assert.False(ledger.AddBatchMember(batch, NewMember("late", "worker-c")));
            Assert.False(ledger.RemoveBatchMember(memberA.TaskId));
            ledger.SealBatch(batch, 99);
            Assert.Equal(firstSeal, batch.SealedAt);
            Assert.Equal(2, batch.ExpectedMemberCount);
            Assert.Equal(2, batch.Members.Count);
            Assert.True(ledger.Flush());
        }

        using var restored = new CollabLedger(store);
        restored.Restore();
        var saved = Assert.Single(restored.Batches.Values);
        Assert.Equal(2, saved.ExpectedMemberCount);
        Assert.Equal(firstSeal, saved.SealedAt);
        Assert.Equal(new[] { "task-a", "task-b" }, saved.Members.Select(m => m.TaskId).ToArray());
        var restoredA = Assert.Single(saved.Members, m => m.TaskId == "task-a");
        Assert.Equal("worker-a", restoredA.SessionId);
        Assert.True(restoredA.Reported);
        Assert.Equal("agreed", restoredA.ReportStatus);
        Assert.Equal(reportedAt, restoredA.ReportedAt);
        Assert.Same(saved, restored.FindBatchForTask("task-a"));
        Assert.False(restored.Tasks.ContainsKey("task-a"));
    }

    [Fact]
    public void Open_and_sealed_batches_survive_retention_of_newer_finished_batches()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        using (var ledger = new CollabLedger(store))
        {
            var open = NewBatch("waiting-open");
            ledger.AddBatch(open);
            ledger.AddBatchMember(open, NewMember("task-open", "worker-open"));

            var sealedBatch = NewBatch("waiting-sealed");
            ledger.AddBatch(sealedBatch);
            ledger.AddBatchMember(sealedBatch, NewMember("task-sealed", "worker-sealed"));
            ledger.SealBatch(sealedBatch, 1);

            for (var i = 0; i < 201; i++)
            {
                var done = NewBatch($"done-{i}");
                ledger.AddBatch(done);
                ledger.SetBatchState(done, CollabBatchState.Settled);
            }
            Assert.True(ledger.Flush());
        }

        using var restored = new CollabLedger(store);
        restored.Restore();
        Assert.Equal(CollabBatchState.Open, restored.FindBatch("waiting-open")?.State);
        Assert.Equal(CollabBatchState.Sealed, restored.FindBatchForTask("task-sealed")?.State);
        Assert.Equal(200, restored.Batches.Values.Count(b => b.State == CollabBatchState.Settled));
        Assert.Equal(202, restored.Batches.Count);
    }

    [Fact]
    public void Finished_batch_retention_keeps_recently_settled_older_batches_and_supports_legacy_records_within_cap()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        var baseTime = new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);

        using (var ledger = new CollabLedger(store))
        {
            var longLived = new CollabBatchRecord
            {
                BatchId = "batch-long-lived",
                CallerItemId = "owner",
                Title = "Long-lived manual",
                JoinPolicy = CollabBatchJoinPolicy.Manual,
                WakePolicy = CollabBatchWakePolicy.IdleOnly,
                CreatedAt = baseTime,
            };
            ledger.AddBatch(longLived);
            ledger.SealBatch(longLived, 1);

            for (var i = 0; i < 200; i++)
            {
                var created = baseTime.AddMinutes(i + 1);
                var newer = new CollabBatchRecord
                {
                    BatchId = $"batch-newer-{i:D3}",
                    CallerItemId = "owner",
                    Title = $"Newer {i}",
                    JoinPolicy = CollabBatchJoinPolicy.All,
                    WakePolicy = CollabBatchWakePolicy.IdleOnly,
                    CreatedAt = created,
                };
                ledger.AddBatch(newer);
                ledger.SealBatch(newer, 1);
                ledger.MarkBatchTriggered(newer, "all_members_settled");
                newer.SettledAt = created;
            }

            longLived.WakeDeliveryId = "bwake-long-lived";
            ledger.MarkBatchTriggered(longLived, "manual_resume");
            Assert.True(ledger.Flush());
        }

        using (var restored = new CollabLedger(store))
        {
            restored.Restore();
            Assert.Equal(200, restored.Batches.Values.Count(b => b.IsFinished));
            var kept = restored.FindBatch("batch-long-lived");
            Assert.NotNull(kept);
            Assert.Equal("bwake-long-lived", kept.WakeDeliveryId);
            Assert.Null(restored.FindBatch("batch-newer-000"));
            Assert.NotNull(restored.FindBatch("batch-newer-199"));
        }

        // Compatibility for older documents where seq is omitted (0): order by settled timestamp, falling back to created.
        using var legacyPaths = NewPaths();
        var legacyStore = new CollabStateStore(legacyPaths);
        var legacyRows = new List<string>
        {
            $$"""{"batch_id":"legacy-old-settled-latest","caller":"owner","title":"Old","join_policy":"manual","wake_policy":"idle_only","state":"settled","created":"{{baseTime:O}}","settled":"{{baseTime.AddHours(10):O}}","triggered":true,"wake_delivery_id":"bwake-legacy"}""",
        };
        for (var i = 0; i < 200; i++)
        {
            var t = baseTime.AddMinutes(i + 1);
            legacyRows.Add(
                $$"""{"batch_id":"legacy-newer-{{i:D3}}","caller":"owner","title":"N{{i}}","join_policy":"all","wake_policy":"idle_only","state":"settled","created":"{{t:O}}","settled":"{{t:O}}","triggered":true}""");
        }
        WriteDocument(legacyStore, $$"""{"version":1,"batches":[{{string.Join(",", legacyRows)}}]}""");

        using (var legacy = new CollabLedger(legacyStore))
        {
            legacy.Restore();
            // Trigger one unrelated dirty write so Flush writes the retained 200 finished batches.
            lock (legacy.Gate)
            {
                legacy.Add(NewTask("task-trigger-flush", "owner", "worker"));
            }
            Assert.True(legacy.Flush());
        }

        using (var legacyRestored = new CollabLedger(legacyStore))
        {
            legacyRestored.Restore();
            Assert.Equal(200, legacyRestored.Batches.Values.Count(b => b.IsFinished));
            Assert.NotNull(legacyRestored.FindBatch("legacy-old-settled-latest"));
            Assert.Equal("bwake-legacy", legacyRestored.FindBatch("legacy-old-settled-latest")!.WakeDeliveryId);
            Assert.Null(legacyRestored.FindBatch("legacy-newer-000"));
        }

        // Legacy records without seq or settled timestamp still fall back deterministically to created timestamp.
        using var createdOnlyPaths = NewPaths();
        var createdOnlyStore = new CollabStateStore(createdOnlyPaths);
        var createdOnlyRows = new List<string>();
        for (var i = 0; i < 201; i++)
        {
            var t = baseTime.AddMinutes(i);
            createdOnlyRows.Add(
                $$"""{"batch_id":"legacy-created-{{i:D3}}","caller":"owner","title":"C{{i}}","join_policy":"all","wake_policy":"idle_only","state":"cancelled","created":"{{t:O}}"}""");
        }
        WriteDocument(createdOnlyStore, $$"""{"version":1,"batches":[{{string.Join(",", createdOnlyRows)}}]}""");

        using (var createdOnly = new CollabLedger(createdOnlyStore))
        {
            createdOnly.Restore();
            lock (createdOnly.Gate)
            {
                createdOnly.Add(NewTask("task-trigger-created-flush", "owner", "worker"));
            }
            Assert.True(createdOnly.Flush());
        }

        using (var createdOnlyRestored = new CollabLedger(createdOnlyStore))
        {
            createdOnlyRestored.Restore();
            Assert.Equal(200, createdOnlyRestored.Batches.Values.Count(b => b.IsFinished));
            Assert.Null(createdOnlyRestored.FindBatch("legacy-created-000"));
            Assert.NotNull(createdOnlyRestored.FindBatch("legacy-created-200"));
        }

        // FlushBatch truthfully reports false when a finished batch is evicted by 200 newer finished batches (cap stays 200).
        using var evictedPaths = NewPaths();
        var evictedStore = new CollabStateStore(evictedPaths);
        using (var evicted = new CollabLedger(evictedStore))
        {
            var displaced = NewBatch("batch-displaced");
            evicted.AddBatch(displaced);
            evicted.MarkBatchTriggered(displaced, "manual_resume");
            for (var i = 0; i < 200; i++)
            {
                var newer = NewBatch($"batch-after-{i:D3}");
                evicted.AddBatch(newer);
                evicted.MarkBatchTriggered(newer, "all_members_settled");
            }
            Assert.False(evicted.FlushBatch("batch-displaced"));
            Assert.True(evicted.FlushBatch("batch-after-199"));
        }
    }

    [Fact]
    public void FlushBatch_cap_miss_preserves_previously_persisted_sealed_batch_and_keyed_event_without_overwriting_disk()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        string eventId;
        string snapshotBeforeMiss;

        using (var ledger = new CollabLedger(store))
        {
            CollabBatchRecord sealedBatch;
            lock (ledger.Gate)
            {
                sealedBatch = NewBatch("batch-sealed-preserve");
                ledger.AddBatch(sealedBatch);
                ledger.AddBatchMember(sealedBatch, NewMember("task-preserve", "worker-a"));
                ledger.SealBatch(sealedBatch, 1);

                var evt = ledger.AppendEvent(
                    ownerItemId: "owner",
                    actorItemId: "worker-a",
                    kind: "report",
                    threadId: "thread-preserve",
                    taskId: "task-preserve",
                    deliveryId: "del-preserve",
                    state: "recorded",
                    payload: """{"message_id":"msg-1"}""",
                    tool: "reply_thread",
                    idempotencyKey: "key-preserve");
                eventId = evt.EventId;
            }
            Assert.True(ledger.Flush());
            snapshotBeforeMiss = File.ReadAllText(store.FilePath);

            lock (ledger.Gate)
            {
                Assert.True(ledger.TrySetEventState(eventId, "dispatching"));
                sealedBatch.WakeDeliveryId = "bwake-displaced";
                ledger.MarkBatchTriggered(sealedBatch, "all_members_settled");

                for (var i = 0; i < 200; i++)
                {
                    var newer = NewBatch($"batch-cap-newer-{i:D3}");
                    ledger.AddBatch(newer);
                    ledger.MarkBatchTriggered(newer, "all_members_settled");
                }
            }

            Assert.False(ledger.FlushBatch("batch-sealed-preserve"));
            Assert.Equal(snapshotBeforeMiss, File.ReadAllText(store.FilePath));

            using (var reloadedAfterMiss = new CollabLedger(store))
            {
                reloadedAfterMiss.Restore();
                var restoredBatch = reloadedAfterMiss.FindBatch("batch-sealed-preserve");
                Assert.NotNull(restoredBatch);
                Assert.Equal(CollabBatchState.Sealed, restoredBatch.State);
                Assert.False(restoredBatch.Triggered);
                Assert.Null(restoredBatch.WakeDeliveryId);
                var restoredEvent = reloadedAfterMiss.FindEvent(eventId);
                Assert.NotNull(restoredEvent);
                Assert.Equal("recorded", restoredEvent.State);
            }

            // A subsequent FlushBatch for an included newer batch still saves cleanly within the 200-finished cap.
            Assert.True(ledger.FlushBatch("batch-cap-newer-199"));
        }

        using var finalReload = new CollabLedger(store);
        finalReload.Restore();
        Assert.Equal(200, finalReload.Batches.Values.Count(b => b.IsFinished));
        Assert.NotNull(finalReload.FindBatch("batch-cap-newer-199"));
    }

    [Fact]
    public void TryCommitBatchTransition_rolls_back_atomically_under_persist_gate_on_cap_miss_and_store_failure()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        using var ledger = new CollabLedger(store);

        CollabBatchRecord sealedBatch;
        string eventId;
        lock (ledger.Gate)
        {
            sealedBatch = NewBatch("batch-atomic-transition");
            ledger.AddBatch(sealedBatch);
            ledger.AddBatchMember(sealedBatch, NewMember("task-atomic", "worker-a"));
            ledger.SealBatch(sealedBatch, 1);
            eventId = ledger.AppendEvent(
                ownerItemId: "owner",
                actorItemId: "worker-a",
                kind: "report",
                threadId: "thread-atomic",
                taskId: "task-atomic",
                deliveryId: "del-atomic",
                state: "recorded",
                payload: """{"message_id":"msg-atomic"}""",
                tool: "reply_thread",
                idempotencyKey: "key-atomic").EventId;
        }
        Assert.True(ledger.Flush());
        var baselineBytes = File.ReadAllText(store.FilePath);

        // 1. Cap-miss rejection leaves disk untouched and rolls back batch + event before releasing persist gate.
        lock (ledger.Gate)
        {
            var highBase = ledger.LatestEventSeq + 1000;
            for (var i = 0; i < 200; i++)
            {
                var newer = NewBatch($"batch-atomic-newer-{i:D3}");
                newer.State = CollabBatchState.Settled;
                newer.Triggered = true;
                newer.SettledAt = DateTimeOffset.UtcNow;
                newer.UpdatedSeq = highBase + i;
                ledger.Batches[newer.BatchId] = newer;
            }
        }
        var committed = false;
        var capOk = ledger.TryCommitBatchTransition(
            sealedBatch.BatchId,
            stageLocked: () =>
            {
                Assert.True(ledger.TrySetEventState(eventId, "dispatching"));
                sealedBatch.WakeDeliveryId = "bwake-cap";
                ledger.MarkBatchTriggered(sealedBatch, "manual_resume");
                return true;
            },
            rollbackLocked: () =>
            {
                Assert.True(ledger.TrySetEventState(eventId, "recorded"));
                sealedBatch.Triggered = false;
                sealedBatch.TriggeredReason = null;
                sealedBatch.State = CollabBatchState.Sealed;
                sealedBatch.SettledAt = null;
                sealedBatch.WakeDeliveryId = null;
                ledger.Touch(sealedBatch);
            },
            onCommittedLocked: () => committed = true,
            out var staged);
        Assert.True(staged);
        Assert.False(capOk);
        Assert.False(committed);
        Assert.Equal(baselineBytes, File.ReadAllText(store.FilePath));

        // 2. Store write failure also rolls back before releasing persist gate so a subsequent Flush never leaks staged state.
        var realData = paths.DataDirectory;
        var blocked = Path.Combine(realData, "blocked");
        Directory.CreateDirectory(blocked);
        File.WriteAllText(Path.Combine(blocked, "collab"), "not a directory");
        paths.DataDirectory = blocked;

        lock (ledger.Gate)
        {
            // Advance past the 200 seeded finished batches so the candidate snapshot includes sealedBatch, isolating store failure.
            typeof(CollabLedger)
                .GetField("_eventSeq", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .SetValue(ledger, ledger.LatestEventSeq + 2000);
        }

        var saveOk = ledger.TryCommitBatchTransition(
            sealedBatch.BatchId,
            stageLocked: () =>
            {
                Assert.True(ledger.TrySetEventState(eventId, "dispatching"));
                sealedBatch.WakeDeliveryId = "bwake-outage";
                ledger.MarkBatchTriggered(sealedBatch, "manual_resume");
                return true;
            },
            rollbackLocked: () =>
            {
                Assert.True(ledger.TrySetEventState(eventId, "recorded"));
                sealedBatch.Triggered = false;
                sealedBatch.TriggeredReason = null;
                sealedBatch.State = CollabBatchState.Sealed;
                sealedBatch.SettledAt = null;
                sealedBatch.WakeDeliveryId = null;
                ledger.Touch(sealedBatch);
            },
            onCommittedLocked: () => committed = true,
            out var outageStaged);
        Assert.True(outageStaged);
        Assert.False(saveOk);
        Assert.False(committed);

        paths.DataDirectory = realData;
        Assert.True(ledger.Flush());
        using (var afterOutage = new CollabLedger(store))
        {
            afterOutage.Restore();
            var restoredBatch = afterOutage.FindBatch(sealedBatch.BatchId);
            Assert.NotNull(restoredBatch);
            Assert.Equal(CollabBatchState.Sealed, restoredBatch.State);
            Assert.False(restoredBatch.Triggered);
            Assert.Null(restoredBatch.WakeDeliveryId);
            Assert.Equal("recorded", afterOutage.FindEvent(eventId)?.State);
        }

        // 3. Retry succeeds cleanly once storage is healthy and persists within the 200-finished cap.
        var retryOk = ledger.TryCommitBatchTransition(
            sealedBatch.BatchId,
            stageLocked: () =>
            {
                Assert.True(ledger.TrySetEventState(eventId, "dispatching"));
                sealedBatch.WakeDeliveryId = "bwake-retry-ok";
                ledger.MarkBatchTriggered(sealedBatch, "manual_resume");
                return true;
            },
            rollbackLocked: () => throw new InvalidOperationException("Should not roll back on healthy save."),
            onCommittedLocked: () => committed = true,
            out var retryStaged);
        Assert.True(retryStaged);
        Assert.True(retryOk);
        Assert.True(committed);

        using var afterRetry = new CollabLedger(store);
        afterRetry.Restore();
        Assert.Equal(200, afterRetry.Batches.Values.Count(b => b.IsFinished));
        var finalBatch = afterRetry.FindBatch(sealedBatch.BatchId);
        Assert.NotNull(finalBatch);
        Assert.True(finalBatch.Triggered);
        Assert.Equal("bwake-retry-ok", finalBatch.WakeDeliveryId);
    }

    [Fact]
    public void Existing_c1_records_and_batch_one_shot_state_survive_restart_together()
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        WriteDocument(store, """
            {
              "version": 2,
              "id_seq": 15,
              "event_seq": 19,
              "tasks": [
                {
                  "task_id": "task-a", "caller": "parent", "target": "worker", "agent": "codex",
                  "title": "A", "goal": "fixed", "status": "Completed", "seq": 16
                }
              ],
              "threads": [
                {
                  "thread_id": "thread-a", "initiator": "parent", "participants": ["parent", "worker"],
                  "status": "agreed", "seq": 17,
                  "messages": [
                    {
                      "id": "msg-a", "from": "worker", "from_label": "Worker", "round": 1,
                      "text": "done", "user": false
                    }
                  ]
                }
              ],
              "seen": { "parent": { "task-a": 16, "thread-a": 17 } },
              "inbox": [
                {
                  "event_id": "event-a", "seq": 19, "owner": "parent", "actor": "worker", "tool": "reply_thread",
                  "kind": "report", "state": "delivered", "thread_id": "thread-a", "task_id": "task-a",
                  "delivery_id": "del-a", "payload": "old payload"
                }
              ],
              "idempotency": [
                { "caller": "worker", "tool": "reply_thread", "key": "key", "event_id": "event-a", "seq": 19 }
              ]
            }
            """);

        using (var writer = new CollabLedger(store))
        {
            writer.Restore();
            lock (writer.Gate)
            {
                var batch = NewBatch("batch-a");
                var member = NewMember("task-a", "worker", stage: "review");
                member.Reported = true;
                member.ReportStatus = "agreed";
                member.ReportText = "Latched report text.";
                writer.AddBatch(batch);
                Assert.True(writer.AddBatchMember(batch, member));
                writer.SealBatch(batch, 1);
                batch.WakeDeliveryId = "wake-a";
                batch.NotifiedExceptions.Add("task-a:error");
                writer.SetBatchState(batch, CollabBatchState.Settled);
                writer.MarkBatchTriggered(batch, "all");
            }
            Assert.True(writer.Flush());
        }

        var json = JsonNode.Parse(File.ReadAllText(store.FilePath))!;
        var row = json["batches"]![0]!;
        Assert.True(row["triggered"]!.GetValue<bool>());
        Assert.Equal("task-a", row["members"]![0]!["task_id"]!.ToString());
        Assert.Equal("wake-a", row["wake_delivery_id"]!.ToString());

        using var restored = new CollabLedger(store);
        restored.Restore();
        var batch2 = Assert.Single(restored.Batches.Values);
        Assert.Same(batch2, restored.FindBatchForTask("task-a"));
        Assert.True(batch2.Triggered);
        Assert.Equal(CollabBatchState.Settled, batch2.State);
        Assert.Equal(1, batch2.ExpectedMemberCount);
        Assert.Equal("wake-a", batch2.WakeDeliveryId);
        Assert.Equal("all", batch2.TriggeredReason);
        Assert.NotNull(batch2.SettledAt);
        Assert.Equal("task-a:error", Assert.Single(batch2.NotifiedExceptions));
        var restoredMember = Assert.Single(batch2.Members);
        Assert.True(restoredMember.Reported);
        Assert.Equal("agreed", restoredMember.ReportStatus);
        Assert.Equal("Latched report text.", restoredMember.ReportText);
        Assert.Equal("review", restoredMember.Stage);

        Assert.Equal("fixed", restored.Tasks["task-a"].Goal);
        Assert.Equal("done", Assert.Single(restored.Threads["thread-a"].Messages).Text);
        Assert.Equal(16L, restored.Seen["parent"]["task-a"]);
        Assert.Equal(17L, restored.Seen["parent"]["thread-a"]);
        var evt = Assert.Single(restored.Inbox);
        Assert.Equal("event-a", evt.EventId);
        Assert.Equal("old payload", evt.Payload);
        Assert.Equal("del-a", evt.DeliveryId);
        Assert.Equal(19L, evt.Seq);
        Assert.Same(evt, restored.FindIdempotentEvent("worker", "reply_thread", "key"));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    public void A_document_from_a_newer_app_version_is_not_overwritten_by_a_batch(string batches)
    {
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        var future = $$"""{ "version": 99, "batches": {{batches}} }""";
        WriteDocument(store, future);
        var before = File.ReadAllText(store.FilePath);

        using var ledger = new CollabLedger(store);
        ledger.Restore();
        Assert.True(ledger.IsStorePreserved);
        lock (ledger.Gate)
        {
            ledger.AddBatch(NewBatch());
        }
        Assert.False(ledger.Flush());
        Assert.Equal(before, File.ReadAllText(store.FilePath));
        ledger.Dispose();
        Assert.Equal(before, File.ReadAllText(store.FilePath));
    }

    [Fact]
    public void Malformed_or_unknown_batch_shapes_are_preserved_without_partial_import()
    {
        var cases = new[]
        {
            SupportedDocumentWithBatches("""null"""),
            SupportedDocumentWithBatches("""{}"""),
            SupportedDocumentWithBatches("""[{"batch_id":"good","caller":"owner"},{"batch_id":"bad","caller":"owner","future_field":true}]"""),
            SupportedDocumentWithBatches("""[{"batch_id":"bad","caller":"owner","members":[{"task_id":"task","session_id":"worker","future_field":1}]}]"""),
            SupportedDocumentWithBatches("""[{"batch_id":"bad","caller":"owner","exceptional_rules":[{"on":"error","policy":"record_only","future_field":1}]}]"""),
            SupportedDocumentWithBatches("""[{"batch_id":"bad","caller":"owner","members":null}]"""),
            SupportedDocumentWithBatches("""[{"batch_id":"bad","caller":"owner","exceptional_rules":null}]"""),
            SupportedDocumentWithBatches("""[{"batch_id":null,"caller":"owner"}]"""),
            SupportedDocumentWithBatches("""[{"batch_id":"a","caller":"owner","members":[{"task_id":"shared","session_id":"worker-a"}]},{"batch_id":"b","caller":"owner","members":[{"task_id":"shared","session_id":"worker-b"}]}]"""),
            SupportedDocumentWithBatches("""[{"batch_id":"bad","caller":"owner","join_policy":"future"}]"""),
            SupportedDocumentWithBatches("""[{"batch_id":"bad","caller":"owner","wake_delivery_state":"future"}]"""),
            SupportedDocumentWithBatches("""[{"batch_id":"bad","caller":"owner","exceptional_rules":[{"on":"error","policy":"record_only"},{"on":"error","policy":"wake_immediately"}]}]"""),
            SupportedDocumentWithBatches("""[{"batch_id":"bad","caller":"owner","members":[{"task_id":"task","session_id":null}]}]"""),
        };

        foreach (var json in cases)
        {
            using var paths = NewPaths();
            var store = new CollabStateStore(paths);
            WriteDocument(store, json);
            using var ledger = new CollabLedger(store);
            Assert.Null(Record.Exception(ledger.Restore));
            Assert.Empty(ledger.Tasks);
            Assert.Empty(ledger.Batches);
            Assert.True(ledger.IsStorePreserved);
            Assert.False(ledger.Flush());
            ledger.Dispose();
            Assert.Equal(json, File.ReadAllText(store.FilePath));
        }
    }

    [Fact]
    public void Milestone_count_counts_retained_explicit_report_after_task_removal_live_and_restored()
    {
        // 1) Live sealed batch: task retention removes memberA's task while memberA.Reported stays true.
        using (var liveLedger = new CollabLedger(store: null))
        {
            var liveBatch = new CollabBatchRecord
            {
                BatchId = "batch_count_live",
                CallerItemId = "parent-item",
                Title = "Count retention live",
                JoinPolicy = CollabBatchJoinPolicy.Milestone,
                WakePolicy = CollabBatchWakePolicy.IdleOnly,
                MilestoneCount = 2,
            };
            liveLedger.AddBatch(liveBatch);
            var memberA = NewMember("task-live-a", "worker-a");
            memberA.Reported = true;
            memberA.ReportStatus = "agreed";
            memberA.ReportText = "Retained explicit report.";
            var memberB = NewMember("task-live-b", "worker-b");
            var taskA = NewTask(memberA.TaskId, liveBatch.CallerItemId, memberA.SessionId);
            taskA.Status = CollabTaskStatus.Completed;
            var taskB = NewTask(memberB.TaskId, liveBatch.CallerItemId, memberB.SessionId);
            liveLedger.Add(taskA);
            liveLedger.Add(taskB);
            Assert.True(liveLedger.AddBatchMember(liveBatch, memberA));
            Assert.True(liveLedger.AddBatchMember(liveBatch, memberB));
            liveLedger.SealBatch(liveBatch, 2);

            Assert.True(liveLedger.RemoveTask(memberA.TaskId));
            Assert.True(liveLedger.MilestoneCriterionReachable(liveBatch));

            var liveBefore = liveLedger.EvaluateBatch(liveBatch);
            Assert.False(liveBefore.ShouldTrigger);
            Assert.Equal(2, liveBefore.Expected);
            Assert.Equal(1, liveBefore.Reported);
            Assert.Equal(1, liveBefore.Reached);
            Assert.Equal(1, liveBefore.Settled);
            Assert.Equal(0, liveBefore.Failed);
            Assert.Equal(1, liveBefore.Running);

            // Recording both explicit report and terminal completion on memberB must count once (no double count).
            memberB.Reported = true;
            memberB.ReportStatus = "agreed";
            liveLedger.SetTaskStatus(taskB, CollabTaskStatus.Completed, "Agreed & completed");

            var liveAfter = liveLedger.EvaluateBatch(liveBatch);
            Assert.True(liveAfter.ShouldTrigger);
            Assert.Equal("milestone_count", liveAfter.Reason);
            Assert.Equal(2, liveAfter.Expected);
            Assert.Equal(2, liveAfter.Reported);
            Assert.Equal(2, liveAfter.Reached);
            Assert.Equal(2, liveAfter.Settled);
            Assert.Equal(0, liveAfter.Failed);
        }

        // 2) Restored open batch: older reported member survives on disk after task retention dropped its task;
        //    a fresh post-restart member joins, seal is reachable, and the second explicit report settles the batch.
        using var paths = NewPaths();
        var store = new CollabStateStore(paths);
        var reportedAt = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        using (var ledger = new CollabLedger(store))
        {
            var batch = new CollabBatchRecord
            {
                BatchId = "batch_count_restored",
                CallerItemId = "parent-item",
                Title = "Count retention restored",
                JoinPolicy = CollabBatchJoinPolicy.Milestone,
                WakePolicy = CollabBatchWakePolicy.IdleOnly,
                MilestoneCount = 2,
            };
            ledger.AddBatch(batch);
            var memberA = NewMember("task-a", "worker-a");
            memberA.Reported = true;
            memberA.ReportStatus = "agreed";
            memberA.ReportText = "Retained explicit report.";
            memberA.ReportedAt = reportedAt;
            Assert.True(ledger.AddBatchMember(batch, memberA));
            Assert.True(ledger.Flush());
        }

        using var restored = new CollabLedger(store);
        restored.Restore();
        Assert.False(restored.Tasks.ContainsKey("task-a"));
        var saved = Assert.Single(restored.Batches.Values);
        var savedA = Assert.Single(saved.Members);
        Assert.True(savedA.Reported);

        var memberB2 = NewMember("task-b", "worker-b");
        var taskB2 = NewTask(memberB2.TaskId, saved.CallerItemId, memberB2.SessionId);
        restored.Add(taskB2);
        Assert.True(restored.AddBatchMember(saved, memberB2));
        Assert.True(restored.MilestoneCriterionReachable(saved));
        restored.SealBatch(saved, 2);

        var restoredBefore = restored.EvaluateBatch(saved);
        Assert.False(restoredBefore.ShouldTrigger);
        Assert.Equal(2, restoredBefore.Expected);
        Assert.Equal(1, restoredBefore.Reported);
        Assert.Equal(1, restoredBefore.Reached);
        Assert.Equal(1, restoredBefore.Settled);
        Assert.Equal(0, restoredBefore.Failed);
        Assert.Equal(1, restoredBefore.Running);

        memberB2.Reported = true;
        memberB2.ReportStatus = "agreed";
        restored.SetTaskStatus(taskB2, CollabTaskStatus.Completed, "Agreed & completed");

        var settled = restored.EvaluateBatch(saved);
        Assert.True(settled.ShouldTrigger);
        Assert.Equal("milestone_count", settled.Reason);
        Assert.Equal(2, settled.Expected);
        Assert.Equal(2, settled.Reported);
        Assert.Equal(2, settled.Reached);
        Assert.Equal(2, settled.Settled);
        Assert.Equal(0, settled.Failed);
    }

    [Fact]
    public void Milestone_ratio_counts_retained_explicit_reports_without_false_counts_and_keeps_exact_boundary()
    {
        // 1) Ratio 1.0 of 2: retained explicit report with pruned task + retained Completed member settles on restore.
        using (var paths = NewPaths())
        {
            var store = new CollabStateStore(paths);
            var ratioOne = new CollabBatchRecord
            {
                BatchId = "batch_ratio_one",
                CallerItemId = "parent-item",
                Title = "Ratio one retention",
                JoinPolicy = CollabBatchJoinPolicy.Milestone,
                WakePolicy = CollabBatchWakePolicy.IdleOnly,
                MilestoneRatio = 1.0,
            };

            using (var ledger = new CollabLedger(store))
            {
                ledger.AddBatch(ratioOne);
                var memberA = NewMember("task-r1-a", "worker-a");
                memberA.Reported = true;
                memberA.ReportStatus = "agreed";
                var memberB = NewMember("task-r1-b", "worker-b");
                var taskA = NewTask(memberA.TaskId, ratioOne.CallerItemId, memberA.SessionId);
                taskA.Status = CollabTaskStatus.Completed;
                var taskB = NewTask(memberB.TaskId, ratioOne.CallerItemId, memberB.SessionId);
                ledger.Add(taskA);
                ledger.Add(taskB);
                Assert.True(ledger.AddBatchMember(ratioOne, memberA));
                Assert.True(ledger.AddBatchMember(ratioOne, memberB));
                ledger.SealBatch(ratioOne, 2);
                Assert.True(ledger.RemoveTask(memberA.TaskId));

                var liveBefore = ledger.EvaluateBatch(ratioOne);
                Assert.False(liveBefore.ShouldTrigger);
                Assert.Equal(1, liveBefore.Reached);
                Assert.Equal(2, liveBefore.Expected);

                memberB.Reported = true;
                memberB.ReportStatus = "agreed";
                ledger.SetTaskStatus(taskB, CollabTaskStatus.Completed, "Done");
                var liveAfter = ledger.EvaluateBatch(ratioOne);
                Assert.True(liveAfter.ShouldTrigger);
                Assert.Equal("milestone_ratio", liveAfter.Reason);
                Assert.Equal(2, liveAfter.Reached);
                Assert.True(ledger.Flush());
            }

            using var restored = new CollabLedger(store);
            restored.Restore();
            Assert.False(restored.Tasks.ContainsKey("task-r1-a"));
            var saved = Assert.Single(restored.Batches.Values);
            Assert.True(restored.MilestoneCriterionReachable(saved));

            var restoredEval = restored.EvaluateBatch(saved);
            Assert.True(restoredEval.ShouldTrigger);
            Assert.Equal("milestone_ratio", restoredEval.Reason);
            Assert.Equal(2, restoredEval.Expected);
            Assert.Equal(2, restoredEval.Reported);
            Assert.Equal(2, restoredEval.Reached);
            Assert.Equal(2, restoredEval.Settled);
            Assert.Equal(0, restoredEval.Failed);
        }

        // 2) Unreported tentative pruned task never falsely counts, compatible retained Completed fallback still counts,
        //    and ordinary all/any policies preserve their exact semantics.
        using (var paths = NewPaths())
        {
            var store = new CollabStateStore(paths);
            using (var ledger = new CollabLedger(store))
            {
                var milestone = new CollabBatchRecord
                {
                    BatchId = "batch_no_false_count",
                    CallerItemId = "parent-item",
                    Title = "No false count",
                    JoinPolicy = CollabBatchJoinPolicy.Milestone,
                    WakePolicy = CollabBatchWakePolicy.IdleOnly,
                    MilestoneCount = 2,
                };
                ledger.AddBatch(milestone);
                var tentativePruned = NewMember("task-m-pruned", "worker-1");
                tentativePruned.TentativeReported = true;
                var completedFallback = NewMember("task-m-completed", "worker-2");
                var completedTask = NewTask(completedFallback.TaskId, milestone.CallerItemId, completedFallback.SessionId);
                completedTask.Status = CollabTaskStatus.Completed;
                ledger.Add(completedTask);
                Assert.True(ledger.AddBatchMember(milestone, tentativePruned));
                Assert.True(ledger.AddBatchMember(milestone, completedFallback));

                var ordinaryAll = new CollabBatchRecord
                {
                    BatchId = "batch_all_retention",
                    CallerItemId = "parent-item",
                    Title = "All retention",
                    JoinPolicy = CollabBatchJoinPolicy.All,
                    WakePolicy = CollabBatchWakePolicy.IdleOnly,
                };
                ledger.AddBatch(ordinaryAll);
                var allA = NewMember("task-all-a", "worker-a");
                allA.Reported = true;
                Assert.True(ledger.AddBatchMember(ordinaryAll, allA));

                var ordinaryAny = new CollabBatchRecord
                {
                    BatchId = "batch_any_tentative_pruned",
                    CallerItemId = "parent-item",
                    Title = "Any tentative pruned",
                    JoinPolicy = CollabBatchJoinPolicy.Any,
                    WakePolicy = CollabBatchWakePolicy.IdleOnly,
                };
                ledger.AddBatch(ordinaryAny);
                var anyPruned = NewMember("task-any-pruned", "worker-x");
                anyPruned.TentativeReported = true;
                ledger.Add(NewTask(anyPruned.TaskId, ordinaryAny.CallerItemId, anyPruned.SessionId));
                Assert.True(ledger.AddBatchMember(ordinaryAny, anyPruned));
                ledger.SealBatch(ordinaryAny, 1);
                Assert.True(ledger.RemoveTask(anyPruned.TaskId));

                Assert.True(ledger.Flush());
            }

            using var restored = new CollabLedger(store);
            restored.Restore();

            var mSaved = restored.FindBatch("batch_no_false_count")!;
            var stillRunning = NewMember("task-m-running", "worker-3");
            var runningTask = NewTask(stillRunning.TaskId, mSaved.CallerItemId, stillRunning.SessionId);
            restored.Add(runningTask);
            Assert.True(restored.AddBatchMember(mSaved, stillRunning));
            Assert.True(restored.MilestoneCriterionReachable(mSaved));
            restored.SealBatch(mSaved, 3);

            var mEval = restored.EvaluateBatch(mSaved);
            Assert.False(mEval.ShouldTrigger);
            Assert.Equal(3, mEval.Expected);
            Assert.Equal(0, mEval.Reported);
            Assert.Equal(1, mEval.Tentative);
            Assert.Equal(1, mEval.Settled);
            Assert.Equal(1, mEval.Failed);
            Assert.Equal(1, mEval.Running);
            Assert.Equal(1, mEval.Reached);

            var allSaved = restored.FindBatch("batch_all_retention")!;
            var allB = NewMember("task-all-b", "worker-b");
            var allBTask = NewTask(allB.TaskId, allSaved.CallerItemId, allB.SessionId);
            restored.Add(allBTask);
            Assert.True(restored.AddBatchMember(allSaved, allB));
            restored.SealBatch(allSaved, 2);

            var allEval = restored.EvaluateBatch(allSaved);
            Assert.False(allEval.ShouldTrigger);
            Assert.Equal(2, allEval.Expected);
            Assert.Equal(1, allEval.Reported);
            Assert.Equal(1, allEval.Settled);
            Assert.Equal(0, allEval.Failed);
            Assert.Equal(1, allEval.Running);
            Assert.Equal(1, allEval.Reached);
            restored.SetTaskStatus(allBTask, CollabTaskStatus.Completed, "Done");
            var allDone = restored.EvaluateBatch(allSaved);
            Assert.True(allDone.ShouldTrigger);
            Assert.Equal("all_members_settled", allDone.Reason);

            var anySaved = restored.FindBatch("batch_any_tentative_pruned")!;
            var anyEval = restored.EvaluateBatch(anySaved);
            Assert.False(anyEval.ShouldTrigger);
            Assert.Equal(0, anyEval.Reported);
            Assert.Equal(1, anyEval.Tentative);
            Assert.Equal(0, anyEval.Reached);
        }

        // 3) Exact ratio boundary 0.28 of 25 (= 7) with 6 retained explicit reports whose tasks were pruned.
        using (var paths = NewPaths())
        {
            var store = new CollabStateStore(paths);
            using (var ledger = new CollabLedger(store))
            {
                var boundary = new CollabBatchRecord
                {
                    BatchId = "batch_ratio_boundary_25",
                    CallerItemId = "parent-item",
                    Title = "Exact 7 of 25 retention",
                    JoinPolicy = CollabBatchJoinPolicy.Milestone,
                    WakePolicy = CollabBatchWakePolicy.IdleOnly,
                    MilestoneRatio = 0.28,
                };
                ledger.AddBatch(boundary);
                for (var i = 1; i <= 6; i++)
                {
                    var member = NewMember($"task-b-{i}", $"worker-{i}");
                    member.Reported = true;
                    member.ReportStatus = "agreed";
                    Assert.True(ledger.AddBatchMember(boundary, member));
                }
                Assert.True(ledger.Flush());
            }

            using var restored = new CollabLedger(store);
            restored.Restore();
            var saved = Assert.Single(restored.Batches.Values);
            for (var i = 7; i <= 25; i++)
            {
                var member = NewMember($"task-b-{i}", $"worker-{i}");
                restored.Add(NewTask(member.TaskId, saved.CallerItemId, member.SessionId));
                Assert.True(restored.AddBatchMember(saved, member));
            }
            Assert.True(restored.MilestoneCriterionReachable(saved));
            restored.SealBatch(saved, 25);

            var sixReached = restored.EvaluateBatch(saved);
            Assert.False(sixReached.ShouldTrigger);
            Assert.Equal(25, sixReached.Expected);
            Assert.Equal(6, sixReached.Reported);
            Assert.Equal(6, sixReached.Reached);

            var seventh = Assert.Single(saved.Members, m => m.TaskId == "task-b-7");
            seventh.Reported = true;
            seventh.ReportStatus = "agreed";

            var sevenReached = restored.EvaluateBatch(saved);
            Assert.True(sevenReached.ShouldTrigger);
            Assert.Equal("milestone_ratio", sevenReached.Reason);
            Assert.Equal(25, sevenReached.Expected);
            Assert.Equal(7, sevenReached.Reported);
            Assert.Equal(7, sevenReached.Reached);
        }
    }

    private static string SupportedDocumentWithBatches(string batches) => $$"""
        {
          "version": 2,
          "tasks": [
            { "task_id": "kept-task", "caller": "owner", "target": "worker", "agent": "codex", "status": "Completed" }
          ],
          "threads": [],
          "seen": {},
          "inbox": [],
          "idempotency": [],
          "batches": {{batches}}
        }
        """;
}
