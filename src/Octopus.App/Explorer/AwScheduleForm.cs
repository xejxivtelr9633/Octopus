using System.Globalization;
using AwA.Arc;
using Octopus.App.Localization;
using Octopus.Core.Bots;
using Octopus.Core.Projects;

namespace Octopus.App.Explorer;

/// <summary>Form ids of the schedule triggers and misfire policies offered by the schedule editor.</summary>
public static class AwScheduleFormValues
{
    public const string KindDaily = "daily";
    public const string KindWeekly = "weekly";
    public const string KindOnce = "once";
    public const string KindCron = "cron";
    public const string MisfireSkip = "skip";
    public const string MisfireRunOnce = "runOnce";
    public const string DefaultTimeOfDay = "09:00";
    public const string DefaultDaysOfWeek = "mon,tue,wed,thu,fri";
    public const string DefaultCron = "0 9 * * 1-5";

    private const int MaxDerivedTitleLength = 48;
    private const string RunAtFormat = "yyyy-MM-dd HH:mm";
    private static readonly string[] DayTokens = ["sun", "mon", "tue", "wed", "thu", "fri", "sat"];

    public static string FormatRunAt(DateTimeOffset at, TimeZoneInfo timeZone) =>
        TimeZoneInfo.ConvertTime(at, timeZone).ToString(RunAtFormat, CultureInfo.InvariantCulture);

    public static string FormatDays(IEnumerable<int>? days)
    {
        var normalized = ProjectScheduleCalculator.NormalizeDays(days);
        return normalized.Count == 0 ? DefaultDaysOfWeek : string.Join(",", normalized.Select(static d => DayTokens[d]));
    }

    /// <summary>A task saved without a name is labelled with the start of its prompt.</summary>
    public static string DeriveTitle(string title, string prompt)
    {
        var trimmed = title.Trim();
        if (trimmed.Length > 0)
        {
            return trimmed;
        }

        var single = prompt.Trim().ReplaceLineEndings(" ");
        return single.Length <= MaxDerivedTitleLength ? single : single[..MaxDerivedTitleLength] + "…";
    }
}

/// <summary>
/// The stored values behind a schedule card, in editor form. Cards only carry display text (a localized
/// trigger summary, a bot-prefixed agent label), so the editor must never read its fields back from them.
/// </summary>
public sealed record AwScheduleFormSeed(
    string Title,
    string AgentId,
    string Prompt,
    string Kind,
    string RunAt,
    string TimeOfDay,
    string DaysOfWeek,
    string Cron,
    string TimeZoneId,
    string MisfirePolicy,
    string Model,
    string Effort,
    bool IsBotSchedule = false)
{
    public static AwScheduleFormSeed CreateDefault(string agentId, DateTimeOffset now) => new(
        Title: string.Empty,
        AgentId: agentId,
        Prompt: string.Empty,
        Kind: AwScheduleFormValues.KindDaily,
        RunAt: AwScheduleFormValues.FormatRunAt(now.AddHours(1), TimeZoneInfo.Local),
        TimeOfDay: AwScheduleFormValues.DefaultTimeOfDay,
        DaysOfWeek: AwScheduleFormValues.DefaultDaysOfWeek,
        Cron: AwScheduleFormValues.DefaultCron,
        TimeZoneId: TimeZoneInfo.Local.Id,
        MisfirePolicy: AwScheduleFormValues.MisfireSkip,
        Model: string.Empty,
        Effort: string.Empty);

    public static AwScheduleFormSeed FromProjectSchedule(ProjectSchedule schedule, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        var timeZone = ProjectScheduleCalculator.ResolveTimeZoneOrLocal(schedule.TimeZoneId);
        return CreateDefault(schedule.AgentId, now) with
        {
            Title = schedule.Title,
            Prompt = schedule.Prompt,
            Kind = schedule.Kind switch
            {
                ProjectScheduleKind.Once => AwScheduleFormValues.KindOnce,
                ProjectScheduleKind.Weekly => AwScheduleFormValues.KindWeekly,
                ProjectScheduleKind.Cron => AwScheduleFormValues.KindCron,
                _ => AwScheduleFormValues.KindDaily,
            },
            RunAt = AwScheduleFormValues.FormatRunAt(schedule.RunAt ?? now.AddHours(1), timeZone),
            TimeOfDay = schedule.TimeOfDay ?? AwScheduleFormValues.DefaultTimeOfDay,
            DaysOfWeek = AwScheduleFormValues.FormatDays(schedule.DaysOfWeek),
            Cron = schedule.Cron ?? AwScheduleFormValues.DefaultCron,
            TimeZoneId = string.IsNullOrWhiteSpace(schedule.TimeZoneId) ? TimeZoneInfo.Local.Id : schedule.TimeZoneId,
            MisfirePolicy = schedule.MisfirePolicy == ProjectScheduleMisfirePolicy.RunOnce
                ? AwScheduleFormValues.MisfireRunOnce
                : AwScheduleFormValues.MisfireSkip,
            Model = schedule.Model ?? string.Empty,
            Effort = schedule.Effort ?? string.Empty,
        };
    }

    public static AwScheduleFormSeed FromBotSchedule(BotSchedule schedule, string agentId, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        return CreateDefault(agentId, now) with
        {
            Title = schedule.Title ?? string.Empty,
            Prompt = schedule.Prompt,
            Kind = schedule.IsRecurring ? AwScheduleFormValues.KindCron : AwScheduleFormValues.KindOnce,
            RunAt = AwScheduleFormValues.FormatRunAt(schedule.RunAt ?? now.AddHours(1), TimeZoneInfo.Local),
            Cron = schedule.Cron ?? AwScheduleFormValues.DefaultCron,
            IsBotSchedule = true,
        };
    }
}

/// <summary>Validated editor values; only the fields <see cref="Kind"/> uses are set.</summary>
public sealed record AwScheduleFormResult(
    string Title,
    string AgentId,
    string Prompt,
    ProjectScheduleKind Kind,
    DateTimeOffset? RunAt,
    string? TimeOfDay,
    IReadOnlyList<int>? DaysOfWeek,
    string? Cron,
    string TimeZoneId,
    ProjectScheduleMisfirePolicy MisfirePolicy,
    string? Model,
    string? Effort)
{
    /// <summary>Copies the validated values onto a stored schedule, clearing the trigger fields its kind does not use.</summary>
    public void ApplyTo(ProjectSchedule schedule, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        var triggerChanged = schedule.Kind != Kind
            || schedule.RunAt != RunAt
            || !string.Equals(schedule.TimeOfDay, TimeOfDay, StringComparison.Ordinal)
            || !string.Equals(schedule.Cron, Cron, StringComparison.Ordinal)
            || !string.Equals(schedule.TimeZoneId, TimeZoneId, StringComparison.Ordinal);

        schedule.Title = Title;
        schedule.AgentId = AgentId;
        schedule.Prompt = Prompt;
        schedule.Kind = Kind;
        schedule.RunAt = RunAt;
        schedule.TimeOfDay = TimeOfDay;
        schedule.DaysOfWeek = DaysOfWeek is null ? null : ProjectScheduleCalculator.NormalizeDays(DaysOfWeek);
        schedule.Cron = Cron;
        schedule.TimeZoneId = TimeZoneId;
        schedule.MisfirePolicy = MisfirePolicy;
        schedule.Model = Model;
        schedule.Effort = Effort;
        schedule.UpdatedAt = now;

        if (schedule.IsRecurring)
        {
            schedule.IsCompleted = false;
        }
        else if (triggerChanged && schedule.RunAt > now)
        {
            // A one-shot task that already ran is only re-armed by a new, future run time.
            schedule.IsCompleted = false;
            schedule.LastTriggeredScheduledAt = null;
        }

        schedule.NextRunAt = ProjectScheduleCalculator.ComputeNextRun(schedule, now);
    }
}

/// <summary>Localized option lists of the schedule editor.</summary>
internal static class AwScheduleFormOptions
{
    private static readonly string[] EffortIds = ["low", "medium", "high", "xhigh", "max", "ultra", "persistent"];

    public static IReadOnlyList<SelectOption> Kinds(bool isBotSchedule)
    {
        var once = new SelectOption(AwScheduleFormValues.KindOnce, AppLangResources.Get(AppLangResourceKind.SchedulesKindOnce));
        var cron = new SelectOption(AwScheduleFormValues.KindCron, AppLangResources.Get(AppLangResourceKind.SchedulesKindCron));
        return isBotSchedule
            ? [once, cron]
            :
            [
                new SelectOption(AwScheduleFormValues.KindDaily, AppLangResources.Get(AppLangResourceKind.SchedulesKindDaily)),
                new SelectOption(AwScheduleFormValues.KindWeekly, AppLangResources.Get(AppLangResourceKind.SchedulesKindWeekly)),
                once,
                cron,
            ];
    }

    public static IReadOnlyList<SelectOption> MisfirePolicies() =>
    [
        new SelectOption(AwScheduleFormValues.MisfireSkip, AppLangResources.Get(AppLangResourceKind.SchedulesMisfireSkip)),
        new SelectOption(AwScheduleFormValues.MisfireRunOnce, AppLangResources.Get(AppLangResourceKind.SchedulesMisfireRunOnce)),
    ];

    public static IReadOnlyList<SelectOption> Efforts()
    {
        var options = new List<SelectOption>(EffortIds.Length + 1)
        {
            new(string.Empty, AppLangResources.Get(AppLangResourceKind.SchedulesFieldEffortDefault)),
        };
        options.AddRange(EffortIds.Select(static id => new SelectOption(id, id)));
        return options;
    }
}
