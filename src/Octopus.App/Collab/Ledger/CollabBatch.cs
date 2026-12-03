namespace Octopus.App.Collab.Ledger;

/// <summary>When a sealed batch is considered settled: every member, the first report, a threshold, or only a human.</summary>
public enum CollabBatchJoinPolicy
{
    All,
    Any,
    Milestone,
    Manual,
}

/// <summary>How the batch owner learns that it settled. <see cref="IdleOnly"/> replaces per-report wakes with one wake.</summary>
public enum CollabBatchWakePolicy
{
    IdleOnly,
    Immediate,
    None,
}

public enum CollabBatchState
{
    Open,
    Sealed,
    /// <summary>A pause for human action (an exceptional rule); <c>batch_resume</c> continues it.</summary>
    Paused,
    Settled,
    Cancelled,
}

/// <summary>The lifecycle facts an opt-in batch can react to. Timeout and exhausted retries have no producer until C3.</summary>
public enum CollabBatchExceptionKind
{
    Error,
    Timeout,
    ProcessExit,
    ApprovalRequired,
    Disconnect,
    RetriesExhausted,
}

public enum CollabBatchExceptionPolicy
{
    /// <summary>Record the fact on the batch; the ordinary join policy still decides when the owner is woken.</summary>
    RecordOnly,
    /// <summary>Wake the owner right away, once per member and kind, before the batch settles.</summary>
    WakeImmediately,
    /// <summary>Cancel the batch's remaining work and settle it once.</summary>
    FailFastCancelBatch,
    /// <summary>Pause the batch until a human calls <c>batch_resume</c>, and say so once.</summary>
    PauseForHuman,
}

/// <summary>The wire / persisted spelling of batch enums. Persisted files keep the letters, not the enum numbers.</summary>
public static class CollabBatchKeys
{
    public static string ToKey(this CollabBatchJoinPolicy policy) => policy switch
    {
        CollabBatchJoinPolicy.Any => "any",
        CollabBatchJoinPolicy.Milestone => "milestone",
        CollabBatchJoinPolicy.Manual => "manual",
        _ => "all",
    };

    public static CollabBatchJoinPolicy ParseJoinPolicy(string? key) => key switch
    {
        "any" => CollabBatchJoinPolicy.Any,
        "milestone" => CollabBatchJoinPolicy.Milestone,
        "manual" => CollabBatchJoinPolicy.Manual,
        _ => CollabBatchJoinPolicy.All,
    };

    public static string ToKey(this CollabBatchWakePolicy policy) => policy switch
    {
        CollabBatchWakePolicy.Immediate => "immediate",
        CollabBatchWakePolicy.None => "none",
        _ => "idle_only",
    };

    public static CollabBatchWakePolicy ParseWakePolicy(string? key) => key switch
    {
        "immediate" => CollabBatchWakePolicy.Immediate,
        "none" => CollabBatchWakePolicy.None,
        _ => CollabBatchWakePolicy.IdleOnly,
    };

    public static string ToKey(this CollabBatchState state) => state switch
    {
        CollabBatchState.Sealed => "sealed",
        CollabBatchState.Paused => "paused",
        CollabBatchState.Settled => "settled",
        CollabBatchState.Cancelled => "cancelled",
        _ => "open",
    };

    public static CollabBatchState ParseState(string? key) => key switch
    {
        "sealed" => CollabBatchState.Sealed,
        "paused" => CollabBatchState.Paused,
        "settled" => CollabBatchState.Settled,
        "cancelled" => CollabBatchState.Cancelled,
        _ => CollabBatchState.Open,
    };

    public static string ToKey(this CollabBatchExceptionKind kind) => kind switch
    {
        CollabBatchExceptionKind.Timeout => "timeout",
        CollabBatchExceptionKind.ProcessExit => "process_exit",
        CollabBatchExceptionKind.ApprovalRequired => "approval_required",
        CollabBatchExceptionKind.Disconnect => "disconnect",
        CollabBatchExceptionKind.RetriesExhausted => "retries_exhausted",
        _ => "error",
    };

    public static CollabBatchExceptionKind? ParseExceptionKind(string? key) => key switch
    {
        "error" => CollabBatchExceptionKind.Error,
        "timeout" => CollabBatchExceptionKind.Timeout,
        "process_exit" => CollabBatchExceptionKind.ProcessExit,
        "approval_required" => CollabBatchExceptionKind.ApprovalRequired,
        "disconnect" => CollabBatchExceptionKind.Disconnect,
        "retries_exhausted" => CollabBatchExceptionKind.RetriesExhausted,
        _ => null,
    };

    public static string ToKey(this CollabBatchExceptionPolicy policy) => policy switch
    {
        CollabBatchExceptionPolicy.WakeImmediately => "wake_immediately",
        CollabBatchExceptionPolicy.FailFastCancelBatch => "fail_fast_cancel_batch",
        CollabBatchExceptionPolicy.PauseForHuman => "pause_for_human",
        _ => "record_only",
    };

    public static CollabBatchExceptionPolicy? ParseExceptionPolicy(string? key) => key switch
    {
        "record_only" => CollabBatchExceptionPolicy.RecordOnly,
        "wake_immediately" => CollabBatchExceptionPolicy.WakeImmediately,
        "fail_fast_cancel_batch" => CollabBatchExceptionPolicy.FailFastCancelBatch,
        "pause_for_human" => CollabBatchExceptionPolicy.PauseForHuman,
        _ => null,
    };

    /// <summary>
    /// The rules a batch starts with: every exception is recorded only, except an approval request, which breaks through
    /// even an <c>all</c> batch so parent and child cannot wait on each other forever. A <c>manual</c> batch stays silent
    /// unless the caller asks for a wake or a pause explicitly.
    /// </summary>
    public static Dictionary<CollabBatchExceptionKind, CollabBatchExceptionPolicy> DefaultExceptionalRules(
        CollabBatchJoinPolicy joinPolicy)
    {
        var rules = new Dictionary<CollabBatchExceptionKind, CollabBatchExceptionPolicy>();
        foreach (var kind in Enum.GetValues<CollabBatchExceptionKind>())
        {
            rules[kind] = kind == CollabBatchExceptionKind.ApprovalRequired
                && joinPolicy != CollabBatchJoinPolicy.Manual
                    ? CollabBatchExceptionPolicy.WakeImmediately
                    : CollabBatchExceptionPolicy.RecordOnly;
        }
        return rules;
    }
}

/// <summary>One delegated task that belongs to a batch, with the report facts the join policy reads.</summary>
public sealed class CollabBatchMember
{
    public required string TaskId { get; init; }
    public required string SessionId { get; init; }
    public string? ThreadId { get; init; }
    public string? Stage { get; init; }

    /// <summary>An explicit <c>reply_thread</c> arrived; this is what <c>any</c> and milestones count.</summary>
    public bool Reported { get; set; }
    /// <summary>The member finished its turn without an explicit report; kept separately so it is never called agreement.</summary>
    public bool TentativeReported { get; set; }
    public string? ReportStatus { get; set; }
    /// <summary>The best report text preserved for the aggregate wake when the task has no final result summary.</summary>
    public string? ReportText { get; set; }
    public DateTimeOffset? ReportedAt { get; set; }
}

/// <summary>
/// An opt-in batch of delegated tasks. The caller that opened it owns it; membership is frozen by
/// <see cref="CollabLedger.SealBatch"/> and the settle wake fires at most once (<see cref="Triggered"/>).
/// </summary>
public sealed class CollabBatchRecord
{
    public required string BatchId { get; init; }
    public required string CallerItemId { get; init; }
    public required string Title { get; init; }
    public CollabBatchJoinPolicy JoinPolicy { get; init; } = CollabBatchJoinPolicy.All;
    public CollabBatchWakePolicy WakePolicy { get; init; } = CollabBatchWakePolicy.IdleOnly;
    public CollabBatchState State { get; set; } = CollabBatchState.Open;

    public int? MilestoneCount { get; init; }
    public double? MilestoneRatio { get; init; }
    public List<string> MilestoneTasks { get; init; } = [];
    public string? MilestoneStage { get; init; }

    public Dictionary<CollabBatchExceptionKind, CollabBatchExceptionPolicy> ExceptionalRules { get; init; } =
        CollabBatchKeys.DefaultExceptionalRules(CollabBatchJoinPolicy.All);

    public List<CollabBatchMember> Members { get; init; } = [];

    /// <summary>The member count frozen at seal; 0 while open.</summary>
    public int ExpectedMemberCount { get; set; }

    public bool AcceptsMembers => State == CollabBatchState.Open && SealedAt is null;
    public bool IsFinished => State is CollabBatchState.Settled or CollabBatchState.Cancelled;
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? SealedAt { get; set; }
    public DateTimeOffset? SettledAt { get; set; }

    public bool Triggered { get; set; }
    public string? TriggeredReason { get; set; }
    /// <summary>The one aggregate wake delivery id; recorded so a retry, reseal or restart never sends a second one.</summary>
    public string? WakeDeliveryId { get; set; }
    /// <summary>The last recorded aggregate wake outcome: delivered, queued_for_idle, failed, skipped, ambiguous when acceptance is unconfirmed, or null while unknown.</summary>
    public string? WakeDeliveryState { get; set; }

    /// <summary>The caller's idempotency keys, scoped to the opening session and the tool that used them.</summary>
    public string? OpenKey { get; init; }
    public string? SealKey { get; set; }

    /// <summary>"taskId:kind" for each exceptional notice already sent, so repeats and restarts stay silent.</summary>
    public List<string> NotifiedExceptions { get; init; } = [];

    public long UpdatedSeq { get; set; }
}

/// <summary>What a batch looks like at one moment: settled counts and whether the join policy is now met.</summary>
public sealed record BatchEvaluation(
    bool ShouldTrigger,
    string? Reason,
    int Expected,
    int Settled,
    int Failed,
    int Running,
    int Queued,
    int Reported,
    int Tentative,
    int Reached)
{
    /// <summary>Every expected member reached a terminal state.</summary>
    public bool AllTerminal => Expected > 0 && Settled + Failed >= Expected;
}
