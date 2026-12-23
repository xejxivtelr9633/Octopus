using AwAUI;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Collab;
using Octopus.App.Localization;
using Octopus.App.Shell;
using Octopus.Core.Usage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class UsageBudgetEnforcementTests
{
    [Fact]
    public async Task Blocked_prompt_is_kept_first_in_the_paused_queue_and_sent_after_allow_once()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport();
        var sent = RecordPrompts(transport);
        var guard = TrippedGuard(UsageBudgetActions.PauseAllAgents);
        await using var controller = await StartControllerAsync(session, transport, guard, ct);
        controller.PauseQueue();
        controller.EnqueuePrompt(Payload("second"));

        var result = await controller.SendPromptAsync(Payload("first"), cancellationToken: ct);

        Assert.Equal("cancelled", result.StopReason);
        Assert.Empty(sent);
        Assert.True(controller.State.QueuedPrompts.IsQueuePaused);
        Assert.Equal(["first", "second"], controller.State.QueuedPrompts.QueuedPrompts.Select(static p => p.Payload?.Text));
        Assert.Contains("12.50", controller.State.ErrorBanner, StringComparison.Ordinal);

        guard.GrantOneTimeBypass();
        await controller.ResumeQueueAsync(ct);

        // One bypass pays for one turn; the next prompt trips the breaker again and stays queued.
        Assert.Equal(["first"], sent);
        Assert.Equal(["second"], controller.State.QueuedPrompts.QueuedPrompts.Select(static p => p.Payload?.Text));
        Assert.True(controller.State.QueuedPrompts.IsQueuePaused);
    }

    [Fact]
    public async Task Background_only_action_refuses_collab_deliveries_but_not_the_user()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport();
        var sent = RecordPrompts(transport);
        await using var controller = await StartControllerAsync(session, transport, TrippedGuard(UsageBudgetActions.PauseBackgroundOnly), ct);

        var delivered = await ((ICollabSessionBridge)controller).DeliverCollabPromptAsync("from a peer", cancellationToken: ct);
        await controller.SendPromptAsync("from the user", cancellationToken: ct);

        Assert.False(delivered);
        Assert.False(controller.State.QueuedPrompts.HasQueuedPrompts);
        Assert.Equal(["from the user"], sent);
    }

    [Fact]
    public async Task Fallback_action_switches_the_model_before_the_turn_and_reports_its_tokens()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport();
        string? modelAtSend = null;
        var tokens = 100;
        transport.OnPrompt = (_, _, _, _) =>
        {
            modelAtSend = transport.LastSetModelId;
            return Task.FromResult(new AcpPromptResult { Usage = new AcpUsage { TotalTokens = tokens } });
        };
        var guard = TrippedGuard(UsageBudgetActions.FallbackModel);
        await using var controller = await StartControllerAsync(session, transport, guard, ct);

        for (var i = 0; i < 5; i++)
        {
            await controller.SendPromptAsync("work", cancellationToken: ct);
        }

        tokens = 1_000_000;
        await controller.SendPromptAsync("runaway", cancellationToken: ct);

        Assert.Equal("claude-opus-4-5", modelAtSend);
        Assert.False(string.IsNullOrEmpty(guard.CurrentStatus.SpikeAlert));
    }

    [Fact]
    public async Task Shell_banner_follows_the_guard_and_allow_once_clears_it()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await LiveRuntimeTestHost.StartAsync(ct);
        using var session = AwTestApp.Fresh();
        var guard = host.Runtime.UsageBudget;
        Assert.NotNull(guard);
        using var mounted = session.MountNode(new OctopusAwShell { Runtime = host.Runtime }, new Size(1280, 760));
        Assert.Null(mounted.FindByAttribute("data-slot", "octopus-budget-tripped-bar"));

        Trip(guard, UsageBudgetActions.PauseAllAgents);
        session.PumpFrames(3);
        Assert.NotNull(mounted.FindByAttribute("data-slot", "octopus-budget-tripped-bar"));

        mounted.ClickAttribute("data-action", "budget-allow-once");
        session.PumpFrames(3);

        Assert.True(guard.CurrentStatus.IsBypassActive);
        Assert.Null(mounted.FindByAttribute("data-slot", "octopus-budget-tripped-bar"));
    }

    [Theory]
    [InlineData("zh-CN", "今日估算消费")]
    [InlineData("en-US", "Estimated daily spend")]
    public void Reason_is_localized(string language, string expected)
    {
        try
        {
            AppLangResources.SetLanguage(language);
            var text = Common.AwUsageBudgetText.Reason(TrippedGuard(UsageBudgetActions.PauseAllAgents).CurrentStatus);
            Assert.StartsWith(expected, text, StringComparison.Ordinal);
            Assert.Contains("$12.50", text, StringComparison.Ordinal);
        }
        finally
        {
            AppLangResources.SetLanguage("zh-CN");
        }
    }

    private static UsageBudgetGuard TrippedGuard(string action)
    {
        var guard = new UsageBudgetGuard();
        Trip(guard, action);
        return guard;
    }

    private static void Trip(IUsageBudgetGuard guard, string action)
    {
        guard.UpdateSettings(new UsageBudgetSettings
        {
            Enabled = true,
            DailyLimitUsd = 10,
            Action = action,
            FallbackModelId = "claude-opus-4-5",
        });
        guard.ReportSpend(new UsageSpendSnapshot(TodayUsd: 12.5, WeekUsd: 12.5, MonthUsd: 12.5));
    }

    private static List<string> RecordPrompts(LiveAcpSessionTests.InMemoryFakeAgentTransport transport)
    {
        var sent = new List<string>();
        transport.OnPrompt = (text, _, _, _) =>
        {
            sent.Add(text);
            return Task.FromResult(new AcpPromptResult());
        };
        return sent;
    }

    private static async Task<AwAcpSessionController> StartControllerAsync(
        AwTestSession session,
        LiveAcpSessionTests.InMemoryFakeAgentTransport transport,
        IUsageBudgetGuard guard,
        CancellationToken cancellationToken)
    {
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = session.Paths.Root,
        };
        var controller = new AwAcpSessionController(state, transport) { BudgetGuard = guard };
        await controller.StartAsync(cancellationToken: cancellationToken);
        return controller;
    }

    private static AwComposerSendPayload Payload(string text) => new(
        Text: text,
        Attachments: [],
        ModeId: "default",
        CustomAgentId: null,
        ModelId: "claude-sonnet-4-5",
        PermissionId: "default",
        EffortIndex: 1,
        FastMode: false,
        ThinkingEnabled: false);
}
