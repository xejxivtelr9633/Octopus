using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Octopus.Acp.Process;
using Octopus.Agents;
using Octopus.Agents.Jobs;
using Octopus.App.Composition;
using Octopus.App.Dialogs;
using Octopus.App.Localization;
using Octopus.App.Platform;
using Octopus.App.Settings;
using Octopus.App.Settings.Agents;
using Octopus.App.Shell;
using Octopus.Core.Agents;
using Octopus.Core.Terminals;
using Octopus.Platform;
using Octopus.Storage;
using Octopus.Terminal;
using Xunit;

namespace Octopus.App.Tests;

public sealed class AgentCliUpdatesTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void Notice_opens_two_pane_agents_and_batch_update_queues_and_retries_through_job_queue()
    {
        using var session = AwTestApp.Fresh();
        var catalog = new TwoAgentCatalog();
        var scanner = new Scanner();
        var installer = new Installer(scanner);
        AwAppHost.Reset();
        AwAppHost.PlatformBackend = session.Platform;
        AwAppHost.ConfigureOverrides = services =>
        {
            services.AddSingleton<IAppPaths>(session.Paths);
            services.AddSingleton<ISettingsStore>(session.Settings);
            services.AddSingleton<IAgentCatalog>(catalog);
            services.AddSingleton<IAgentScanner>(scanner);
            services.AddSingleton<IAgentInstaller>(installer);
        };
        try
        {
            var updates = AwAppHost.Get<AgentCliUpdates>();
            var dialogs = AwAppHost.Get<AwDialogCoordinator>();
            using var handle = session.MountNode(new OctopusAwShell
            {
                AgentUpdates = updates,
                LayoutState = new LayoutCustomizerState { ShowStatusBar = true },
                ThemeService = session.ThemeService,
                Dialogs = dialogs,
            }, new Size(1152, 720));
            var root = handle.Root.RootElement;
            updates.SetWindowVisible(true);
            _ = updates.CheckAsync();
            Pump(session, () => !updates.IsBusy);
            Assert.NotNull(Find(root, "agent-cli-status"));
            Assert.NotNull(Find(root, "agent-cli-notice"));
            Click(handle, "agent-cli-open");
            session.PumpFrames(4);
            Assert.NotNull(Find(root, "settings-agents-page"));
            Assert.NotNull(Find(root, "agents-workbench"));
            Assert.False(updates.ShowNotice);
            Assert.NotNull(Find(root, "agent-cli-check"));
            Assert.NotNull(Find(root, "agent-cli-update"));
            Click(handle, "agent-cli-update-all");
            Pump(session, () => !updates.IsBusy && installer.Installed.Count == 2);
            Assert.False(dialogs.IsOpen);
            Assert.Equal(["claude", "codex"], installer.Installed.OrderBy(static x => x, StringComparer.Ordinal).ToArray());
            Assert.NotNull(Find(root, "agents-group-attention"));
            Assert.NotNull(Find(root, "agent-cli-result"));
            Assert.True(updates.Row("codex")?.IsError);
            Assert.False(updates.Row("claude")?.IsError);
            Assert.True(updates.CanUpdateAll);

            installer.After = "2.0.0";
            Click(handle, "agent-cli-update-all");
            Pump(session, () => !updates.IsBusy && updates.Count == 0);
            Assert.Equal(0, updates.Count);
            Assert.Equal(3, installer.Installed.Count);
        }
        finally
        {
            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = null;
            AwAppHost.PlatformBackend = null;
        }
    }

    [Fact]
    public void Startup_and_catchup_require_visibility_and_respect_manual_only_interval()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualClock();
        var scanner = new Scanner();
        var installer = new Installer(scanner);
        using var updates = new AgentCliUpdates(new TwoAgentCatalog(), scanner, installer, session.Settings,
            new AwDialogCoordinator(), session.PlatformServices.Dispatcher, clock);
        clock.Advance(TimeSpan.FromDays(1));
        Assert.False(updates.IsBusy);
        updates.SetWindowVisible(true);
        clock.Advance(TimeSpan.FromSeconds(14));
        session.PumpFrames();
        Assert.Equal(0, updates.Count);
        clock.Advance(TimeSpan.FromSeconds(1));
        Pump(session, () => updates.Count == 2 && !updates.IsBusy);
        Assert.True(updates.ShowNotice);
        updates.Dismiss();
        updates.SetWindowVisible(false);
        clock.Advance(TimeSpan.FromHours(2));
        session.PumpFrames();
        Assert.False(updates.IsChecking);
        Assert.Equal(2, installer.Queries);
        updates.SetWindowVisible(true);
        clock.Advance(TimeSpan.Zero);
        Pump(session, () => installer.Queries == 4 && !updates.IsBusy);
        Assert.False(updates.ShowNotice);
        installer.Target = "3.0.0";
        clock.Advance(TimeSpan.FromHours(1));
        Pump(session, () => updates.ShowNotice);
        Assert.Equal("3.0.0", updates.Row("codex")?.Target);

        // Setting UpdateCheckHours = 0 disables further automatic checks.
        session.Settings.Update(s => s.Agents.UpdateCheckHours = 0);
        session.PumpFrames();
        var queriesBefore = installer.Queries;
        clock.Advance(TimeSpan.FromHours(12));
        session.PumpFrames();
        Assert.Equal(queriesBefore, installer.Queries);

        installer.Target = null;
        _ = updates.CheckAsync();
        Pump(session, () => !updates.IsBusy);
        Assert.Equal(0, updates.Count);
        Assert.False(updates.ShowNotice);
        Assert.True(updates.Row("codex")?.CanUpdate);
    }

    [Theory]
    [InlineData("1.0.0", false)]
    [InlineData("0.9.0", false)]
    [InlineData("1.9.9", false)]
    [InlineData(null, false)]
    [InlineData("2.0.0-beta.1", false)]
    [InlineData("2.0.0", true)]
    [InlineData("2.0.1", true)]
    public async Task Only_a_verified_upgrade_reports_success_and_clears_the_adapter(string? after, bool success)
    {
        using var session = AwTestApp.Fresh();
        var scanner = new Scanner();
        var installer = new Installer(scanner) { After = after };
        var catalog = new TwoAgentCatalog();
        catalog.Definitions[0].Acp = new AgentAcpDefinition { Mode = "adapter" };
        var adapter = new AcpAdapterInstaller(session.Paths, new AcpRegistryClient(session.Paths));
        var directory = adapter.AdapterRoot("codex");
        Directory.CreateDirectory(directory);
        var dialogs = new AwDialogCoordinator();
        using var updates = new AgentCliUpdates(catalog, scanner, installer, session.Settings, dialogs, new AwUiDispatcher(null),
            TimeProvider.System, adapter);
        await updates.CheckAsync();
        var jobId = await updates.UpdateOneAsync("codex");
        Assert.NotNull(jobId);
        await updates.Queue.WaitAsync(jobId.Value, Token);
        Assert.Equal(!success, updates.Row("codex")?.IsError);
        Assert.Equal(!success, Directory.Exists(directory));
        Assert.Equal(2, scanner.ForcedScans);
        if (after == "1.9.9")
        {
            Assert.True(updates.Row("codex")?.CanUpdate);
            Assert.Contains("2.0.0", updates.Row("codex")?.Message, StringComparison.Ordinal);
        }
        if (success)
        {
            scanner.SetVersion("codex", "1.0.0");
            await updates.CheckAsync();
            Assert.Null(updates.Row("codex")?.Message);
        }
    }

    [Fact]
    public async Task A_new_target_or_launch_override_before_execution_requires_a_fresh_check()
    {
        using var session = AwTestApp.Fresh();
        var scanner = new Scanner();
        var installer = new Installer(scanner);
        var dialogs = new AwDialogCoordinator();
        using var updates = new AgentCliUpdates(new TwoAgentCatalog(), scanner, installer, session.Settings, dialogs,
            new AwUiDispatcher(null), TimeProvider.System);
        await updates.CheckAsync();
        installer.Target = "3.0.0";
        var jobId = await updates.UpdateOneAsync("codex");
        Assert.NotNull(jobId);
        var state = await updates.Queue.WaitAsync(jobId.Value, Token);
        Assert.Empty(installer.Installed);
        Assert.Equal(AgentJobFailure.Changed, state?.Failure);
        Assert.True(updates.Row("codex")?.IsError);
        Assert.False(updates.Row("codex")?.CanUpdate);

        await updates.CheckAsync();
        session.Settings.Update(s => s.Agents.Profiles["codex"] = new AgentProfile { Command = "/private/other/codex" });
        Assert.Null(updates.Row("codex"));
    }

    [Fact]
    public async Task A_permission_failure_pauses_in_needs_admin_and_scripts_never_join_the_batch()
    {
        using var session = AwTestApp.Fresh();
        var scanner = new Scanner();
        var installer = new Installer(scanner) { Script = "claude", NeedsAdmin = true };
        var dialogs = new AwDialogCoordinator();
        using var updates = new AgentCliUpdates(new TwoAgentCatalog(), scanner, installer, session.Settings, dialogs,
            new AwUiDispatcher(null), TimeProvider.System);
        await updates.CheckAsync();
        var batchId = await updates.UpdateAllAsync();
        Assert.NotNull(batchId);
        var paused = await updates.Queue.WaitAsync(batchId.Value, Token);
        Assert.Equal(AgentJobStatus.NeedsAdmin, paused?.Status);
        Assert.DoesNotContain("claude", installer.Installed);
        Assert.True(updates.Row("codex")?.NeedsAdmin);
        Assert.False(updates.CanUpdateAll);
        Assert.False(installer.Elevated);

        var retryTask = updates.ResolveNeedsAdminAsync("codex", moveToUserDirectory: false, Token);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.SettingsUpdateAsAdmin),
            Assert.IsType<AwLongTextDialogRequest>(dialogs.ActivePayload).ActionLabel);
        dialogs.Complete(true);
        var retryId = await retryTask;
        Assert.NotNull(retryId);
        var done = await updates.Queue.WaitAsync(retryId.Value, Token);
        Assert.Equal(AgentJobStatus.Succeeded, done?.Status);
        Assert.True(installer.Elevated);
        Assert.False(updates.Row("codex")?.IsError);
    }

    [Fact]
    public async Task Needs_admin_can_move_npm_agent_to_user_folder_without_elevation()
    {
        using var session = AwTestApp.Fresh();
        var scanner = new Scanner();
        var userBin = Path.Combine(AgentSearchPaths.UserPrefix(session.Paths.DataDirectory), "bin", "codex");
        var installer = new Installer(scanner) { NeedsAdmin = true, UserInstallPath = userBin };
        var dialogs = new AwDialogCoordinator();
        using var updates = new AgentCliUpdates(new TwoAgentCatalog(), scanner, installer, session.Settings, dialogs,
            new AwUiDispatcher(null), TimeProvider.System, paths: session.Paths);
        await updates.CheckAsync();
        var jobId = await updates.UpdateOneAsync("codex");
        Assert.NotNull(jobId);
        Assert.Equal(AgentJobStatus.NeedsAdmin, (await updates.Queue.WaitAsync(jobId.Value, Token))?.Status);
        Assert.True(await updates.CanMoveToUserDirectoryAsync("codex", Token));

        var movedId = await updates.ResolveNeedsAdminAsync("codex", moveToUserDirectory: true, Token);
        Assert.NotNull(movedId);
        var result = await updates.Queue.WaitAsync(movedId.Value, Token);
        Assert.Equal(AgentJobStatus.Succeeded, result?.Status);
        Assert.False(installer.Elevated);
        Assert.Equal(userBin, session.Settings.Current.Agents.ProfileOf("codex").PreferredPath);
    }

    [Fact]
    public async Task Switch_version_pins_agent_and_excludes_it_from_updates_and_notices()
    {
        using var session = AwTestApp.Fresh();
        var scanner = new Scanner();
        var installer = new Installer(scanner);
        using var updates = new AgentCliUpdates(new TwoAgentCatalog(), scanner, installer, session.Settings,
            new AwDialogCoordinator(), new AwUiDispatcher(null), TimeProvider.System);
        updates.SetWindowVisible(true);
        await updates.CheckAsync();
        Assert.Equal(2, updates.Count);

        var switchId = await updates.SwitchVersionAsync("codex", "0.9.0", Token);
        Assert.NotNull(switchId);
        var done = await updates.Queue.WaitAsync(switchId.Value, Token);
        Assert.Equal(AgentJobStatus.Succeeded, done?.Status);
        Assert.Equal(AgentUpdatePolicy.Pin, session.Settings.Current.Agents.ProfileOf("codex").UpdatePolicy);
        Assert.True(updates.IsPinned("codex"));

        await updates.CheckAsync();
        Assert.Equal(1, updates.Count);
        Assert.False(updates.HasDueUpdate("codex"));
        Assert.Equal("2.0.0", updates.AvailableVersion("codex"));
    }

    [Fact]
    public async Task Auto_update_defers_while_sessions_are_running_and_starts_when_they_close()
    {
        using var session = AwTestApp.Fresh();
        var scanner = new Scanner();
        var installer = new Installer(scanner) { After = "2.0.0" };
        var runningSessions = 1;
        Action? notifySessions = null;
        session.Settings.Update(s =>
        {
            s.Agents.DefaultUpdatePolicy = AgentUpdatePolicy.Auto;
            s.Agents.DeferUpdatesWhileRunning = true;
        });
        using var updates = new AgentCliUpdates(new TwoAgentCatalog(), scanner, installer, session.Settings,
            new AwDialogCoordinator(), new AwUiDispatcher(null), TimeProvider.System,
            activeSessions: id => id == "codex" ? runningSessions : 0,
            subscribeSessions: cb =>
            {
                notifySessions = cb;
                return new DummyDisposable();
            });
        await updates.CheckAsync();
        // claude had 0 sessions so it auto-updated immediately; codex waited for its 1 running session.
        Assert.True(updates.IsWaitingForSessions("codex"));
        Assert.Null(updates.Job("codex"));

        runningSessions = 0;
        notifySessions?.Invoke();
        var codexJob = updates.Job("codex");
        Assert.NotNull(codexJob);
        var done = await updates.Queue.WaitAsync(codexJob.Id, Token);
        Assert.Equal(AgentJobStatus.Succeeded, done?.Status);
        Assert.Equal("2.0.0", scanner.Find("codex")?.Version);
    }

    [Fact]
    public async Task Remove_requires_confirmation_and_warns_about_running_sessions()
    {
        using var session = AwTestApp.Fresh();
        var scanner = new Scanner();
        var installer = new Installer(scanner);
        var dialogs = new AwDialogCoordinator();
        using var updates = new AgentCliUpdates(new TwoAgentCatalog(), scanner, installer, session.Settings, dialogs,
            new AwUiDispatcher(null), TimeProvider.System, activeSessions: _ => 2);

        var declinedTask = updates.RemoveAsync("codex", cancellationToken: Token);
        var dialog = Assert.IsType<AwLongTextDialogRequest>(dialogs.ActivePayload);
        Assert.Contains("2", dialog.Text, StringComparison.Ordinal);
        Assert.Contains("npm uninstall -g codex", dialog.Text, StringComparison.Ordinal);
        dialogs.Complete(false);
        Assert.Null(await declinedTask);
        Assert.NotNull(scanner.Find("codex"));

        var acceptedTask = updates.RemoveAsync("codex", cancellationToken: Token);
        dialogs.Complete(true);
        var jobId = await acceptedTask;
        Assert.NotNull(jobId);
        var result = await updates.Queue.WaitAsync(jobId.Value, Token);
        Assert.Equal(AgentJobStatus.Succeeded, result?.Status);
        Assert.Null(scanner.Find("codex"));
    }

    [Fact]
    public void Two_pane_ui_displays_duplicate_copies_and_allows_switching_preferred_copy()
    {
        using var session = AwTestApp.Fresh();
        var catalog = new TwoAgentCatalog();
        var scanner = new Scanner();
        scanner.Current.Duplicates.Add(new AgentInstallation
        {
            AgentId = "codex",
            Version = "0.8.0",
            Path = "/usr/local/bin/codex",
            RealPath = "/usr/local/lib/node_modules/codex/bin/codex",
        });
        var installer = new Installer(scanner);
        using var updates = new AgentCliUpdates(catalog, scanner, installer, session.Settings,
            new AwDialogCoordinator(), session.PlatformServices.Dispatcher, TimeProvider.System);
        var page = new AwAgentsPageView
        {
            Settings = session.Settings,
            Catalog = catalog,
            Scanner = scanner,
            Installer = installer,
            Updates = updates,
        };
        using var handle = session.MountNode(page, new Size(1024, 680));
        session.PumpFrames(3);
        Assert.NotNull(Find(handle.Root.RootElement, "agent-copies-list"));
        Assert.NotNull(Find(handle.Root.RootElement, "agent-copy-use"));
        Click(handle, "agent-copy-use");
        Pump(session, () => session.Settings.Current.Agents.ProfileOf("codex").PreferredPath == "/usr/local/bin/codex");
        Assert.Equal("/usr/local/bin/codex", session.Settings.Current.Agents.ProfileOf("codex").PreferredPath);
    }

    [Fact]
    public void Agent_list_shows_enabled_agents_in_saved_order_and_disabled_ones_last()
    {
        using var session = AwTestApp.Fresh();
        session.Settings.Update(s =>
        {
            s.Agents.ListOrder = ["claude", "codex"];
            s.Agents.Profiles["claude"] = new AgentProfile { Enabled = false };
        });
        using var handle = MountAgentsPage(session, out _);
        Assert.Equal(["codex", "claude"], ListedAgentIds(handle));

        session.Settings.Update(s => s.Agents.Profiles["claude"].Enabled = true);
        using var reloaded = MountAgentsPage(session, out _);
        Assert.Equal(["claude", "codex"], ListedAgentIds(reloaded));
    }

    [Fact]
    public void Dragging_an_enabled_agent_reorders_the_list_and_saves_the_order()
    {
        using var session = AwTestApp.Fresh();
        using var handle = MountAgentsPage(session, out _);
        Assert.Equal(["codex", "claude"], ListedAgentIds(handle));

        var claude = Find(handle.Root.RootElement, "claude", "data-agent-id");
        var codex = Find(handle.Root.RootElement, "codex", "data-agent-id");
        Assert.NotNull(claude);
        Assert.NotNull(codex);
        var from = claude.GetBoundingRect();
        var to = codex.GetBoundingRect();
        var start = new Point(from.X + (from.Width * 0.5f), from.Y + (from.Height * 0.5f));
        var end = new Point(to.X + (to.Width * 0.5f), to.Y + 2f);
        SendPointer(handle, RawPointerEventType.Down, start, PointerButtons.Left);
        SendPointer(handle, RawPointerEventType.Move, new Point(start.X, start.Y - 10f), PointerButtons.Left);
        SendPointer(handle, RawPointerEventType.Move, end, PointerButtons.Left);
        session.PumpFrames(2);
        SendPointer(handle, RawPointerEventType.Up, end, PointerButtons.None);
        session.PumpFrames(3);

        Assert.Equal(["claude", "codex"], ListedAgentIds(handle));
        Assert.Equal(["claude", "codex"], session.Settings.Current.Agents.ListOrder);
    }

    [Fact]
    public void Disabled_agents_cannot_be_dragged()
    {
        using var session = AwTestApp.Fresh();
        session.Settings.Update(s => s.Agents.Profiles["claude"] = new AgentProfile { Enabled = false });
        using var handle = MountAgentsPage(session, out _);
        var claude = Find(handle.Root.RootElement, "claude", "data-agent-id");
        Assert.NotNull(claude);
        Assert.Equal("false", claude.GetAttribute("data-agent-reorder"));
    }

    private static AwMountedNodeHandle MountAgentsPage(AwTestSession session, out AgentCliUpdates updates)
    {
        var catalog = new TwoAgentCatalog();
        var scanner = new Scanner();
        var installer = new Installer(scanner);
        updates = new AgentCliUpdates(catalog, scanner, installer, session.Settings,
            new AwDialogCoordinator(), session.PlatformServices.Dispatcher, TimeProvider.System);
        var page = new AwAgentsPageView
        {
            Settings = session.Settings,
            Catalog = catalog,
            Scanner = scanner,
            Installer = installer,
            Updates = updates,
        };
        var handle = session.MountNode(page, new Size(1024, 680));
        session.PumpFrames(3);
        return handle;
    }

    private static List<string> ListedAgentIds(AwMountedNodeHandle handle)
    {
        var ids = new List<string>();
        Collect(handle.Root.RootElement);
        return ids;

        void Collect(Element node)
        {
            if (node.GetAttribute("data-slot") == "agent-list-item" && node.GetAttribute("data-agent-id") is { } id)
            {
                ids.Add(id);
            }
            foreach (var child in node.Children) Collect(child);
        }
    }

    private static void SendPointer(AwMountedNodeHandle handle, RawPointerEventType type, Point at, PointerButtons buttons)
    {
        var raw = new RawPointerEvent(type, PointerType.Mouse, 1, at, PointerButtons.Left, buttons, KeyModifiers.None,
            TimeSpan.FromMilliseconds(10));
        handle.Window.SendPointer(in raw);
    }

    [Fact]
    public async Task A_populated_startup_cache_does_not_hide_a_newly_installed_agent()
    {
        using var session = AwTestApp.Fresh();
        var tools = new WrapperTools(session.Paths.DataDirectory);
        var catalog = new TwoAgentCatalog();
        var scanner = new AgentScanner(catalog, tools, tools, tools, session.Paths, () => []);
        Directory.CreateDirectory(session.Paths.DataDirectory);
        await File.WriteAllTextAsync(Path.Combine(session.Paths.DataDirectory, "codex"), "codex", Token);
        await scanner.ScanAsync(Token);
        Assert.Single(scanner.Current.Installations);
        await File.WriteAllTextAsync(Path.Combine(session.Paths.DataDirectory, "claude"), "claude", Token);
        using var updates = new AgentCliUpdates(catalog, scanner, new Installer(new Scanner()), session.Settings,
            new AwDialogCoordinator(), new AwUiDispatcher(null), TimeProvider.System);
        await updates.CheckAsync();
        Assert.Equal(2, updates.Count);
        Assert.Equal("2.0.0", updates.Row("claude")?.Target);
    }

    [Fact]
    public async Task A_manual_upgrade_freshly_probes_an_unchanged_wrapper_and_keeps_other_cached_versions()
    {
        using var session = AwTestApp.Fresh();
        var paths = session.Paths;
        Directory.CreateDirectory(paths.DataDirectory);
        var tools = new WrapperTools(paths.DataDirectory);
        await File.WriteAllTextAsync(Path.Combine(paths.DataDirectory, "codex"), "stable wrapper", Token);
        await File.WriteAllTextAsync(Path.Combine(paths.DataDirectory, "claude"), "stable wrapper", Token);
        var catalog = new TwoAgentCatalog();
        var scanner = new AgentScanner(catalog, tools, tools, tools, paths, () => []);
        await scanner.ScanAsync(Token);
        var installer = new Installer(new Scanner()) { Target = null, InstalledAction = () => tools.CodexVersion = "2.0.0" };
        var dialogs = new AwDialogCoordinator();
        using var updates = new AgentCliUpdates(catalog, scanner, installer, session.Settings, dialogs,
            new AwUiDispatcher(null), TimeProvider.System);
        await updates.CheckAsync();
        Assert.False(updates.CanUpdateAll);
        var jobId = await updates.UpdateOneAsync("codex");
        Assert.NotNull(jobId);
        var result = await updates.Queue.WaitAsync(jobId.Value, Token);
        Assert.Equal(AgentJobStatus.Succeeded, result?.Status);
        Assert.Equal("2.0.0", scanner.Find("codex")?.Version);
        Assert.Equal(1, tools.OtherProbes);
        Assert.False(updates.Row("codex")?.IsError);
    }

    [Fact]
    public void Remote_agent_settings_never_show_local_update_actions()
    {
        using var session = AwTestApp.Fresh();
        var scanner = new Scanner();
        var installer = new Installer(scanner);
        var catalog = new TwoAgentCatalog();
        using var updates = new AgentCliUpdates(catalog, scanner, installer, session.Settings,
            new AwDialogCoordinator(), session.PlatformServices.Dispatcher, TimeProvider.System);
        var settings = new AwSettingsView
        {
            Settings = session.Settings,
            ThemeService = session.ThemeService,
            AgentCatalog = catalog,
            AgentUpdates = updates,
            InitialSection = "agents",
        };
        using var handle = session.MountNode(settings, new Size(1152, 720));
        Assert.NotNull(Find(handle.Root.RootElement, "agent-cli-check"));
        settings.SelectDevice(AwSettingsDeviceOption.RemoteKey("offline"));
        session.PumpFrames();
        Assert.NotNull(Find(handle.Root.RootElement, "settings-remote-context-bar"));
        Assert.Null(Find(handle.Root.RootElement, "agent-cli-check"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_individual_script_confirms_and_runs_once_in_the_terminal_and_cancellation_cannot_report_success(bool cancel)
    {
        using var session = AwTestApp.Fresh();
        var scanner = new Scanner();
        var installer = new Installer(scanner) { Script = "codex", CanElevateInBackground = false };
        var dialogs = new AwDialogCoordinator();
        var terminal = new TestTerminal();
        using var updates = new AgentCliUpdates(new TwoAgentCatalog(), scanner, installer, session.Settings, dialogs,
            session.PlatformServices.Dispatcher, TimeProvider.System, planner: terminal, terminals: terminal);
        using var handle = session.MountNode(new AwModalDialogHost { Coordinator = dialogs }, new Size(1024, 680));
        _ = updates.CheckAsync();
        Pump(session, () => !updates.IsBusy);
        _ = updates.UpdateOneAsync("codex");
        Assert.Equal(0, terminal.Starts);
        Assert.Contains("npm", Assert.IsType<AwLongTextDialogRequest>(dialogs.ActivePayload).Text, StringComparison.Ordinal);
        dialogs.Complete(true);
        Pump(session, () => terminal.Starts > 0);
        Assert.Equal(AwDialogKind.AgentUpdateTerminal, dialogs.ActiveKind);
        if (cancel)
        {
            dialogs.Cancel();
        }
        else
        {
            scanner.SetVersion("codex", "2.0.0");
            terminal.Exit();
        }
        Pump(session, () => !updates.IsBusy && terminal.Disposed);
        Assert.Equal(1, terminal.Starts);
        Assert.Empty(installer.Installed);
        Assert.False(dialogs.IsOpen);
        if (cancel) Assert.Equal(AgentJobStatus.Cancelled, updates.Job("codex")?.Status);
        else Assert.False(updates.Row("codex")?.IsError);
    }

    private static void Pump(AwTestSession session, Func<bool> ready)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (!ready() && elapsed.Elapsed < TimeSpan.FromSeconds(10))
        {
            session.PumpFrames();
            Thread.Yield();
        }
        Assert.True(ready());
        session.PumpFrames(3);
    }

    private static Element? Find(Element root, string value, string attribute = "data-slot")
    {
        if (root.GetAttribute(attribute) == value) return root;
        foreach (var child in root.Children)
        {
            if (Find(child, value, attribute) is { } match) return match;
        }
        return null;
    }

    private static void Click(AwMountedNodeHandle handle, string value, string attribute = "data-slot")
    {
        var element = Find(handle.Root.RootElement, value, attribute);
        Assert.NotNull(element);
        var rect = element.GetBoundingRect();
        var center = new Point(rect.X + (rect.Width * 0.5f), rect.Y + (rect.Height * 0.5f));
        var down = new RawPointerEvent(RawPointerEventType.Down, PointerType.Mouse, 1, center,
            PointerButtons.Left, PointerButtons.Left, KeyModifiers.None, TimeSpan.FromMilliseconds(10));
        var up = new RawPointerEvent(RawPointerEventType.Up, PointerType.Mouse, 1, center,
            PointerButtons.Left, PointerButtons.None, KeyModifiers.None, TimeSpan.FromMilliseconds(20));
        handle.Window.SendPointer(in down);
        handle.Window.SendPointer(in up);
    }

    private sealed class DummyDisposable : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class TestTerminal : ITerminalLaunchPlanner, ITerminalConnectionFactory, ITerminalConnection
    {
        private readonly TaskCompletionSource<TerminalExit> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ProcessId => 42;
        public Task<TerminalExit> Exited => _exit.Task;
        public int Starts { get; private set; }
        public bool Disposed { get; private set; }

        public LaunchSpec PlanAgent(AgentCommand command, string? workingDirectory, string? shellPath = null) =>
            new(command.Executable, command.Arguments, workingDirectory, command.Environment);

        public LaunchSpec PlanShell(string? workingDirectory, string? shellPath = null) => throw new NotSupportedException();
        public LaunchSpec PlanRemoteShell(string host, string? remoteDirectory, string? shellPath = null, IReadOnlyList<string>? sshOptions = null) =>
            throw new NotSupportedException();
        public LaunchSpec PlanMoshShell(string host, string? remoteDirectory) => throw new NotSupportedException();
        public LaunchSpec PlanTelnet(string host, int? port) => throw new NotSupportedException();

        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows)
        {
            Starts++;
            return this;
        }

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Exited.WaitAsync(cancellationToken);
            yield break;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight) => ValueTask.CompletedTask;
        public ValueTask SignalAsync(TerminalSignal signal) => ValueTask.CompletedTask;
        public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>(null);
        public void Exit() => _exit.TrySetResult(new TerminalExit(0, null));

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            Exit();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Scanner : IAgentScanner
    {
        public AgentScanResult Current { get; } = new()
        {
            ScannedAt = DateTimeOffset.UnixEpoch,
            Installations =
            [
                new() { AgentId = "codex", Version = "1.0.0", Path = "/bin/codex" },
                new() { AgentId = "claude", Version = "1.0.0", Path = "/bin/claude" },
            ],
        };

        public int ForcedScans { get; private set; }
        public bool IsScanning => false;
        public event EventHandler? Changed;
        public AgentInstallation? Find(string agentId) => Current.Installations.Find(i => i.AgentId == agentId);
        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);

        public Task<AgentScanResult> ScanForUpgradeAsync(string agentId, CancellationToken cancellationToken = default)
        {
            ForcedScans++;
            Changed?.Invoke(this, EventArgs.Empty);
            return Task.FromResult(Current);
        }

        public void SetVersion(string id, string? version)
        {
            if (Current.Installations.Find(i => i.AgentId == id) is { } existing) existing.Version = version;
            Changed?.Invoke(this, EventArgs.Empty);
        }

        public void Remove(string id)
        {
            Current.Installations.RemoveAll(i => i.AgentId == id);
            Changed?.Invoke(this, EventArgs.Empty);
        }

        public void AddCopy(string id, string version, string path)
        {
            Current.Duplicates.Add(new AgentInstallation { AgentId = id, Version = version, Path = path });
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private sealed class Installer(Scanner scanner) : IAgentInstaller
    {
        private int _queries;
        public int Queries => Volatile.Read(ref _queries);
        public List<string> Installed { get; } = [];
        public Action? InstalledAction { get; init; }
        public string? Target { get; set; } = "2.0.0";
        public string? After { get; set; } = "1.0.0";
        public string? Script { get; init; }
        public bool NeedsAdmin { get; init; }
        public string? UserInstallPath { get; init; }
        public bool Elevated { get; private set; }
        public bool CanElevateInBackground { get; init; } = true;

        public Task<AgentInstallPlan?> PlanAsync(AgentDefinition definition, CancellationToken cancellationToken = default) =>
            PlanAsync(definition.Id, definition.Detect.InstallHints, cancellationToken);

        public Task<AgentInstallPlan?> PlanAsync(string id, IReadOnlyList<AgentInstallHint> hints, CancellationToken cancellationToken = default) =>
            Task.FromResult<AgentInstallPlan?>(new AgentInstallPlan(id, hints[0], "npm", "sh", ["-c", hints[0].Command])
            {
                IsScript = id == Script,
            });

        public Task<AgentInstallPlan?> PlanVersionAsync(
            AgentDefinition definition, AgentInstallation installation, string version, CancellationToken cancellationToken = default) =>
            Task.FromResult<AgentInstallPlan?>(new AgentInstallPlan(
                definition.Id,
                new AgentInstallHint { Kind = "npm", Command = $"npm i -g {definition.Id}@{version}" },
                "npm", "sh", ["-c", $"npm i -g {definition.Id}@{version}"]));

        public Task<AgentInstallPlan?> PlanRemoveAsync(
            AgentDefinition definition, AgentInstallation installation, CancellationToken cancellationToken = default) =>
            Task.FromResult<AgentInstallPlan?>(new AgentInstallPlan(
                definition.Id,
                new AgentInstallHint { Kind = "npm", Command = $"npm uninstall -g {definition.Id}" },
                "npm", "sh", ["-c", $"npm uninstall -g {definition.Id}"]));

        public Task<AgentInstallPlan?> PlanUserInstallAsync(
            AgentDefinition definition, string? version = null, CancellationToken cancellationToken = default) =>
            UserInstallPath is null
                ? Task.FromResult<AgentInstallPlan?>(null)
                : Task.FromResult<AgentInstallPlan?>(new AgentInstallPlan(
                    definition.Id,
                    new AgentInstallHint { Kind = "npm", Command = $"npm i -g {definition.Id}@latest --prefix user" },
                    "npm", "sh", ["-c", $"npm i -g {definition.Id}@latest --prefix user"]));

        public Task<string?> CheckLatestVersionAsync(AgentDefinition definition, AgentInstallation? installation = null,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _queries);
            return Task.FromResult(Target);
        }

        public Task<AgentInstallResult> InstallAsync(AgentInstallPlan plan, CancellationToken cancellationToken = default)
        {
            Installed.Add(plan.AgentId);
            if (plan.CommandLine.Contains("--prefix user", StringComparison.Ordinal) && UserInstallPath is not null)
            {
                scanner.AddCopy(plan.AgentId, Target ?? "2.0.0", UserInstallPath);
                return Task.FromResult(new AgentInstallResult(true, ""));
            }
            if (plan.CommandLine.Contains("uninstall", StringComparison.Ordinal))
            {
                scanner.Remove(plan.AgentId);
                return Task.FromResult(new AgentInstallResult(true, ""));
            }
            if (plan.CommandLine.Contains('@', StringComparison.Ordinal)
                && !plan.CommandLine.EndsWith("@latest", StringComparison.Ordinal))
            {
                var ver = plan.CommandLine[(plan.CommandLine.LastIndexOf('@') + 1)..];
                scanner.SetVersion(plan.AgentId, ver);
                return Task.FromResult(new AgentInstallResult(true, ""));
            }
            if (NeedsAdmin) return Task.FromResult(new AgentInstallResult(false, "EACCES", true));
            scanner.SetVersion(plan.AgentId, plan.AgentId == "codex" ? After : Target);
            InstalledAction?.Invoke();
            return Task.FromResult(new AgentInstallResult(true, ""));
        }

        public Task<AgentInstallResult> InstallElevatedAsync(AgentInstallPlan plan, CancellationToken cancellationToken = default)
        {
            Elevated = true;
            scanner.SetVersion(plan.AgentId, Target);
            return Task.FromResult(new AgentInstallResult(true, ""));
        }

        public AgentCommand BuildTerminalCommand(AgentInstallPlan plan, bool elevated) =>
            new(plan.Shell, plan.ShellArguments, new Dictionary<string, string>());
    }

    private sealed class ManualClock : TimeProvider
    {
        private readonly List<ClockTimer> _timers = [];
        private DateTimeOffset _now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            var timer = new ClockTimer(_now + dueTime, () => callback(state));
            _timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan duration)
        {
            _now += duration;
            foreach (var timer in _timers.Where(t => t.Due <= _now).ToArray())
            {
                _timers.Remove(timer);
                timer.Fire();
            }
        }
    }

    private sealed class ClockTimer(DateTimeOffset due, Action callback) : ITimer
    {
        private bool _disposed;
        public DateTimeOffset Due => due;
        public void Fire()
        {
            if (!_disposed) callback();
        }
        public bool Change(TimeSpan dueTime, TimeSpan period) => false;
        public void Dispose() => _disposed = true;
        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class WrapperTools(string directory) : IExecutableLocator, IProcessRunner, ILoginEnvironment
    {
        private int _otherProbes;
        public string CodexVersion { get; set; } = "1.0.0";
        public int OtherProbes => Volatile.Read(ref _otherProbes);

        public IReadOnlyList<string> FindAll(string name, string? pathVariable) =>
            name is "codex" or "claude" && File.Exists(Path.Combine(directory, name)) ? [Path.Combine(directory, name)] : [];

        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["PATH"] = directory });

        public Task<ProcessResult> RunAsync(string fileName, IEnumerable<string> arguments,
            IReadOnlyDictionary<string, string>? environment = null, string? workingDirectory = null,
            TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            if (Path.GetFileName(fileName) == "codex") return Task.FromResult(new ProcessResult(0, CodexVersion, "", false));
            Interlocked.Increment(ref _otherProbes);
            return Task.FromResult(new ProcessResult(0, "1.0.0", "", false));
        }
    }

    private sealed class TwoAgentCatalog : IAgentCatalog
    {
        public IReadOnlyList<AgentDefinition> Definitions { get; } = [Definition("codex"), Definition("claude")];
        public event EventHandler? Changed { add { } remove { } }
        public AgentDefinition? Find(string agentId) => Definitions.FirstOrDefault(d => d.Id == agentId);
        public void Reload() { }

        private static AgentDefinition Definition(string id) => new()
        {
            Id = id,
            Name = id,
            Detect = new AgentDetect
            {
                Executables = [id],
                VersionArgs = ["--version"],
                InstallHints = [new AgentInstallHint { Kind = "npm", Command = "npm i -g " + id }],
            },
        };
    }
}
