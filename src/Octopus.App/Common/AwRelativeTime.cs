using Octopus.App.Localization;

namespace Octopus.App.Common;

/// <summary>"5 min ago" in the language of the app.</summary>
internal static class AwRelativeTime
{
    public static string Format(DateTimeOffset date, DateTimeOffset now)
    {
        var span = now - date;
        if (span < TimeSpan.FromMinutes(1))
        {
            return AppLangResources.Get(AppLangResourceKind.ExplorerAgoNow);
        }

        return span switch
        {
            { TotalHours: < 1 } => AppLangResources.Format(AppLangResourceKind.ExplorerAgoMinutes, (int)span.TotalMinutes),
            { TotalDays: < 1 } => AppLangResources.Format(AppLangResourceKind.ExplorerAgoHours, (int)span.TotalHours),
            { TotalDays: < 30 } => AppLangResources.Format(AppLangResourceKind.ExplorerAgoDays, (int)span.TotalDays),
            { TotalDays: < 365 } => AppLangResources.Format(AppLangResourceKind.ExplorerAgoMonths, (int)(span.TotalDays / 30)),
            _ => AppLangResources.Format(AppLangResourceKind.ExplorerAgoYears, (int)(span.TotalDays / 365)),
        };
    }
}
