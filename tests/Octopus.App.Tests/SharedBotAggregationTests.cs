using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Octopus.App.Bots;
using Octopus.App.Bots.Remote;
using Octopus.App.Composition;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.Core.Projects;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Xunit;

namespace Octopus.App.Tests;

public sealed class SharedBotAggregationTests
{
    [AvaloniaFact]
    public void Long_group_preview_keeps_member_avatar_and_group_name_inside_the_sidebar()
    {
        var host = new SharedBotHostViewModel("host", "Host") { IsConnected = true };
        host.Bots.Add(new SharedBotRowViewModel("host", new BotMessage { Id = "bot", Name = "Member", Icon = "Rocket", Color = "#22c55e" }));
        var selected = 0;
        string? openedThread = null;
        using var group = new SharedBotGroupRowViewModel(host, new BotGroupMessageDto
        {
            Id = "group",
            Name = "Research team",
            LatestText = string.Join(" ", Enumerable.Repeat("A long unbroken preview of the latest group conversation", 25)),
            Members = [new BotGroupMemberDto { BotId = "bot", BotName = "Member" }],
            Threads = [new BotGroupThreadDto { Id = "topic", Title = "A long topic name that must stay inside the sidebar width" }],
        }, _ => selected++, (_, thread) => openedThread = thread, _ => Task.CompletedTask)
        { IsExpanded = true, HostOnline = true };
        host.Groups.Add(group);
        host.ApplyGroupFilter();
        var panel = new BotPanelView();
        var view = new ItemsControl
        {
            ItemsSource = host.VisibleGroups,
            ItemTemplate = (IDataTemplate)panel.Resources["BotSidebarGroupTemplate"]!,
        };
        var window = new Window { Width = 240, Height = 300, Content = view };
        window.Show();
        try
        {
            Frames.Pump();
            var row = view.GetVisualDescendants().OfType<Button>().Single(b => ReferenceEquals(b.Command, group.SelectCommand));
            var avatar = row.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "GroupAvatar");
            var title = row.GetVisualDescendants().OfType<TextBlock>().Single(b => b.Name == "GroupName");
            Assert.Equal("Research team", title.Text);
            AssertContained(avatar, row);
            AssertContained(title, row);
            AssertContained(avatar, view);
            AssertContained(title, view);
            Click(window, row);
            Assert.Equal(1, selected);
            var thread = view.GetVisualDescendants().OfType<Button>()
                .Single(b => b.DataContext is Octopus.App.Bots.Groups.BotGroupRoomRowViewModel room && room.ThreadId == "topic" && ReferenceEquals(b.Command, room.OpenCommand));
            AssertContained(thread, view);
            Click(window, thread);
            Assert.Equal("topic", openedThread);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task Real_group_rows_open_host_rooms_and_route_same_group_and_thread_ids_without_creating_local_groups()
    {
        var bots = AppHost.Get<IBotService>();
        var local = bots.CreateBot(new NewBotRequest("Local bot", "claude", "#3b82d6", "blank", "Local instructions"));
        var localChatIds = local.Chats.Select(c => c.Id).ToArray();
        var localGroups = AppHost.Get<Octopus.App.Bots.Groups.IBotGroupService>();
        var localGroupCount = localGroups.Groups.Count;
        var shell = AppHost.Get<ShellViewModel>();
        shell.IsRightPanelOpen = true;
        var shared = AppHost.Get<SharedBotsViewModel>();
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var identity = await AppHost.Get<RemoteIdentityProvider>().GetAsync();
        await using var studio = new BotComputer("Studio", identity, supportsGroups: true);
        await using var laptop = new BotComputer("Laptop", identity, supportsGroups: true);
        await using var older = new BotComputer("Older", identity);
        runtime.Dial = (address, ct) => address.Host switch
        {
            "192.0.2.1" => studio.Dial(),
            "192.0.2.2" => laptop.Dial(),
            "192.0.2.3" => older.Dial(),
            _ => throw new InvalidOperationException("Unexpected connection: " + address),
        };
        var window = new MainWindow { Width = 1400, Height = 1000 };
        window.Show();
        try
        {
            runtime.Hosts.Add(studio.Identity.PublicKey, new DeviceDescription("Studio", DeviceKind.Desktop), ["ws://192.0.2.1:47600/"]);
            runtime.Hosts.Add(laptop.Identity.PublicKey, new DeviceDescription("Laptop", DeviceKind.Desktop), ["ws://192.0.2.2:47600/"]);
            runtime.Hosts.Add(older.Identity.PublicKey, new DeviceDescription("Older", DeviceKind.Desktop), ["ws://192.0.2.3:47600/"]);
            await Complete(Task.WhenAll(runtime.ConnectAsync(studio.Identity.Id), runtime.ConnectAsync(laptop.Identity.Id), runtime.ConnectAsync(older.Identity.Id)));
            await Until(() => shared.Hosts.Sum(h => h.Groups.Count) == 2 && shared.Bots.Count == 5, "True remote groups must load alongside individual Bots.");
            Assert.Empty(shared.Hosts.Single(h => h.HostId == older.Identity.Id).Groups);
            Assert.Equal(0, older.Workspace.GroupListCalls);
            var nativePanel = window.GetVisualDescendants().OfType<BotPanelView>().Single();
            var nativeGroups = nativePanel.GetVisualDescendants().OfType<ItemsControl>()
                .Single(v => ReferenceEquals(v.ItemsSource, AppHost.Get<BotPanelViewModel>().SidebarGroups));
            Assert.Same(nativePanel.Resources["BotSidebarGroupTemplate"], nativeGroups.ItemTemplate);
            Assert.Equal(2, nativeGroups.ItemCount);
            Assert.DoesNotContain(nativePanel.GetVisualDescendants().OfType<ItemsControl>(),
                v => shared.Hosts.Any(h => ReferenceEquals(v.ItemsSource, h.VisibleGroups)));
            var groupButtons = window.GetVisualDescendants().OfType<Button>()
                .Where(b => b.DataContext is SharedBotGroupRowViewModel row && ReferenceEquals(b.Command, row.SelectCommand)).ToArray();
            Assert.Equal(2, groupButtons.Length);
            var studioButton = groupButtons.Single(b => ((SharedBotGroupRowViewModel)b.DataContext!).HostId == studio.Identity.Id);
            studioButton.BringIntoView();
            Click(window, studioButton);
            await Until(() => shared.GroupRoom.Entries.Count == 1, "Clicking a group must read the real group room.");
            Assert.Null(shared.SelectedBot);
            Assert.True(shared.HasSelectedGroup);
            Assert.True(shell.IsSharedBotMode);
            Assert.Equal("Studio main room", Assert.Single(shared.GroupRoom.Entries).Text);
            Assert.Equal("Studio Bot reply", Assert.Single(shared.GroupRoom.Entries[0].Turns).Body);
            Assert.False(shared.Conversation.HasConversation);
            var nativeRoom = Assert.IsType<Octopus.App.Bots.Groups.BotGroupRoomViewModel>(shared.NativeGroupRoom);
            var nativeRight = Assert.IsType<Octopus.App.Bots.Groups.BotGroupRightPanelViewModel>(shared.NativeGroupRightPanel);
            Assert.Equal("Studio main room", Assert.Single(nativeRoom.Messages).Text);
            Assert.Equal(2, nativeRight.Members.Count);
            Assert.All(nativeRoom.LiveMembers, member => Assert.True(member.IsIdle));
            Assert.Single(window.GetVisualDescendants().OfType<Octopus.App.Bots.Groups.BotGroupRoomView>(),
                v => ReferenceEquals(v.DataContext, nativeRoom) && v.IsEffectivelyVisible);
            Assert.Single(window.GetVisualDescendants().OfType<Octopus.App.Bots.Groups.BotGroupRightPanelView>(),
                v => ReferenceEquals(v.DataContext, nativeRight) && v.IsEffectivelyVisible);
            Assert.Single(nativeRoom.Messages[0].Turns).InspectCommand.Execute(null);
            Assert.True(nativeRight.IsInspectingMember);
            Assert.True(nativeRight.HasNoInspectorSteps);
            Assert.True(nativeRight.CanOpenFullInspectorSession);
            nativeRight.OpenFullInspectorSessionCommand.Execute(null);
            Assert.Equal(BotComputer.HiddenChatId, shared.SelectedChat?.Id);
            Assert.Contains(shared.SelectedBot!.Chats, c => c.Id == BotComputer.HiddenChatId);
            await Until(() => shared.Conversation.IsConnected, "The full inspector must open a host member session absent from the ordinary chat list.");
            Assert.Equal("Studio history", Assert.Single(shared.Conversation.Entries).Body);

            var laptopRow = shared.Hosts.Single(h => h.HostId == laptop.Identity.Id).Groups.Single();
            laptopRow.SelectCommand.Execute(null);
            await Until(() => shared.GroupRoom.Entries.FirstOrDefault()?.Text == "Laptop main room", "The same group ID on another host must select that host's room.");
            var laptopHost = shared.Hosts.Single(h => h.HostId == laptop.Identity.Id);
            Assert.True(laptopRow.HasMultiAvatar);
            Assert.Equal(2, laptopRow.Avatars.Count);
            Assert.Same(laptopHost.Bots.Single(b => b.Id == BotComputer.BotId).AvatarBrush, laptopRow.Avatars[0].AvatarBrush);
            Assert.True(laptopRow.Avatars[0].HasAvatarIcon);
            laptopHost.SearchQuery = "Topic";
            Assert.Single(laptopHost.VisibleGroups);
            Assert.Empty(laptopHost.VisibleBots);
            Frames.Pump();
            var threadButton = nativeGroups.GetVisualDescendants().OfType<Button>()
                .Single(b => b.DataContext is Octopus.App.Bots.Groups.BotGroupRoomRowViewModel room
                    && laptopRow.Rooms.Contains(room) && room.ThreadId == BotComputer.GroupThreadId && ReferenceEquals(b.Command, room.OpenCommand));
            threadButton.BringIntoView();
            Click(window, threadButton);
            await Until(() => shared.GroupRoom.Entries.FirstOrDefault()?.Text == "Laptop topic", "A sidebar thread must select its host group thread.");
            Assert.Equal("Laptop topic", Assert.Single(shared.GroupRoom.Entries).Text);
            var helper = Assert.Single(shared.NativeGroupRoom!.LiveMembers, m => m.BotId == "helper-bot-id");
            Assert.True(helper.IsRunning);
            Assert.True(helper.HasPendingApproval);
            Assert.Null(helper.LiveToolText);
            Assert.True(Assert.Single(shared.NativeGroupRoom.LiveMembers, m => m.BotId == BotComputer.BotId).IsIdle);
            laptopHost.SearchQuery = "";
            shared.NativeGroupRoom!.ComposerText = "Run in Laptop group";
            Assert.True(shared.NativeGroupRoom.CanSend);
            await Complete(shared.NativeGroupRoom.SendCommand.ExecuteAsync(null));
            var sent = Assert.Single(laptop.Workspace.GroupSends);
            Assert.Equal((BotComputer.GroupId, BotComputer.GroupThreadId, 7), (sent.GroupId, sent.ThreadId, sent.Revision));
            Assert.Equal("Run in Laptop group", sent.Text);
            Assert.False(string.IsNullOrWhiteSpace(sent.MessageId));
            Assert.Empty(studio.Workspace.GroupSends);
            Assert.Empty(laptop.Workspace.Prompts);
            Assert.Empty(studio.Workspace.GroupUpdates);
            Assert.Empty(laptop.Workspace.GroupUpdates);
            shared.NativeGroupRightPanel!.SelectedMaxHopsKey = "12";
            await Until(() => !laptop.Workspace.GroupUpdates.IsEmpty, "The original group settings panel must update the selected remote host.");
            Assert.Equal(12, Assert.Single(laptop.Workspace.GroupUpdates).MaxHops);
            Assert.Empty(studio.Workspace.GroupUpdates);
            await Complete(shared.NativeGroupRoom.CreateThreadCommand.ExecuteAsync(null));
            await Until(() => shared.GroupRoom.ThreadId == "new-thread-id", "The original room command must select the newly created remote thread.");
            Assert.Equal("new-thread-id", shared.GroupRoom.ThreadId);
            Assert.Equal(1, laptop.Workspace.CreatedGroupThreads);
            Assert.Equal(0, studio.Workspace.CreatedGroupThreads);
            var dialogs = AppHost.Get<FakeDialogService>();
            dialogs.NewBotGroupResult = new Octopus.App.Bots.Groups.BotGroupDialogResult("Created remotely",
                [BotComputer.BotId, "helper-bot-id"], new Octopus.Core.Bots.BotGroupReplyMode { Kind = Octopus.Core.Bots.BotGroupReplyModeKind.All }, 6, WorkingDirectory: null);
            await Complete(AppHost.Get<BotPanelViewModel>().NewGroupAsync());
            Assert.Single(laptop.Workspace.GroupCreates);
            Assert.Empty(studio.Workspace.GroupCreates);
            Assert.All(dialogs.LastBotGroupCandidates!, b => Assert.Equal(DeviceKeys.Remote(laptop.Identity.Id), b.HostDeviceKey));
            Assert.Equal("created-group-id", shared.SelectedGroup?.Id);
            var link = BotShareCodec.Encode(new Octopus.Core.Bots.BotSharePayload { Version = 1, Name = "Imported remotely", AgentId = "claude" });
            dialogs.NameAnswer = link;
            await Complete(AppHost.Get<BotPanelViewModel>().ImportBotFromLinkAsync());
            Assert.Equal(link, Assert.Single(laptop.Workspace.Imports).ShareLink);
            Assert.Empty(studio.Workspace.Imports);
            Assert.Equal(laptop.Identity.Id, shared.SelectedBot?.HostId);
            Assert.Equal("imported-bot-id", shared.SelectedBot?.Id);
            Assert.Equal(localGroupCount, localGroups.Groups.Count);
            Assert.Same(local, Assert.Single(bots.Bots));
            Assert.Equal(localChatIds, local.Chats.Select(c => c.Id).ToArray());

            AppHost.Get<BotPanelViewModel>().BotNodes.Single().ToggleCommand.Execute(null);
            Frames.Pump();
            Assert.False(shared.HasRemoteSelection);
            Assert.False(shell.IsSharedBotMode);
            Assert.Null(shared.GroupRoom.Group);
            Assert.Equal(3, shared.Hosts.Sum(h => h.Groups.Count));
        }
        finally
        {
            shared.ClearRemoteSelection();
            await Complete(runtime.DisconnectAllAsync());
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task Sidebar_combines_local_and_two_connected_hosts_and_routes_colliding_bot_and_chat_ids_to_their_host()
    {
        var bots = AppHost.Get<IBotService>();
        var local = bots.CreateBot(new NewBotRequest("Local bot", "claude", "#3b82d6", "blank", "Local instructions"));
        var localChats = local.Chats.Select(c => c.Id).ToArray();
        var shell = AppHost.Get<ShellViewModel>();
        var shared = AppHost.Get<SharedBotsViewModel>();
        var projects = AppHost.Get<IProjectService>();
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var identity = await AppHost.Get<RemoteIdentityProvider>().GetAsync();
        await using var studio = new BotComputer("Studio", identity);
        await using var laptop = new BotComputer("Laptop", identity);
        runtime.Dial = (address, ct) => address.Host switch
        {
            "192.0.2.1" => studio.Dial(),
            "192.0.2.2" => laptop.Dial(),
            _ => throw new InvalidOperationException("Unexpected connection: " + address),
        };
        var window = new MainWindow { Width = 1400, Height = 1000 };
        window.Show();
        try
        {
            // These are already-paired hosts, using the same runtime as the existing device/project UI.
            runtime.Hosts.Add(studio.Identity.PublicKey, new DeviceDescription("Studio", DeviceKind.Desktop), ["ws://192.0.2.1:47600/"]);
            runtime.Hosts.Add(laptop.Identity.PublicKey, new DeviceDescription("Laptop", DeviceKind.Desktop), ["ws://192.0.2.2:47600/"]);
            await Complete(Task.WhenAll(runtime.ConnectAsync(studio.Identity.Id), runtime.ConnectAsync(laptop.Identity.Id)));
            await Until(() => shared.Hosts.Count == 2 && shared.Bots.Count == 2, "Both connected hosts must appear without selecting a remote device.");

            Assert.False(shell.IsSharedBotMode);
            Assert.Equal(2, shared.Bots.Select(b => b.Key).Distinct().Count());
            Assert.All(shared.Bots, b => Assert.Equal(BotComputer.BotId, b.Id));
            var localPanel = window.GetVisualDescendants().OfType<BotPanelView>().Single();
            var remotePanel = localPanel;
            Assert.True(localPanel.IsEffectivelyVisible);
            Assert.True(remotePanel.IsEffectivelyVisible);
            var localRows = localPanel.GetVisualDescendants().OfType<ItemsControl>()
                .Single(v => ReferenceEquals(v.ItemsSource, AppHost.Get<BotPanelViewModel>().BotSections.Single(section => section.Bots.Any(b => b.BotId == local.Id)).Bots));
            foreach (var host in shared.Hosts)
            {
                var remoteRows = localPanel.GetVisualDescendants().OfType<ItemsControl>()
                    .Single(v => ReferenceEquals(v.ItemsSource, host.VisibleBots));
                Assert.Same(localRows.ItemTemplate, remoteRows.ItemTemplate);
                Assert.Same(localPanel.Resources["BotSidebarNodeTemplate"], remoteRows.ItemTemplate);
            }
            Assert.Equal(2, RemoteButtons(window).Count());

            Click(window, RemoteButtons(window).Single(b => ((SharedBotRowViewModel)b.DataContext!).HostId == studio.Identity.Id));
            Assert.Equal(studio.Identity.Id, shared.SelectedBot?.HostId);
            Assert.True(shell.IsSharedBotMode);
            Assert.True(localPanel.IsEffectivelyVisible);
            Assert.Same(local, bots.CurrentBot);
            Assert.Same(local, Assert.Single(bots.Bots));
            var chatItem = Assert.Single(remotePanel.GetVisualDescendants().OfType<Button>(), b =>
                b.DataContext is SharedBotChatRowViewModel && b.IsEffectivelyVisible);
            Click(window, chatItem);
            Assert.Same(Assert.Single(shared.Chats), shared.SelectedChat);
            await Until(() => shared.Conversation.IsConnected, "The Studio conversation must attach through the existing connection.");
            Assert.Equal("Studio history", Assert.Single(shared.Conversation.Entries).Body);

            shell.IsRightPanelOpen = true;
            await Until(() => window.GetVisualDescendants().OfType<BotRightPanelView>()
                .Any(p => p.IsEffectivelyVisible && p.Bounds.Width > 100), "The Bot inspector must be visible.");
            var inspector = window.GetVisualDescendants().OfType<BotRightPanelView>().Single();
            var center = window.GetVisualDescendants().OfType<SharedBotWorkspaceView>().Single();
            var origin = new Point(0, 0);
            Assert.True(localPanel.TranslatePoint(origin, window)!.Value.X < center.TranslatePoint(origin, window)!.Value.X);
            Assert.True(center.TranslatePoint(origin, window)!.Value.X < inspector.TranslatePoint(origin, window)!.Value.X);
            Click(window, inspector.FindControl<Control>("BotSettingsButton")!);
            Assert.True(shell.BotRightPanel!.IsSettingsOpen);
            Assert.True(inspector.FindControl<Grid>("BotSettingsPage")!.IsEffectivelyVisible);
            Frames.Pump();
            Assert.Empty(studio.Workspace.Updates);
            Assert.Empty(laptop.Workspace.Updates);
            Assert.Equal("Studio history", Assert.Single(shared.Conversation.Entries).Body);

            // Both IDs collide deliberately. The actual sidebar button must switch the connection as well as the row.
            Click(window, RemoteButtons(window).Single(b => ((SharedBotRowViewModel)b.DataContext!).HostId == laptop.Identity.Id));
            Assert.Equal(laptop.Identity.Id, shared.SelectedBot?.HostId);
            await Until(() => shared.Conversation.IsConnected && shared.Conversation.Entries.Any(e => e.Body == "Laptop history"),
                "Selecting the Laptop Bot must open its conversation, even with the same chat ID on Studio.");
            Assert.Equal("Laptop history", Assert.Single(shared.Conversation.Entries).Body);

            shared.Conversation.InputText = "Run on Laptop";
            await Complete(shared.Conversation.SendCommand.ExecuteAsync(null));
            Assert.Equal("Run on Laptop", Assert.Single(laptop.Workspace.Prompts).Text);
            Assert.Empty(studio.Workspace.Prompts);
            await Complete(shared.ApplyPanelSettingsAsync(shared.SelectedBot!, b => b.Name = "Laptop renamed"));
            await Until(() => shared.Bots.Any(b => b.HostId == laptop.Identity.Id && b.Name == "Laptop renamed"), "The changed host must refresh its own row.");
            Assert.Equal("Studio bot", shared.Bots.Single(b => b.HostId == studio.Identity.Id).Name);
            Assert.Empty(studio.Workspace.Updates);
            Assert.Equal("Laptop renamed", Assert.Single(laptop.Workspace.Updates).Name);
            Assert.Same(shell.BotRightPanel, inspector.DataContext);
            shell.BotRightPanel!.IsBotEnabled = false;
            await Until(() => laptop.Workspace.Updates.Any(p => p.IsPaused == true), "The native switch must send its change to the selected host.");
            Assert.DoesNotContain(studio.Workspace.Updates, p => p.IsPaused.HasValue);
            Assert.False(local.IsPaused);
            Assert.Equal("Local bot", local.Name);
            Assert.Equal(localChats, local.Chats.Select(c => c.Id).ToArray());

            // Changing the device rail is independent of choosing which host owns the open Bot.
            projects.SetActiveDevice(DeviceKeys.Remote(studio.Identity.Id));
            Frames.Pump();
            Assert.Equal(laptop.Identity.Id, shared.SelectedBot?.HostId);
            Assert.Equal("Laptop history", Assert.Single(shared.Conversation.Entries).Body);

            // CurrentBot is still the local Bot. Clicking it must switch back even without a CurrentBot change event.
            Frames.Pump();
            var localButton = localPanel.GetVisualDescendants().OfType<Button>().Single(b =>
                b.DataContext is BotTreeNodeViewModel row && row.BotId == local.Id
                && ReferenceEquals(b.Command, row.ToggleCommand) && b.IsEffectivelyVisible);
            Click(window, localButton);
            Assert.False(shell.IsSharedBotMode);
            Assert.Null(shared.SelectedBot);
            Assert.False(shared.Conversation.HasConversation);
            Assert.Same(local, bots.CurrentBot);
            Assert.True(shell.Workspace.ShowDockLayout);
            Assert.Equal(2, shared.Bots.Count);
            Assert.Equal(localChats, local.Chats.Select(c => c.Id).ToArray());

            // Losing one host keeps its cached rows visibly offline and leaves the other host usable.
            await Complete(runtime.DisconnectAsync(studio.Identity.Id));
            await Until(() => !shared.Hosts.Single(h => h.HostId == studio.Identity.Id).IsConnected, "The disconnected group must become offline.");
            Assert.False(shared.Bots.Single(b => b.HostId == studio.Identity.Id).HostOnline);
            Assert.True(shared.Bots.Single(b => b.HostId == laptop.Identity.Id).HostOnline);
            Assert.False(RemoteButtons(window).Single(b => ((SharedBotRowViewModel)b.DataContext!).HostId == studio.Identity.Id).IsEnabled);
            Click(window, RemoteButtons(window).Single(b => ((SharedBotRowViewModel)b.DataContext!).HostId == laptop.Identity.Id));
            Assert.Equal(laptop.Identity.Id, shared.SelectedBot?.HostId);
            var dialogs = Assert.IsType<FakeDialogService>(AppHost.Get<IDialogService>());
            dialogs.NextBotRequest = new NewBotRequest("From template", "claude", "#234567", "ci", "Shared role", DeviceKeys.Remote(laptop.Identity.Id));
            await Complete(AppHost.Get<BotPanelViewModel>().OpenNewBotDialogAsync("ci"));
            Assert.Equal("ci", dialogs.LastBotTemplateId);
            Assert.Equal("created-bot", shared.SelectedBot?.Id);
            var creation = Assert.Single(laptop.Workspace.Creations);
            Assert.Equal("From template", creation.Name);
            Assert.Equal("Shared role", creation.Soul);
            Assert.Equal("#234567", creation.Color);
            Assert.Empty(studio.Workspace.Creations);
            Assert.Same(local, Assert.Single(bots.Bots));
            Assert.Equal(1, studio.Dials);
            Assert.Equal(1, laptop.Dials);
        }
        finally
        {
            shared.ClearRemoteSelection();
            await Complete(runtime.DisconnectAllAsync());
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ReplacingTheRemoteHomeFollowsItsNewAcpSessionAndLeavesAnOpenChildChatAttached()
    {
        var shared = AppHost.Get<SharedBotsViewModel>();
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var identity = await AppHost.Get<RemoteIdentityProvider>().GetAsync();
        await using var host = new BotComputer("Studio", identity);
        runtime.Dial = (_, _) => host.Dial();

        const string child = "history-child";
        static BotChatMessage Chat(string id, string agent, string kind) => new()
        {
            BotId = BotComputer.BotId,
            Id = id,
            AgentId = agent,
            Kind = kind,
            Title = id,
            Surface = ItemSurfaces.Gui,
            IsOpen = kind == "home",
        };
        static BotMessage Snapshot(string agent, string home, params BotChatMessage[] history) => new()
        {
            Id = BotComputer.BotId,
            Name = "Studio bot",
            AgentId = agent,
            HomeChatId = home,
            Chats = [Chat(home, agent, "home"), Chat(child, "claude", "chat"), .. history],
        };

        host.Workspace.PublishBotSnapshot(Snapshot("claude", "original-home"));
        try
        {
            runtime.Hosts.Add(host.Identity.PublicKey, new DeviceDescription("Studio", DeviceKind.Desktop), ["ws://192.0.2.1:47600/"]);
            await Complete(runtime.ConnectAsync(host.Identity.Id));
            await Until(() => shared.Bots.Count == 1, "The paired host must publish its bot.");
            shared.Bots.Single().SelectCommand.Execute(null);
            await Until(() => shared.Conversation.IsConnected && shared.Conversation.Entries.Any(e => e.Body == "original-home"), "The original Home must attach.");
            Assert.Equal("original-home", shared.SelectedChat?.Id);
            Assert.Equal("claude", shared.Conversation.AgentName);

            host.Workspace.PublishBotSnapshot(Snapshot("codex", "new-home", Chat("original-home", "claude", "chat")));
            await Until(() => shared.SelectedChat?.Id == "new-home" && shared.Conversation.IsConnected && shared.Conversation.AgentName == "codex",
                "Changing the host's default agent must attach the replacement Home even when the old Home remains in history.");
            Assert.Equal("new-home", Assert.Single(shared.Conversation.Entries).Body);

            shared.Chats.Single(c => c.Id == child).OpenCommand.Execute(null);
            await Until(() => shared.Conversation.IsConnected && shared.Conversation.Entries.Any(e => e.Body == child), "The child chat must attach independently.");
            var originalEntry = Assert.Single(shared.Conversation.Entries);
            shared.Conversation.InputText = "Unsent child draft";
            host.Workspace.PublishBotSnapshot(Snapshot("hermes", "third-home", Chat("new-home", "codex", "chat")));
            await Until(() => shared.SelectedBot?.Message.HomeChatId == "third-home", "The second replacement snapshot must reach the selected bot.");
            Assert.Equal(child, shared.SelectedChat?.Id);
            Assert.True(shared.Conversation.IsConnected);
            Assert.Equal("claude", shared.Conversation.AgentName);
            Assert.Same(originalEntry, Assert.Single(shared.Conversation.Entries));
            Assert.Equal("Unsent child draft", shared.Conversation.InputText);
        }
        finally
        {
            shared.ClearRemoteSelection();
            await Complete(runtime.DisconnectAllAsync());
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task RemoteBotDeviceMentionsStayWithTheirOwnerAndResolveIdenticalNamesToTheSelectedDevice()
    {
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var identity = await AppHost.Get<RemoteIdentityProvider>().GetAsync();
        await using var studio = new BotComputer("Studio", identity);
        await using var laptop = new BotComputer("Laptop", identity);
        runtime.Dial = (address, _) => address.Host == "192.0.2.1" ? studio.Dial() : laptop.Dial();
        using var model = new RemoteBotConversationViewModel(runtime);
        try
        {
            runtime.Hosts.Add(studio.Identity.PublicKey, new DeviceDescription("Studio", DeviceKind.Desktop), ["ws://192.0.2.1:47600/"]);
            runtime.Hosts.Add(laptop.Identity.PublicKey, new DeviceDescription("Laptop", DeviceKind.Desktop), ["ws://192.0.2.2:47600/"]);
            await Complete(model.OpenAsync(studio.Identity.Id, BotComputer.BotId, BotComputer.ChatId, "Studio"));
            model.ToggleDeviceMentionsCommand.Execute(null);
            await Until(() => model.DeviceMentions.Count == 2, "The remote Bot should offer the devices of its owner.");
            Assert.All(model.DeviceMentions, m => Assert.Equal("@Mini/Codex", m.DisplayName));
            Assert.Equal(2, model.DeviceMentions.Select(m => m.Subtitle).Distinct().Count());
            model.InsertDeviceMention(model.DeviceMentions.Single(m => m.TargetId == "Studio-2/codex"));
            model.InputText += "review the current branch";
            var draft = model.InputText;
            await Complete(model.OpenAsync(laptop.Identity.Id, BotComputer.BotId, BotComputer.ChatId, "Laptop"));
            Assert.Empty(model.MentionTokens);
            Assert.Empty(model.InputText);
            model.ToggleDeviceMentionsCommand.Execute(null);
            await Until(() => model.DeviceMentions.Count == 2, "The second owner should supply its own devices.");
            Assert.All(model.DeviceMentions, m => Assert.StartsWith("Laptop-", m.TargetId, StringComparison.Ordinal));
            var stale = model.DeviceMentions[0];
            await Complete(model.OpenAsync(studio.Identity.Id, BotComputer.BotId, BotComputer.ChatId, "Studio"));
            model.InsertDeviceMention(stale);
            Assert.Equal(draft, model.InputText);
            Assert.Equal("Studio-2/codex", Assert.Single(model.MentionTokens).TargetId);
            await Complete(model.SendCommand.ExecuteAsync(null));
            var prompt = Assert.Single(studio.Workspace.Prompts);
            Assert.Equal(BotComputer.ChatId, prompt.ItemId);
            var mention = Assert.Single(prompt.Mentions!);
            Assert.Equal("device-agent", mention.Kind);
            Assert.Equal("Studio-2/codex", mention.TargetId);
            Assert.Contains(mention.Text, prompt.Text, StringComparison.Ordinal);
            Assert.Empty(laptop.Workspace.Prompts);
        }
        finally
        {
            model.Clear();
            await Complete(runtime.DisconnectAllAsync());
        }
    }

    private static IEnumerable<Button> RemoteButtons(Window window) => window.GetVisualDescendants()
        .OfType<Button>().Where(b => b.DataContext is SharedBotRowViewModel row && ReferenceEquals(b.Command, row.SelectCommand));

    private static void AssertContained(Control child, Control container)
    {
        Assert.True(child.IsEffectivelyVisible);
        Assert.True(child.Bounds.Width > 0 && child.Bounds.Height > 0);
        var point = child.TranslatePoint(default, container)!.Value;
        Assert.True(point.X >= -0.5 && point.Y >= -0.5, "The avatar or title was shifted outside the sidebar.");
        Assert.True(point.X + child.Bounds.Width <= container.Bounds.Width + 0.5
            && point.Y + child.Bounds.Height <= container.Bounds.Height + 0.5, "The avatar or title was clipped by the sidebar.");
    }

    private static void Click(Window window, Control control)
    {
        // Pump before looking up a row. A dispatcher pass can replace it after a device switch.
        Assert.Same(window, TopLevel.GetTopLevel(control));
        Assert.True(control.IsEffectivelyVisible);
        Assert.True(control.IsEnabled);
        Assert.True(control.Bounds.Width > 0 && control.Bounds.Height > 0);
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
        Assert.True(point.HasValue, "The clicked control must belong to the displayed window.");
        window.MouseDown(point.Value, MouseButton.Left);
        window.MouseUp(point.Value, MouseButton.Left);
        Frames.Pump();
    }

    private static async Task Until(Func<bool> done, string reason)
    {
        var end = Environment.TickCount64 + 8000;
        while (!done() && Environment.TickCount64 < end)
        {
            Frames.Pump();
            await Task.Delay(5);
        }
        Frames.Pump();
        Assert.True(done(), reason);
    }

    private static async Task Complete(Task task)
    {
        await Until(() => task.IsCompleted, "The remote operation did not finish in time.");
        await task;
    }

    [AvaloniaFact]
    public async Task Saved_Bot_hosts_connect_from_startup_and_recover_when_the_host_comes_online()
    {
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var identity = await AppHost.Get<RemoteIdentityProvider>().GetAsync();
        await using var host = new BotComputer("Saved host", identity, supportsGroups: true);
        var attempts = 0;
        runtime.Dial = (_, _) => Interlocked.Increment(ref attempts) == 1
            ? Task.FromException<IMessageTransport>(new IOException("Offline at startup"))
            : host.Dial();
        runtime.Hosts.Add(host.Identity.PublicKey, new DeviceDescription("Saved host", DeviceKind.Desktop), ["ws://192.0.2.10:47600/"]);
        var shared = AppHost.Get<SharedBotsViewModel>();
        try
        {
            await Until(() => shared.Bots.Count == 2 && shared.Hosts.Single().Groups.Count == 1,
                "An offline paired host must populate Bots and groups automatically when it comes online.");
            Assert.Equal(2, attempts);
            Assert.True(shared.Hosts.Single().IsConnected);
            Assert.All(shared.Bots, b => Assert.True(b.HostOnline));
            await Complete(runtime.DisconnectAsync(host.Identity.Id));
            runtime.FollowPairedHosts();
            Assert.Null(runtime.ClientOf(host.Identity.Id));
            Assert.False(shared.Hosts.Single().IsConnected);
            Assert.All(shared.Bots, b => Assert.False(b.HostOnline));
        }
        finally { await Complete(runtime.DisconnectAllAsync()); }
    }

    [AvaloniaFact]
    public async Task A_shared_Home_retries_an_interrupted_first_open_and_reuses_the_attachment_on_reselection()
    {
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var shared = AppHost.Get<SharedBotsViewModel>();
        var identity = await AppHost.Get<RemoteIdentityProvider>().GetAsync();
        await using var host = new BotComputer("Studio", identity);
        var firstOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Workspace.HoldFirstChatOpen = firstOpen.Task;
        runtime.Dial = (_, _) => host.Dial();
        try
        {
            runtime.Hosts.Add(host.Identity.PublicKey, new DeviceDescription("Studio", DeviceKind.Desktop), ["ws://192.0.2.1:47600/"]);
            await Complete(runtime.ConnectAsync(host.Identity.Id));
            await Until(() => shared.Bots.Count == 1, "The host must publish its Bot.");
            var bot = shared.Bots.Single();
            var home = bot.Chats.Single();
            bot.SelectCommand.Execute(null);
            await Until(() => host.Workspace.ChatOpens == 1, "The first Home request must be waiting for its reply.");
            await Complete(shared.RefreshCommand.ExecuteAsync(null));
            bot.SelectCommand.Execute(null);
            bot.SelectCommand.Execute(null);
            home.OpenCommand.Execute(null);
            Assert.Same(shared.Bots.Single(), shared.SelectedBot);
            Assert.Same(shared.Chats.Single(), shared.SelectedChat);
            Assert.Equal(1, host.Workspace.ChatOpens);

            await Complete(runtime.ClientOf(host.Identity.Id)!.DisposeAsync().AsTask());
            await Until(() => shared.Conversation.IsConnected, "The replacement connection must open and attach the selected Home automatically.");
            firstOpen.TrySetResult();
            var entry = Assert.Single(shared.Conversation.Entries);
            shared.Conversation.InputText = "Draft";
            Assert.Equal(2, host.Dials);
            Assert.Equal(2, host.Workspace.ChatOpens);
            Assert.Equal(1, host.Workspace.ChatAttachments);

            bot.SelectCommand.Execute(null);
            bot.SelectCommand.Execute(null);
            home.OpenCommand.Execute(null);
            await Complete(shared.RefreshCommand.ExecuteAsync(null));
            shared.Chats.Single().OpenCommand.Execute(null);
            Assert.Equal(2, host.Dials);
            Assert.Equal(2, host.Workspace.ChatOpens);
            Assert.Equal(1, host.Workspace.ChatAttachments);
            Assert.Same(entry, Assert.Single(shared.Conversation.Entries));
            Assert.Equal("Draft", shared.Conversation.InputText);
        }
        finally
        {
            firstOpen.TrySetResult();
            shared.ClearRemoteSelection();
            await Complete(runtime.DisconnectAllAsync());
        }
    }

    [AvaloniaFact]
    public async Task A_newly_paired_Bot_host_reconnects_its_existing_connection_after_loss()
    {
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var shared = AppHost.Get<SharedBotsViewModel>();
        var identity = await AppHost.Get<RemoteIdentityProvider>().GetAsync();
        await using var host = new BotComputer("New host", identity);
        runtime.Dial = (_, _) => host.Dial();
        host.Service.OpenPairing(TimeSpan.FromMinutes(1));
        var link = host.Service.CreatePairingLink(["ws://192.0.2.11:47600/"])!;
        try
        {
            await Complete(runtime.PairAsync(link.ToString(), null, TestContext.Current.CancellationToken));
            await Until(() => shared.Bots.Count == 1, "The paired host must supply its Bot list.");
            var first = runtime.ClientOf(host.Identity.Id)!;
            Assert.Equal(1, host.Dials);
            await Complete(first.DisposeAsync().AsTask());
            await Until(() => runtime.ClientOf(host.Identity.Id) is { } next && !ReferenceEquals(next, first)
                && shared.Bots.Single().HostOnline, "A dropped connection must be replaced without a manual connect.");
            Assert.Equal(2, host.Dials);
        }
        finally { await Complete(runtime.RemoveHostAsync(host.Identity.Id)); }
    }

    [AvaloniaFact]
    public async Task CrossHost_group_owner_discovers_its_own_peers_and_keeps_offline_members()
    {
        var local = AppHost.Get<IBotService>().CreateBot(new NewBotRequest("Owner Bot", "claude", "#3377bb", "blank", null));
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var owner = await AppHost.Get<RemoteIdentityProvider>().GetAsync();
        await using var member = new BotComputer("Member computer", owner);
        using var observer = DeviceIdentity.Create();
        var devices = new PairedPeerStore(null);
        var observerName = new DeviceDescription("Observer", DeviceKind.Desktop);
        devices.Add(observer.PublicKey, observerName);
        await using var service = new RemoteHostService(owner, () => new DeviceDescription("Owner", DeviceKind.Desktop),
            devices, AppHost.Get<HostWorkspace>(), RemoteHostRuntime.Hello);
        runtime.Dial = (_, _) => member.Dial();
        runtime.Hosts.Add(member.Identity.PublicKey, new DeviceDescription("Member computer", DeviceKind.Desktop), ["ws://192.0.2.10:47600/"]);
        try
        {
            await Complete(runtime.ConnectAsync(member.Identity.Id));
            Assert.False(runtime.ClientOf(member.Identity.Id)!.SupportsCrossHostBotGroups);
            var (a, b) = InMemoryTransport.CreatePair();
            _ = service.ServeAsync(b);
            var connect = Octopus.Remote.Client.RemoteHostClient.ConnectAsync(a, observer, observerName,
                PeerExpectation.Paired(owner.PublicKey), RemoteHostRuntime.Hello);
            await Complete(connect);
            await using var client = await connect;
            Assert.True(client.SupportsCrossHostBotGroups);
            var candidates = client.ListBotGroupCandidatesAsync();
            await Complete(candidates);
            var options = await candidates;
            Assert.Contains(options, m => m.BotId == local.Id && m.SourceHostId is null);
            var remote = Assert.Single(options, m => m.SourceHostId == member.Identity.Id);
            Assert.Equal("Member computer bot", remote.BotName);
            var create = client.CreateBotGroupAsync(new()
            {
                Name = "Mixed",
                BotIds = [local.Id, remote.BotId],
                ReplyModeKind = "bot",
                ReplyModeBotId = remote.BotId,
                WorkingDirectory = "owner-project",
            });
            await Complete(create);
            var group = await create;
            Assert.Equal("owner-project", group.WorkingDirectory);
            var saved = Assert.Single(group.Members, m => m.BotId == remote.BotId);
            Assert.Equal(member.Identity.Id, saved.SourceHostId);
            Assert.Equal(BotComputer.BotId, saved.SourceBotId);
            Assert.NotEqual(group.Members[0].ChatId, saved.ChatId);
            var send = client.SendBotGroupMessageAsync(new() { GroupId = group.Id, Revision = group.Revision, MessageId = "owner-message", Text = "Test the route" });
            await Complete(send);
            var groupService = AppHost.Get<Octopus.App.Bots.Groups.IBotGroupService>();
            await Until(() => groupService.ReadRoom(group.Id).Messages.SelectMany(m => m.Turns).Any(t =>
                t.Status is Octopus.Core.Bots.BotGroupTurnStatus.Completed or Octopus.Core.Bots.BotGroupTurnStatus.Failed), "The member host must finish its turn.");
            var read = client.ReadBotGroupRoomAsync(new BotGroupRoomReadRequestMessage { GroupId = group.Id });
            await Complete(read);
            var room = await read;
            var turn = Assert.Single(room.Messages.SelectMany(m => m.Turns));
            Assert.Equal("completed", turn.Status);
            Assert.Equal("Reply from Member computer", turn.Reply);
            Assert.Equal(remote.BotId, turn.BotId);
            Assert.Equal("dedicated-peer-chat", Assert.Single(member.Workspace.Prompts).ItemId);
            Assert.Equal("dedicated-peer-chat", Assert.Single(room.Group.Members, m => m.BotId == remote.BotId).SourceChatId);
            await Complete(runtime.DisconnectAsync(member.Identity.Id));
            var update = client.UpdateBotGroupAsync(new()
            {
                GroupId = group.Id,
                Revision = group.Revision,
                BotIds = [remote.BotId],
                UpdateWorkingDirectory = true,
            });
            await Complete(update);
            Assert.Null((await update).WorkingDirectory);
            Assert.Equal(saved.ChatId, Assert.Single((await update).Members).ChatId);
            var unknown = Octopus.Core.Bots.BotGroupMemberIdentity.Create(member.Identity.Id, "missing-bot");
            var rejected = client.CreateBotGroupAsync(new() { Name = "Unreachable", BotIds = [local.Id, unknown] });
            await Until(() => rejected.IsCompleted, "The owner must reject an unresolvable member.");
            await Assert.ThrowsAsync<RemoteException>(async () => await rejected);
        }
        finally
        {
            await Complete(runtime.DisconnectAllAsync());
        }
    }

    private sealed class BotComputer : IAsyncDisposable
    {
        public const string BotId = "same-bot-id";
        public const string ChatId = "same-chat-id";
        public const string HiddenChatId = "hidden-group-member-chat";
        public const string GroupId = "same-group-id";
        public const string GroupThreadId = "same-thread-id";
        public DeviceIdentity Identity { get; } = DeviceIdentity.Create();
        public BotWorkspace Workspace { get; }
        public RemoteHostService Service { get; }
        public int Dials { get; private set; }

        public BotComputer(string name, DeviceIdentity controller, bool supportsGroups = false)
        {
            var devices = new PairedPeerStore(null);
            devices.Add(controller.PublicKey, new DeviceDescription("Controller", DeviceKind.Desktop));
            Workspace = new BotWorkspace(name, supportsGroups);
            Service = new RemoteHostService(Identity, () => new DeviceDescription(name, DeviceKind.Desktop), devices, Workspace, RemoteHostRuntime.Hello);
        }

        public Task<IMessageTransport> Dial()
        {
            Dials++;
            var (device, host) = InMemoryTransport.CreatePair();
            _ = Service.ServeAsync(host);
            return Task.FromResult<IMessageTransport>(device);
        }

        public async ValueTask DisposeAsync()
        {
            await Service.DisposeAsync();
            Identity.Dispose();
        }
    }

    private sealed class BotWorkspace(string name, bool supportsGroups) : IHostWorkspace
    {
        private string _botName = name + " bot";
        private BotMessage? _publishedBot;
        public void PublishBotSnapshot(BotMessage bot)
        {
            _publishedBot = bot;
            Changed?.Invoke();
        }

        private int _maxHops = 6;
        private readonly List<BotGroupThreadDto> _createdThreads = [];
        private readonly List<BotGroupMessageDto> _createdGroups = [];
        private readonly List<BotMessage> _addedBots = [];
        public ConcurrentQueue<AcpPromptMessage> Prompts { get; } = new();
        public ConcurrentQueue<UpdateBotMessage> Updates { get; } = new();
        public ConcurrentQueue<CreateBotMessage> Creations { get; } = new();
        public Task<BotMessage> CreateBotAsync(CreateBotMessage request)
        {
            Creations.Enqueue(request);
            var bot = new BotMessage { Id = "created-bot", Name = request.Name };
            _addedBots.Add(bot);
            return Task.FromResult(bot);
        }

        public ConcurrentQueue<BotGroupSendMessage> GroupSends { get; } = new();
        public ConcurrentQueue<UpdateBotGroupMessage> GroupUpdates { get; } = new();
        public ConcurrentQueue<CreateBotGroupMessage> GroupCreates { get; } = new();
        public ConcurrentQueue<ImportBotMessage> Imports { get; } = new();
        public bool SupportsBotGroups => supportsGroups;
        public int GroupListCalls { get; private set; }
        public int CreatedGroupThreads => _createdThreads.Count;
        private BotGroupMessageDto Group() => new()
        {
            Id = BotComputer.GroupId,
            Name = name + " group",
            Revision = 7,
            ReplyModeKind = "all",
            MaxHops = _maxHops,
            Members = GroupMembers(),
            Threads = [new BotGroupThreadDto { Id = BotComputer.GroupThreadId, Title = "Topic", Members = GroupMembers() }, .. _createdThreads],
        };
        private List<BotGroupMemberDto> GroupMembers() =>
        [
            new BotGroupMemberDto { BotId = BotComputer.BotId, BotName = name + " Bot", ChatId = BotComputer.ChatId },
            new BotGroupMemberDto { BotId = "helper-bot-id", BotName = name + " Helper", ChatId = "helper-chat-id" },
        ];
        public Task<BotGroupMessageDto> UpdateBotGroupAsync(UpdateBotGroupMessage request)
        {
            GroupUpdates.Enqueue(request);
            if (request.MaxHops is { } max) _maxHops = max;
            Changed?.Invoke();
            return Task.FromResult(Group());
        }
        public Task<BotGroupMessageDto> CreateBotGroupAsync(CreateBotGroupMessage request)
        {
            GroupCreates.Enqueue(request);
            var group = new BotGroupMessageDto { Id = "created-group-id", Name = request.Name, Members = GroupMembers(), ReplyModeKind = request.ReplyModeKind ?? "mentions" };
            _createdGroups.Add(group);
            Changed?.Invoke();
            return Task.FromResult(group);
        }
        public Task<BotMessage> ImportBotAsync(ImportBotMessage request)
        {
            Imports.Enqueue(request);
            var bot = new BotMessage { Id = "imported-bot-id", Name = "Imported remotely", AgentId = "claude", SettingsVersion = 1 };
            _addedBots.Add(bot);
            Changed?.Invoke();
            return Task.FromResult(bot);
        }
        public Task<BotGroupThreadDto> CreateBotGroupThreadAsync(string groupId)
        {
            Assert.Equal(BotComputer.GroupId, groupId);
            var thread = new BotGroupThreadDto { Id = "new-thread-id", Title = "New topic", Members = GroupMembers() };
            _createdThreads.Add(thread);
            Changed?.Invoke();
            return Task.FromResult(thread);
        }
        public Task<IReadOnlyList<BotGroupMessageDto>> ListBotGroupsAsync()
        {
            GroupListCalls++;
            return Task.FromResult<IReadOnlyList<BotGroupMessageDto>>([Group(), .. _createdGroups]);
        }
        public Task<BotGroupRoomSnapshotMessage> ReadBotGroupRoomAsync(BotGroupRoomReadRequestMessage request)
        {
            var group = request.GroupId == BotComputer.GroupId ? Group() : _createdGroups.Single(g => g.Id == request.GroupId);
            var first = new BotGroupEntryDto
            {
                Id = "same-group-message-id",
                GroupId = request.GroupId,
                ThreadId = request.ThreadId,
                Sequence = 1,
                Text = name + (request.ThreadId is null ? " main room" : " topic"),
                Turns = [new BotGroupTurnDto { BotId = BotComputer.BotId, BotName = name + " Bot", ChatId = BotComputer.HiddenChatId, Status = "completed", Reply = name + " Bot reply" }],
            };
            var snapshot = new BotGroupRoomSnapshotMessage { Group = group, ThreadId = request.ThreadId, Messages = [first] };
            if (request.ThreadId == BotComputer.GroupThreadId)
            {
                var helper = group.Members.Single(m => m.BotId == "helper-bot-id");
                first.Turns.Add(new BotGroupTurnDto { OperationId = "helper-turn", BotId = helper.BotId, BotName = helper.BotName, ChatId = helper.ChatId, Status = "running" });
                snapshot.Approvals.Add(new BotGroupApprovalDto
                {
                    ApprovalId = "helper-approval",
                    GroupId = request.GroupId,
                    ThreadId = request.ThreadId,
                    BotId = helper.BotId,
                    BotName = helper.BotName,
                    ChatId = helper.ChatId,
                    Title = "Confirm the change",
                });
            }
            return Task.FromResult(snapshot);
        }
        public Task<BotGroupEntryDto> SendBotGroupMessageAsync(BotGroupSendMessage request)
        {
            GroupSends.Enqueue(request);
            Changed?.Invoke();
            return Task.FromResult(new BotGroupEntryDto { Id = request.MessageId, GroupId = request.GroupId, ThreadId = request.ThreadId, Sequence = 2, Text = request.Text });
        }
        public HostInfoMessage Info => new() { Name = name, Os = "windows", Home = "C:/host" };
        public event Action? Changed;
        public event Action<ItemMessage>? ItemChanged { add { } remove { } }
        private static BotChatMessage Chat() => new() { Id = BotComputer.ChatId, BotId = BotComputer.BotId, Title = "Shared chat", Kind = "home", Surface = ItemSurfaces.Gui };
        private BotMessage Bot() => _publishedBot ?? new()
        {
            Id = BotComputer.BotId,
            Name = _botName,
            AgentId = "claude",
            Model = "host-model",
            Icon = "Rocket",
            SettingsVersion = 1,
            HomePath = "C:/host/bot",
            HomeChatId = BotComputer.ChatId,
            Chats = [Chat()],
        };
        public Task<IReadOnlyList<BotMessage>> ListBotsAsync() => Task.FromResult<IReadOnlyList<BotMessage>>(supportsGroups
            ? [Bot(), new BotMessage { Id = "helper-bot-id", Name = name + " Helper", Icon = "Wrench", Color = "#10b981" }, .. _addedBots]
            : [Bot(), .. _addedBots]);
        public Task<BotMessage> UpdateBotAsync(UpdateBotMessage request)
        {
            Assert.Equal(BotComputer.BotId, request.BotId);
            Updates.Enqueue(request);
            if (request.Name is not null) _botName = request.Name;
            Changed?.Invoke();
            return Task.FromResult(Bot());
        }
        private Action<AcpUpdateMessage>? _memberUpdated;
        private readonly AcpSnapshotMessage _memberRoom = new() { ItemId = "dedicated-peer-chat", State = AcpStates.Ready };
        public Task<BotChatMessage> CreateBotChatAsync(CreateBotChatMessage request)
        {
            Assert.Equal(BotComputer.BotId, request.BotId);
            return Task.FromResult(new BotChatMessage { BotId = request.BotId, Id = _memberRoom.ItemId, Title = request.Title!, Surface = ItemSurfaces.Gui });
        }
        private int _chatOpens;
        private int _chatAttachments;
        public int ChatOpens => Volatile.Read(ref _chatOpens);
        public int ChatAttachments => Volatile.Read(ref _chatAttachments);
        public Task? HoldFirstChatOpen { get; set; }
        public async Task<BotChatMessage> OpenBotChatAsync(string botId, string chatId)
        {
            if (Interlocked.Increment(ref _chatOpens) == 1 && HoldFirstChatOpen is { } pending) await pending;
            Assert.Equal(BotComputer.BotId, botId);
            if (_publishedBot is { } published) return published.Chats.Single(c => c.Id == chatId);
            Assert.Contains(chatId, new[] { BotComputer.ChatId, BotComputer.HiddenChatId, _memberRoom.ItemId });
            return chatId == BotComputer.ChatId ? Chat() : new BotChatMessage { Id = chatId, BotId = botId, Title = "Member session", Surface = ItemSurfaces.Gui };
        }
        public Task<IAcpAttachment> AttachConversationAsync(string itemId, Action<AcpUpdateMessage> updated)
        {
            Interlocked.Increment(ref _chatAttachments);
            if (itemId == _memberRoom.ItemId)
            {
                _memberUpdated = updated;
                return Task.FromResult<IAcpAttachment>(new Conversation(_memberRoom));
            }
            var chat = _publishedBot?.Chats.Single(c => c.Id == itemId);
            if (chat is null) Assert.Contains(itemId, new[] { BotComputer.ChatId, BotComputer.HiddenChatId });
            return Task.FromResult<IAcpAttachment>(new Conversation(new AcpSnapshotMessage
            {
                ItemId = itemId,
                State = AcpStates.Ready,
                AgentName = chat?.AgentId ?? "Claude",
                Entries = [new AcpEntryMessage { Id = "same-entry-id", Kind = AcpEntryKinds.Assistant, Text = chat?.Id ?? name + " history" }],
            }));
        }
        public Task<AcpMentionTargetsMessage> ListMentionTargetsAsync(AcpMentionTargetsRequestMessage request) =>
            Task.FromResult(new AcpMentionTargetsMessage
            {
                Targets =
                [
                    new() { Kind = "agent", TargetId = "codex", Name = "Codex" },
                    new() { Kind = "device-agent", TargetId = name + "-1/codex", Name = "Mini/Codex", AgentId = "codex" },
                    new() { Kind = "device-agent", TargetId = name + "-2/codex", Name = "Mini/Codex", AgentId = "codex" },
                ],
            });

        public Task PromptAsync(AcpPromptMessage prompt)
        {
            Assert.Contains(prompt.ItemId, new[] { BotComputer.ChatId, _memberRoom.ItemId });
            Prompts.Enqueue(prompt);
            if (prompt.ItemId == _memberRoom.ItemId)
            {
                _memberRoom.Sequence++;
                _memberRoom.Entries =
                [
                    new AcpEntryMessage { Id = "u", Kind = AcpEntryKinds.User, Text = prompt.Text },
                    new AcpEntryMessage { Id = "a", AfterId = "u", Kind = AcpEntryKinds.Assistant, Text = "Reply from " + name },
                ];
                _memberUpdated?.Invoke(new AcpUpdateMessage { ItemId = prompt.ItemId, Sequence = _memberRoom.Sequence, State = AcpStates.Ready, Upserts = _memberRoom.Entries });
            }
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync() => Task.FromResult<IReadOnlyList<AgentMessage>>(
            [new AgentMessage { Id = "claude", Name = "Claude", SupportsAcp = true, IsDefault = true, DefaultSurface = ItemSurfaces.Gui }]);
        public Task<IReadOnlyList<ProjectMessage>> ListProjectsAsync() => Task.FromResult<IReadOnlyList<ProjectMessage>>([]);
        public Task<IReadOnlyList<ItemMessage>> ListItemsAsync(string projectId) => Task.FromResult<IReadOnlyList<ItemMessage>>([]);
        public Task<ProjectMessage> CreateProjectAsync(CreateProjectMessage request) => throw new NotSupportedException();
        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request) => throw new NotSupportedException();
        public Task RemoveItemAsync(string itemId) => throw new NotSupportedException();
        public Task RenameItemAsync(string itemId, string? title) => throw new NotSupportedException();
        public Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink) => throw new NotSupportedException();
        public Task RestartAsync(string itemId) => throw new NotSupportedException();
        public Task<string> ResolveAsync(string path) => throw new NotSupportedException();
        public Task<IReadOnlyList<FileEntryMessage>> ListAsync(string directory) => throw new NotSupportedException();
        public Task<bool> ExistsAsync(string path) => throw new NotSupportedException();
        public Task<(byte[] Data, long Size)> ReadAsync(string path, long offset, int length) => throw new NotSupportedException();
        public Task WriteAsync(string path, string upload, byte[] data, bool last) => throw new NotSupportedException();
        public Task CreateFileAsync(string path) => throw new NotSupportedException();
        public Task CreateDirectoryAsync(string path) => throw new NotSupportedException();
        public Task RenameAsync(string path, string newPath) => throw new NotSupportedException();
        public Task DeleteAsync(string path, bool isDirectory) => throw new NotSupportedException();
        public Task<IDisposable> WatchAsync(string folder, Action changed) => throw new NotSupportedException();
        public Task<BrowseFolderResultMessage> BrowseFolderAsync(BrowseFolderMessage request) => throw new NotSupportedException();
        public Task<string> BrowseCreateDirectoryAsync(CreateBrowseFolderMessage request) => throw new NotSupportedException();
        public Task<string> GitAsync(string method, string arguments) => throw new NotSupportedException();
    }

    private sealed class Conversation(AcpSnapshotMessage snapshot) : IAcpAttachment
    {
        public AcpSnapshotMessage Snapshot => snapshot;
        public void Dispose() { }
    }
}
