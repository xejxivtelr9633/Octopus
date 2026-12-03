using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Plugins.Marketplace;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Shell.Keymap;
using Octopus.App.Sidebar;
using Octopus.Core.Projects;
using Octopus.Storage;
using TKCode.Arc.Motion;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Scheme D bottom-left overflow dock: hidden projects, right-click Hide/Unhide, and VS Code-style Plugin Marketplace.</summary>
public class ProjectRailOverflowAndMarketplaceTests
{
    private static Project Add(string name) =>
        AppHost.Get<IProjectService>().AddProject(Directory.CreateTempSubdirectory("octopus-hide-" + name + "-").FullName, name);

    [AvaloniaFact, FreshApp]
    public async Task Hiding_a_project_moves_it_into_HiddenChips_and_persists()
    {
        var projects = AppHost.Get<IProjectService>();
        var rail = AppHost.Get<ProjectRailViewModel>();
        var a = Add("alpha");
        var b = Add("beta");

        var visibleChip = rail.Chips.Single(c => c.Id == a.Id);
        Assert.False(visibleChip.IsHidden);
        Assert.Contains(ProjectChipView.ContextMenuEntriesOf(visibleChip),
            e => e.Header == AppLangResources.Get(AppLangResourceKind.HideProject));

        visibleChip.ToggleHiddenCommand.Execute(null);

        Assert.True(a.IsHidden);
        Assert.DoesNotContain(rail.Entries.OfType<ProjectChipViewModel>(), c => c.Id == a.Id);
        var hiddenChip = Assert.Single(rail.HiddenChips);
        Assert.Equal(a.Id, hiddenChip.Id);
        Assert.True(hiddenChip.IsHidden);
        Assert.True(rail.HasHiddenProjects);
        Assert.Equal(1, rail.HiddenProjectCount);
        Assert.Contains(ProjectChipView.ContextMenuEntriesOf(hiddenChip),
            e => e.Header == AppLangResources.Get(AppLangResourceKind.UnhideProject));

        // Hidden state survives flush + reload.
        await projects.FlushAsync();
        await projects.LoadAsync();
        Assert.True(projects.Projects.Single(p => p.Id == a.Id).IsHidden);
        Assert.False(projects.Projects.Single(p => p.Id == b.Id).IsHidden);

        // Unhiding via right-click menu command restores it to the main rail.
        rail.HiddenChips.Single(c => c.Id == a.Id).ToggleHiddenCommand.Execute(null);
        Assert.False(projects.Projects.Single(p => p.Id == a.Id).IsHidden);
        Assert.Empty(rail.HiddenChips);
        Assert.Contains(rail.Entries.OfType<ProjectChipViewModel>(), c => c.Id == a.Id);
    }

    [AvaloniaFact, FreshApp]
    public void Hiding_all_projects_in_a_group_hides_the_folder_until_unhidden()
    {
        var projects = AppHost.Get<IProjectService>();
        var rail = AppHost.Get<ProjectRailViewModel>();
        var a = Add("alpha");
        var b = Add("beta");
        var group = projects.AddGroup("Work", [a.Id]);

        Assert.Contains(rail.Entries.OfType<ProjectGroupViewModel>(), g => g.Id == group.Id);

        projects.SetProjectHidden(a.Id, true);
        Assert.DoesNotContain(rail.Entries.OfType<ProjectGroupViewModel>(), g => g.Id == group.Id);
        Assert.Single(rail.HiddenChips, c => c.Id == a.Id);
        Assert.Contains(rail.Entries.OfType<ProjectChipViewModel>(), c => c.Id == b.Id);

        projects.SetProjectHidden(a.Id, false);
        var restoredGroup = Assert.Single(rail.Entries.OfType<ProjectGroupViewModel>(), g => g.Id == group.Id);
        Assert.Single(restoredGroup.Chips, c => c.Id == a.Id);
    }

    [AvaloniaFact, FreshApp]
    public void Scheme_D_pin_persists_and_keeps_overflow_dock_visible_when_projects_are_hidden()
    {
        var projects = AppHost.Get<IProjectService>();
        var settings = AppHost.Get<ISettingsStore>();
        var rail = AppHost.Get<ProjectRailViewModel>();
        var a = Add("alpha");

        // Default Scheme D: Marketplace is tucked inside "..." and not pinned.
        Assert.False(rail.IsPluginMarketplacePinned);
        Assert.True(rail.ShowMarketplaceInOverflow);
        Assert.False(rail.ShowPinnedMarketplace);
        Assert.True(rail.ShowOverflowDock);

        // Pinning moves Marketplace above Settings and hides "..." when no projects are hidden.
        rail.TogglePluginMarketplacePinCommand.Execute(null);
        Assert.True(rail.IsPluginMarketplacePinned);
        Assert.True(settings.Current.Sidebar.IsPluginMarketplacePinned);
        Assert.True(rail.ShowPinnedMarketplace);
        Assert.False(rail.ShowMarketplaceInOverflow);
        Assert.False(rail.ShowOverflowDock);

        // Hiding a project brings "..." back while Marketplace stays pinned.
        projects.SetProjectHidden(a.Id, true);
        Assert.True(rail.ShowOverflowDock);
        Assert.True(rail.ShowPinnedMarketplace);
        Assert.False(rail.ShowOverflowSeparator);

        // Unpinning returns Marketplace to "..." alongside the hidden project with a divider between them.
        rail.TogglePluginMarketplacePinCommand.Execute(null);
        Assert.False(rail.IsPluginMarketplacePinned);
        Assert.False(settings.Current.Sidebar.IsPluginMarketplacePinned);
        Assert.True(rail.ShowMarketplaceInOverflow);
        Assert.True(rail.ShowOverflowSeparator);
    }

    [AvaloniaFact, FreshApp]
    public void Plugin_marketplace_mode_switches_shell_and_exits_when_selecting_hidden_project()
    {
        var projects = AppHost.Get<IProjectService>();
        var rail = AppHost.Get<ProjectRailViewModel>();
        var shell = AppHost.Get<ShellViewModel>();
        var a = Add("alpha");
        var b = Add("beta");
        projects.SetProjectHidden(a.Id, true);
        projects.SetCurrent(b.Id);

        // Opening Marketplace via rail command activates VS Code-style mode.
        rail.TogglePluginMarketplaceCommand.Execute(null);
        Assert.True(shell.IsPluginMarketplaceMode);
        Assert.True(rail.IsPluginMarketplaceMode);
        Assert.True(rail.ShowPinnedMarketplace);
        Assert.False(shell.ShowProjectSidebar);
        Assert.False(shell.ShowBotSidebar);

        // Selecting a hidden project exits Marketplace mode and focuses that project.
        rail.HiddenChips.Single(c => c.Id == a.Id).SelectCommand.Execute(null);
        Assert.False(shell.IsPluginMarketplaceMode);
        Assert.Equal(a.Id, projects.Current?.Id);

        // Keyboard shortcut toggles Marketplace mode on and off.
        shell.Execute(AppCommand.TogglePluginMarketplace);
        Assert.True(shell.IsPluginMarketplaceMode);
        shell.Execute(AppCommand.TogglePluginMarketplace);
        Assert.False(shell.IsPluginMarketplaceMode);
    }

    [AvaloniaFact, FreshApp]
    public void Dragging_onto_overflow_dock_hides_and_dragging_to_rail_unhides()
    {
        var projects = AppHost.Get<IProjectService>();
        var rail = AppHost.Get<ProjectRailViewModel>();
        var a = Add("alpha");

        rail.DropOnOverflowDock(a.Id);
        Assert.True(projects.Projects.Single(p => p.Id == a.Id).IsHidden);
        Assert.Single(rail.HiddenChips, c => c.Id == a.Id);

        rail.DropOnRail(a.Id);
        Assert.False(projects.Projects.Single(p => p.Id == a.Id).IsHidden);
        Assert.Empty(rail.HiddenChips);
        Assert.Contains(rail.Entries.OfType<ProjectChipViewModel>(), c => c.Id == a.Id);
    }

    [AvaloniaFact, FreshApp]
    public void ShellView_mounts_overflow_dock_and_plugin_marketplace_views_cleanly()
    {
        var projects = AppHost.Get<IProjectService>();
        var shell = AppHost.Get<ShellViewModel>();
        var a = Add("hidden-proj");
        projects.SetProjectHidden(a.Id, true);

        shell.Rail.IsOverflowOpen = true;
        var view = new ShellView { DataContext = shell };
        var window = new Window { Width = 1200, Height = 760, Content = view };
        window.Show();
        try
        {
            window.UpdateLayout();

            var railView = view.FindDescendantOfType<ProjectRailView>();
            Assert.NotNull(railView);
            // The marketplace is built the first time it opens (further down), not with the shell.
            Assert.Null(view.FindDescendantOfType<PluginMarketplaceSidebarView>());
            Assert.Null(view.FindDescendantOfType<PluginMarketplaceWorkspaceView>());

            // Expanded overflow capsule must expand upward and never overlap the Settings button below it.
            var dock = railView.FindControl<Border>("OverflowDockHost");
            var settingsBtn = railView.FindControl<Control>("SettingsButton");
            Assert.NotNull(dock);
            Assert.NotNull(settingsBtn);
            var dockPos = dock.TranslatePoint(new Point(0, dock.Bounds.Height), railView);
            var settingsPos = settingsBtn.TranslatePoint(new Point(0, 0), railView);
            Assert.True(dock.Bounds.Height > 60, $"Expected expanded dock height > 60, got {dock.Bounds.Height}");
            Assert.NotNull(dockPos);
            Assert.NotNull(settingsPos);
            Assert.True(dockPos.Value.Y <= settingsPos.Value.Y,
                $"Overflow dock bottom ({dockPos.Value.Y}) overlapped Settings top ({settingsPos.Value.Y})");

            shell.Rail.TogglePluginMarketplaceCommand.Execute(null);
            window.UpdateLayout();
            Assert.True(shell.IsPluginMarketplaceMode);
            Assert.NotNull(view.FindDescendantOfType<PluginMarketplaceSidebarView>());
            Assert.NotNull(view.FindDescendantOfType<PluginMarketplaceWorkspaceView>());

            shell.Rail.TogglePluginMarketplacePinCommand.Execute(null);
            window.UpdateLayout();
            Assert.True(shell.Rail.IsPluginMarketplacePinned);

            // Collapsing the sidebar while Marketplace is open reserves top-left clearance for CollapsedLead and exposes inline tools.
            shell.IsSidebarCollapsed = true;
            window.UpdateLayout();
            var marketHost = view.FindDescendantOfType<PluginMarketplaceWorkspaceView>();
            Assert.NotNull(marketHost);
            Assert.True(marketHost.IsSidebarCollapsed);
            var collapsedTools = marketHost.FindControl<Control>("CollapsedHeaderTools");
            Assert.NotNull(collapsedTools);
            Assert.True(collapsedTools.IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact, FreshApp]
    public void Bottom_left_rail_plugin_and_overflow_controls_use_premultiplied_ArcBrushTransition()
    {
        var shell = AppHost.Get<ShellViewModel>();
        shell.Rail.IsOverflowOpen = true;
        var view = new ShellView { DataContext = shell };
        var window = new Window { Width = 1200, Height = 760, Content = view };
        window.Show();
        try
        {
            window.UpdateLayout();

            var railView = view.FindDescendantOfType<ProjectRailView>();
            Assert.NotNull(railView);

            var dock = railView.FindControl<Border>("OverflowDockHost");
            var handle = railView.FindControl<Button>("OverflowHandleButton");
            var overflowMarketplace = railView.FindControl<Button>("OverflowMarketplaceButton");
            var pinnedMarketplace = railView.FindControl<Button>("PinnedMarketplaceButton");

            Assert.NotNull(dock);
            Assert.NotNull(handle);
            Assert.NotNull(overflowMarketplace);
            Assert.NotNull(pinnedMarketplace);

            // Avalonia's built-in BrushTransition mixes non-premultiplied ARGB from Transparent (#00FFFFFF),
            // causing a translucent light-gray flash on dark surfaces; ArcBrushTransition mixes premultiplied alpha.
            static void AssertOnlyArcBrushTransitions(Animatable target)
            {
                Assert.NotNull(target.Transitions);
                Assert.DoesNotContain(target.Transitions, t => t is BrushTransition);
                Assert.Contains(target.Transitions, t => t is ArcBrushTransition);
            }

            AssertOnlyArcBrushTransitions(dock);
            AssertOnlyArcBrushTransitions(handle);
            AssertOnlyArcBrushTransitions(overflowMarketplace);
            AssertOnlyArcBrushTransitions(pinnedMarketplace);

            var handleBg = handle.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Name == "PART_Handle");
            var overflowBg = overflowMarketplace.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Name == "PART_Bg");
            Assert.NotNull(handleBg);
            Assert.NotNull(overflowBg);
            AssertOnlyArcBrushTransitions(handleBg);
            AssertOnlyArcBrushTransitions(overflowBg);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact, FreshApp]
    public void Overflow_hidden_projects_scroll_without_showing_a_visible_scrollbar()
    {
        var projects = AppHost.Get<IProjectService>();
        var shell = AppHost.Get<ShellViewModel>();
        for (var i = 0; i < 8; i++)
        {
            var p = Add($"hidden-{i}");
            projects.SetProjectHidden(p.Id, true);
        }

        shell.Rail.IsOverflowOpen = true;
        var view = new ShellView { DataContext = shell };
        var window = new Window { Width = 1200, Height = 760, Content = view };
        window.Show();
        try
        {
            Frames.Pump();
            window.UpdateLayout();

            var railView = view.FindDescendantOfType<ProjectRailView>();
            Assert.NotNull(railView);

            var scroller = railView.FindControl<ScrollViewer>("HiddenProjectsScrollViewer");
            Assert.NotNull(scroller);
            Assert.Equal(Avalonia.Controls.Primitives.ScrollBarVisibility.Hidden, scroller.VerticalScrollBarVisibility);
            Assert.True(scroller.Extent.Height > scroller.Viewport.Height,
                $"Expected overflow list to exceed viewport ({scroller.Extent.Height} <= {scroller.Viewport.Height}).");

            var verticalBar = scroller.GetVisualDescendants()
                .OfType<Avalonia.Controls.Primitives.ScrollBar>()
                .FirstOrDefault(b => b.Orientation == Avalonia.Layout.Orientation.Vertical);
            Assert.True(verticalBar is null || !verticalBar.IsEffectivelyVisible, "Vertical scrollbar must stay hidden.");

            scroller.Offset = new Vector(0, 40);
            Frames.Pump();
            Assert.True(scroller.Offset.Y > 0, $"Expected hidden projects list to remain scrollable, got Offset.Y={scroller.Offset.Y}.");
        }
        finally
        {
            window.Close();
        }
    }
}
