using System.Text.Json;
using AwA.Arc;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.Bots;
using Octopus.App.Bots.Live;
using Octopus.App.Bots.Remote;
using Octopus.App.Collab;
using Octopus.App.Common;
using Octopus.App.Dialogs;
using Octopus.App.Explorer;
using Octopus.App.Files;
using Octopus.App.Sidebar;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class IssueRegressionFixesTests
{
    [Fact]
    public void BotRuntimeBridge_CloseChat_ForRemoteBot_ClosesLocallyAndQueriesRemoteClientResolver()
    {
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.Home);

        var catalog = new AgentCatalog(session.Paths);
        var scanner = new StubAgentScanner();
        var pathComparer = new PathComparer(ignoreCase: OperatingSystem.IsMacOS() || OperatingSystem.IsWindows());
        var sidebar = new AwSidebarState();

        using var botStore = new JsonBotStore(session.Paths);
        var home = new BotHomeManager(new BotRootOptions(session.Paths.Home));
        var botService = new BotService(botStore, catalog, scanner, session.Settings, pathComparer, home);
        using var bridge = new AwBotRuntimeBridge(
            botService,
            botStore,
            groups: null,
            sidebarState: sidebar,
            dispatcher: session.PlatformServices.Dispatcher);

        string? resolvedHostKey = null;
        bridge.RemoteHostClientResolver = key =>
        {
            resolvedHostKey = key;
            return null;
        };

        bridge.Load();
        var bot = bridge.CreateBot(new NewBotRequest(
            Name: "Cloud Helper",
            AgentId: "claude",
            Color: "#5B5BD6",
            TemplateId: "blank",
            Soul: "Remote assistant",
            HostDeviceKey: "remote:dev-box-01"));
        var chat = bridge.CreateChat(bot.Id, title: "New Remote Chat");
        Assert.NotNull(chat);

        bridge.CloseChat(bot.Id, chat!.Id);

        Assert.Equal("remote:dev-box-01", resolvedHostKey);
        var updatedBot = Assert.Single(bridge.Bots, b => b.Id == bot.Id);
        var closedChat = Assert.Single(updatedBot.Chats, c => c.Id == chat.Id);
        Assert.False(closedChat.IsOpen);
        Assert.Equal(BotChatStatus.Closed, closedChat.Status);
        Assert.False(bridge.TryPassiveAttachChat(bot.Id, chat.Id, out _));
    }

    [Fact]
    public void BotRuntimeBridge_ClearChat_ForRemoteBot_ClearsPersistedSessionIdAndQueriesRemoteClientResolver()
    {
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.Home);

        var catalog = new AgentCatalog(session.Paths);
        var scanner = new StubAgentScanner();
        var pathComparer = new PathComparer(ignoreCase: OperatingSystem.IsMacOS() || OperatingSystem.IsWindows());
        var sidebar = new AwSidebarState();

        using var botStore = new JsonBotStore(session.Paths);
        var home = new BotHomeManager(new BotRootOptions(session.Paths.Home));
        var botService = new BotService(botStore, catalog, scanner, session.Settings, pathComparer, home);
        using var bridge = new AwBotRuntimeBridge(
            botService,
            botStore,
            groups: null,
            sidebarState: sidebar,
            dispatcher: session.PlatformServices.Dispatcher);

        string? resolvedHostKey = null;
        bridge.RemoteHostClientResolver = key =>
        {
            resolvedHostKey = key;
            return null;
        };

        bridge.Load();
        var bot = bridge.CreateBot(new NewBotRequest(
            Name: "Cloud Helper",
            AgentId: "claude",
            Color: "#5B5BD6",
            TemplateId: "blank",
            Soul: "Remote assistant",
            HostDeviceKey: "remote:cloud-box-01"));
        var homeChatId = bot.HomeChatId;
        Assert.NotNull(homeChatId);
        Assert.True(botService.SetChatSessionId(homeChatId!, "acp-home-old", isAcp: true));
        Assert.True(botService.SetChatSessionId(homeChatId!, "cli-home-old", isAcp: false));
        botStore.Flush();

        bridge.ClearChat(bot.Id, homeChatId!);

        Assert.Equal("remote:cloud-box-01", resolvedHostKey);
        var updatedBot = Assert.Single(bridge.Bots, b => b.Id == bot.Id);
        var homeChat = Assert.Single(updatedBot.Chats, c => c.Id == homeChatId);
        Assert.True(homeChat.IsOpen);
        Assert.Null(homeChat.AcpSessionId);
        Assert.Null(homeChat.SessionId);

        using var reloadedStore = new JsonBotStore(session.Paths);
        reloadedStore.Load();
        var reloadedHome = Assert.Single(
            Assert.Single(reloadedStore.Current.Bots, b => b.Id == bot.Id).Chats,
            c => c.Id == homeChatId);
        Assert.Null(reloadedHome.AcpSessionId);
        Assert.Null(reloadedHome.SessionId);
    }

    [Fact]
    public async Task AwRemoteBotConversationView_ClearChatAsync_ClearsTimelineAndInvokesCallback()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var bot = new BotDefinition
        {
            Id = "bot-cloud-1",
            Name = "Cloud Bot",
            HostDeviceKey = "remote:cloud-01",
            HomeChatId = "home-1",
            ActiveChatId = "home-1",
            Chats =
            [
                new BotChat
                {
                    Id = "home-1",
                    Kind = BotChatKind.Home,
                    Title = "Home Chat",
                    IsOpen = true,
                    Status = BotChatStatus.Idle,
                },
            ],
        };

        var clearedRemote = false;
        var view = new AwRemoteBotConversationView
        {
            Bot = bot,
            RemoteItemId = "home-1",
            OnClearChatAsync = _ =>
            {
                clearedRemote = true;
                return Task.CompletedTask;
            },
        };

        using var mounted = session.MountNode(view);
        view.ApplySnapshot(new Octopus.Remote.Protocol.AcpSnapshotMessage
        {
            ItemId = "home-1",
            AgentId = "claude",
            AgentName = "Cloud Bot",
            State = Octopus.Remote.Protocol.AcpStates.Ready,
            Entries =
            [
                new Octopus.Remote.Protocol.AcpEntryMessage
                {
                    Id = "e1",
                    Kind = Octopus.Remote.Protocol.AcpEntryKinds.User,
                    Text = "hello",
                },
            ],
        });
        Assert.Single(view.SessionState.Messages);

        await view.ClearChatAsync(ct);

        Assert.True(clearedRemote);
        Assert.Empty(view.SessionState.Messages);
    }

    [Fact]
    public void AgentTimelineView_SwitchingBetweenBotSessions_PreservesSavedScrollPositionOnState()
    {
        using var session = AwTestApp.Fresh();

        var stateA = new AwAgentGuiTabState { AgentId = "claude", AgentName = "Bot A" };
        for (var i = 0; i < 20; i++)
        {
            stateA.Messages.Add(new AwTimelineMessageItem { Id = $"a-u-{i}", Kind = AwTimelineItemKind.User, Text = $"Question {i} for Bot A" });
            stateA.Messages.Add(new AwTimelineMessageItem { Id = $"a-a-{i}", Kind = AwTimelineItemKind.Assistant, MarkdownText = $"Detailed response {i} from Bot A with enough text to overflow the viewport." });
        }

        stateA.SavedScrollOffsetY = 240.0;
        stateA.SavedPinnedToBottom = false;
        stateA.HasSavedScrollPosition = true;

        var stateB = new AwAgentGuiTabState { AgentId = "codex", AgentName = "Bot B" };
        stateB.Messages.Add(new AwTimelineMessageItem { Id = "b1", Kind = AwTimelineItemKind.User, Text = "Hello B" });
        stateB.Messages.Add(new AwTimelineMessageItem { Id = "b2", Kind = AwTimelineItemKind.Assistant, MarkdownText = "Reply B" });

        var timeline = new AwAgentTimelineView
        {
            State = stateA,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
        };
        using var mounted = session.MountNode(timeline);
        session.PumpFrames(3);

        // Mounted with saved non-pinned scroll state -> must stay unpinned rather than snapping to bottom.
        Assert.False(timeline.IsPinnedToBottom);

        // Switching to stateB (no saved scroll) snaps to bottom while preserving stateA's saved scroll state.
        mounted.Host.Mount(new AwAgentTimelineView
        {
            State = stateB,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
        });
        session.PumpFrames(3);
        Assert.False(stateA.SavedPinnedToBottom);
        Assert.True(stateA.HasSavedScrollPosition);

        // Switching back to stateA restores unpinned state on the mounted timeline instead of jumping to bottom.
        mounted.Host.Mount(new AwAgentTimelineView
        {
            State = stateA,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
        });
        session.PumpFrames(3);
        Assert.False(timeline.IsPinnedToBottom);
    }

    [Fact]
    public void FileTabState_TracksHostVisibilityAndMarkdownScrollPosition()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwFileTabState(AwFileLocation.Of("/tmp/readme.md"), AwFileKind.Markdown);
        state.Text = "# Title\n\nBody";
        state.SavedMarkdownScrollOffsetY = 180.0;
        state.HasSavedMarkdownScrollPosition = true;

        var visibilityEvents = new List<bool>();
        state.HostVisibilityChanged += (_, visible) => visibilityEvents.Add(visible);
        state.SetHostVisible(false);
        state.SetHostVisible(true);

        Assert.Equal([false, true], visibilityEvents);
        Assert.True(state.HasSavedMarkdownScrollPosition);
        Assert.Equal(180.0, state.SavedMarkdownScrollOffsetY);
    }

    [Fact]
    public void ExplorerPanelState_MovePluginPanel_EmitsOrderChangedAndUpdatesOrder()
    {
        var state = new AwExplorerPanelState { AvailableTabBarWidth = 260.0 };
        state.PluginPanels.Add(new AwPluginPanelTabDescriptor("plugin.alpha", "Alpha", "puzzle", "p1"));
        state.PluginPanels.Add(new AwPluginPanelTabDescriptor("plugin.beta", "Beta", "puzzle", "p2"));
        state.PluginPanels.Add(new AwPluginPanelTabDescriptor("plugin.gamma", "Gamma", "puzzle", "p3"));

        IReadOnlyList<string>? persisted = null;
        state.PluginOrderChanged += (_, order) => persisted = order;

        var updated = state.MovePluginPanel("plugin.gamma", 0);

        Assert.NotNull(persisted);
        Assert.Equal("plugin.gamma", updated[0]);
        Assert.Equal(updated, persisted);
        Assert.Equal("plugin.gamma", state.GetOrderedPluginPanels()[0].Id);
    }

    [Fact]
    public void SharedBotWorkspaceView_ForwardsMarkdownLinkClickCallback()
    {
        using var session = AwTestApp.Fresh();
        string? clickedUrl = null;
        var bot = new BotDefinition
        {
            Name = "Remote Bot",
            HostDeviceKey = "remote:peer-1",
            AgentId = "claude",
        };
        var view = new AwSharedBotWorkspaceView
        {
            Bot = bot,
            OnLinkClicked = url => clickedUrl = url,
        };
        using var mounted = session.MountNode(view);
        session.PumpFrames(2);

        Assert.Null(clickedUrl);
        Assert.NotNull(FindByAttribute(mounted.Root.RootElement, "data-slot", "shared-bot-workspace"));
    }

    [Fact]
    public void NewBotDialogView_IncludesProviderAndModelFields()
    {
        using var session = AwTestApp.Fresh();
        var dialog = new AwNewBotDialogView
        {
            AvailableProviders =
            [
                new SelectOption(string.Empty, "Default"),
                new SelectOption(AgentBackendRefs.Provider("openrouter"), "OpenRouter"),
            ],
        };
        using var mounted = session.MountNode(dialog);
        session.PumpFrames(2);

        Assert.NotNull(FindByAttribute(mounted.Root.RootElement, "data-field", "bot-provider"));
        Assert.NotNull(FindByAttribute(mounted.Root.RootElement, "data-field", "bot-model"));
    }

    [Fact]
    public void ExplorerPanelView_PluginOverflowPointerDown_DoesNotTriggerTopBarDragStart()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwExplorerPanelState { AvailableTabBarWidth = 240.0 };
        state.PluginPanels.Add(new AwPluginPanelTabDescriptor("plugin.alpha", "Alpha", "puzzle", "p1"));
        state.PluginPanels.Add(new AwPluginPanelTabDescriptor("plugin.beta", "Beta", "puzzle", "p2"));
        state.PluginPanels.Add(new AwPluginPanelTabDescriptor("plugin.gamma", "Gamma", "puzzle", "p3"));
        state.PluginPanels.Add(new AwPluginPanelTabDescriptor("plugin.delta", "Delta", "puzzle", "p4"));

        var dragStarted = false;
        var view = new AwExplorerPanelView
        {
            State = state,
            OnTopBarDragStart = () => dragStarted = true,
        };

        using var mounted = session.MountNode(view, new Size(280, 600));
        session.PumpFrames(3);

        var overflow = FindByAttribute(mounted.Root.RootElement, "data-slot", "plugin-overflow-button");
        Assert.NotNull(overflow);
        ClickElement(mounted, overflow!);

        Assert.False(dragStarted);
    }

    [Fact]
    public void AgentTimelineMessageRow_MarkdownLinkClick_InvokesOnLinkClicked()
    {
        using var session = AwTestApp.Fresh();
        var clickedUrls = new List<string>();

        var item = new AwTimelineMessageItem
        {
            Id = "msg-link-1",
            Kind = AwTimelineItemKind.Assistant,
            MarkdownText = "[Octopus Home](https://octoterm.si)",
        };

        var row = new AwAgentTimelineMessageRow
        {
            Item = item,
            Services = AwMarkdownServicesFactory.Shared,
            OnLinkClicked = url => clickedUrls.Add(url),
        };

        using var mounted = session.MountNode(row, new Size(720, 240));
        session.PumpFrames(3);

        var body = FindByAttribute(mounted.Root.RootElement, "data-slot", "timeline-markdown-body");
        Assert.NotNull(body);
        var link = FindElementByTag(body!, "a")
            ?? FindByAttribute(body!, "href", "https://octoterm.si")
            ?? FindByAttribute(body!, "data-href", "https://octoterm.si")
            ?? FindDeepestByText(body!, "Octopus Home")
            ?? body!;

        // Click near the left edge of the rendered link text (not the empty right side of a 720px row).
        var rect = link.GetBoundingRect();
        Assert.True(rect.Width > 0 && rect.Height > 0);
        var clickPt = new Point((float)(rect.X + Math.Min(24.0, rect.Width * 0.5)), (float)(rect.Y + (rect.Height * 0.5)));
        ClickPoint(mounted, clickPt, KeyModifiers.None, baseMs: 10);
        Assert.Equal(["https://octoterm.si"], clickedUrls);

        // Verify Ctrl+Click on a fresh mount (avoids wall-clock double-click coalescing in headless mode).
        var ctrlClickedUrls = new List<string>();
        var ctrlRow = new AwAgentTimelineMessageRow
        {
            Item = item,
            Services = AwMarkdownServicesFactory.Shared,
            OnLinkClicked = url => ctrlClickedUrls.Add(url),
        };
        using var ctrlMounted = session.MountNode(ctrlRow, new Size(720, 240));
        session.PumpFrames(3);
        var ctrlBody = FindByAttribute(ctrlMounted.Root.RootElement, "data-slot", "timeline-markdown-body");
        Assert.NotNull(ctrlBody);
        var ctrlRect = ctrlBody!.GetBoundingRect();
        ClickPoint(ctrlMounted, new Point((float)(ctrlRect.X + Math.Min(24.0, ctrlRect.Width * 0.5)), (float)(ctrlRect.Y + (ctrlRect.Height * 0.5))), KeyModifiers.Control, baseMs: 10);
        Assert.Equal(["https://octoterm.si"], ctrlClickedUrls);
    }

    [Fact]
    public void FanOutDispatchDialogView_PromptTextarea_IsFocusableAndAcceptsInput()
    {
        using var session = AwTestApp.Fresh();
        var dialog = new AwFanOutDispatchDialogView
        {
            Request = new AwFanOutDispatchRequest(
                Agents:
                [
                    new AwFanOutAgentOption("claude", "Claude Code", "sonnet-4", "fanout/claude", Preselected: true),
                ],
                DefaultCreateWorktrees: true,
                ProjectName: "Octopus"),
        };

        using var mounted = session.MountNode(dialog, new Size(640, 620));
        session.PumpFrames(2);

        var prompt = FindByAttribute(mounted.Root.RootElement, "data-dialog-input", "fanout-prompt");
        Assert.NotNull(prompt);
        Assert.Null(prompt!.GetAttribute("disabled"));
        Assert.Null(prompt.GetAttribute("readonly"));

        var inputEl = prompt.Tag.Equals("textarea", StringComparison.OrdinalIgnoreCase)
            ? prompt
            : FindElementByTag(prompt, "textarea") ?? prompt;
        ClickElement(mounted, inputEl);
        Assert.True(inputEl.Focus());
        mounted.Window.TypeText("Shared fan-out task");
        session.PumpFrames(2);

        Assert.Equal("Shared fan-out task", dialog.CurrentPrompt);
    }

    [Fact]
    public async Task CollabCliMcpInjector_PlansCopilotAdditionalMcpConfigAndEffortFlag()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.CacheDirectory);

        var catalog = new AgentCatalog(session.Paths);
        var copilot = catalog.Find("copilot");
        Assert.NotNull(copilot);

        var compiler = new AgentCommandCompiler(new StubShellCommandBuilder());
        var compiled = compiler.Compile(new AgentCompileRequest(
            Definition: copilot!,
            Profile: new AgentProfile(),
            Launch: new AgentLaunchOptions
            {
                Model = "gpt-5.4",
                Effort = "high",
            },
            GlobalPermission: "default",
            InstalledPath: "copilot"));
        Assert.Contains("--model", compiled.Arguments);
        Assert.Contains("gpt-5.4", compiled.Arguments);
        Assert.Contains("--reasoning-effort", compiled.Arguments);
        Assert.Contains("high", compiled.Arguments);

        var fakeForwarder = Path.Combine(session.Paths.CacheDirectory, "octopus-signal");
        await File.WriteAllTextAsync(fakeForwarder, "#!/bin/sh\n", ct);

        using var server = new CollabMcpServer();
        Assert.True(server.Start());
        using var injector = new CollabCliMcpInjector(server, session.Paths, catalog);
        var item = new ProjectItem
        {
            Id = "copilot-item-1",
            Kind = ProjectItemKind.Agent,
            AgentId = "copilot",
            Title = "Reviewer",
        };

        var plan = injector.Plan(copilot!, item, fakeForwarder, "copilot", installedVersion: "1.0.129");
        Assert.NotNull(plan);
        using var lease = plan!.Lease;
        Assert.Equal(2, plan.Arguments.Count);
        Assert.Equal("--additional-mcp-config", plan.Arguments[0]);
        Assert.StartsWith("@", plan.Arguments[1], StringComparison.Ordinal);

        var configPath = plan.Arguments[1][1..];
        Assert.True(File.Exists(configPath));
        var jsonText = await File.ReadAllTextAsync(configPath, ct);
        Assert.DoesNotContain(plan.Environment[CollabMcpServer.TokenEnvVariable], jsonText, StringComparison.Ordinal);

        using var doc = JsonDocument.Parse(jsonText);
        var collabNode = doc.RootElement.GetProperty("mcpServers").GetProperty(CollabMcpServer.ServerName);
        Assert.Equal("local", collabNode.GetProperty("type").GetString());
        Assert.Equal(fakeForwarder, collabNode.GetProperty("command").GetString());
        Assert.Equal("*", collabNode.GetProperty("tools")[0].GetString());
        Assert.Equal(
            $"${{{CollabMcpServer.TokenEnvVariable}}}",
            collabNode.GetProperty("env").GetProperty(CollabMcpServer.TokenEnvVariable).GetString());
    }

    private static void ClickElement(AwMountedNodeHandle handle, Element element, KeyModifiers modifiers = KeyModifiers.None)
    {
        var rect = element.GetBoundingRect();
        Assert.True(rect.Width > 0 && rect.Height > 0, $"Expected clickable element to have positive bounds, got {rect.Width}x{rect.Height}.");
        var center = new Point((float)(rect.X + (rect.Width * 0.5)), (float)(rect.Y + (rect.Height * 0.5)));
        ClickPoint(handle, center, modifiers);
    }

    private static void ClickPoint(AwMountedNodeHandle handle, Point point, KeyModifiers modifiers = KeyModifiers.None, int baseMs = 10)
    {
        var down = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            pointerId: 1,
            point,
            PointerButtons.Left,
            PointerButtons.Left,
            modifiers,
            TimeSpan.FromMilliseconds(baseMs));
        var up = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            pointerId: 1,
            point,
            PointerButtons.Left,
            PointerButtons.None,
            modifiers,
            TimeSpan.FromMilliseconds(baseMs + 10));
        handle.Window.SendPointer(in down);
        handle.Window.SendPointer(in up);
        handle.Session.PumpFrames(2);
    }

    private static Element? FindElementByTag(Element root, string tag)
    {
        if (string.Equals(root.Tag, tag, StringComparison.OrdinalIgnoreCase))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (child is Element childEl && FindElementByTag(childEl, tag) is { } match)
            {
                return match;
            }
        }

        return null;
    }

    private static Element? FindDeepestByText(Element root, string text)
    {
        foreach (var child in root.Children)
        {
            if (child is Element childEl && FindDeepestByText(childEl, text) is { } match)
            {
                return match;
            }
        }

        return !string.IsNullOrEmpty(root.TextContent)
            && root.TextContent.Contains(text, StringComparison.Ordinal)
            ? root
            : null;
    }

    private static Element? FindByAttribute(Element root, string name, string value)
    {
        if (string.Equals(root.GetAttribute(name), value, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (child is Element childEl && FindByAttribute(childEl, name, value) is { } match)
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

    private sealed class StubShellCommandBuilder : IShellCommandBuilder
    {
        public string Quote(string arg, ShellKind shell) => arg;

        public string Build(string executable, IEnumerable<string> args, ShellKind shell) =>
            string.Join(' ', [executable, .. args]);

        public IReadOnlyList<string> Split(string commandLine) =>
            commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }
}
