using System.Text;
using AwA.Arc;
using AwAUI;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Agents;
using Octopus.App.Bots;
using Octopus.App.Bots.Live;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Runtime;
using Octopus.App.Sidebar;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Security;
using Octopus.Remote.Protocol;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class BotsAndSidebarIssueFixesTests
{
    [Fact]
    public void ProjectGroupView_expanded_header_shows_icon_only_and_preserves_tooltip()
    {
        using var session = AwTestApp.Fresh();

        var group = new AwProjectGroupItem("grp-cloud", "Cloud Ops", "#0EA5E9", IsExpanded: true);
        var members = new List<AwProjectChipItem>
        {
            new("p1", "Alpha", "/tmp/alpha", GroupId: "grp-cloud"),
            new("p2", "Apex", "/tmp/apex", GroupId: "grp-cloud"),
        };

        var expandedHost = new Div
        {
            Class = "octopus-rail-column",
            Children =
            [
                new Div
                {
                    Class = "octopus-rail-entries-stack",
                    Children =
                    [
                        new AwProjectGroupView
                        {
                            Group = group,
                            Members = members,
                            MotionLevelOverride = static () => ArcMotionLevel.Reduced,
                        },
                    ],
                },
            ],
        };

        using (var mounted = session.MountNode(expandedHost, new Size(64, 420)))
        {
            session.PumpFrames(2);
            var root = mounted.Root.RootElement;
            var header = Assert.IsAssignableFrom<Element>(FindByAttr(root, "data-rail-group-header", "grp-cloud"));
            Assert.Null(FindByAttr(header, "data-slot", "rail-group-header-label"));
            Assert.Equal(string.Empty, CollectText(header));
            Assert.Contains("Cloud Ops", header.GetAttribute("title") ?? string.Empty, StringComparison.Ordinal);
            Assert.Contains("Cloud Ops", header.GetAttribute("aria-label") ?? string.Empty, StringComparison.Ordinal);
        }

        // Collapsed state keeps the compact 2x2 preview tile without any header label.
        var collapsedHost = new Div
        {
            Class = "octopus-rail-column",
            Children =
            [
                new Div
                {
                    Class = "octopus-rail-entries-stack",
                    Children =
                    [
                        new AwProjectGroupView
                        {
                            Group = group with { IsExpanded = false },
                            Members = members,
                            MotionLevelOverride = static () => ArcMotionLevel.Reduced,
                        },
                    ],
                },
            ],
        };

        using (var collapsedMounted = session.MountNode(collapsedHost, new Size(64, 420)))
        {
            session.PumpFrames(2);
            var root = collapsedMounted.Root.RootElement;
            Assert.NotNull(FindByAttr(root, "data-rail-group-folder", "grp-cloud"));
            Assert.Null(FindByAttr(root, "data-rail-group-header", "grp-cloud"));
            Assert.Null(FindByAttr(root, "data-slot", "rail-group-header-label"));
        }
    }

    [Fact]
    public void ProjectRailView_distinguishes_multiple_expanded_groups_via_header_tooltips()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwSidebarState();
        state.SetProjects(
            [
                new AwProjectChipItem("p1", "Alpha", "/tmp/work/alpha", GroupId: "grp-work"),
                new AwProjectChipItem("p2", "Atlas", "/tmp/personal/atlas", GroupId: "grp-personal"),
            ],
            [
                new AwProjectGroupItem("grp-work", "Work", "#0EA5E9", IsExpanded: true),
                new AwProjectGroupItem("grp-personal", "Personal", "#10B981", IsExpanded: true),
            ]);

        using var mounted = session.MountNode(new AwProjectRailView { State = state }, new Size(64, 480));
        session.PumpFrames(3);

        var root = mounted.Root.RootElement;
        var workHeader = Assert.IsType<Element>(FindByAttr(root, "data-rail-group-header", "grp-work"));
        var personalHeader = Assert.IsType<Element>(FindByAttr(root, "data-rail-group-header", "grp-personal"));

        Assert.Equal(string.Empty, CollectText(workHeader));
        Assert.Equal(string.Empty, CollectText(personalHeader));
        Assert.Contains("Work", workHeader.GetAttribute("title") ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("Personal", personalHeader.GetAttribute("title") ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BotPanelView_switching_to_octopus_cloud_syncs_displays_cloud_bots_host_filter_and_attribution()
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
                new AwDeviceEntry(
                    "cloud-dev-1",
                    "Octopus Cloud",
                    "Cloud",
                    AwDeviceKind.Cloud,
                    AwDeviceConnectionStatus.Online,
                    CloudState: "running"),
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

        bridge.CreateBot(new NewBotRequest("Local Alpha", "claude", "#5B5BD6", "blank", "Local bot 1"));
        bridge.CreateBot(new NewBotRequest("Local Beta", "codex", "#16A34A", "blank", "Local bot 2"));

        bridge.RemoteBotsFetcher = (hostId, _) =>
        {
            Assert.Equal("cloud-dev-1", hostId);
            IReadOnlyList<BotMessage> result =
            [
                new BotMessage
                {
                    Id = "bot-cloud-1",
                    Name = "Cloud Deploy Bot",
                    Slug = "cloud-deploy-bot",
                    AgentId = "claude",
                    Color = "#0284C7",
                    HomePath = "/home/octo/.octopus/bots/cloud-deploy-bot",
                    HomeChatId = "chat-cloud-home",
                    Chats =
                    [
                        new BotChatMessage
                        {
                            Id = "chat-cloud-home",
                            BotId = "bot-cloud-1",
                            Kind = "home",
                            Title = "Home Chat",
                            AgentId = "claude",
                            IsOpen = true,
                        },
                    ],
                },
            ];
            return Task.FromResult(result);
        };

        var panel = new AwBotPanelView { Bridge = bridge };
        using var mounted = session.MountNode(panel, new Size(260, 720));
        session.PumpFrames(2);

        var root = mounted.Root.RootElement;
        Assert.Null(FindByAttr(root, "data-slot", "bot-panel-host-filter"));
        Assert.Equal("2", FindByAttr(root, "data-slot", "bot-panel-view")!.GetAttribute("data-bot-count"));

        // Switch active device to Octopus Cloud and sync remote bots.
        sidebar.SelectDevice("cloud-dev-1");
        bridge.SetActiveDevice("remote:cloud-dev-1", "Octopus Cloud", isCloud: true);
        var synced = await bridge.SyncActiveRemoteHostAsync(ct);
        session.PumpFrames(3);

        Assert.True(synced);
        Assert.Equal("3", FindByAttr(root, "data-slot", "bot-panel-view")!.GetAttribute("data-bot-count"));
        Assert.NotNull(FindByAttr(root, "data-slot", "bot-panel-host-filter"));
        Assert.Null(FindByAttr(root, "data-slot", "bot-panel-remote-sync-banner"));

        var cloudBotNode = Assert.IsType<Element>(FindByAttr(root, "data-bot-id", "bot-cloud-1"));
        var cloudNodeText = CollectText(cloudBotNode);
        Assert.Contains("Cloud Deploy Bot", cloudNodeText, StringComparison.Ordinal);
        Assert.Contains("Octopus Cloud", cloudNodeText, StringComparison.Ordinal);

        // Cloud bot belonging to the active cloud host is prioritized ahead of local bots.
        var renderedBotIds = CollectBotNodeIds(root);
        Assert.Equal("bot-cloud-1", renderedBotIds[0]);

        // Selecting a remote bot preserves its selection without polluting local bots.json persistence.
        bridge.SelectBot("bot-cloud-1");
        Assert.Equal("bot-cloud-1", bridge.SelectedBotId);
        Assert.Equal("chat-cloud-home", bridge.SelectedChatId);
        Assert.Equal(2, botService.Bots.Count);
    }

    [Fact]
    public async Task BotPanelView_surfaces_error_banner_and_retry_recovers_cloud_bots_when_fetch_fails()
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
                new AwDeviceEntry(
                    "cloud-dev-2",
                    "Octopus Cloud",
                    "Cloud",
                    AwDeviceKind.Cloud,
                    AwDeviceConnectionStatus.Online,
                    CloudState: "running"),
            ],
            activeDeviceId: "cloud-dev-2");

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
        bridge.CreateBot(new NewBotRequest("Local Helper", "claude", "#5B5BD6", "blank", "Local bot"));

        var failFetch = true;
        bridge.RemoteBotsFetcher = (_, _) =>
        {
            if (failFetch)
            {
                return Task.FromException<IReadOnlyList<BotMessage>>(new IOException("Cloud relay timed out"));
            }

            IReadOnlyList<BotMessage> recovered =
            [
                new BotMessage
                {
                    Id = "bot-cloud-recovered",
                    Name = "Cloud Ops Bot",
                    Slug = "cloud-ops-bot",
                    AgentId = "codex",
                    Color = "#0EA5E9",
                    HomeChatId = "chat-cloud-ops",
                    Chats =
                    [
                        new BotChatMessage
                        {
                            Id = "chat-cloud-ops",
                            BotId = "bot-cloud-recovered",
                            Kind = "home",
                            Title = "Home Chat",
                            IsOpen = true,
                        },
                    ],
                },
            ];
            return Task.FromResult(recovered);
        };

        bridge.SetActiveDevice("remote:cloud-dev-2", "Octopus Cloud", isCloud: true);
        var firstAttempt = await bridge.SyncActiveRemoteHostAsync(ct);
        Assert.False(firstAttempt);

        var panel = new AwBotPanelView { Bridge = bridge };
        using var mounted = session.MountNode(panel, new Size(260, 720));
        session.PumpFrames(2);

        var root = mounted.Root.RootElement;
        Assert.NotNull(FindByAttr(root, "data-slot", "bot-panel-host-filter"));
        var banner = Assert.IsType<Element>(FindByAttr(root, "data-slot", "bot-panel-remote-sync-banner"));
        Assert.Equal("error", banner.GetAttribute("data-sync-state"));
        var bannerText = CollectText(banner);
        Assert.Contains("Octopus Cloud", bannerText, StringComparison.Ordinal);
        Assert.Contains("Cloud relay timed out", bannerText, StringComparison.Ordinal);
        Assert.NotNull(FindByAttr(banner, "data-slot", "bot-panel-remote-retry-btn"));

        // Retry after transient failure recovers the cloud bots and clears the error banner.
        failFetch = false;
        var retried = await bridge.RetryRemoteHostSyncAsync("cloud-dev-2", ct);
        session.PumpFrames(3);

        Assert.True(retried);
        Assert.Null(FindByAttr(root, "data-slot", "bot-panel-remote-sync-banner"));
        var recoveredNode = Assert.IsType<Element>(FindByAttr(root, "data-bot-id", "bot-cloud-recovered"));
        Assert.Contains("Cloud Ops Bot", CollectText(recoveredNode), StringComparison.Ordinal);
        Assert.Contains("Octopus Cloud", CollectText(recoveredNode), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkbenchRuntime_switching_active_device_to_cloud_triggers_remote_bot_sync_and_merges_bots()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.CacheDirectory);
        Directory.CreateDirectory(session.Paths.Home);

        var realOctopus = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".octopus");
        Assert.False(session.Paths.DataDirectory.StartsWith(realOctopus, StringComparison.OrdinalIgnoreCase));

        try
        {
            AwAppHost.Reset();
            AwAppHost.PlatformBackend = null;
            AwAppHost.ConfigureOverrides = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAppPaths>(session.Paths));
                services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(session.Paths)));
                services.Replace(ServiceDescriptor.Singleton(new UserHome(session.Paths.Home)));
                services.Replace(ServiceDescriptor.Singleton(new AgentCustomizationService(session.Paths.Home)));
            };

            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);

            var botBridge = Assert.IsType<AwBotRuntimeBridge>(runtime.BotBridge);
            var localBot = botBridge.CreateBot(new NewBotRequest("Local Builder", "claude", "#5B5BD6", "blank", "Local bot"));

            var fetchedHostIds = new List<string>();
            botBridge.RemoteBotsFetcher = (hostId, _) =>
            {
                fetchedHostIds.Add(hostId);
                IReadOnlyList<BotMessage> cloudBots =
                [
                    new BotMessage
                    {
                        Id = "bot-cloud-reviewer",
                        Name = "Cloud Reviewer",
                        Slug = "cloud-reviewer",
                        AgentId = "claude",
                        Color = "#0284C7",
                        HomePath = "/home/octo/workspace/.bots/cloud-reviewer",
                        HomeChatId = "chat-cloud-reviewer-home",
                        Chats =
                        [
                            new BotChatMessage
                            {
                                Id = "chat-cloud-reviewer-home",
                                BotId = "bot-cloud-reviewer",
                                Kind = "home",
                                Title = "Home Chat",
                                IsOpen = true,
                            },
                        ],
                    },
                ];
                return Task.FromResult(cloudBots);
            };

            runtime.SidebarState.SetDevices(
                [
                    new AwDeviceEntry("local", "This Mac", "Local", AwDeviceKind.Local, AwDeviceConnectionStatus.Online),
                    new AwDeviceEntry(
                        "cloud-device-42",
                        "Octopus Cloud",
                        "Cloud",
                        AwDeviceKind.Cloud,
                        AwDeviceConnectionStatus.Online,
                        CloudState: "running"),
                ],
                activeDeviceId: "local");

            runtime.SidebarState.SelectDevice("cloud-device-42");
            var synced = await runtime.ConnectAndSyncRemoteDeviceAsync("cloud-device-42", isCloud: true, ct);

            Assert.True(synced);
            Assert.Contains("cloud-device-42", fetchedHostIds);
            Assert.Equal("remote:cloud-device-42", botBridge.ActiveDeviceKey);
            Assert.True(botBridge.IsActiveDeviceRemote);
            Assert.Contains(runtime.Bots, b => string.Equals(b.Id, localBot.Id, StringComparison.Ordinal));
            Assert.Contains(runtime.Bots, b =>
                string.Equals(b.Id, "bot-cloud-reviewer", StringComparison.Ordinal)
                && string.Equals(b.HostDeviceKey, "remote:cloud-device-42", StringComparison.Ordinal));
            Assert.Equal("Octopus Cloud", runtime.ResolveRemoteHostDisplayName("remote:cloud-device-42"));
            Assert.Equal("Octopus Cloud", botBridge.FormatHostDisplayName("remote:cloud-device-42"));
        }
        finally
        {
            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = null;
            AwAppHost.PlatformBackend = null;
            AppLangResources.SetLanguage("zh-CN");
            ArcThemeManager.Apply(ArcThemeState.Default);
        }
    }

    private static List<string> CollectBotNodeIds(Element root)
    {
        var ids = new List<string>();
        CollectBotNodeIdsCore(root, ids);
        return ids;
    }

    private static void CollectBotNodeIdsCore(Element element, List<string> ids)
    {
        if (element.GetAttribute("data-bot-id") is { Length: > 0 } botId)
        {
            ids.Add(botId);
        }

        foreach (var child in element.ElementChildren)
        {
            CollectBotNodeIdsCore(child, ids);
        }
    }

    private static Element? FindByAttr(Element root, string attr, string value)
    {
        if (string.Equals(root.GetAttribute(attr), value, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.ElementChildren)
        {
            if (FindByAttr(child, attr, value) is { } match)
            {
                return match;
            }
        }

        return null;
    }

    private static string CollectText(Element element)
    {
        var sb = new StringBuilder();
        CollectTextCore(element, sb);
        return sb.ToString();
    }

    private static void CollectTextCore(Element element, StringBuilder sb)
    {
        if (element is TextElement text && !string.IsNullOrEmpty(text.Content))
        {
            sb.Append(text.Content).Append(' ');
        }
        else if (element.Children.Count == 0 && !string.IsNullOrEmpty(element.TextContent))
        {
            sb.Append(element.TextContent).Append(' ');
        }

        foreach (var child in element.Children)
        {
            if (child is Element childEl)
            {
                CollectTextCore(childEl, sb);
            }
        }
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
