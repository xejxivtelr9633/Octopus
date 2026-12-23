using System.Globalization;

namespace Octopus.Core.Bots;

/// <summary>Aggregated non-cached input, cache read/creation, output tokens, and optional cost (#426).</summary>
public sealed record BotTokenUsageBucket(
    long NonCachedInputTokens,
    long CacheReadTokens,
    long CacheCreationTokens,
    long OutputTokens,
    decimal? EstimatedCostUsd)
{
    public static BotTokenUsageBucket Empty { get; } = new(0, 0, 0, 0, null);

    public long TotalTokens => NonCachedInputTokens + CacheReadTokens + CacheCreationTokens + OutputTokens;

    public bool HasUsage => TotalTokens > 0 || EstimatedCostUsd is > 0;

    public BotTokenUsageBucket Add(BotTurnTokenUsage usage)
    {
        var cost = usage.EstimatedCostUsd is { } add
            ? (EstimatedCostUsd ?? 0m) + add
            : EstimatedCostUsd;
        return new BotTokenUsageBucket(
            NonCachedInputTokens + Math.Max(0, usage.InputTokens),
            CacheReadTokens + Math.Max(0, usage.CacheReadTokens),
            CacheCreationTokens + Math.Max(0, usage.CacheCreationTokens),
            OutputTokens + Math.Max(0, usage.OutputTokens),
            cost);
    }
}

/// <summary>Per-bot/role breakdown of execution count, retries, duration, and attributed token usage (#426).</summary>
public sealed record BotRoleUsageEntry(
    string BotId,
    string BotName,
    string AgentId,
    int TurnCount,
    int RetryCount,
    int FailedCount,
    TimeSpan ExecutionTime,
    BotTokenUsageBucket AttributedUsage);

/// <summary>Per-model breakdown of attributed token usage (#426).</summary>
public sealed record BotModelUsageEntry(
    string ModelId,
    int TurnCount,
    BotTokenUsageBucket AttributedUsage);

/// <summary>
/// A shared long-lived session whose token counts could not be isolated to a single work item.
/// Listed explicitly for auditability and NEVER summed into <see cref="BotWorkItemMetrics.AttributedUsage"/> (#426).
/// </summary>
public sealed record BotUnattributedSessionEntry(
    string OperationId,
    string BotId,
    string BotName,
    string? ModelId,
    string Note,
    BotTokenUsageBucket SessionTokens);

/// <summary>Optional delegated sub-run entry linked to a <see cref="BotWorkItem"/> (#426).</summary>
public sealed record BotWorkItemSubRunEntry(
    string Id,
    string BotId,
    string BotName,
    string AgentId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    bool IsFailed = false,
    bool IsRetry = false,
    BotTurnTokenUsage? Usage = null);

/// <summary>Aggregated timing, delivery verification, wakeup coalescing, and token breakdown for a work item (#426).</summary>
public sealed record BotWorkItemMetrics(
    string WorkItemId,
    int WorkItemNumber,
    string Title,
    TimeSpan WallElapsed,
    TimeSpan EffectiveExecutionTime,
    TimeSpan QueuedTime,
    TimeSpan WaitingTime,
    TimeSpan RetryTime,
    int TotalTurns,
    int CompletedTurns,
    int VerifiedTurns,
    int NeedsVerificationTurns,
    int UnconfirmedTurns,
    int FailedTurns,
    int RetryCount,
    int DuplicateDispatchCount,
    int ScheduledSentCount,
    int CoalescedWakeupCount,
    int ScheduledFailedCount,
    int ScheduledMissedCount,
    BotTokenUsageBucket AttributedUsage,
    IReadOnlyList<BotUnattributedSessionEntry> UnattributedSessions,
    IReadOnlyList<BotRoleUsageEntry> ByBot,
    IReadOnlyList<BotModelUsageEntry> ByModel)
{
    public bool HasAnyActivity =>
        TotalTurns > 0
        || ScheduledSentCount > 0
        || CoalescedWakeupCount > 0
        || ScheduledFailedCount > 0
        || ScheduledMissedCount > 0
        || AttributedUsage.HasUsage
        || UnattributedSessions.Count > 0;

    public string FormatCompactSummary(bool zh)
    {
        List<string> parts = [];
        if (EffectiveExecutionTime > TimeSpan.Zero)
        {
            parts.Add(zh
                ? $"执行 {FormatDuration(EffectiveExecutionTime)}"
                : $"exec {FormatDuration(EffectiveExecutionTime)}");
        }
        else if (WallElapsed > TimeSpan.Zero && HasAnyActivity)
        {
            parts.Add(zh
                ? $"耗时 {FormatDuration(WallElapsed)}"
                : $"elapsed {FormatDuration(WallElapsed)}");
        }

        if (CoalescedWakeupCount > 0)
        {
            parts.Add(zh
                ? $"已合并唤醒 {CoalescedWakeupCount}"
                : $"coalesced {CoalescedWakeupCount}");
        }

        if (AttributedUsage.HasUsage)
        {
            parts.Add($"{FormatTokens(AttributedUsage.TotalTokens)} tok");
        }
        else if (UnattributedSessions.Count > 0)
        {
            parts.Add(zh
                ? $"共享会话×{UnattributedSessions.Count}"
                : $"{UnattributedSessions.Count} shared");
        }

        return string.Join(" · ", parts);
    }

    public static string FormatDuration(TimeSpan span)
    {
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        if (span.TotalHours >= 1.0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalHours}h {span.Minutes}m");
        }
        if (span.TotalMinutes >= 1.0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalMinutes}m {span.Seconds}s");
        }
        return string.Create(CultureInfo.InvariantCulture, $"{Math.Max(0, (int)Math.Round(span.TotalSeconds))}s");
    }

    public static string FormatTokens(long tokens)
    {
        if (tokens >= 1_000_000)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{tokens / 1_000_000.0:0.1}M");
        }
        if (tokens >= 1_000)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{tokens / 1_000.0:0.1}k");
        }
        return tokens.ToString(CultureInfo.InvariantCulture);
    }
}

/// <summary>
/// Pure, UI-free aggregator that computes non-overlapping wall/effective execution times, wakeup savings,
/// verification counts, and double-count-safe token attribution for a <see cref="BotWorkItem"/> (#426).
/// </summary>
public static class BotWorkItemMetricsAggregator
{
    public static BotWorkItemMetrics Aggregate(
        BotWorkItem item,
        IReadOnlyList<BotGroupTurn> linkedTurns,
        IReadOnlyList<BotSchedule> linkedSchedules,
        IReadOnlyList<BotWorkItemSubRunEntry>? subRuns = null,
        DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        var clockNow = now ?? DateTimeOffset.UtcNow;

        var executionIntervals = new List<(DateTimeOffset Start, DateTimeOffset End)>();
        var activeOrQueuedIntervals = new List<(DateTimeOffset Start, DateTimeOffset End)>();
        var queuedTime = TimeSpan.Zero;
        var retryTime = TimeSpan.Zero;

        var totalTurns = 0;
        var completedTurns = 0;
        var verifiedTurns = 0;
        var needsVerificationTurns = 0;
        var unconfirmedTurns = 0;
        var failedTurns = 0;
        var retryCount = 0;
        var duplicateCount = 0;

        var attributedTotal = BotTokenUsageBucket.Empty;
        var unattributed = new List<BotUnattributedSessionEntry>();
        var byBot = new Dictionary<string, BotRoleAccumulator>(StringComparer.Ordinal);
        var byModel = new Dictionary<string, ModelAccumulator>(StringComparer.OrdinalIgnoreCase);

        var earliest = item.CreatedAt;
        var latest = item.CompletedAt ?? item.UpdatedAt;
        if (latest < earliest) latest = earliest;

        void ConsiderBounds(DateTimeOffset start, DateTimeOffset end)
        {
            if (start < earliest) earliest = start;
            if (end > latest) latest = end;
        }

        void RecordUsage(
            string operationId,
            string botId,
            string botName,
            BotTurnTokenUsage? usage,
            BotRoleAccumulator botAcc)
        {
            if (usage is null)
            {
                return;
            }

            if (!usage.IsIncremental)
            {
                var note = string.IsNullOrWhiteSpace(usage.AttributionNote)
                    ? "Shared session token usage cannot be isolated to this work item; excluded from totals to prevent double-counting."
                    : usage.AttributionNote!;
                unattributed.Add(new BotUnattributedSessionEntry(
                    operationId,
                    botId,
                    botName,
                    usage.ModelId,
                    note,
                    BotTokenUsageBucket.Empty.Add(usage)));
                return;
            }

            attributedTotal = attributedTotal.Add(usage);
            botAcc.Usage = botAcc.Usage.Add(usage);

            var modelKey = string.IsNullOrWhiteSpace(usage.ModelId) ? "unknown" : usage.ModelId!.Trim();
            if (!byModel.TryGetValue(modelKey, out var modelAcc))
            {
                modelAcc = new ModelAccumulator(modelKey);
                byModel[modelKey] = modelAcc;
            }
            modelAcc.TurnCount++;
            modelAcc.Usage = modelAcc.Usage.Add(usage);
        }

        for (var i = 0; i < linkedTurns.Count; i++)
        {
            var turn = linkedTurns[i];
            totalTurns++;

            var isRetry = !string.IsNullOrWhiteSpace(turn.RetryOfOperationId);
            if (isRetry) retryCount++;
            if (turn.DuplicateDispatchDetected) duplicateCount++;

            if (turn.Status == BotGroupTurnStatus.Completed) completedTurns++;
            if (turn.Status == BotGroupTurnStatus.Failed) failedTurns++;

            switch (turn.VerificationState)
            {
                case BotGroupTurnVerificationState.Verified:
                    verifiedTurns++;
                    break;
                case BotGroupTurnVerificationState.NeedsVerification:
                    needsVerificationTurns++;
                    break;
                case BotGroupTurnVerificationState.Unconfirmed:
                    unconfirmedTurns++;
                    break;
            }

            var created = turn.CreatedAt;
            var started = turn.StartedAt;
            var ended = turn.CompletedAt
                ?? (turn.Status is BotGroupTurnStatus.Running or BotGroupTurnStatus.Queued ? clockNow : turn.LastActivityAt ?? started ?? created);
            if (ended < created) ended = created;
            ConsiderBounds(created, ended);

            if (started is { } s && s > created)
            {
                var qEnd = s > ended ? ended : s;
                queuedTime += qEnd - created;
                activeOrQueuedIntervals.Add((created, qEnd));
            }

            var execStart = started ?? created;
            if (execStart > ended) execStart = ended;
            var execDuration = ended - execStart;
            if (turn.Status != BotGroupTurnStatus.Queued && execDuration > TimeSpan.Zero)
            {
                executionIntervals.Add((execStart, ended));
                activeOrQueuedIntervals.Add((execStart, ended));
                if (isRetry)
                {
                    retryTime += execDuration;
                }
            }

            var botKey = string.IsNullOrWhiteSpace(turn.BotId) ? turn.BotName : turn.BotId;
            if (!byBot.TryGetValue(botKey, out var botAcc))
            {
                botAcc = new BotRoleAccumulator(turn.BotId, turn.BotName, turn.AgentId);
                byBot[botKey] = botAcc;
            }
            botAcc.TurnCount++;
            if (isRetry) botAcc.RetryCount++;
            if (turn.Status == BotGroupTurnStatus.Failed) botAcc.FailedCount++;
            if (turn.Status != BotGroupTurnStatus.Queued && execDuration > TimeSpan.Zero)
            {
                botAcc.ExecutionTime += execDuration;
            }
            RecordUsage(turn.OperationId, turn.BotId, turn.BotName, turn.Usage, botAcc);
        }

        if (subRuns is { Count: > 0 })
        {
            for (var i = 0; i < subRuns.Count; i++)
            {
                var sub = subRuns[i];
                totalTurns++;
                if (sub.IsRetry) retryCount++;
                if (sub.IsFailed) failedTurns++;
                else if (sub.CompletedAt.HasValue) completedTurns++;

                var created = sub.CreatedAt;
                var ended = sub.CompletedAt ?? clockNow;
                if (ended < created) ended = created;
                ConsiderBounds(created, ended);

                if (sub.StartedAt is { } s && s > created)
                {
                    var qEnd = s > ended ? ended : s;
                    queuedTime += qEnd - created;
                    activeOrQueuedIntervals.Add((created, qEnd));
                }

                var execStart = sub.StartedAt ?? created;
                if (execStart > ended) execStart = ended;
                var execDuration = ended - execStart;
                if (execDuration > TimeSpan.Zero)
                {
                    executionIntervals.Add((execStart, ended));
                    activeOrQueuedIntervals.Add((execStart, ended));
                    if (sub.IsRetry)
                    {
                        retryTime += execDuration;
                    }
                }

                var botKey = string.IsNullOrWhiteSpace(sub.BotId) ? sub.BotName : sub.BotId;
                if (!byBot.TryGetValue(botKey, out var botAcc))
                {
                    botAcc = new BotRoleAccumulator(sub.BotId, sub.BotName, sub.AgentId);
                    byBot[botKey] = botAcc;
                }
                botAcc.TurnCount++;
                if (sub.IsRetry) botAcc.RetryCount++;
                if (sub.IsFailed) botAcc.FailedCount++;
                if (execDuration > TimeSpan.Zero)
                {
                    botAcc.ExecutionTime += execDuration;
                }
                RecordUsage(sub.Id, sub.BotId, sub.BotName, sub.Usage, botAcc);
            }
        }

        var sentCount = 0;
        var coalescedCount = 0;
        var schedFailedCount = 0;
        var missedCount = 0;
        for (var i = 0; i < linkedSchedules.Count; i++)
        {
            var runs = linkedSchedules[i].RecentRuns;
            for (var r = 0; r < runs.Count; r++)
            {
                var run = runs[r];
                var runEnd = run.DurationMs is { } ms && ms > 0
                    ? run.ExecutedAt.AddMilliseconds(ms)
                    : run.ExecutedAt;
                ConsiderBounds(run.ExecutedAt, runEnd);

                switch (run.Status)
                {
                    case BotScheduleRunStatus.Sent:
                        sentCount++;
                        break;
                    case BotScheduleRunStatus.Coalesced:
                        coalescedCount++;
                        break;
                    case BotScheduleRunStatus.Failed:
                        schedFailedCount++;
                        break;
                    case BotScheduleRunStatus.Missed:
                        missedCount++;
                        break;
                }
            }
        }

        var wallEnd = item.CompletedAt ?? (item.IsClosed ? latest : (clockNow > latest ? clockNow : latest));
        if (wallEnd < earliest) wallEnd = earliest;
        var wallElapsed = wallEnd - earliest;
        var effectiveExec = MergeAndSum(executionIntervals);
        var coveredByWorkOrQueue = MergeAndSum(activeOrQueuedIntervals);
        var waitingTime = wallElapsed > coveredByWorkOrQueue
            ? wallElapsed - coveredByWorkOrQueue
            : TimeSpan.Zero;

        var botEntries = byBot.Values
            .OrderByDescending(static b => b.AttributedUsageTotal)
            .ThenByDescending(static b => b.ExecutionTime)
            .ThenBy(static b => b.BotName, StringComparer.OrdinalIgnoreCase)
            .Select(static b => new BotRoleUsageEntry(
                b.BotId,
                b.BotName,
                b.AgentId,
                b.TurnCount,
                b.RetryCount,
                b.FailedCount,
                b.ExecutionTime,
                b.Usage))
            .ToList();

        var modelEntries = byModel.Values
            .OrderByDescending(static m => m.Usage.TotalTokens)
            .ThenBy(static m => m.ModelId, StringComparer.OrdinalIgnoreCase)
            .Select(static m => new BotModelUsageEntry(m.ModelId, m.TurnCount, m.Usage))
            .ToList();

        return new BotWorkItemMetrics(
            WorkItemId: item.Id,
            WorkItemNumber: item.Number,
            Title: item.Title,
            WallElapsed: wallElapsed,
            EffectiveExecutionTime: effectiveExec,
            QueuedTime: queuedTime,
            WaitingTime: waitingTime,
            RetryTime: retryTime,
            TotalTurns: totalTurns,
            CompletedTurns: completedTurns,
            VerifiedTurns: verifiedTurns,
            NeedsVerificationTurns: needsVerificationTurns,
            UnconfirmedTurns: unconfirmedTurns,
            FailedTurns: failedTurns,
            RetryCount: retryCount,
            DuplicateDispatchCount: duplicateCount,
            ScheduledSentCount: sentCount,
            CoalescedWakeupCount: coalescedCount,
            ScheduledFailedCount: schedFailedCount,
            ScheduledMissedCount: missedCount,
            AttributedUsage: attributedTotal,
            UnattributedSessions: unattributed,
            ByBot: botEntries,
            ByModel: modelEntries);
    }

    /// <summary>Merges overlapping intervals so parallel worker durations are never double-counted.</summary>
    public static TimeSpan MergeAndSum(List<(DateTimeOffset Start, DateTimeOffset End)> intervals)
    {
        if (intervals.Count == 0)
        {
            return TimeSpan.Zero;
        }

        intervals.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        var currentStart = intervals[0].Start;
        var currentEnd = intervals[0].End;
        var total = TimeSpan.Zero;

        for (var i = 1; i < intervals.Count; i++)
        {
            var next = intervals[i];
            if (next.End <= next.Start)
            {
                continue;
            }
            if (next.Start <= currentEnd)
            {
                if (next.End > currentEnd)
                {
                    currentEnd = next.End;
                }
            }
            else
            {
                if (currentEnd > currentStart)
                {
                    total += currentEnd - currentStart;
                }
                currentStart = next.Start;
                currentEnd = next.End;
            }
        }

        if (currentEnd > currentStart)
        {
            total += currentEnd - currentStart;
        }
        return total;
    }

    private sealed class BotRoleAccumulator(string botId, string botName, string agentId)
    {
        public string BotId { get; } = botId;
        public string BotName { get; } = botName;
        public string AgentId { get; } = agentId;
        public int TurnCount { get; set; }
        public int RetryCount { get; set; }
        public int FailedCount { get; set; }
        public TimeSpan ExecutionTime { get; set; }
        public BotTokenUsageBucket Usage { get; set; } = BotTokenUsageBucket.Empty;
        public long AttributedUsageTotal => Usage.TotalTokens;
    }

    private sealed class ModelAccumulator(string modelId)
    {
        public string ModelId { get; } = modelId;
        public int TurnCount { get; set; }
        public BotTokenUsageBucket Usage { get; set; } = BotTokenUsageBucket.Empty;
    }
}
