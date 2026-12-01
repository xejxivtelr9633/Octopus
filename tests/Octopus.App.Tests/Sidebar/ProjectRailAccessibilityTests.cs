using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Octopus.App.Activity;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Sidebar;
using Octopus.Core.Projects;
using TKCode.Arc.Localization;
using Xunit;

namespace Octopus.App.Tests.Sidebar;

public class ProjectRailAccessibilityTests
{
    private static Project AddProject(string name) =>
        AppHost.Get<IProjectService>().AddProject(Directory.CreateTempSubdirectory("octopus-a11y-" + name + "-").FullName, name);

    [AvaloniaFact, FreshApp]
    public void ProjectChip_exposes_live_activity_status_in_AutomationProperties_and_raises_automation_events()
    {
        var previousLang = ArcLanguage.Current;
        ArcLanguage.Set(LanguageTags.EnUS);
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var activity = AppHost.Get<IItemActivityService>();
            var rail = AppHost.Get<ProjectRailViewModel>();

            var alpha = AddProject("Alpha");
            var beta = AddProject("Beta");
            var agent = new ProjectItem { Kind = ProjectItemKind.Agent, Title = "Agent" };
            projects.AddItem(alpha, agent, activate: false);
            // Keep Beta active so Alpha is not viewed (allowing Done state to stick).
            projects.SetCurrent(beta.Id);

            var chip = rail.Chips.Single(c => c.Id == alpha.Id);
            var chipView = new ProjectChipView { DataContext = chip };
            var window = new Window { Width = 200, Height = 200, Content = chipView };
            window.Show();
            Frames.Pump();

            var chipButton = chipView.FindControl<Button>("ChipButton")!;
            var peer = ControlAutomationPeer.CreatePeerForElement(chipButton)!;
            var changedProperties = new List<AutomationProperty>();
            peer.PropertyChanged += (_, args) => changedProperties.Add(args.Property);

            var announcements = new List<string>();
            rail.AccessibilityAnnouncementRequested += (_, msg) => announcements.Add(msg);

            Assert.Equal("Alpha", AutomationProperties.GetName(chipButton));
            Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(chipButton));

            // 1. Working
            activity.ReportStatus(agent.Id, ItemActivity.Working);
            Frames.Pump();
            Assert.True(chip.IsWorking);
            Assert.Contains("Alpha", AutomationProperties.GetName(chipButton));
            Assert.Contains("Working", AutomationProperties.GetName(chipButton));
            Assert.Contains("Working", AutomationProperties.GetHelpText(chipButton));
            Assert.Contains(AutomationElementIdentifiers.NameProperty, changedProperties);
            Assert.Contains(announcements, a => a.Contains("Alpha") && a.Contains("Working"));

            // 2. Waiting
            changedProperties.Clear();
            activity.ReportStatus(agent.Id, ItemActivity.Waiting);
            Frames.Pump();
            Assert.True(chip.NeedsInput);
            Assert.Contains("Waiting", AutomationProperties.GetName(chipButton));
            Assert.Contains("Waiting", AutomationProperties.GetHelpText(chipButton));
            Assert.Contains(AutomationElementIdentifiers.NameProperty, changedProperties);

            // 3. Error
            changedProperties.Clear();
            activity.ReportStatus(agent.Id, ItemActivity.Error);
            Frames.Pump();
            Assert.True(chip.HasError);
            Assert.Contains("Error", AutomationProperties.GetName(chipButton));
            Assert.Contains("Error", AutomationProperties.GetHelpText(chipButton));
            Assert.Contains(AutomationElementIdentifiers.NameProperty, changedProperties);

            // 4. Working -> Idle while unviewed transitions to Done
            activity.ReportStatus(agent.Id, ItemActivity.Working);
            activity.ReportStatus(agent.Id, ItemActivity.Idle);
            Frames.Pump();
            Assert.True(chip.IsDone);
            Assert.Contains("Done", AutomationProperties.GetName(chipButton));
            Assert.Contains("Done", AutomationProperties.GetHelpText(chipButton));

            // 5. MarkSeen returns to Idle
            activity.MarkSeen(agent.Id);
            Frames.Pump();
            Assert.Equal("Alpha", AutomationProperties.GetName(chipButton));

            window.Close();
        }
        finally
        {
            ArcLanguage.Set(previousLang);
        }
    }

    [AvaloniaFact, FreshApp]
    public void ProjectChip_and_Group_support_keyboard_reorder_commands_and_context_menu_entries()
    {
        var previousLang = ArcLanguage.Current;
        ArcLanguage.Set(LanguageTags.EnUS);
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var rail = AppHost.Get<ProjectRailViewModel>();

            var a = AddProject("Alpha");
            var b = AddProject("Beta");
            var c = AddProject("Gamma");

            ProjectChipViewModel ChipOf(string id) => rail.Chips.Single(x => x.Id == id);

            // Ungrouped reorder boundaries & context menu entries.
            Assert.False(ChipOf(a.Id).CanMoveUp);
            Assert.True(ChipOf(a.Id).CanMoveDown);
            Assert.True(ChipOf(b.Id).CanMoveUp);
            Assert.True(ChipOf(b.Id).CanMoveDown);
            Assert.True(ChipOf(c.Id).CanMoveUp);
            Assert.False(ChipOf(c.Id).CanMoveDown);

            var menu = ProjectChipView.ContextMenuEntriesOf(ChipOf(b.Id));
            Assert.Contains(menu, e => e.Header == "Move Up");
            Assert.Contains(menu, e => e.Header == "Move Down");

            ChipOf(b.Id).MoveUpCommand.Execute(null);
            Assert.Equal([b.Id, a.Id, c.Id], rail.Entries.OfType<ProjectChipViewModel>().Select(x => x.Id));

            ChipOf(b.Id).MoveDownCommand.Execute(null);
            Assert.Equal([a.Id, b.Id, c.Id], rail.Entries.OfType<ProjectChipViewModel>().Select(x => x.Id));

            // Reordering inside a group stays within that group.
            var g1 = projects.AddGroup("GroupOne", [a.Id, b.Id]);
            var g2 = projects.AddGroup("GroupTwo", [c.Id]);

            Assert.False(ChipOf(a.Id).CanMoveUp);
            Assert.True(ChipOf(a.Id).CanMoveDown);
            Assert.True(ChipOf(b.Id).CanMoveUp);
            Assert.False(ChipOf(b.Id).CanMoveDown);

            ChipOf(b.Id).MoveUpCommand.Execute(null);
            var group1Vm = rail.Entries.OfType<ProjectGroupViewModel>().Single(g => g.Id == g1.Id);
            Assert.Equal([b.Id, a.Id], group1Vm.Chips.Select(x => x.Id));
            Assert.Equal(g1.Id, projects.Projects.Single(p => p.Id == b.Id).GroupId);

            // Reordering groups via MoveUp/MoveDown commands & menu.
            var groupMenu = ProjectGroupView.MenuOf(group1Vm);
            Assert.Contains(groupMenu, e => e.Header == "Move Up");
            Assert.Contains(groupMenu, e => e.Header == "Move Down");

            group1Vm.MoveDownCommand.Execute(null);
            Assert.Equal([g2.Id, g1.Id], rail.Entries.OfType<ProjectGroupViewModel>().Select(g => g.Id));
        }
        finally
        {
            ArcLanguage.Set(previousLang);
        }
    }

    [AvaloniaFact, FreshApp]
    public void ProjectRailView_keyboard_Alt_Up_Down_reorders_and_preserves_focus_and_announces()
    {
        var previousLang = ArcLanguage.Current;
        ArcLanguage.Set(LanguageTags.EnUS);
        try
        {
            var a = AddProject("Alpha");
            var b = AddProject("Beta");
            var c = AddProject("Gamma");

            var rail = AppHost.Get<ProjectRailViewModel>();
            var railView = new ProjectRailView { DataContext = rail };
            var window = new Window { Width = 120, Height = 600, Content = railView };
            window.Show();
            Frames.Pump();

            var chipViews = railView.GetVisualDescendants().OfType<ProjectChipView>().ToList();
            var betaView = chipViews.Single(v => v.DataContext is ProjectChipViewModel vm && vm.Id == b.Id);
            var betaButton = betaView.FindControl<Button>("ChipButton")!;
            betaButton.Focus();
            Frames.Pump();
            Assert.True(betaButton.IsFocused);

            // Alt+Up moves Beta above Alpha and keeps focus on Beta's new ChipButton.
            window.KeyPress(Key.Up, RawInputModifiers.Alt, PhysicalKey.ArrowUp, null);
            Frames.Pump();

            Assert.Equal([b.Id, a.Id, c.Id], rail.Entries.OfType<ProjectChipViewModel>().Select(x => x.Id));
            Assert.Contains("Beta", rail.LiveAnnouncement);

            var newBetaView = railView.GetVisualDescendants()
                .OfType<ProjectChipView>()
                .Single(v => v.DataContext is ProjectChipViewModel vm && vm.Id == b.Id);
            var newBetaButton = newBetaView.FindControl<Button>("ChipButton")!;
            Assert.True(newBetaButton.IsFocused);

            // Plain Down arrow moves focus to the next rail item (Alpha).
            window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Frames.Pump();
            var alphaView = railView.GetVisualDescendants()
                .OfType<ProjectChipView>()
                .Single(v => v.DataContext is ProjectChipViewModel vm && vm.Id == a.Id);
            Assert.True(alphaView.FindControl<Button>("ChipButton")!.IsFocused);

            window.Close();
        }
        finally
        {
            ArcLanguage.Set(previousLang);
        }
    }
}
