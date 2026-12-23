using System.Globalization;
using Octopus.App.Localization;
using Octopus.Core.Usage;

namespace Octopus.App.Common;

/// <summary>Localized wording for a tripped usage budget; the core model only carries English text.</summary>
public static class AwUsageBudgetText
{
    public static string Reason(UsageBudgetDecision decision)
    {
        ArgumentNullException.ThrowIfNull(decision);
        return decision.Status is { } status ? Reason(status) : decision.BlockedReason ?? string.Empty;
    }

    public static string Reason(UsageBudgetStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        AppLangResourceKind? kind = status.Scope switch
        {
            "daily" => AppLangResourceKind.BudgetReasonDaily,
            "weekly" => AppLangResourceKind.BudgetReasonWeekly,
            "monthly" => AppLangResourceKind.BudgetReasonMonthly,
            "agent" => AppLangResourceKind.BudgetReasonAgent,
            "project" => AppLangResourceKind.BudgetReasonProject,
            _ => null,
        };
        // The cast keeps the first amount from binding to the overload that takes a language name.
        return kind is { } known
            ? AppLangResources.Format(
                known,
                (object?)status.CurrentUsd.ToString("F2", CultureInfo.InvariantCulture),
                status.LimitUsd.ToString("F2", CultureInfo.InvariantCulture),
                status.ScopeKey)
            : status.SummaryReason;
    }
}
