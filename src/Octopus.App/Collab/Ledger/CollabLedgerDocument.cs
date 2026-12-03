using System.Text.Json.Serialization;

namespace Octopus.App.Collab.Ledger;

// The persisted form of the ledger (collab/state.json). Source-generated (NativeAOT safe). Names match the first,
// hand-written version of the file so ledgers written by it still load. To add a field: add it here and map it in
// CollabLedger.ToDocument / FromDocument; bump Version only when an old file needs converting.

internal sealed class CollabLedgerDocument
{
    public const int CurrentVersion = 1;

    [JsonPropertyName("version")] public int Version { get; set; } = CurrentVersion;
    [JsonPropertyName("id_seq")] public int IdSeq { get; set; }
    [JsonPropertyName("event_seq")] public long EventSeq { get; set; }
    [JsonPropertyName("tasks")] public List<CollabTaskDocument> Tasks { get; set; } = [];
    [JsonPropertyName("threads")] public List<CollabThreadDocument> Threads { get; set; } = [];
    /// <summary>Per caller: task/thread id → the sequence number await_events last reported.</summary>
    [JsonPropertyName("seen")] public Dictionary<string, Dictionary<string, long>> Seen { get; set; } = [];
    /// <summary>Durable, owner-scoped events (reports and other transitions) read by await_events(after_seq). Additive in v1.</summary>
    [JsonPropertyName("inbox")] public List<CollabEventDocument> Inbox { get; set; } = [];
    /// <summary>Applied idempotency keys: caller + tool + key → the event they produced. Additive in v1.</summary>
    [JsonPropertyName("idempotency")] public List<CollabIdempotencyDocument> Idempotency { get; set; } = [];
    /// <summary>Opt-in batches and their frozen membership; files written before batches load with none.</summary>
    [JsonPropertyName("batches")] public List<CollabBatchDocument> Batches { get; set; } = [];
}

internal sealed class CollabBatchDocument
{
    [JsonPropertyName("batch_id")] public string BatchId { get; set; } = "";
    [JsonPropertyName("caller")] public string Caller { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("join_policy")] public string? JoinPolicy { get; set; }
    [JsonPropertyName("wake_policy")] public string? WakePolicy { get; set; }
    [JsonPropertyName("state")] public string? State { get; set; }
    [JsonPropertyName("milestone_count")] public int? MilestoneCount { get; set; }
    [JsonPropertyName("milestone_ratio")] public double? MilestoneRatio { get; set; }
    [JsonPropertyName("milestone_tasks")] public List<string> MilestoneTasks { get; set; } = [];
    [JsonPropertyName("milestone_stage")] public string? MilestoneStage { get; set; }
    [JsonPropertyName("exceptional_rules")] public List<CollabBatchRuleDocument> ExceptionalRules { get; set; } = [];
    [JsonPropertyName("members")] public List<CollabBatchMemberDocument> Members { get; set; } = [];
    [JsonPropertyName("expected_member_count")] public int ExpectedMemberCount { get; set; }
    [JsonPropertyName("created")] public DateTimeOffset? Created { get; set; }
    [JsonPropertyName("sealed")] public DateTimeOffset? Sealed { get; set; }
    [JsonPropertyName("settled")] public DateTimeOffset? Settled { get; set; }
    [JsonPropertyName("triggered")] public bool Triggered { get; set; }
    [JsonPropertyName("triggered_reason")] public string? TriggeredReason { get; set; }
    [JsonPropertyName("wake_delivery_id")] public string? WakeDeliveryId { get; set; }
    /// <summary><c>delivered</c>, <c>queued_for_idle</c>, <c>failed</c>, <c>skipped</c>, or <c>ambiguous</c>; omitted by older documents.</summary>
    [JsonPropertyName("wake_delivery_state")] public string? WakeDeliveryState { get; set; }
    [JsonPropertyName("open_key")] public string? OpenKey { get; set; }
    [JsonPropertyName("seal_key")] public string? SealKey { get; set; }
    [JsonPropertyName("notified_exceptions")] public List<string> NotifiedExceptions { get; set; } = [];
    [JsonPropertyName("seq")] public long Seq { get; set; }
}

internal sealed class CollabBatchMemberDocument
{
    [JsonPropertyName("task_id")] public string TaskId { get; set; } = "";
    [JsonPropertyName("session_id")] public string SessionId { get; set; } = "";
    [JsonPropertyName("thread_id")] public string? ThreadId { get; set; }
    [JsonPropertyName("stage")] public string? Stage { get; set; }
    [JsonPropertyName("reported")] public bool Reported { get; set; }
    [JsonPropertyName("tentative_reported")] public bool TentativeReported { get; set; }
    [JsonPropertyName("report_status")] public string? ReportStatus { get; set; }
    [JsonPropertyName("report_text")] public string? ReportText { get; set; }
    [JsonPropertyName("reported_at")] public DateTimeOffset? ReportedAt { get; set; }
}

internal sealed class CollabBatchRuleDocument
{
    [JsonPropertyName("on")] public string Event { get; set; } = "";
    [JsonPropertyName("policy")] public string Policy { get; set; } = "";
}

internal sealed class CollabTaskDocument
{
    [JsonPropertyName("task_id")] public string TaskId { get; set; } = "";
    [JsonPropertyName("caller")] public string Caller { get; set; } = "";
    [JsonPropertyName("target")] public string Target { get; set; } = "";
    [JsonPropertyName("agent")] public string Agent { get; set; } = "";
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("goal")] public string Goal { get; set; } = "";
    [JsonPropertyName("isolation")] public string? Isolation { get; set; }
    [JsonPropertyName("group_room_key")] public string? GroupRoomKey { get; set; }
    [JsonPropertyName("group_operation_id")] public string? GroupOperationId { get; set; }
    [JsonPropertyName("worktree_branch")] public string? WorktreeBranch { get; set; }
    [JsonPropertyName("worktree_path")] public string? WorktreePath { get; set; }
    [JsonPropertyName("thread_id")] public string? ThreadId { get; set; }
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("activity")] public string? Activity { get; set; }
    [JsonPropertyName("result")] public string? Result { get; set; }
    [JsonPropertyName("reported_summary")] public string? ReportedSummary { get; set; }
    [JsonPropertyName("delivery_id")] public string? DeliveryId { get; set; }
    [JsonPropertyName("result_delivery_id")] public string? ResultDeliveryId { get; set; }
    [JsonPropertyName("outcome")] public string? Outcome { get; set; }
    /// <summary>Typed terminal reason; absent in documents written before it existed.</summary>
    [JsonPropertyName("exit_reason")] public string? ExitReason { get; set; }
    [JsonPropertyName("artifacts")] public List<string>? Artifacts { get; set; }
    [JsonPropertyName("modified_files")] public List<string>? ModifiedFiles { get; set; }
    [JsonPropertyName("account_id")] public string? AccountId { get; set; }
    [JsonPropertyName("created")] public DateTimeOffset? Created { get; set; }
    [JsonPropertyName("completed")] public DateTimeOffset? Completed { get; set; }
    [JsonPropertyName("seq")] public long Seq { get; set; }
}

internal sealed class CollabThreadDocument
{
    [JsonPropertyName("thread_id")] public string ThreadId { get; set; } = "";
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("initiator")] public string Initiator { get; set; } = "";
    [JsonPropertyName("participants")] public List<string> Participants { get; set; } = [];
    [JsonPropertyName("hops")] public int Hops { get; set; }
    [JsonPropertyName("max_hops")] public int? MaxHops { get; set; }
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("updated")] public DateTimeOffset? Updated { get; set; }
    [JsonPropertyName("seq")] public long Seq { get; set; }
    [JsonPropertyName("messages")] public List<CollabMessageDocument> Messages { get; set; } = [];
}

internal sealed class CollabMessageDocument
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("from")] public string From { get; set; } = "";
    [JsonPropertyName("from_label")] public string FromLabel { get; set; } = "";
    [JsonPropertyName("from_agent")] public string? FromAgent { get; set; }
    [JsonPropertyName("to")] public string? To { get; set; }
    [JsonPropertyName("to_label")] public string? ToLabel { get; set; }
    [JsonPropertyName("round")] public int Round { get; set; }
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    [JsonPropertyName("status")] public string? Status { get; set; }
    [JsonPropertyName("outcome")] public string? Outcome { get; set; }
    [JsonPropertyName("summary")] public string? Summary { get; set; }
    [JsonPropertyName("artifacts")] public List<string>? Artifacts { get; set; }
    [JsonPropertyName("modified_files")] public List<string>? ModifiedFiles { get; set; }
    [JsonPropertyName("delivery_id")] public string? DeliveryId { get; set; }
    [JsonPropertyName("exit_reason")] public string? ExitReason { get; set; }
    [JsonPropertyName("user")] public bool User { get; set; }
    [JsonPropertyName("at")] public DateTimeOffset? At { get; set; }
}

/// <summary>
/// One durable inbox event. <see cref="Owner"/> is the only session allowed to read it through await_events(after_seq);
/// <see cref="Seq"/> is the ledger's monotonic sequence and <see cref="EventId"/> stays the same across retries and restarts.
/// </summary>
internal sealed class CollabEventDocument
{
    [JsonPropertyName("event_id")] public string EventId { get; set; } = "";
    [JsonPropertyName("seq")] public long Seq { get; set; }
    [JsonPropertyName("owner")] public string Owner { get; set; } = "";
    [JsonPropertyName("actor")] public string? Actor { get; set; }
    /// <summary>The tool that produced a keyed event; null for events restored from older files.</summary>
    [JsonPropertyName("tool")] public string? Tool { get; set; }
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("thread_id")] public string? ThreadId { get; set; }
    [JsonPropertyName("task_id")] public string? TaskId { get; set; }
    [JsonPropertyName("delivery_id")] public string? DeliveryId { get; set; }
    /// <summary><c>recorded</c>, <c>dispatching</c>, <c>delivered</c>, <c>skipped</c>, <c>failed</c>, or <c>ambiguous</c>.</summary>
    [JsonPropertyName("state")] public string State { get; set; } = "";
    /// <summary>The event payload as a JSON object string (kept as text so the source-generated context stays reflection-free).</summary>
    [JsonPropertyName("payload")] public string? Payload { get; set; }
    [JsonPropertyName("at")] public DateTimeOffset? At { get; set; }
}

/// <summary>An applied idempotency key: <see cref="Caller"/> + <see cref="Tool"/> + <see cref="Key"/> produced <see cref="EventId"/>.</summary>
internal sealed class CollabIdempotencyDocument
{
    [JsonPropertyName("caller")] public string Caller { get; set; } = "";
    [JsonPropertyName("tool")] public string Tool { get; set; } = "";
    [JsonPropertyName("key")] public string Key { get; set; } = "";
    [JsonPropertyName("event_id")] public string EventId { get; set; } = "";
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CollabLedgerDocument))]
internal sealed partial class CollabLedgerJsonContext : JsonSerializerContext;
