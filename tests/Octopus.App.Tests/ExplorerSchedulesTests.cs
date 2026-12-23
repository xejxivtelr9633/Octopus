using AwAUI;
using Octopus.App.Bots;
using Octopus.App.Composition;
using Octopus.App.Explorer;
using Octopus.App.Localization;
using Octopus.Core.Bots;
using Octopus.Core.Projects;
using Octopus.Runtime.Headless;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class ExplorerSchedulesTests
{
    [Fact]
    public async Task Saving_a_cron_task_keeps_its_expression_and_starts_the_scheduler_in_session()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await LiveRuntimeTestHost.StartAsync(ct);
        await host.AddGitProjectAsync("cron-repo", ct);
        var scheduler = AwAppHost.Get<HeadlessProjectScheduler>();
        Assert.False(scheduler.IsStarted);

        var form = host.Runtime.ExplorerState.Schedules;
        form.BeginCreate();
        form.FormAgentId = "codex";
        form.FormModel = "gpt-test";
        form.FormEffort = "high";
        form.FormKind = AwScheduleFormValues.KindCron;
        form.FormCron = "30 6 * * 1";
        form.FormTimeZoneId = "UTC";
        form.FormMisfirePolicy = AwScheduleFormValues.MisfireRunOnce;
        form.FormPrompt = "Check the dependencies";

        Assert.True(host.Runtime.SaveExplorerScheduleForm());

        var saved = Assert.Single(AwAppHost.Get<IProjectScheduleStore>().Current.Schedules);
        Assert.Equal(ProjectScheduleKind.Cron, saved.Kind);
        Assert.Equal("30 6 * * 1", saved.Cron);
        Assert.Null(saved.TimeOfDay);
        Assert.Equal("codex", saved.AgentId);
        Assert.Equal("gpt-test", saved.Model);
        Assert.Equal("high", saved.Effort);
        Assert.Equal("UTC", saved.TimeZoneId);
        Assert.Equal(ProjectScheduleMisfirePolicy.RunOnce, saved.MisfirePolicy);
        Assert.Equal("Check the dependencies", saved.Title);
        Assert.NotNull(saved.NextRunAt);
        Assert.False(form.IsEditing);
        Assert.True(scheduler.IsStarted);
    }

    [Fact]
    public async Task Editing_a_weekly_task_through_the_view_updates_it_in_place()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await LiveRuntimeTestHost.StartAsync(ct);
        await host.AddGitProjectAsync("weekly-repo", ct);
        var store = AwAppHost.Get<IProjectScheduleStore>();
        store.Update(doc => doc.Schedules.Add(new ProjectSchedule
        {
            Id = "weekly-1",
            ProjectId = host.Runtime.CurrentProject!.Id,
            Title = "Weekly review",
            AgentId = "claude",
            Prompt = "Review open work",
            Kind = ProjectScheduleKind.Weekly,
            TimeOfDay = "18:30",
            DaysOfWeek = [2, 4],
            TimeZoneId = "UTC",
            Enabled = false,
            RunCount = 7,
        }));
        host.Runtime.RefreshExplorerSchedules();

        var state = host.Runtime.ExplorerState.Schedules;
        state.BeginEdit(Assert.Single(state.Schedules));
        Assert.Equal(AwScheduleFormValues.KindWeekly, state.FormKind);
        Assert.Equal("18:30", state.FormTimeOfDay);
        Assert.Equal("tue,thu", state.FormDaysOfWeek);
        Assert.Equal("claude", state.FormAgentId);

        using var session = AwTestApp.Fresh();
        using var mounted = session.MountNode(
            new AwSchedulesPanelView { State = state, OnSaveSchedule = host.Runtime.SaveExplorerScheduleForm },
            new Size(340, 900));
        state.FormTitle = "Weekly review (renamed)";
        mounted.ClickAttribute("data-action", "schedule-save");

        var saved = Assert.Single(store.Current.Schedules);
        Assert.Equal("weekly-1", saved.Id);
        Assert.Equal("Weekly review (renamed)", saved.Title);
        Assert.Equal(ProjectScheduleKind.Weekly, saved.Kind);
        Assert.Equal("18:30", saved.TimeOfDay);
        Assert.Equal([2, 4], saved.DaysOfWeek);
        Assert.Equal(7, saved.RunCount);
        Assert.False(saved.Enabled);
        Assert.False(state.IsEditing);
    }

    [Fact]
    public async Task Editing_a_bot_task_keeps_its_kind_and_starts_the_bot_scheduler()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await LiveRuntimeTestHost.StartAsync(ct);
        var bridge = host.Runtime.BotBridge!;
        var bot = bridge.CreateBot(new NewBotRequest(
            Name: "Auditor", AgentId: "claude", Color: "#6366F1", TemplateId: null, Soul: "Audit"));
        Assert.True(bridge.UpsertSchedule(bot.Id, new BotSchedule
        {
            Id = "sched-1",
            Title = "Digest",
            Prompt = "Summarize",
            Cron = "15 8 * * *",
        }));
        host.Runtime.RefreshExplorerSchedules();
        Assert.True(AwAppHost.Get<BotScheduler>().IsStarted);

        var state = host.Runtime.ExplorerState.Schedules;
        state.BeginEdit(Assert.Single(state.Schedules, static r => r.Title == "Digest"));
        Assert.True(state.IsBotSchedule);
        Assert.Equal("15 8 * * *", state.FormCron);
        state.FormPrompt = "Summarize the open pull requests";
        Assert.True(host.Runtime.SaveExplorerScheduleForm());

        var saved = host.Runtime.Bots.Single(b => b.Id == bot.Id).Schedules.Single(static s => s.Id == "sched-1");
        Assert.Equal(BotScheduleKinds.Custom, saved.Kind);
        Assert.Equal("15 8 * * *", saved.Cron);
        Assert.Equal("Summarize the open pull requests", saved.Prompt);
    }

    [Theory]
    [InlineData(AwScheduleFormValues.KindDaily, "25:00", AppLangResourceKind.SchedulesErrTimeInvalid)]
    [InlineData(AwScheduleFormValues.KindCron, "every monday", AppLangResourceKind.SchedulesErrCronInvalid)]
    [InlineData(AwScheduleFormValues.KindOnce, "soon", AppLangResourceKind.SchedulesErrRunAtInvalid)]
    public void An_invalid_trigger_is_reported_instead_of_replaced_by_a_default(
        string kind, string value, AppLangResourceKind expected)
    {
        var state = new AwSchedulesPanelState();
        state.BeginCreate();
        state.FormPrompt = "Do something";
        state.FormKind = kind;
        state.FormTimeOfDay = value;
        state.FormCron = value;
        state.FormRunAt = value;

        Assert.Null(state.TryReadForm());
        Assert.Equal(AppLangResources.Get(expected), state.FormError);
        Assert.True(state.IsEditing);
    }

    [Fact]
    public async Task Opening_a_run_activates_the_session_it_was_executed_in()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await LiveRuntimeTestHost.StartAsync(ct);
        var directory = await host.AddGitProjectAsync("run-repo", ct);
        var other = Path.Combine(directory, "other.md");
        await File.WriteAllTextAsync(other, "other\n", ct);
        var executed = host.Runtime.OpenFileTab(Path.Combine(directory, "README.md"));
        Assert.NotNull(executed);
        host.Runtime.OpenFileTab(other);
        Assert.NotEqual(executed!.Id, host.Runtime.ActiveProjectDock?.ActivePane?.Id);

        Assert.True(host.Runtime.OpenExplorerScheduleRun(new AwScheduleRunRow("run-1", "Completed", "09:00", SessionItemId: executed.Id)));
        Assert.Equal(executed.Id, host.Runtime.ActiveProjectDock?.ActivePane?.Id);
        Assert.False(host.Runtime.OpenExplorerScheduleRun(new AwScheduleRunRow("run-2", "Completed", "09:00", SessionItemId: "gone")));
    }
}
