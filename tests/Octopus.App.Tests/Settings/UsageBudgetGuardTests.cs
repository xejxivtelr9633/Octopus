using Octopus.Core.Usage;
using Xunit;

namespace Octopus.App.Tests.Settings;

/// <summary>Regression tests for Issue #78 (hard usage budget circuit breaker, actions, bypasses, and spike alerts).</summary>
public sealed class UsageBudgetGuardTests
{
    [Fact]
    public void Issue78_HardBudgetGuard_TripsOnDailyWeeklyMonthlyAndPerAgentLimits()
    {
        var now = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var guard = new UsageBudgetGuard(
            new UsageBudgetSettings
            {
                Enabled = true,
                DailyLimitUsd = 10.0,
                WeeklyLimitUsd = 50.0,
                MonthlyLimitUsd = 150.0,
                Action = UsageBudgetActions.PauseAllAgents,
                PerAgentDailyLimits = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["codex"] = 3.0 },
            },
            clock: () => now);

        UsageBudgetStatus? trippedEvent = null;
        guard.Tripped += (_, s) => trippedEvent = s;

        // Under global daily limit, but codex crosses per-agent limit.
        guard.ReportSpend(new UsageSpendSnapshot(
            TodayUsd: 4.0,
            WeekUsd: 12.0,
            MonthUsd: 20.0,
            PerAgentTodayUsd: new Dictionary<string, double> { ["claude"] = 1.0, ["codex"] = 3.5 }));

        Assert.True(guard.CheckLaunch("claude").Allowed);
        Assert.False(guard.CheckLaunch("codex").Allowed);

        // Cross global daily limit -> trips and fires Tripped event.
        guard.ReportSpend(new UsageSpendSnapshot(TodayUsd: 10.5, WeekUsd: 18.0, MonthUsd: 25.0));
        Assert.NotNull(trippedEvent);
        Assert.True(guard.CurrentStatus.IsTripped);
        Assert.Equal("daily", guard.CurrentStatus.Scope);
        Assert.False(guard.CheckLaunch("claude").Allowed);
    }

    [Fact]
    public void Issue78_OneTimeAndTemporaryBypass_AndActions_WorkAsConfigured()
    {
        var now = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var guard = new UsageBudgetGuard(
            new UsageBudgetSettings
            {
                Enabled = true,
                DailyLimitUsd = 5.0,
                Action = UsageBudgetActions.PauseAllAgents,
            },
            clock: () => now);

        guard.ReportSpend(new UsageSpendSnapshot(TodayUsd: 6.0, WeekUsd: 6.0, MonthUsd: 6.0));
        Assert.False(guard.CheckLaunch("claude", consumeOneTimeBypass: true).Allowed);

        // One-time bypass allows exactly 1 launch, then blocks again.
        guard.GrantOneTimeBypass(1);
        Assert.True(guard.CheckLaunch("claude", consumeOneTimeBypass: true).Allowed);
        Assert.False(guard.CheckLaunch("claude", consumeOneTimeBypass: true).Allowed);

        // Temporary bypass lasts until expiry.
        guard.GrantTemporaryBypass(TimeSpan.FromMinutes(30));
        Assert.True(guard.CheckLaunch("claude").Allowed);
        now = now.AddMinutes(31);
        Assert.False(guard.CheckLaunch("claude").Allowed);

        // FallbackModel action allows launch with downgraded model override.
        guard.UpdateSettings(new UsageBudgetSettings
        {
            Enabled = true,
            DailyLimitUsd = 5.0,
            Action = UsageBudgetActions.FallbackModel,
            FallbackModelId = "claude-haiku-4-5",
        });
        var fallback = guard.CheckLaunch("claude");
        Assert.True(fallback.Allowed);
        Assert.Equal("claude-haiku-4-5", fallback.OverrideModelId);

        // PauseBackgroundOnly allows interactive turns while blocking background/delegated agents.
        guard.UpdateSettings(new UsageBudgetSettings
        {
            Enabled = true,
            DailyLimitUsd = 5.0,
            Action = UsageBudgetActions.PauseBackgroundOnly,
        });
        Assert.True(guard.CheckLaunch("claude", isBackground: false).Allowed);
        Assert.False(guard.CheckLaunch("claude", isBackground: true).Allowed);
    }

    [Fact]
    public void Issue78_SingleTurnTokenSpike_RaisesAndClearsAlert()
    {
        var guard = new UsageBudgetGuard(new UsageBudgetSettings { Enabled = true, SingleTurnSpikeMultiplier = 5.0 });
        guard.ReportTurnTokens(1000);
        guard.ReportTurnTokens(1100);
        guard.ReportTurnTokens(900);
        Assert.Null(guard.CurrentStatus.SpikeAlert);

        guard.ReportTurnTokens(15_000);
        Assert.NotNull(guard.CurrentStatus.SpikeAlert);

        guard.ClearSpikeAlert();
        Assert.Null(guard.CurrentStatus.SpikeAlert);
    }

    [Fact]
    public void Issue120_OneTimeThenTemporaryBypass_WindowExpiryLeavesNoGhostBypass()
    {
        var now = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var guard = new UsageBudgetGuard(
            new UsageBudgetSettings { Enabled = true, DailyLimitUsd = 5.0, Action = UsageBudgetActions.PauseAllAgents },
            clock: () => now);
        guard.ReportSpend(new UsageSpendSnapshot(TodayUsd: 6.0, WeekUsd: 6.0, MonthUsd: 6.0));
        Assert.True(guard.CurrentStatus.IsTripped);

        guard.GrantOneTimeBypass(1);
        Assert.Equal(1, guard.CurrentStatus.BypassRemainingRuns);

        // Latest grant wins: the temporary window discards the pending one-time run instead of freezing it.
        guard.GrantTemporaryBypass(TimeSpan.FromMinutes(30));
        Assert.Equal(0, guard.CurrentStatus.BypassRemainingRuns);
        Assert.True(guard.CheckLaunch("claude").Allowed);

        // After the window expires nothing may keep bypassing; strict blocking resumes.
        now = now.AddMinutes(31);
        Assert.False(guard.CheckLaunch("claude", consumeOneTimeBypass: true).Allowed);

        guard.ReportSpend(new UsageSpendSnapshot(TodayUsd: 6.0, WeekUsd: 6.0, MonthUsd: 6.0));
        Assert.False(guard.CurrentStatus.IsBypassActive);
        Assert.Equal(0, guard.CurrentStatus.BypassRemainingRuns);
    }

    [Fact]
    public void Issue120_OneTimeBypassGrantedDuringTempWindow_ReplacesWindowAndConsumesOnce()
    {
        var now = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var guard = new UsageBudgetGuard(
            new UsageBudgetSettings { Enabled = true, DailyLimitUsd = 5.0, Action = UsageBudgetActions.PauseAllAgents },
            clock: () => now);
        guard.ReportSpend(new UsageSpendSnapshot(TodayUsd: 6.0, WeekUsd: 6.0, MonthUsd: 6.0));

        guard.GrantTemporaryBypass(TimeSpan.FromMinutes(30));
        Assert.NotNull(guard.CurrentStatus.BypassUntilUtc);

        // Granting one-time runs cancels the window instead of stacking a hidden allowance behind it.
        guard.GrantOneTimeBypass(1);
        Assert.Null(guard.CurrentStatus.BypassUntilUtc);
        Assert.Equal(1, guard.CurrentStatus.BypassRemainingRuns);

        Assert.True(guard.CheckLaunch("claude", consumeOneTimeBypass: true).Allowed);
        Assert.False(guard.CheckLaunch("claude", consumeOneTimeBypass: true).Allowed);
    }

    [Fact]
    public void Issue120_OneTimeBypass_ExpiresWhenItsBudgetPeriodRollsOver()
    {
        var now = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var guard = new UsageBudgetGuard(
            new UsageBudgetSettings
            {
                Enabled = true,
                DailyLimitUsd = 5.0,
                WeeklyLimitUsd = 10.0,
                Action = UsageBudgetActions.PauseAllAgents,
            },
            clock: () => now);

        guard.ReportSpend(new UsageSpendSnapshot(TodayUsd: 6.0, WeekUsd: 12.0, MonthUsd: 12.0));
        Assert.Equal("daily", guard.CurrentStatus.Scope);

        guard.GrantOneTimeBypass(1);
        Assert.Equal(1, guard.CurrentStatus.BypassRemainingRuns);

        // Next day: the daily bucket resets but the rolling 7-day spend is still over budget.
        // The bypass belonged to yesterday's daily period and must not leak into the new trip.
        now = now.AddDays(1);
        guard.ReportSpend(new UsageSpendSnapshot(TodayUsd: 0.5, WeekUsd: 12.0, MonthUsd: 12.0));

        Assert.Equal("weekly", guard.CurrentStatus.Scope);
        Assert.Equal(0, guard.CurrentStatus.BypassRemainingRuns);
        Assert.False(guard.CurrentStatus.IsBypassActive);
        Assert.False(guard.CheckLaunch("claude", consumeOneTimeBypass: true).Allowed);
    }

    [Fact]
    public void Issue120_OneTimeBypassForWeeklyTrip_SurvivesWithinPeriodAndExpiresOnRollover()
    {
        var now = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero); // Monday
        var guard = new UsageBudgetGuard(
            new UsageBudgetSettings { Enabled = true, WeeklyLimitUsd = 10.0, Action = UsageBudgetActions.PauseAllAgents },
            clock: () => now);

        guard.ReportSpend(new UsageSpendSnapshot(TodayUsd: 3.0, WeekUsd: 12.0, MonthUsd: 12.0));
        Assert.Equal("weekly", guard.CurrentStatus.Scope);
        guard.GrantOneTimeBypass(1);

        // Same calendar week: the bypass is still pending.
        now = now.AddDays(3);
        guard.ReportSpend(new UsageSpendSnapshot(TodayUsd: 0.5, WeekUsd: 12.0, MonthUsd: 12.0));
        Assert.Equal(1, guard.CurrentStatus.BypassRemainingRuns);
        Assert.True(guard.CurrentStatus.IsBypassActive);

        // Next calendar week: the rolling window still trips but the bypass has expired.
        now = now.AddDays(8);
        guard.ReportSpend(new UsageSpendSnapshot(TodayUsd: 0.5, WeekUsd: 12.0, MonthUsd: 12.0));
        Assert.Equal(0, guard.CurrentStatus.BypassRemainingRuns);
        Assert.False(guard.CheckLaunch("claude", consumeOneTimeBypass: true).Allowed);
    }

    [Fact]
    public void Issue120_OneTimeBypassForMonthlyTrip_ExpiresOnMonthRollover()
    {
        var now = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var guard = new UsageBudgetGuard(
            new UsageBudgetSettings { Enabled = true, MonthlyLimitUsd = 10.0, Action = UsageBudgetActions.PauseAllAgents },
            clock: () => now);

        guard.ReportSpend(new UsageSpendSnapshot(TodayUsd: 3.0, WeekUsd: 6.0, MonthUsd: 12.0));
        Assert.Equal("monthly", guard.CurrentStatus.Scope);
        guard.GrantOneTimeBypass(1);

        // Same calendar month: still pending.
        now = now.AddDays(10);
        guard.ReportSpend(new UsageSpendSnapshot(TodayUsd: 0.5, WeekUsd: 6.0, MonthUsd: 12.0));
        Assert.Equal(1, guard.CurrentStatus.BypassRemainingRuns);

        // Next calendar month: expired even though the rolling window still trips.
        now = now.AddDays(20);
        guard.ReportSpend(new UsageSpendSnapshot(TodayUsd: 0.5, WeekUsd: 6.0, MonthUsd: 12.0));
        Assert.Equal(0, guard.CurrentStatus.BypassRemainingRuns);
        Assert.False(guard.CheckLaunch("claude", consumeOneTimeBypass: true).Allowed);
    }

    [Fact]
    public void Issue120_OneTimeBypassGrantedBeforeTrip_IsBoundToFinestEnabledPeriod()
    {
        var now = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var guard = new UsageBudgetGuard(
            new UsageBudgetSettings { Enabled = true, DailyLimitUsd = 5.0, Action = UsageBudgetActions.PauseAllAgents },
            clock: () => now);

        // Nothing is tripped, so the bypass binds to the finest enabled period: the day.
        guard.ReportSpend(new UsageSpendSnapshot(TodayUsd: 1.0, WeekUsd: 1.0, MonthUsd: 1.0));
        guard.GrantOneTimeBypass(1);
        Assert.Equal(1, guard.CurrentStatus.BypassRemainingRuns);

        now = now.AddDays(1);
        guard.ReportSpend(new UsageSpendSnapshot(TodayUsd: 6.0, WeekUsd: 7.0, MonthUsd: 7.0));
        Assert.True(guard.CurrentStatus.IsTripped);
        Assert.Equal(0, guard.CurrentStatus.BypassRemainingRuns);
        Assert.False(guard.CheckLaunch("claude", consumeOneTimeBypass: true).Allowed);
    }

    [Fact]
    public void Issue101_PerProjectLimit_TripsTargetedAndAnyProjectChecks()
    {
        var now = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var guard = new UsageBudgetGuard(
            new UsageBudgetSettings
            {
                Enabled = true,
                Action = UsageBudgetActions.PauseAllAgents,
                PerProjectDailyLimits = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
                {
                    ["/repo/app"] = 2.0,
                },
            },
            clock: () => now);

        guard.ReportSpend(new UsageSpendSnapshot(
            TodayUsd: 4.0,
            WeekUsd: 8.0,
            MonthUsd: 12.0,
            PerProjectTodayUsd: new Dictionary<string, double> { ["/repo/app"] = 2.5, ["/repo/other"] = 1.0 }));

        // Global status trips on the project over its limit, and a launch in that project is blocked while another is not.
        var status = guard.CurrentStatus;
        Assert.True(status.IsTripped);
        Assert.Equal("project", status.Scope);
        Assert.Equal("/repo/app", status.ScopeKey);
        Assert.False(guard.CheckLaunch("claude", projectPath: "/repo/app").Allowed);
        Assert.True(guard.CheckLaunch("claude", projectPath: "/repo/other").Allowed);
    }

    [Fact]
    public void Issue101_PerProjectSpend_ResolverMergesWorkspaceAndSubdirKeys()
    {
        var now = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        // Resolver mimics ProjectService.ProjectKeyOf: subdirectories and branch workspaces of a project key under its root.
        var guard = new UsageBudgetGuard(
            new UsageBudgetSettings
            {
                Enabled = true,
                Action = UsageBudgetActions.PauseAllAgents,
                PerProjectDailyLimits = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
                {
                    ["/repo/app"] = 3.0,
                },
            },
            clock: () => now,
            projectKeyResolver: dir => dir is not null
                && (dir.Equals("/repo/app", StringComparison.OrdinalIgnoreCase)
                    || dir.StartsWith("/repo/app/", StringComparison.OrdinalIgnoreCase))
                ? "/repo/app"
                : dir);

        guard.ReportSpend(new UsageSpendSnapshot(
            TodayUsd: 4.0,
            WeekUsd: 8.0,
            MonthUsd: 12.0,
            PerProjectTodayUsd: new Dictionary<string, double>
            {
                ["/repo/app/sub"] = 1.5,
                ["/repo/app-worktrees/feature"] = 1.2,
                ["/repo/app"] = 0.6,
            }));

        // The subdirectory row merges into /repo/app (1.5 + 0.6 = 2.1 < 3.0, no trip); the sibling worktree directory
        // does not start with "/repo/app/" so it stays a key of its own.
        var spend = guard.CurrentSpend.PerProjectTodayUsd;
        Assert.NotNull(spend);
        Assert.Equal(2.1, spend["/repo/app"], 5);
        Assert.Equal(1.2, spend["/repo/app-worktrees/feature"], 5);
        Assert.False(guard.CurrentStatus.IsTripped);

        // A launch anywhere under the project resolves to the project key.
        guard.ReportSpend(new UsageSpendSnapshot(
            TodayUsd: 5.0,
            WeekUsd: 9.0,
            MonthUsd: 13.0,
            PerProjectTodayUsd: new Dictionary<string, double> { ["/repo/app/deep/dir"] = 3.5 }));
        Assert.False(guard.CheckLaunch("claude", projectPath: "/repo/app/inner").Allowed);
        Assert.True(guard.CheckLaunch("claude", projectPath: "/repo/app-worktrees/feature").Allowed);
    }

    [Fact]
    public void Issue101_UnknownProjectBucket_CanCarryItsOwnLimit()
    {
        var now = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var guard = new UsageBudgetGuard(
            new UsageBudgetSettings
            {
                Enabled = true,
                Action = UsageBudgetActions.PauseAllAgents,
                PerProjectDailyLimits = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
                {
                    ["?"] = 1.0,
                },
            },
            clock: () => now);

        // Spend recorded with no working directory lands in the "?" bucket and trips its own limit.
        guard.ReportSpend(new UsageSpendSnapshot(
            TodayUsd: 1.5,
            WeekUsd: 2.0,
            MonthUsd: 3.0,
            PerProjectTodayUsd: new Dictionary<string, double> { ["?"] = 1.5 }));

        Assert.True(guard.CurrentStatus.IsTripped);
        Assert.Equal("project", guard.CurrentStatus.Scope);
        Assert.Equal("?", guard.CurrentStatus.ScopeKey);
        Assert.False(guard.CheckLaunch("claude").Allowed);
    }
}
