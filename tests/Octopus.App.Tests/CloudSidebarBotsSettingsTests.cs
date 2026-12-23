using AwAUI;
using AwAUI.UI;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.Bots;
using Octopus.App.Bots.Live;
using Octopus.App.Bots.Remote;
using Octopus.App.Common;
using Octopus.App.Settings;
using Octopus.App.Sidebar;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Octopus.Remote.Protocol;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CloudSidebarBotsSettingsTests
{
    [Fact]
    public void SidebarState_SelectDevice_resets_session_and_filters_and_scopes_CurrentProject()
    {
        var state = new AwSidebarState();
        state.SetDevices(
            [
                new AwDeviceEntry("local", "This Mac", "Local", AwDeviceKind.Local, AwDeviceConnectionStatus.Online),
                new AwDeviceEntry("cloud-1", "Octopus Cloud", "Cloud", AwDeviceKind.Cloud, AwDeviceConnectionStatus.Online, CloudState: "running"),
                new AwDeviceEntry("cloud-empty", "Empty Cloud", "Cloud", AwDeviceKind.Cloud, AwDeviceConnectionStatus.Online, CloudState: "running"),
            ],
            activeDeviceId: "local");

        state.SetProjects(
            [
                new AwProjectChipItem("proj-local", "LocalRepo", "/tmp/local", DeviceId: "local"),
                new AwProjectChipItem("proj-cloud", "CloudRepo", "/home/octo/app", DeviceId: "cloud-1"),
            ]);
        state.SetProjectSessions(
            "proj-local",
            [new AwSessionRowItem("sess-local", "proj-local", "Claude", ProjectItemKind.Agent, AgentId: "claude")]);

        state.SelectProject("proj-local");
        state.ActiveSessionId = "sess-local";
        state.SetFilterQuery("bug");
        state.SetStatusFilter(SessionStatusFilter.Working);

        // Switching device resets ActiveSessionId, FilterQuery, and StatusFilter, and selects a project on that device.
        state.SelectDevice("cloud-1");
        Assert.Equal("cloud-1", state.ActiveDeviceId);
        Assert.Equal("proj-cloud", state.ActiveProjectId);
        Assert.Equal("proj-cloud", state.CurrentProject?.Id);
        Assert.Null(state.ActiveSessionId);
        Assert.Equal(string.Empty, state.FilterQuery);
        Assert.Equal(SessionStatusFilter.All, state.StatusFilter);

        // CurrentProject never returns a project belonging to a different device even if ActiveProjectId is stale.
        state.ActiveProjectId = "proj-local";
        Assert.Equal("proj-cloud", state.CurrentProject?.Id);

        // Switching to a device with zero projects yields null CurrentProject.
        state.SelectDevice("cloud-empty");
        Assert.Null(state.ActiveProjectId);
        Assert.Null(state.CurrentProject);

        // SetProjects and SetDevices re-validate ActiveProjectId against ActiveDeviceId.
        state.ActiveProjectId = "proj-local";
        state.SetProjects(
            [
                new AwProjectChipItem("proj-local", "LocalRepo", "/tmp/local", DeviceId: "local"),
                new AwProjectChipItem("proj-cloud", "CloudRepo", "/home/octo/app", DeviceId: "cloud-1"),
            ]);
        Assert.Null(state.ActiveProjectId);

        state.SetDevices(
            [
                new AwDeviceEntry("local", "This Mac", "Local", AwDeviceKind.Local, AwDeviceConnectionStatus.Online),
                new AwDeviceEntry("cloud-1", "Octopus Cloud", "Cloud", AwDeviceKind.Cloud, AwDeviceConnectionStatus.Online, CloudState: "running"),
            ],
            activeDeviceId: "cloud-1");
        Assert.Equal("proj-cloud", state.ActiveProjectId);
    }

    [Fact]
    public void ProjectPanelView_and_context_menus_hide_local_only_actions_for_remote_projects()
    {
        using var session = AwTestApp.Fresh();

        var localProject = new AwProjectChipItem("proj-local", "LocalRepo", "/tmp/local", DeviceId: "local");
        var cloudProject = new AwProjectChipItem("proj-cloud", "CloudRepo", "/home/octo/app", DeviceId: "cloud-1");

        // 1. Empty remote device hides local ExternalImport button; empty local device shows it.
        var emptyState = new AwSidebarState();
        emptyState.SetDevices(
            [
                new AwDeviceEntry("local", "This Mac", "Local", AwDeviceKind.Local, AwDeviceConnectionStatus.Online),
                new AwDeviceEntry("cloud-1", "Octopus Cloud", "Cloud", AwDeviceKind.Cloud, AwDeviceConnectionStatus.Online, CloudState: "running"),
            ],
            activeDeviceId: "cloud-1");
        emptyState.SetProjects([]);

        using (var emptyRemoteMount = session.MountNode(new AwProjectPanelView { State = emptyState }, new Size(280, 520)))
        {
            session.PumpFrames(2);
            Assert.Null(FindByAttr(emptyRemoteMount.Root.RootElement, "data-action", "panel-import-external"));
        }

        emptyState.SelectDevice("local");
        using (var emptyLocalMount = session.MountNode(new AwProjectPanelView { State = emptyState }, new Size(280, 520)))
        {
            session.PumpFrames(2);
            Assert.NotNull(FindByAttr(emptyLocalMount.Root.RootElement, "data-action", "panel-import-external"));
        }

        // 2. Active remote project hides Run/Test, New branch, Fan-out, and Convergence, keeping New Session.
        var state = new AwSidebarState();
        state.SetDevices(
            [
                new AwDeviceEntry("local", "This Mac", "Local", AwDeviceKind.Local, AwDeviceConnectionStatus.Online),
                new AwDeviceEntry("cloud-1", "Octopus Cloud", "Cloud", AwDeviceKind.Cloud, AwDeviceConnectionStatus.Online, CloudState: "running"),
            ],
            activeDeviceId: "cloud-1");
        state.SetProjects([localProject, cloudProject]);
        state.SetProjectWorkspaces("proj-cloud", [new AwWorkspaceGroupItem("ws-main", "main", IsDefault: true)]);
        state.SetProjectSessions(
            "proj-cloud",
            [new AwSessionRowItem("sess-1", "proj-cloud", "Cloud Agent", ProjectItemKind.Agent, AgentId: "claude", WorkspaceId: "ws-main")]);

        using (var remotePanelMount = session.MountNode(new AwProjectPanelView { State = state }, new Size(280, 520)))
        {
            session.PumpFrames(2);
            var root = remotePanelMount.Root.RootElement;
            Assert.Null(FindByAttr(root, "data-slot", "panel-run-configs-btn"));
            Assert.Null(FindByAttr(root, "data-slot", "panel-new-branch-btn"));
            Assert.Null(FindByAttr(root, "data-slot", "panel-fanout-btn"));
            Assert.Null(FindByAttr(root, "data-slot", "panel-convergence-btn"));
            Assert.NotNull(FindByAttr(root, "data-slot", "panel-new-session-btn"));
        }

        // 3. Project rail context menu disables local-only items for non-local projects.
        var localMenu = AwProjectRailView.BuildProjectContextMenuItems(state, localProject);
        var remoteMenu = AwProjectRailView.BuildProjectContextMenuItems(state, cloudProject);

        Assert.True(localMenu.Single(static i => i.Id == "project-relocate").IsEnabled);
        Assert.True(localMenu.Single(static i => i.Id == "project-sandbox").IsEnabled);
        Assert.True(localMenu.Single(static i => i.Id == "project-reveal").IsEnabled);

        Assert.False(remoteMenu.Single(static i => i.Id == "project-relocate").IsEnabled);
        Assert.False(remoteMenu.Single(static i => i.Id == "project-sandbox").IsEnabled);
        Assert.False(remoteMenu.Single(static i => i.Id == "project-reveal").IsEnabled);

        // 4. Workspace group context menu hides ws-reveal, ws-run-configs, ws-convergence for remote projects.
        var branchWorkspace = new AwWorkspaceGroupItem("ws-feat", "feat/cloud", IsDefault: false);
        var localWsMenu = AwWorkspaceGroupView.BuildWorkspaceContextMenuItems(state, branchWorkspace, isLocalProject: true);
        var remoteWsMenu = AwWorkspaceGroupView.BuildWorkspaceContextMenuItems(state, branchWorkspace, isLocalProject: false);

        Assert.Contains(localWsMenu, static i => i.Id == "ws-reveal");
        Assert.Contains(localWsMenu, static i => i.Id == "ws-run-configs");
        Assert.Contains(localWsMenu, static i => i.Id == "ws-convergence");

        Assert.DoesNotContain(remoteWsMenu, static i => i.Id == "ws-reveal");
        Assert.DoesNotContain(remoteWsMenu, static i => i.Id == "ws-run-configs");
        Assert.DoesNotContain(remoteWsMenu, static i => i.Id == "ws-convergence");
        Assert.Contains(remoteWsMenu, static i => i.Id == "ws-pin");

        // 5. Session context menu hides session-reveal-dir for remote projects while retaining copy path.
        var localRow = new AwSessionRowItem("s-local", "proj-local", "Local Session", ProjectItemKind.Agent, AgentId: "claude");
        var remoteRow = new AwSessionRowItem("s-cloud", "proj-cloud", "Cloud Session", ProjectItemKind.Agent, AgentId: "claude");

        var localRowMenu = AwItemRowView.BuildSessionContextMenuItems(state, localRow, canArrange: true);
        var remoteRowMenu = AwItemRowView.BuildSessionContextMenuItems(state, remoteRow, canArrange: true);

        Assert.Contains(localRowMenu, static i => i.Id == "session-reveal-dir");
        Assert.DoesNotContain(remoteRowMenu, static i => i.Id == "session-reveal-dir");
        Assert.Contains(remoteRowMenu, static i => i.Id == "session-copy-dir");
    }

    [Fact]
    public async Task BotRuntimeBridge_switching_to_cloud_scopes_selection_to_remote_host_and_restores_local_on_return()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.Home);

        var catalog = new AgentCatalog(session.Paths);
        var scanner = new StubAgentScanner();
        var pathComparer = new PathComparer(ignoreCase: OperatingSystem.IsMacOS() || OperatingSystem.IsWindows());
        var sidebar = new AwSidebarState();
        sidebar.SetDevices(
            [
                new AwDeviceEntry("local", "This Mac", "Local", AwDeviceKind.Local, AwDeviceConnectionStatus.Online),
                new AwDeviceEntry("cloud-1", "Octopus Cloud", "Cloud", AwDeviceKind.Cloud, AwDeviceConnectionStatus.Online, CloudState: "running"),
            ],
            activeDeviceId: "local");

        using var botStore = new JsonBotStore(session.Paths);
        var home = new BotHomeManager(new BotRootOptions(session.Paths.Home));
        var botService = new BotService(botStore, catalog, scanner, session.Settings, pathComparer, home);
        using var bridge = new AwBotRuntimeBridge(
            botService,
            botStore,
            groups: null,
            sidebarState: sidebar,
            dispatcher: session.PlatformServices.Dispatcher);
        bridge.Load();

        var localBot = bridge.CreateBot(new NewBotRequest("Local Bot", "claude", "#5B5BD6", "blank", "Local bot"));
        Assert.Equal(localBot.Id, bridge.SelectedBotId);
        Assert.Equal(localBot.Id, bridge.SelectedBot?.Id);

        bridge.RemoteBotsFetcher = (_, _) =>
        {
            IReadOnlyList<BotMessage> result =
            [
                new BotMessage
                {
                    Id = "bot-cloud-1",
                    Name = "Cloud Bot",
                    Slug = "cloud-bot",
                    AgentId = "claude",
                    HomeChatId = "chat-cloud-1",
                    Chats =
                    [
                        new BotChatMessage
                        {
                            Id = "chat-cloud-1",
                            BotId = "bot-cloud-1",
                            Kind = "home",
                            Title = "Home",
                            IsOpen = true,
                        },
                    ],
                },
            ];
            return Task.FromResult(result);
        };

        // Switching to Cloud before remote bots arrive must NOT keep local bot selected.
        sidebar.SelectDevice("cloud-1");
        bridge.SetActiveDevice("remote:cloud-1", "Octopus Cloud", isCloud: true);
        Assert.Null(bridge.SelectedBotId);
        Assert.Null(bridge.SelectedBot);

        // Once cloud bots sync, selection automatically binds to the cloud host's bot.
        var synced = await bridge.SyncActiveRemoteHostAsync(ct);
        Assert.True(synced);
        Assert.Equal("bot-cloud-1", bridge.SelectedBotId);
        Assert.Equal("bot-cloud-1", bridge.SelectedBot?.Id);
        Assert.Equal("chat-cloud-1", bridge.SelectedChatId);

        // Switching back to local restores the local bot selection.
        sidebar.SelectDevice("local");
        bridge.SetActiveDevice("local");
        Assert.Equal(localBot.Id, bridge.SelectedBotId);
        Assert.Equal(localBot.Id, bridge.SelectedBot?.Id);
    }

    [Fact]
    public void CloudBotTargetResolver_normalizes_cloud_prefix_and_does_not_misclassify_non_cloud_remote_bot()
    {
        var cloudBot = new BotDefinition
        {
            Id = "bot-cloud",
            Name = "Cloud Bot",
            HostDeviceKey = "cloud:cm_99",
        };
        var cloudTarget = CloudBotTargetResolver.Resolve(cloudBot);
        Assert.True(cloudTarget.IsCloud);
        Assert.Equal("cm_99", cloudTarget.HostDeviceId);
        Assert.Equal("cm_99", cloudTarget.MachineId);

        var cloudDevice = new AwDeviceEntry(
            "cloud:cm_42",
            "Octopus Cloud",
            "Running",
            AwDeviceKind.Cloud,
            AwDeviceConnectionStatus.Online,
            CloudState: "running");

        // A bot pinned to a non-cloud remote host must not be misclassified as Cloud even when Cloud device is active.
        var lanRemoteBot = new BotDefinition
        {
            Id = "bot-lan",
            Name = "LAN Mac Bot",
            HostDeviceKey = "remote:dev-mac-mini",
        };
        Assert.False(CloudBotTargetResolver.Resolve(lanRemoteBot, cloudDevice).IsCloud);

        // Null bot with active Cloud device resolves to that Cloud device with stripped "cloud:" prefix.
        var fromDevice = CloudBotTargetResolver.Resolve(null, cloudDevice);
        Assert.True(fromDevice.IsCloud);
        Assert.Equal("cm_42", fromDevice.HostDeviceId);
        Assert.Equal("cm_42", fromDevice.MachineId);

        // Explicit local bot without explicit activeDevice never resolves as Cloud.
        var localBot = new BotDefinition
        {
            Id = "bot-local",
            Name = "Local Bot",
            HostDeviceKey = "local",
        };
        Assert.False(CloudBotTargetResolver.Resolve(localBot).IsCloud);
    }

    [Fact]
    public void BotRightPanelView_remote_bot_files_tab_does_not_read_local_disk_or_show_reveal()
    {
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.Home);

        var catalog = new AgentCatalog(session.Paths);
        var scanner = new StubAgentScanner();
        var pathComparer = new PathComparer(ignoreCase: OperatingSystem.IsMacOS() || OperatingSystem.IsWindows());
        using var botStore = new JsonBotStore(session.Paths);
        var home = new BotHomeManager(new BotRootOptions(session.Paths.Home));
        var botService = new BotService(botStore, catalog, scanner, session.Settings, pathComparer, home);
        using var bridge = new AwBotRuntimeBridge(
            botService,
            botStore,
            groups: null,
            sidebarState: null,
            dispatcher: session.PlatformServices.Dispatcher);

        var remoteBot = new BotDefinition
        {
            Id = "bot-remote-files",
            Name = "Cloud Worker",
            Slug = "cloud-worker-isolated",
            AgentId = "claude",
            HostDeviceKey = "remote:cloud-1",
            WorkingDirectory = "/home/octo/.octopus/bots/cloud-worker-isolated",
        };

        var localWouldBeHome = home.GetHomePath(remoteBot);
        Assert.False(Directory.Exists(localWouldBeHome));

        var rightPanel = new AwBotRightPanelView
        {
            Bridge = bridge,
            Bot = remoteBot,
            CloudTargetOverride = CloudBotTarget.NotCloud,
        };

        using var handle = session.MountNode(rightPanel, new Size(360, 760));
        rightPanel.SelectTab("files");
        session.PumpFrames(2);

        var root = handle.Root.RootElement;
        Assert.NotNull(FindByAttr(root, "data-slot", "bot-files-remote-notice"));
        Assert.Null(FindByAttr(root, "data-action", "files-reveal-home"));
        Assert.Null(FindByAttr(root, "data-slot", "bot-files-tree"));
        Assert.False(Directory.Exists(localWouldBeHome));
    }

    [Fact]
    public void RemoteDeviceSettingsView_shows_hibernated_cloud_gate_when_offline()
    {
        using var session = AwTestApp.Fresh();

        var view = new AwRemoteDeviceSettingsView
        {
            HostId = "cloud-dev-1",
            DeviceName = "Octopus Cloud",
            SectionKey = "skills",
            IsOnline = false,
            IsCloud = true,
            IsHibernated = true,
            CloudMachineId = "cm_1",
        };

        using var handle = session.MountNode(view, new Size(800, 600));
        session.PumpFrames(2);

        var root = handle.Root.RootElement;
        Assert.NotNull(FindByAttr(root, "data-slot", "settings-remote-device-view"));
        Assert.NotNull(FindByAttr(root, "data-slot", "remote-device-offline-gate"));
    }

    [Fact]
    public void RemoteAgentGuiTabView_team_read_only_viewer_disables_composer_input()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwRemoteAgentGuiTabState
        {
            HostName = "Team Cloud",
            IsCloudHost = true,
            IsTeamReadOnlyViewer = true,
        };
        Assert.True(state.Session.Composer.IsInputEnabled);

        var sendCount = 0;
        var enqueueCount = 0;
        var view = new AwRemoteAgentGuiTabView
        {
            State = state,
            OnSend = _ => sendCount++,
            OnEnqueue = _ => enqueueCount++,
        };

        using var handle = session.MountNode(view, new Size(900, 680));
        session.PumpFrames(2);

        Assert.False(state.Session.Composer.IsInputEnabled);
        Assert.Equal(0, sendCount);
        Assert.Equal(0, enqueueCount);

        // Dynamically toggling IsTeamReadOnlyViewer also disables composer input.
        var dynamicState = new AwRemoteAgentGuiTabState
        {
            HostName = "Team Cloud",
            IsCloudHost = true,
            IsTeamReadOnlyViewer = false,
        };
        var dynamicView = new AwRemoteAgentGuiTabView { State = dynamicState };
        using var dynamicHandle = session.MountNode(dynamicView, new Size(900, 680));
        session.PumpFrames(2);
        Assert.True(dynamicState.Session.Composer.IsInputEnabled);

        dynamicState.IsTeamReadOnlyViewer = true;
        session.PumpFrames(2);
        Assert.False(dynamicState.Session.Composer.IsInputEnabled);
    }

    private static Element? FindByAttr(Element root, string attr, string value)
    {
        if (string.Equals(root.GetAttribute(attr), value, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindByAttr(child, attr, value) is { } match)
            {
                return match;
            }
        }

        return null;
    }

    private sealed class StubAgentScanner : IAgentScanner
    {
        public AgentScanResult Current { get; } = new();

        public bool IsScanning => false;

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);

        public AgentInstallation? Find(string agentId) => null;
    }
}
