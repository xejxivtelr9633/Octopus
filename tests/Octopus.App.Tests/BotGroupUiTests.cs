using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.Agents;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Common.Mentions;
using Octopus.App.Composition;
using Octopus.App.Dialogs;
using Octopus.App.Services;
using Octopus.Core.Bots;
using Octopus.Ssh;
using Octopus.Storage;
using TKCode.Arc.Icons.Lucide;
using Xunit;

namespace Octopus.App.Tests;

public sealed class BotGroupUiTests
{
    private sealed class FixedWindowAccessor(TopLevel window) : IWindowAccessor
    {
        public TopLevel? Window { get; set; } = window;
    }

    [AvaloniaFact]
    public async Task NewGroupDialog_opens_cleanly_and_toggles_members_without_error()
    {
        var window = new Window { Width = 1000, Height = 700 };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var dialogs = new DialogService(
            new FixedWindowAccessor(window),
            AppHost.Get<IPickerService>(),
            AppHost.Get<ISshHostCatalog>(),
            AppHost.Get<IProjectIconStore>());

        var bot1 = new BotDefinition { Id = "b1", Name = "小李", AgentId = "claude", Color = "#d97757" };
        var bot2 = new BotDefinition { Id = "b2", Name = "小王", AgentId = "codex", Color = "#5b5bd6" };

        var task = dialogs.AskNewBotGroupAsync([bot1, bot2]);
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();

        if (task.IsFaulted)
        {
            throw task.Exception!;
        }

        Assert.False(task.IsCompleted, "Dialog should stay open waiting for user action.");

        // Also validate editing an existing group does not throw during construction or toggle.
        var dialogVm = new BotGroupDialogViewModel([bot1, bot2]);
        Assert.Equal(2, dialogVm.SelectedCount);
        Assert.True(dialogVm.CanConfirm);
        dialogVm.Members[0].ToggleCommand.Execute(null);
        Assert.Equal(1, dialogVm.SelectedCount);
        dialogVm.Members[1].ToggleCommand.Execute(null);
        Assert.Equal(0, dialogVm.SelectedCount);
        Assert.False(dialogVm.CanConfirm);

        window.Close();
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void BotGroupRoomView_and_RightPanelView_initialize_cleanly()
    {
        var window = new Window { Width = 1000, Height = 700 };
        var roomVm = AppHost.Get<BotGroupRoomViewModel>();
        var rightVm = AppHost.Get<BotGroupRightPanelViewModel>();
        var panelVm = AppHost.Get<BotPanelViewModel>();

        var host = new StackPanel();
        host.Children.Add(new BotPanelView { DataContext = panelVm });
        host.Children.Add(new BotGroupRoomView { DataContext = roomVm });
        host.Children.Add(new BotGroupRightPanelView { DataContext = rightVm });
        window.Content = host;
        window.Show();
        Dispatcher.UIThread.RunJobs();

        window.Close();
    }

    [AvaloniaFact]
    public async Task BotGroupThread_context_menu_allows_deleting_new_threads()
    {
        var bots = AppHost.Get<IBotService>();
        var groups = AppHost.Get<IBotGroupService>();
        var bot = bots.CreateBot(new NewBotRequest("测试助手", "claude", "#d97757", null, null));
        var group = groups.CreateGroup(new CreateBotGroupRequest("测试群组", [bot.Id]));
        var thread = await groups.CreateThreadAsync(group.Id);
        Assert.Single(groups.FindGroup(group.Id)!.Threads);
        Assert.Equal(thread.Id, groups.CurrentThreadId);

        var panelVm = AppHost.Get<BotPanelViewModel>();
        panelVm.Rebuild();

        var groupNode = Assert.Single(panelVm.GroupNodes, n => n.GroupId == group.Id);
        Assert.Equal(2, groupNode.Rooms.Count);
        var mainRoomRow = groupNode.Rooms[0];
        var threadRow = groupNode.Rooms[1];

        Assert.False(mainRoomRow.CanDelete);
        Assert.True(threadRow.CanDelete);

        // Verify right-click context menu attaches cleanly to the thread row in BotPanelView.
        var window = new Window { Width = 360, Height = 700, Content = new BotPanelView { DataContext = panelVm } };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        // Execute delete command (empty new thread deletes directly without blocking modal).
        await threadRow.DeleteCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.Empty(groups.FindGroup(group.Id)!.Threads);
        Assert.Null(groups.CurrentThreadId);

        window.Close();
        await groups.DeleteGroupAsync(group.Id);
        bots.DeleteBot(bot.Id);
    }

    [AvaloniaFact]
    public async Task BotGroupRoomView_triggers_mentions_by_typing_at_without_toolbar_at_button()
    {
        var bots = AppHost.Get<IBotService>();
        var groups = AppHost.Get<IBotGroupService>();
        var bot1 = bots.CreateBot(new NewBotRequest("小李", "claude", "#d97757", null, null));
        var bot2 = bots.CreateBot(new NewBotRequest("小王", "codex", "#5b5bd6", null, null));
        var group = groups.CreateGroup(new CreateBotGroupRequest("提及测试群", [bot1.Id, bot2.Id]));

        var roomVm = AppHost.Get<BotGroupRoomViewModel>();
        roomVm.Refresh();

        var view = new BotGroupRoomView { DataContext = roomVm };
        var window = new Window { Width = 960, Height = 700, Content = view };
        window.Show();
        try
        {
            Frames.Pump();

            // Composer toolbar must not have a dedicated '@' button (mentions are triggered inline by typing '@').
            var composerAtButtons = view.GetVisualDescendants()
                .OfType<Button>()
                .Where(b => b.Classes.Contains("group-composer-chip"))
                .SelectMany(b => b.GetVisualDescendants().OfType<LucideIcon>())
                .Where(i => i.Kind == LucideIconKind.AtSign)
                .ToList();
            Assert.Empty(composerAtButtons);

            var box = view.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "ComposerInput");
            Assert.Single(box.GetVisualDescendants().OfType<MentionHighlightLayer>());

            // Typing '@' opens the inline picker with @everyone and room members.
            roomVm.ComposerText = "@";
            roomVm.ComposerCaretIndex = 1;
            Frames.Pump();
            Assert.True(roomVm.IsMentionPopupOpen);
            Assert.Equal(3, roomVm.FilteredMentions.Count);
            Assert.Equal("@everyone", roomVm.FilteredMentions[0].TokenText);
            Assert.True(roomVm.FilteredMentions[0].IsSelected);

            // Up/Down moves selection and Escape dismisses the popup.
            Assert.True(roomVm.MoveMentionSelection(1));
            Assert.False(roomVm.FilteredMentions[0].IsSelected);
            Assert.True(roomVm.FilteredMentions[1].IsSelected);

            box.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Escape,
                Source = box,
            });
            Frames.Pump();
            Assert.False(roomVm.IsMentionPopupOpen);

            // Typing '@' after CJK text filters members and inserts a leading space so BotGroupMentionParser recognizes it.
            roomVm.ComposerText = "请@小王";
            roomVm.ComposerCaretIndex = roomVm.ComposerText.Length;
            Frames.Pump();
            Assert.True(roomVm.IsMentionPopupOpen);
            var matched = Assert.Single(roomVm.FilteredMentions);
            Assert.Equal("@小王", matched.TokenText);

            // Pressing Enter while the inline picker is open commits the mention instead of sending.
            box.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Enter,
                Source = box,
            });
            Frames.Pump();

            Assert.False(roomVm.IsMentionPopupOpen);
            Assert.Equal("请 @小王 ", roomVm.ComposerText);
            Assert.Equal(roomVm.ComposerText.Length, roomVm.ComposerCaretIndex);
            Assert.False(roomVm.HasAudienceError);
            Assert.Contains("小王", roomVm.AudiencePreviewText);

            // Inline mention is tracked as an atomic highlighted token.
            var spans = MentionEditing.GetSpans(box);
            var span = Assert.Single(spans);
            Assert.Equal("@小王", span.Token.Text);

            // Backspacing into the token removes the entire @小王 atomically.
            var beforeDelete = box.Text!;
            box.Text = beforeDelete.Remove(span.End - 1, 1);
            Frames.Pump();
            Assert.Equal("请  ", box.Text);
            Assert.Empty(MentionEditing.GetSpans(box));
        }
        finally
        {
            roomVm.ComposerText = "";
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await groups.DeleteGroupAsync(group.Id);
            bots.DeleteBot(bot1.Id);
            bots.DeleteBot(bot2.Id);
        }
    }

    [AvaloniaFact]
    public async Task Panel_mentions_target_the_owning_room_when_group_bot_and_chat_ids_match()
    {
        var bots = AppHost.Get<IBotService>();
        var groups = AppHost.Get<IBotGroupService>();
        var bot = bots.CreateBot(new NewBotRequest("Sage", "claude", "#d97757", null, null));
        var group = groups.CreateGroup(new CreateBotGroupRequest("Team", [bot.Id]));
        var firstRoom = AppHost.Get<BotGroupRoomViewModel>();
        var firstPanel = AppHost.Get<BotGroupRightPanelViewModel>();
        try
        {
            // Mirror the identifiers, as two independently paired hosts are allowed to do.
            var otherStore = new InMemoryBotGroupStore();
            otherStore.Update(document => document.Groups.Add(group));
            using var otherGroups = new BotGroupService(otherStore, bots, () => null);
            var dialogs = AppHost.Get<IDialogService>();
            var catalog = AppHost.Get<IAgentCatalog>();
            using var otherRoom = new BotGroupRoomViewModel(otherGroups, bots, dialogs, catalog);
            using var otherPanel = new BotGroupRightPanelViewModel(otherGroups, bots, dialogs, catalog);

            otherRoom.ComposerText = "other draft";
            Assert.Single(firstPanel.Members).MentionCommand.Execute(null);
            Assert.Contains("@Sage", firstRoom.ComposerText);
            Assert.Equal("other draft", otherRoom.ComposerText);

            firstRoom.ComposerText = "first draft";
            otherRoom.ComposerText = "";
            otherPanel.OpenInlineInspector(bot.Id);
            otherPanel.MentionInspectedBotCommand.Execute(null);
            Assert.Contains("@Sage", otherRoom.ComposerText);
            Assert.Equal("first draft", firstRoom.ComposerText);
        }
        finally
        {
            await groups.DeleteGroupAsync(group.Id);
            bots.DeleteBot(bot.Id);
        }
    }

    [AvaloniaFact]
    public async Task BotGroupRoomView_redesign_blocks_dead_send_in_mentions_mode_supports_live_members_and_inline_inspector()
    {
        var bots = AppHost.Get<IBotService>();
        var groups = AppHost.Get<IBotGroupService>();
        var bot1 = bots.CreateBot(new NewBotRequest("小李", "claude", "#d97757", null, null));
        var bot2 = bots.CreateBot(new NewBotRequest("小王", "codex", "#5b5bd6", null, null));
        var group = groups.CreateGroup(new CreateBotGroupRequest(
            "重设计测试群",
            [bot1.Id, bot2.Id],
            new BotGroupReplyMode { Kind = BotGroupReplyModeKind.Mentions }));

        var roomVm = AppHost.Get<BotGroupRoomViewModel>();
        var rightVm = AppHost.Get<BotGroupRightPanelViewModel>();
        roomVm.Refresh();
        rightVm.Refresh();

        var host = new Grid();
        host.Children.Add(new BotGroupRoomView { DataContext = roomVm });
        host.Children.Add(new BotGroupRightPanelView { DataContext = rightVm });
        var window = new Window { Width = 1100, Height = 720, Content = host };
        window.Show();
        try
        {
            Frames.Pump();

            // Slim 1-row topbar shows active room breadcrumb & live member avatars.
            Assert.False(string.IsNullOrWhiteSpace(roomVm.ActiveRoomTitle));
            Assert.Equal(2, roomVm.LiveMembers.Count);

            // In Mentions mode, plain text without '@' must not allow sending a dead message, and shows quick-pick nudge.
            roomVm.ComposerText = "请排查性能问题";
            Frames.Pump();
            Assert.True(roomVm.IsMentionRequiredWarning);
            Assert.True(roomVm.ShowMentionNudge);
            Assert.False(roomVm.CanSend);

            // Clicking a live member avatar in topbar inserts @BotName and enables Send.
            roomVm.LiveMembers[0].ClickCommand.Execute(null);
            Frames.Pump();
            Assert.Contains("@小李", roomVm.ComposerText);
            Assert.False(roomVm.IsMentionRequiredWarning);
            Assert.True(roomVm.IsAudienceHighlighted);
            Assert.True(roomVm.CanSend);

            // Right panel cockpit tabs & slide-over inline ACP process inspector.
            Assert.Equal(BotGroupRightTab.Team, rightVm.Tab);
            Assert.True(rightVm.IsTeamTab);
            Assert.Equal(2, rightVm.Members.Count);

            rightVm.HandleOpenRequest(new OpenBotGroupRightPanelRequested(Tab: BotGroupRightTab.Files));
            Assert.True(rightVm.IsFilesTab);
            rightVm.HandleOpenRequest(new OpenBotGroupRightPanelRequested(Tab: BotGroupRightTab.Settings));
            Assert.True(rightVm.IsSettingsTab);

            // Inline inspector opens without navigating away from the group room.
            rightVm.OpenInlineInspector(bot2.Id);
            Frames.Pump();
            Assert.True(rightVm.IsInspectingMember);
            Assert.False(rightVm.ShowCockpitChrome);
            Assert.Equal("小王", rightVm.InspectorBotName);

            // Clicking "Mention @小王" from the inspector inserts @小王 into the group composer via messenger.
            roomVm.ComposerText = "";
            rightVm.MentionInspectedBotCommand.Execute(null);
            Frames.Pump();
            Assert.Contains("@小王", roomVm.ComposerText);

            // Closing inspector returns cleanly to cockpit chrome.
            rightVm.CloseInspectorCommand.Execute(null);
            Frames.Pump();
            Assert.False(rightVm.IsInspectingMember);
            Assert.True(rightVm.ShowCockpitChrome);
        }
        finally
        {
            roomVm.ComposerText = "";
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await groups.DeleteGroupAsync(group.Id);
            bots.DeleteBot(bot1.Id);
            bots.DeleteBot(bot2.Id);
        }
    }
}
