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
