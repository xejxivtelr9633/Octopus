using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Octopus.App.Bots.Groups;
using Octopus.Core.Bots;

namespace Octopus.App.Bots;

public sealed partial class BotScheduleMcpServer
{
    private Func<IBotGroupService?>? _groupService;

    /// <summary>Optional hook connecting <c>work_item_metrics</c> to Bot Group turns (#426).</summary>
    public Func<IBotGroupService?>? GroupServiceProvider
    {
        get => _groupService;
        set => _groupService = value;
    }

    private JsonObject GetWorkItemMetrics(BotDefinition bot, JsonObject? args)
    {
        var item = ResolveBotWorkItem(bot.Id, args, out var error);
        if (item is null)
        {
            return Error(error!);
        }

        var linkedSchedules = bot.Schedules
            .Where(s => string.Equals(s.WorkItemId, item.Id, StringComparison.Ordinal))
            .ToList();

        var linkedTurns = new List<BotGroupTurn>();
        var groups = _groupService?.Invoke();
        if (groups is not null)
        {
            foreach (var group in groups.Groups)
            {
                var turns = groups.GetLinkedWorkItemTurns(group.Id, item.Id);
                if (turns.Count > 0)
                {
                    linkedTurns.AddRange(turns);
                }
            }
        }

        var metrics = BotWorkItemMetricsAggregator.Aggregate(item, linkedTurns, linkedSchedules, now: _time.GetUtcNow());
        return Text(FormatWorkItemMetricsText(metrics));
    }

    private static string FormatWorkItemMetricsText(BotWorkItemMetrics metrics)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Work item #{metrics.WorkItemNumber} \"{metrics.Title}\" (id={metrics.WorkItemId}):");
        sb.Append("- Time: wall=").Append(BotWorkItemMetrics.FormatDuration(metrics.WallElapsed))
            .Append(", effective_exec=").Append(BotWorkItemMetrics.FormatDuration(metrics.EffectiveExecutionTime))
            .Append(", queued=").Append(BotWorkItemMetrics.FormatDuration(metrics.QueuedTime))
            .Append(", waiting=").Append(BotWorkItemMetrics.FormatDuration(metrics.WaitingTime))
            .Append(", retry=").AppendLine(BotWorkItemMetrics.FormatDuration(metrics.RetryTime));
        sb.Append("- Turns: total=").Append(metrics.TotalTurns)
            .Append(", completed=").Append(metrics.CompletedTurns)
            .Append(", verified=").Append(metrics.VerifiedTurns)
            .Append(", needs_verification=").Append(metrics.NeedsVerificationTurns)
            .Append(", unconfirmed=").Append(metrics.UnconfirmedTurns)
            .Append(", failed=").Append(metrics.FailedTurns)
            .Append(", retries=").Append(metrics.RetryCount)
            .Append(", duplicate_dispatches=").AppendLine(metrics.DuplicateDispatchCount.ToString(CultureInfo.InvariantCulture));
        sb.Append("- Scheduled follow-ups: sent=").Append(metrics.ScheduledSentCount)
            .Append(", coalesced=").Append(metrics.CoalescedWakeupCount)
            .Append(", failed=").Append(metrics.ScheduledFailedCount)
            .Append(", missed=").AppendLine(metrics.ScheduledMissedCount.ToString(CultureInfo.InvariantCulture));

        var u = metrics.AttributedUsage;
        sb.Append("- Attributed tokens (incremental only): input=").Append(u.NonCachedInputTokens)
            .Append(", cache_read=").Append(u.CacheReadTokens)
            .Append(", cache_create=").Append(u.CacheCreationTokens)
            .Append(", output=").Append(u.OutputTokens);
        if (u.EstimatedCostUsd is { } cost)
        {
            sb.Append(CultureInfo.InvariantCulture, $", est_cost_usd={cost:0.0000}");
        }
        sb.AppendLine();

        if (metrics.ByBot.Count > 0)
        {
            sb.AppendLine("- By bot:");
            foreach (var b in metrics.ByBot)
            {
                sb.Append("  - ").Append(b.BotName)
                    .Append(" (turns=").Append(b.TurnCount)
                    .Append(", retries=").Append(b.RetryCount)
                    .Append(", failed=").Append(b.FailedCount)
                    .Append(", exec=").Append(BotWorkItemMetrics.FormatDuration(b.ExecutionTime))
                    .Append(", tok=").Append(b.AttributedUsage.TotalTokens)
                    .AppendLine(")");
            }
        }

        if (metrics.ByModel.Count > 0)
        {
            sb.AppendLine("- By model:");
            foreach (var m in metrics.ByModel)
            {
                sb.Append("  - ").Append(m.ModelId)
                    .Append(" (turns=").Append(m.TurnCount)
                    .Append(", input=").Append(m.AttributedUsage.NonCachedInputTokens)
                    .Append(", cache_read=").Append(m.AttributedUsage.CacheReadTokens)
                    .Append(", cache_create=").Append(m.AttributedUsage.CacheCreationTokens)
                    .Append(", output=").Append(m.AttributedUsage.OutputTokens)
                    .AppendLine(")");
            }
        }

        if (metrics.UnattributedSessions.Count > 0)
        {
            sb.AppendLine("- Unattributed shared sessions (excluded from totals):");
            foreach (var s in metrics.UnattributedSessions)
            {
                sb.Append("  - ").Append(s.BotName)
                    .Append(" (op=").Append(s.OperationId)
                    .Append(string.IsNullOrWhiteSpace(s.ModelId) ? "" : $", model={s.ModelId}")
                    .Append(", session_tok=").Append(s.SessionTokens.TotalTokens)
                    .Append("): ").AppendLine(s.Note);
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static JsonObject WorkItemMetricsToolSchema() => Tool(
        "work_item_metrics",
        "Inspect duration, delivery verification, coalesced follow-ups, and double-count-safe token usage breakdown for a work item.",
        new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["id"] = new JsonObject { ["type"] = "string", ["description"] = "Work item id." },
                ["number"] = new JsonObject { ["type"] = "integer", ["description"] = "Work item # number (alternative to id)." },
            },
        });
}
