using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.Agents.Sessions;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Explorer.Sessions;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

/// <summary>Integration tests for Issue #102: incremental session stats persistence, context vs cumulative UI, and Sessions panel enrichment.</summary>
public sealed class SessionStatsIntegrationTests
{
    private sealed class StaticSessionService : IAgentSessionService
    {
        public AgentSessionGroup? Group { get; set; }
        public bool CanRead(string agentId) => true;
        public Task<IReadOnlyList<AgentSessionAccount>> AccountsAsync(AgentDefinition agent, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AgentSessionAccount>>([]);
        public Task<AgentSessionGroup> ListAsync(AgentDefinition agent, string projectPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(Group ?? new AgentSessionGroup(agent, true, []));
        public Task<SessionTranscript> ReadAsync(AgentSessionInfo session, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SessionTranscript(session, []));
        public IReadOnlyList<SessionMigrationKind> MigrationKinds(string sourceAgentId, AgentDefinition target) => [];
        public Task<SessionMigrationResult> MigrateAsync(AgentSessionInfo session, SessionMigrationKind kind, SessionMigrationRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Dictionary<string, string>? AccountEnvironment(AgentDefinition agent, string accountDirectory, IReadOnlyDictionary<string, string>? inherited) => null;
    }

    private sealed class NoopMigrationDialog : ISessionMigrationDialog
    {
        public Task<SessionMigrationChoice?> AskAsync(SessionMigrationFormViewModel form) => Task.FromResult<SessionMigrationChoice?>(null);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 4000, string failureMessage = "Timed out waiting for condition.")
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate() && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(15);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(predicate(), failureMessage);
    }

    [AvaloniaFact]
    public async Task Live_turns_persist_incrementally_separate_context_from_cumulative_and_surface_in_sessions_panel()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-stats-int-").FullName;
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);

        var turnIndex = 0;
        fakeFactory.ConfigureNext = session =>
        {
            session.SessionId = "sess-stats-102";
            session.PromptHandler = (s, _, _, _) =>
            {
                turnIndex++;
                if (turnIndex == 1)
                {
                    // Same ToolCallId transitions from in_progress -> completed: should count once!
                    s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate { ToolCallId = "tc-read-1", Kind = "read", Title = "Read file", Status = "in_progress" }));
                    s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate { ToolCallId = "tc-read-1", Kind = "read", Title = "Read file", Status = "completed" }));
                    s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate { ToolCallId = "tc-exec-1", Kind = "execute", Title = "Run tests", Status = "failed", ExitCode = 1 }));
                    s.Emit(new AcpUsageEvent(new AcpContextUsage { Used = 12_000, Size = 200_000, CostAmount = 0.15, CostCurrency = "USD" }));
                    s.Emit(new AcpTextDeltaEvent("assistant", "Turn 1 done.", null));
                    return Task.FromResult(new AcpPromptResult
                    {
                        StopReason = "end_turn",
                        Usage = new AcpUsage { InputTokens = 3000, OutputTokens = 800, CachedReadTokens = 1000, ThoughtTokens = 200, TotalTokens = 5000 },
                    });
                }

                s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate { ToolCallId = "tc-edit-1", Kind = "edit", Title = "Edit file", Status = "completed" }));
                s.Emit(new AcpUsageEvent(new AcpContextUsage { Used = 15_000, Size = 200_000, CostAmount = 0.42, CostCurrency = "USD" }));
                s.Emit(new AcpTextDeltaEvent("assistant", "Turn 2 done.", null));
                return Task.FromResult(new AcpPromptResult
                {
                    StopReason = "end_turn",
                    Usage = new AcpUsage { InputTokens = 4500, OutputTokens = 1200, CachedReadTokens = 1200, ThoughtTokens = 400, TotalTokens = 7300 },
                });
            };
        };

        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(tempDir, "stats-proj");
        var opener = AppHost.Get<IItemOpener>();
        var registry = AppHost.Get<ITabContentRegistry>();
        var statsStore = AppHost.Get<ISessionStatsStore>();
        var item = opener.OpenAgent("claude")!;
        var view = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1100, Height = 720, Content = view };
        window.Show();

        try
        {
            vm.EnsureStarted();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);

            // Turn 1: persists immediately as "active" without waiting for tab close.
            vm.InputText = "First turn";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.SessionTurnCount == 1);

            var afterTurn1 = statsStore.GetBySessionId("sess-stats-102");
            Assert.NotNull(afterTurn1);
            Assert.Equal("active", afterTurn1.ExitReason);
            Assert.Null(afterTurn1.EndedAt);
            Assert.Equal(1, afterTurn1.TurnCount);
            Assert.Equal(5000, afterTurn1.TotalTokens);
            Assert.Equal(2, afterTurn1.TotalToolCalls);
            Assert.Equal(1, afterTurn1.FailedToolCalls);
            Assert.Equal(0.15, afterTurn1.EstimatedCostUsd!.Value, 4);

            // Turn 2: accumulates tokens, cost, tool calls, and keeps Current Context separate from Session Cumulative.
            vm.InputText = "Second turn";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.SessionTurnCount == 2);

            Assert.True(vm.HasContextUsage);
            Assert.Contains("15k", vm.ContextUsageText);
            Assert.Contains("200k", vm.ContextUsageText);
            Assert.DoesNotContain("$0.42", vm.ContextUsageText);
            Assert.DoesNotContain("tools", vm.ContextUsageText);

            Assert.True(vm.HasSessionStats);
            Assert.Contains("12.3K tokens", vm.SessionStatsText);
            Assert.Contains("$0.42", vm.SessionStatsText);
            Assert.Contains("3 tools", vm.SessionStatsText);
            Assert.Contains("1 failed", vm.SessionStatsText);

            Assert.True(vm.HasUsageStats);
            Assert.Equal(vm.ContextUsageText, vm.UsageStatsText);
            Assert.Equal("12,300", vm.SessionTotalTokensText);
            Assert.Contains("cached", vm.SessionTokenBreakdownText);
            Assert.Equal("$0.42", vm.SessionCostText);
            Assert.Equal("3 (1 failed)", vm.SessionToolCallsText);

            var usageBadge = view.FindControl<Button>("UsageStatsBadge");
            var usageHoverCard = view.FindControl<TKCode.Arc.HoverCard>("UsageStatsHoverCard");
            var oldStatsBadge = view.FindControl<Border>("SessionStatsBadge");
            Assert.NotNull(usageBadge);
            Assert.NotNull(usageHoverCard);
            Assert.True(usageBadge.IsVisible);
            Assert.Null(oldStatsBadge);

            // The usage update makes the badge visible and invalidates the composer layout.
            window.UpdateLayout();
            Frames.Pump();
            var usageCenter = usageBadge.TranslatePoint(new Point(usageBadge.Bounds.Width / 2, usageBadge.Bounds.Height / 2), window);
            Assert.NotNull(usageCenter);
            // Arc requires motion inside the trigger so a badge appearing under a stationary pointer stays closed.
            window.MouseMove(usageCenter.Value - new Vector(1, 0));
            window.MouseMove(usageCenter.Value);
            Assert.True(usageBadge.IsPointerOver, "The pointer did not reach the usage badge.");
            // Yield to Avalonia's dispatcher loop so it can deliver the hover-intent timer.
            await WaitUntilAsync(() => usageHoverCard.IsOpen, timeoutMs: 1500, failureMessage: "Usage hover card did not open.");

            // Closing the tab finalizes EndedAt & ExitReason = completed.
            await vm.CloseAsync();
            var finalized = statsStore.GetBySessionId("sess-stats-102");
            Assert.NotNull(finalized);
            Assert.Equal("completed", finalized.ExitReason);
            Assert.NotNull(finalized.EndedAt);
            Assert.Equal(2, finalized.TurnCount);
            Assert.Equal(12_300, finalized.TotalTokens);
            Assert.Equal(3, finalized.TotalToolCalls);
            Assert.Equal(1, finalized.FailedToolCalls);
            var categories = finalized.GetToolCountsByCategory();
            Assert.Equal(1, categories["read"]);
            Assert.Equal(1, categories["execute"]);
            Assert.Equal(1, categories["edit"]);

            // Sessions panel surfaces persisted summary on the session row.
            var catalog = AppHost.Get<IAgentCatalog>();
            var claude = catalog.Find("claude")!;
            var info = new AgentSessionInfo("claude", "/tmp/acc", "sess-stats-102", "Stats Session", DateTimeOffset.UtcNow.AddMinutes(-10), DateTimeOffset.UtcNow, 4, "claude-opus-4-5", "main", "/tmp/acc/sess-stats-102.jsonl");
            var sessionService = new StaticSessionService
            {
                Group = new AgentSessionGroup(claude, true, [new AgentSessionAccount("/tmp/acc", "Default", true, [info])]),
            };
            var panel = new SessionsPanelViewModel(
                sessionService,
                catalog,
                AppHost.Get<IAgentScanner>(),
                settings,
                projects,
                opener,
                new NoopMigrationDialog(),
                AppHost.Get<IDialogService>(),
                AppHost.Get<IAppPaths>(),
                sessionStats: statsStore);
            panel.SetProject(tempDir);
            panel.IsActive = true;
            await panel.LoadAsync();
            panel.Agents[0].OpenCommand.Execute(null);

            var row = Assert.Single(Assert.Single(panel.Groups).Rows);
            Assert.True(row.HasStatsSummary);
            Assert.Contains("12.3K tokens", row.StatsSummaryText);
            Assert.Contains("$0.42", row.StatsSummaryText);
            Assert.Contains("3 tools", row.StatsSummaryText);
            Assert.Contains("1 failed", row.StatsSummaryText);
            Assert.NotNull(row.Stats);
        }
        finally
        {
            window.Close();
            vm.Dispose();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [AvaloniaFact]
    public async Task Cancelled_or_failed_turn_persists_stats_and_finalizes_corresponding_exit_reason()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-stats-err-").FullName;
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);

        fakeFactory.ConfigureNext = session =>
        {
            session.SessionId = "sess-stats-err";
            session.PromptHandler = (s, _, _, _) =>
            {
                s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate { ToolCallId = "tc-fail", Kind = "execute", Title = "Failing cmd", Status = "failed" }));
                throw new InvalidOperationException("Upstream model error");
            };
        };

        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(tempDir, "err-proj");
        var opener = AppHost.Get<IItemOpener>();
        var registry = AppHost.Get<ITabContentRegistry>();
        var statsStore = AppHost.Get<ISessionStatsStore>();
        var item = opener.OpenAgent("claude")!;
        var view = Assert.IsType<AgentGuiTabView>(registry.GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
        var window = new Window { Width = 1000, Height = 700, Content = view };
        window.Show();

        try
        {
            vm.EnsureStarted();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);

            vm.InputText = "Trigger failure";
            await vm.SendPromptAsync();
            await WaitUntilAsync(() => vm.SessionToolCalls == 1);

            var active = statsStore.GetBySessionId("sess-stats-err");
            Assert.NotNull(active);
            Assert.Equal("active", active.ExitReason);
            Assert.Equal(1, active.TotalToolCalls);
            Assert.Equal(1, active.FailedToolCalls);

            await vm.CloseAsync();
            var finalized = statsStore.GetBySessionId("sess-stats-err");
            Assert.NotNull(finalized);
            Assert.Equal("error", finalized.ExitReason);
            Assert.NotNull(finalized.EndedAt);
        }
        finally
        {
            window.Close();
            vm.Dispose();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
