using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Hosts;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class MobileBotsTests
{
    [AvaloniaFact]
    public async Task BotsTab_AggregatesCrossHostBots_ResolvesApprovals_AndHandlesDeepLinkImport()
    {
        using var phone = new Phone();
        var hostsPage = phone.Top<HostsPage>();
        var hostsVm = Assert.IsType<HostsViewModel>(hostsPage.DataContext);

        // Switch to the dedicated Bots tab (Scheme A 4-tab bar)
        hostsVm.SelectedTab = HostsViewModel.TabBots;
        Assert.True(hostsVm.IsBotsTab);
        Assert.Equal(2, hostsVm.Bots.TotalBotCount);
        Assert.True(hostsVm.Bots.TotalNeedsCount >= 1);
        Assert.Contains("(", hostsVm.BotsTabLabel);

        // 西瓜 card is expanded with pending work item & embedded active chats
        var xiguaCard = hostsVm.Bots.VisibleBots.Single(c => c.Name == "西瓜");
        Assert.True(xiguaCard.IsExpanded);
        Assert.True(xiguaCard.HasPendingWorkItems);
        Assert.Equal(3, xiguaCard.ActiveChats.Count);

        // 1-tap inline approval resolves the pending work item
        var itemVm = xiguaCard.PendingWorkItems[0];
        await itemVm.Options[0].ChooseCommand.ExecuteAsync(null);
        Assert.Equal(0, hostsVm.Bots.TotalNeedsCount);

        // Filter by working bots
        hostsVm.Bots.SelectFilterWorkingCommand.Execute(null);
        Assert.NotEmpty(hostsVm.Bots.VisibleBots);
        hostsVm.Bots.SelectFilterAllCommand.Execute(null);

        // Create a new Bot via sheet command -> navigates to BotDetailPage
        hostsVm.Bots.OpenNewBotCommand.Execute(null);
        hostsVm.Bots.NewBotName = "测试助手";
        await hostsVm.Bots.ConfirmCreateBotCommand.ExecuteAsync(null);
        Assert.Equal(3, hostsVm.Bots.TotalBotCount);
        Assert.IsType<BotDetailPage>(phone.Shell.Top);

        // Deep-link octopus://bot/import opens Bots tab & pre-fills Import Sheet
        phone.Shell.HandleDeepLink(new Uri("octopus://bot/import?data=demo-test"));
        Assert.IsType<HostsPage>(phone.Shell.Top);
        Assert.Equal(HostsViewModel.TabBots, hostsVm.SelectedTab);
        Assert.True(hostsVm.Bots.IsImportOpen);
        Assert.Equal("octopus://bot/import?data=demo-test", hostsVm.Bots.ImportLink);

        await hostsVm.Bots.ConfirmImportBotCommand.ExecuteAsync(null);
        Assert.Equal(4, hostsVm.Bots.TotalBotCount);
        Assert.IsType<BotDetailPage>(phone.Shell.Top);
    }

    [AvaloniaFact]
    public async Task BotSettings_CanSwitchDefaultAgentWithoutRewritingPreviousHome()
    {
        using var phone = new Phone();
        var bot = phone.Workspace.Hosts.SelectMany(h => h.Bots).Single(b => b.Id == "bot-xigua");
        var original = bot.Chats.Single(c => c.Id == bot.HomeChatId);
        var originalAgent = original.AgentId;
        phone.Shell.ShowBot(bot, BotDetailTab.Settings);
        var settings = phone.Top<BotDetailPage>();
        var vm = Assert.IsType<BotDetailViewModel>(settings.DataContext);
        var originalOption = bot.Host.Agents.Single(a => a.Id == bot.AgentId);
        var choice = bot.Host.Agents.Select((a, i) => (a.Id, Index: i)).First(a => a.Id != bot.AgentId);
        Assert.True(vm.CanSelectDefaultAgent);
        var row = settings.FindControl<Control>("DefaultAgentRow")!;
        Assert.True(Phone.Until(() => row.GetVisualDescendants().OfType<TextBlock>()
            .Any(t => t.Text == originalOption.Name && t.IsEffectivelyVisible && t.Bounds.Width > 0)));
        TapWhenReady(phone, row);
        Assert.True(Phone.Until(() => vm.IsDefaultAgentPickerOpen));
        var picker = settings.FindControl<ListBox>("DefaultAgentOptions")!;
        Assert.True(Phone.Until(() => picker.ContainerFromIndex(choice.Index) is Control { Bounds.Width: > 0 }));
        TapWhenReady(phone, picker.ContainerFromIndex(choice.Index)!);
        Assert.True(Phone.Until(() => vm.SelectedDefaultAgentIndex == choice.Index));
        Assert.Equal(originalOption.Id, bot.AgentId); // Choosing does not write before Save.

        var save = settings.FindControl<Control>("SaveDefaultAgentButton")!;
        TapWhenReady(phone, save);

        Assert.True(Phone.Until(() => bot.AgentId == choice.Id));
        var home = Assert.Single(bot.Chats, c => c.IsHome);
        Assert.Equal(bot.HomeChatId, home.Id);
        Assert.Equal(choice.Id, home.ToRemoteSession().AgentId);
        Assert.NotEqual(original.Id, home.Id);
        Assert.Contains(original, bot.Chats);
        Assert.Equal(originalAgent, original.AgentId);
        Assert.False(original.IsHome);
        Assert.Null(vm.ErrorMessage);
        vm.SelectedTab = (int)BotDetailTab.Sessions;
        Assert.Equal(home.Id, vm.ActiveChats[0].Chat.Id);
        await vm.ActiveChats[0].OpenCommand.ExecuteAsync(null);
        var page = phone.Top<Octopus.Mobile.Conversations.ConversationPage>();
        var conversation = Assert.IsType<Octopus.Mobile.Conversations.ConversationViewModel>(page.DataContext);
        Assert.Equal(home.Id, conversation.Session.Id);
        Assert.Equal(choice.Id, conversation.Session.AgentId);
    }

    [AvaloniaFact]
    public async Task BotConnectors_AddLuckinWithTokenFromThePhone_AndForgetTheTokenAfterwards()
    {
        using var phone = new Phone();
        var bot = phone.Workspace.Hosts.SelectMany(h => h.Bots).Single(b => b.Id == "bot-xigua");
        phone.Shell.ShowBot(bot, BotDetailTab.Connectors);
        var vm = Assert.IsType<BotDetailViewModel>(phone.Top<BotDetailPage>().DataContext);

        vm.OpenAddConnectorCommand.Execute(null);
        Assert.True(vm.IsAddConnectorOpen);
        // OAuth-only apps need a sign-in on the computer, so the phone only offers token / key / no-auth ones.
        var luckin = Octopus.Core.Bots.BotCatalog.ConnectorApps.Where(a => a.AuthMode != "oauth" && !string.IsNullOrWhiteSpace(a.McpUrl))
            .Select((a, i) => (a.Id, Index: i)).Single(a => a.Id == "luckin").Index;
        vm.SelectedConnectorAppIndex = luckin;
        Assert.True(vm.ShowConnectorToken);
        Assert.False(vm.CanSaveConnector);

        vm.ConnectorToken = "secret-token";
        Assert.True(vm.CanSaveConnector);
        await vm.SaveConnectorCommand.ExecuteAsync(null);

        var connector = Assert.Single(bot.Connectors, c => c.AppId == "luckin");
        Assert.True(connector.HasSecret);
        Assert.True(connector.Enabled);
        Assert.False(vm.IsAddConnectorOpen);
        Assert.Equal("", vm.ConnectorToken);
    }

    [AvaloniaFact]
    public async Task BotConnectors_TappingAConnectedRow_ReopensItsTokenSheet()
    {
        using var phone = new Phone();
        var bot = phone.Workspace.Hosts.SelectMany(h => h.Bots).Single(b => b.Id == "bot-xigua");
        await phone.Workspace.ConfigureBotConnectorAsync(bot, "luckin", null, "t1");
        phone.Shell.ShowBot(bot, BotDetailTab.Connectors);
        var vm = Assert.IsType<BotDetailViewModel>(phone.Top<BotDetailPage>().DataContext);
        var row = Assert.Single(vm.Connectors, c => c.Connector.AppId == "luckin");

        Assert.True(row.CanEdit);
        row.EditCommand.Execute(null);

        Assert.True(vm.IsAddConnectorOpen);
        Assert.True(vm.ShowConnectorToken);
        Assert.Contains("luckin", Octopus.Core.Bots.BotCatalog.ConnectorApps.Select(a => a.Id));
        Assert.False(vm.CanSaveConnector);
    }

    [AvaloniaFact]
    public void BotSettings_ScrollsLongModelMenuAndSavesOrClearsTheSelectedModel()
    {
        using var phone = new Phone();
        var bot = phone.Workspace.Hosts.SelectMany(h => h.Bots).Single(b => b.Id == "bot-xigua");
        bot.CanEditDefaultModel = true;
        var models = Enumerable.Range(1, 50).Select(i => $"Model {i:D2}").ToArray();
        bot.Host.Agents = bot.Host.Agents.Select(a => a.Id == bot.AgentId ? a with { Models = models } : a).ToArray();
        phone.Shell.ShowBot(bot, BotDetailTab.Settings);
        var page = phone.Top<BotDetailPage>();
        var vm = Assert.IsType<BotDetailViewModel>(page.DataContext);
        var row = page.FindControl<Control>("DefaultAgentRow")!;
        Assert.True(Phone.Until(() => row.Bounds.Width > 0));
        TapWhenReady(phone, row);
        Assert.True(Phone.Until(() => vm.IsDefaultAgentPickerOpen));
        var modelButton = page.FindControl<Control>("DefaultModelButton")!;
        var menu = page.FindControl<Avalonia.Controls.Primitives.Popup>("DefaultModelMenu")!;
        var picker = page.FindControl<ListBox>("DefaultModelOptions")!;
        Assert.False(menu.IsOpen);
        var triggerText = Assert.Single(modelButton.GetVisualDescendants().OfType<TextBlock>());
        Assert.Equal(vm.DefaultModelNames[vm.SelectedDefaultModelIndex], triggerText.Text);
        TapWhenReady(phone, modelButton, touch: true);
        Assert.True(Phone.Until(() => menu.IsOpen && picker.ContainerFromIndex(0) is Control { Bounds.Height: > 0 }),
            $"Model popup open={menu.IsOpen}, width={menu.Width}, options={picker.ItemCount}, list bounds={picker.Bounds}.");
        var scroller = picker.ContainerFromIndex(0)!.GetVisualAncestors().OfType<ScrollViewer>().First();
        Assert.True(scroller.Extent.Height > scroller.Viewport.Height);
        Assert.True(scroller.Bounds.Height <= menu.MaxHeight);
        var save = page.FindControl<Control>("SaveDefaultAgentButton")!;
        var last = models.Length; // Index 0 follows the host default.
        Assert.False(IsVisibleInPicker(last));
        SwipeTo(last, towardsEnd: true);
        TapWhenReady(phone, picker.ContainerFromIndex(last)!, touch: true);
        Assert.True(Phone.Until(() => !menu.IsOpen && vm.SelectedDefaultModelIndex == last));
        Assert.Null(bot.DefaultModelId);
        TapWhenReady(phone, save);
        Assert.True(Phone.Until(() => bot.DefaultModelId is not null));
        var chosen = bot.DefaultModelId;
        Assert.Equal(bot.AgentId + "/" + models[^1], chosen);
        Assert.Equal(chosen, vm.DefaultModelSummary);

        TapWhenReady(phone, row);
        Assert.True(Phone.Until(() => vm.IsDefaultAgentPickerOpen));
        Assert.True(Phone.Until(() => vm.SelectedDefaultModelIndex == last));
        TapWhenReady(phone, modelButton, touch: true);
        Assert.True(Phone.Until(() => menu.IsOpen));
        Assert.True(phone.Shell.HandleBackRequest());
        Assert.False(menu.IsOpen);
        Assert.True(vm.IsDefaultAgentPickerOpen);
        TapWhenReady(phone, modelButton, touch: true);
        Assert.True(Phone.Until(() => menu.IsOpen && picker.ContainerFromIndex(last) is Control { Bounds.Height: > 0 }));
        scroller = picker.ContainerFromIndex(last)!.GetVisualAncestors().OfType<ScrollViewer>().First();
        SwipeTo(0, towardsEnd: false);
        TapWhenReady(phone, picker.ContainerFromIndex(0)!, touch: true);
        Assert.True(Phone.Until(() => vm.SelectedDefaultModelIndex == 0));
        TapWhenReady(phone, save);
        Assert.True(Phone.Until(() => bot.DefaultModelId is null));
        Assert.Null(vm.ErrorMessage);

        bool IsVisibleInPicker(int index)
        {
            if (picker.ContainerFromIndex(index) is not Control { Bounds.Height: > 0 } item) return false;
            var center = item.TranslatePoint(new Point(item.Bounds.Width / 2, item.Bounds.Height / 2), scroller);
            return center is { } point && point.Y > 2 && point.Y < scroller.Bounds.Height - 2;
        }

        void SwipeTo(int index, bool towardsEnd)
        {
            var popup = TopLevel.GetTopLevel(scroller)!;
            var sheetPosition = save.TranslatePoint(default, phone.Window)!.Value;
            for (var i = 0; i < models.Length && !IsVisibleInPicker(index); i++)
            {
                var direction = towardsEnd ? -1 : 1;
                var start = scroller.TranslatePoint(new Point(scroller.Bounds.Width / 2,
                    scroller.Bounds.Height * (towardsEnd ? .8 : .2)), popup)!.Value;
                var end = start + new Point(0, direction * scroller.Bounds.Height * .6);
                using var finger = popup.TouchBegin(start);
                popup.TouchMove(finger, start + new Point(0, direction * 16));
                Phone.Pump();
                popup.TouchMove(finger, end);
                Phone.Pump();
                // Check before release: the parent sheet could spring back after stealing the drag.
                Assert.Equal(sheetPosition, save.TranslatePoint(default, phone.Window)!.Value);
                Assert.True(vm.IsDefaultAgentPickerOpen);
                popup.TouchEnd(finger, end);
                Phone.Pump();
            }
            Assert.True(IsVisibleInPicker(index), $"Touch swipes did not reveal model {index}.");
        }
    }

    [AvaloniaFact]
    public void BotSettings_ShowsSavedAgentWhileHostCatalogIsUnavailable()
    {
        using var phone = new Phone();
        var bot = phone.Workspace.Hosts.SelectMany(h => h.Bots).Single(b => b.Id == "bot-xigua");
        var savedId = bot.AgentId;
        bot.Host.Agents = [];
        phone.Shell.ShowBot(bot, BotDetailTab.Settings);
        var settings = phone.Top<BotDetailPage>();
        var vm = Assert.IsType<BotDetailViewModel>(settings.DataContext);
        var row = settings.FindControl<Control>("DefaultAgentRow")!;
        Assert.True(Phone.Until(() => row.GetVisualDescendants().OfType<TextBlock>()
            .Any(t => t.Text == savedId && t.IsEffectivelyVisible && t.Bounds.Width > 0)));
        Assert.False(vm.CanSelectDefaultAgent);
        Assert.False(vm.IsDefaultAgentPickerOpen);
    }

    private static void TapWhenReady(Phone phone, Control control, bool touch = false)
    {
        var top = TopLevel.GetTopLevel(control) ?? phone.Window;
        Point? previous = null;
        Point point = default;
        string? hitType = null;
        Assert.True(Phone.Until(() =>
        {
            var candidate = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), top);
            var hit = candidate is { } position ? top.InputHitTest(position) as Visual : null;
            hitType = hit?.GetType().Name;
            if (candidate is not { } center || !control.IsEffectivelyVisible || !control.IsEffectivelyEnabled ||
                hit is null || (hit != control && !hit.GetVisualAncestors().Contains(control)))
            {
                previous = null;
                return false;
            }

            // Wait for the sheet's entrance/layout to stop moving the actual hit target.
            var stable = center == previous;
            previous = point = center;
            return stable;
        }), $"{control.Name ?? control.GetType().Name} never became tappable. Bounds={control.Bounds}, visible={control.IsEffectivelyVisible}, enabled={control.IsEffectivelyEnabled}, children={control.GetVisualChildren().Count()}, hit={hitType}.");
        if (touch)
        {
            using var finger = top.TouchBegin(point);
            top.TouchEnd(finger, point);
        }
        else
        {
            top.MouseDown(point, MouseButton.Left);
            top.MouseUp(point, MouseButton.Left);
        }
        Phone.Pump();
    }

    [AvaloniaFact]
    public async Task BotDetailPage_FullSessionLifecycle_Connectors_AndSettingsWork()
    {
        using var phone = new Phone();
        var xigua = phone.Workspace.Hosts.SelectMany(h => h.Bots).Single(b => b.Id == "bot-xigua");

        phone.Shell.ShowBot(xigua, BotDetailTab.Sessions);
        var page = phone.Top<BotDetailPage>();
        var vm = Assert.IsType<BotDetailViewModel>(page.DataContext);

        // Initial sessions: 3 active + 1 closed history
        Assert.True(vm.IsSessionsTab);
        Assert.Equal(3, vm.ActiveChats.Count);
        Assert.Single(vm.ClosedChats);

        // Create a new sub-chat -> opens session page
        vm.OpenNewChatCommand.Execute(null);
        vm.NewChatTitle = "排查移动重连";
        await vm.ConfirmCreateChatCommand.ExecuteAsync(null);
        Assert.Equal(4, xigua.Chats.Count(c => c.IsOpen));
        phone.Shell.Back();

        // Rename the created chat
        var created = xigua.Chats.Single(c => c.Title == "排查移动重连");
        vm.ActiveChats.Single(c => c.Chat.Id == created.Id).OpenMenuCommand.Execute(null);
        Assert.True(vm.IsChatMenuOpen);
        Assert.True(vm.MenuChatCanDelete);
        vm.StartRenameMenuChatCommand.Execute(null);
        vm.RenameTitle = "重连修复记录";
        await vm.ConfirmRenameChatCommand.ExecuteAsync(null);
        Assert.Equal("重连修复记录", created.Title);

        // Close chat -> moves from ActiveChats to ClosedChats (preserving history)
        vm.ActiveChats.Single(c => c.Chat.Id == created.Id).OpenMenuCommand.Execute(null);
        await vm.CloseMenuChatCommand.ExecuteAsync(null);
        Assert.False(created.IsOpen);
        Assert.Equal(2, vm.ClosedChats.Count);

        // Reopen from ClosedChats -> moves back to ActiveChats
        await vm.ClosedChats.Single(c => c.Chat.Id == created.Id).ReopenCommand.ExecuteAsync(null);
        Assert.True(created.IsOpen);
        phone.Shell.Back();

        // Delete non-Home chat
        vm.ActiveChats.Single(c => c.Chat.Id == created.Id).OpenMenuCommand.Execute(null);
        await vm.DeleteMenuChatCommand.ExecuteAsync(null);
        Assert.DoesNotContain(xigua.Chats, c => c.Id == created.Id);

        // Connectors tab: toggle Remote MCP switch
        vm.SelectedTab = (int)BotDetailTab.Connectors;
        Assert.True(vm.IsConnectorsTab);
        var gh = vm.Connectors.Single(c => c.Connector.AppId == "github");
        gh.IsEnabled = false;
        await Task.Delay(20);
        Assert.False(gh.Connector.Enabled);

        // Settings tab: toggle look-around & memory maintenance
        vm.SelectedTab = (int)BotDetailTab.Settings;
        Assert.True(vm.IsSettingsTab);
        vm.LookAroundEnabled = false;
        vm.TidyUpMemoryEnabled = false;
        await Task.Delay(20);
        Assert.False(xigua.LookAroundEnabled);
        Assert.False(xigua.TidyUpMemoryEnabled);
    }
}
