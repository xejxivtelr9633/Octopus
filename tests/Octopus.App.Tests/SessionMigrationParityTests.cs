using AwAUI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Agents.Sessions;
using Octopus.App.Dialogs;
using Octopus.App.Explorer;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Xunit;

namespace Octopus.App.Tests;

public sealed class SessionMigrationParityTests
{
    [Fact]
    public void SessionMigrationDialog_selects_native_target_by_default_switches_modes_and_accounts()
    {
        using var session = AwTestApp.Fresh();
        var claude = new AgentDefinition { Id = "claude", Name = "Claude Code" };
        var codex = new AgentDefinition { Id = "codex", Name = "Codex" };
        var gemini = new AgentDefinition { Id = "gemini", Name = "Gemini CLI" };
        var info = SampleSession("claude", "s-1", "/tmp/claude-default");

        var targets = new List<AwSessionMigrationTarget>
        {
            new(gemini, [SessionMigrationKind.Handoff], []),
            new(codex, [SessionMigrationKind.Native, SessionMigrationKind.Handoff], [
                new AgentSessionAccount("/tmp/codex-default", "Default", true, []),
                new AgentSessionAccount("/tmp/codex-work", "Work", false, []),
            ]),
            new(claude, [], []),
        };

        AwSessionMigrationChoice? submitted = null;
        var cancelled = false;
        var dialog = new AwSessionMigrationDialogView
        {
            Request = new AwSessionMigrationRequest(info, "Claude Code", "Default", targets),
            OnSubmit = c => submitted = c,
            OnCancel = () => cancelled = true,
        };

        using var h = session.MountNode(dialog, new Size(480, 620));
        // Native-capable target (Codex) is preferred over Handoff-only target (Gemini).
        Assert.Equal("codex", dialog.SelectedTarget?.Agent.Id);
        Assert.True(dialog.IsNative);
        Assert.Equal("/tmp/codex-default", dialog.AccountDirectory);
        Assert.NotNull(h.FindByAttribute("data-slot", "migration-account-field"));
        Assert.Null(h.FindByAttribute("data-dialog-toggle", "migration-recent-only"));

        // Selecting Handoff-only target forces Handoff mode and reveals RecentOnly.
        dialog.SelectTarget("gemini");
        session.PumpFrames(2);
        Assert.Equal("gemini", dialog.SelectedTarget?.Agent.Id);
        Assert.True(dialog.IsHandoff);
        dialog.SetMode(AwSessionMigrationDialogView.NativeValue);
        Assert.True(dialog.IsHandoff);
        Assert.NotNull(h.FindByAttribute("data-dialog-toggle", "migration-recent-only"));
        Assert.Null(h.FindByAttribute("data-slot", "migration-account-field"));

        // Unavailable target cannot be selected.
        dialog.SelectTarget("claude");
        Assert.Equal("gemini", dialog.SelectedTarget?.Agent.Id);

        // Switch back to Codex, pick second account, switch to Handoff + RecentOnly, and submit.
        dialog.SelectTarget("codex");
        dialog.SetAccountDirectory("/tmp/codex-work");
        dialog.SetMode(AwSessionMigrationDialogView.HandoffValue);
        dialog.SetIncludeToolOutput(false);
        dialog.SetRecentOnly(true);
        Assert.True(dialog.TrySubmit());

        Assert.NotNull(submitted);
        Assert.Equal("codex", submitted!.Target.Id);
        Assert.Equal(SessionMigrationKind.Handoff, submitted.Kind);
        Assert.Equal("/tmp/codex-work", submitted.AccountDirectory);
        Assert.False(submitted.IncludeToolOutput);
        Assert.True(submitted.RecentOnly);

        dialog.OnCancel?.Invoke();
        Assert.True(cancelled);
    }

    [Fact]
    public void SessionsPanelView_migrate_button_invokes_migrate_without_resuming()
    {
        using var session = AwTestApp.Fresh();
        var info = SampleSession("claude", "s-btn", "/tmp/claude");
        var row = new AwSessionItemRow(
            SessionId: "s-btn",
            AgentId: "claude",
            Title: "Refactor auth",
            WhenText: "2m ago",
            MetaText: "12 msgs",
            SourceInfo: info);

        var state = new AwSessionsPanelState { SelectedAgentId = "claude" };
        state.Agents.Add(new AwSessionAgentRow("claude", "Claude Code", "1 session", Sessions: [row]));

        var resumed = 0;
        AwSessionItemRow? migrated = null;
        var panel = new AwSessionsPanelView
        {
            State = state,
            OnContinueSession = _ => resumed++,
            OnMigrateSession = r => migrated = r,
        };

        using var h = session.MountNode(panel, new Size(340, 480));
        h.ClickAttribute("data-action", "session-migrate");

        Assert.Same(row, migrated);
        Assert.Equal(0, resumed);
    }

    [Fact]
    public async Task Runtime_migrate_session_supports_native_handoff_and_error_dialogs()
    {
        var ct = TestContext.Current.CancellationToken;
        var fakeService = new FakeSessionService();
        using var host = await LiveRuntimeTestHost.StartAsync(
            ct,
            services => services.Replace(ServiceDescriptor.Singleton<IAgentSessionService>(fakeService)));

        var projectDir = await host.AddGitProjectAsync("migrate-repo", ct);
        var info = SampleSession("claude", "s-orig", "/tmp/claude-a");
        var row = new AwSessionItemRow(
            SessionId: "s-orig",
            AgentId: "claude",
            Title: "Migrate me",
            WhenText: "now",
            MetaText: "4 msgs",
            AccountLabel: "Account A",
            SourceInfo: info,
            WorkspacePath: projectDir);

        // 1. Native migration into another account of Claude (verifies current account is excluded and env is passed).
        fakeService.AccountsByAgent["claude"] =
        [
            new AgentSessionAccount("/tmp/claude-a", "Account A", true, []),
            new AgentSessionAccount("/tmp/claude-b", "Account B", false, []),
        ];
        fakeService.NextResult = new SessionMigrationResult(SessionMigrationKind.Native, ResumeSessionId: "s-migrated-native");

        var nativeTask = host.Runtime.MigrateExplorerSessionAsync(row, ct);
        await WaitForDialogAsync(host.Runtime.Dialogs, AwDialogKind.SessionMigration, ct);
        var req = Assert.IsType<AwSessionMigrationRequest>(host.Runtime.Dialogs.ActivePayload);
        var claudeTarget = Assert.Single(req.Targets, t => t.Agent.Id == "claude");
        Assert.DoesNotContain(claudeTarget.Accounts, a => a.Directory == "/tmp/claude-a");
        Assert.Contains(claudeTarget.Accounts, a => a.Directory == "/tmp/claude-b");
        Assert.Equal([SessionMigrationKind.Native], claudeTarget.Kinds);

        host.Runtime.Dialogs.Complete(new AwSessionMigrationChoice(
            claudeTarget.Agent,
            SessionMigrationKind.Native,
            "/tmp/claude-b",
            IncludeToolOutput: true,
            RecentOnly: false));

        var nativeResult = await nativeTask;
        Assert.NotNull(nativeResult);
        Assert.Equal("s-migrated-native", nativeResult!.ResumeSessionId);
        var openedNative = host.Runtime.ProjectService.Current!.Items
            .Last(i => i.Kind == ProjectItemKind.Agent && i.AcpSessionId == "s-migrated-native");
        Assert.Equal("/tmp/claude-b", openedNative.Launch?.Env?["CLAUDE_CONFIG_DIR"]);

        // 2. Handoff migration to Codex with RecentOnly sets RecentTurns = 8 and opens Codex tab.
        fakeService.NextResult = new SessionMigrationResult(SessionMigrationKind.Handoff, Prompt: "Continue from handoff note.");
        var handoffTask = host.Runtime.MigrateExplorerSessionAsync(row, ct);
        await WaitForDialogAsync(host.Runtime.Dialogs, AwDialogKind.SessionMigration, ct);
        var req2 = Assert.IsType<AwSessionMigrationRequest>(host.Runtime.Dialogs.ActivePayload);
        var codexTarget = Assert.Single(req2.Targets, t => t.Agent.Id == "codex");
        host.Runtime.Dialogs.Complete(new AwSessionMigrationChoice(
            codexTarget.Agent,
            SessionMigrationKind.Handoff,
            AccountDirectory: null,
            IncludeToolOutput: false,
            RecentOnly: true));

        var handoffResult = await handoffTask;
        Assert.NotNull(handoffResult);
        Assert.Equal(8, fakeService.LastRequest?.RecentTurns);
        Assert.False(fakeService.LastRequest?.IncludeToolOutput);
        Assert.Contains(host.Runtime.ProjectService.Current!.Items, i => i.AgentId == "codex");

        // 3. IOException during migration shows localized failure confirmation dialog.
        fakeService.ThrowOnMigrate = new IOException("Disk full");
        var failTask = host.Runtime.MigrateExplorerSessionAsync(row, ct);
        await WaitForDialogAsync(host.Runtime.Dialogs, AwDialogKind.SessionMigration, ct);
        host.Runtime.Dialogs.Complete(new AwSessionMigrationChoice(
            codexTarget.Agent,
            SessionMigrationKind.Handoff,
            null,
            true,
            false));
        await WaitForDialogAsync(host.Runtime.Dialogs, AwDialogKind.Confirm, ct);
        var failConfirm = Assert.IsType<AwConfirmDialogRequest>(host.Runtime.Dialogs.ActivePayload);
        Assert.Equal("Disk full", failConfirm.Message);
        host.Runtime.Dialogs.Complete(true);
        Assert.Null(await failTask);
    }

    private static AgentSessionInfo SampleSession(string agentId, string id, string accountDir) =>
        new(
            AgentId: agentId,
            AccountDirectory: accountDir,
            SessionId: id,
            Title: "Sample session",
            StartedAt: DateTimeOffset.UtcNow.AddMinutes(-5),
            UpdatedAt: DateTimeOffset.UtcNow,
            MessageCount: 6,
            Model: "claude-sonnet-4-6",
            GitBranch: "main",
            FilePath: Path.Combine(accountDir, $"{id}.jsonl"));

    private static async Task WaitForDialogAsync(AwDialogCoordinator dialogs, AwDialogKind expected, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (dialogs.ActiveKind != expected && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(5, ct);
        }

        Assert.Equal(expected, dialogs.ActiveKind);
    }

    private sealed class FakeSessionService : IAgentSessionService
    {
        public Dictionary<string, IReadOnlyList<AgentSessionAccount>> AccountsByAgent { get; } = new(StringComparer.OrdinalIgnoreCase);

        public SessionMigrationResult NextResult { get; set; } = new(SessionMigrationKind.Handoff, Prompt: "handoff");

        public Exception? ThrowOnMigrate { get; set; }

        public SessionMigrationRequest? LastRequest { get; private set; }

        public bool CanRead(string agentId) => true;

        public Task<IReadOnlyList<AgentSessionAccount>> AccountsAsync(AgentDefinition agent, CancellationToken cancellationToken = default) =>
            Task.FromResult(AccountsByAgent.TryGetValue(agent.Id, out var accounts) ? accounts : []);

        public Task<AgentSessionGroup> ListAsync(AgentDefinition agent, string projectPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AgentSessionGroup(agent, true, []));

        public Task<SessionTranscript> ReadAsync(AgentSessionInfo session, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SessionTranscript(session, []));

        public IReadOnlyList<SessionMigrationKind> MigrationKinds(string sourceAgentId, AgentDefinition target) =>
            [SessionMigrationKind.Native, SessionMigrationKind.Handoff];

        public Task<SessionMigrationResult> MigrateAsync(
            AgentSessionInfo session,
            SessionMigrationKind kind,
            SessionMigrationRequest request,
            CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            if (ThrowOnMigrate is not null)
            {
                throw ThrowOnMigrate;
            }

            return Task.FromResult(NextResult);
        }

        public Dictionary<string, string>? AccountEnvironment(
            AgentDefinition agent,
            string accountDirectory,
            IReadOnlyDictionary<string, string>? inherited) =>
            new(StringComparer.Ordinal) { ["CLAUDE_CONFIG_DIR"] = accountDirectory };
    }
}
