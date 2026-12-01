using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Explorer;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using Octopus.App.Workspace;
using Octopus.Core.Projects;
using TKCode.Arc;
using TKCode.Arc.Motion;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Smooth, direction-aware animations when switching between projects across workspace, rail, project panel, and explorer.</summary>
public class ProjectSwitchAnimationTests
{
    private static MainWindow Open()
    {
        var window = new MainWindow();
        window.Show();
        Frames.Pump();
        window.UpdateLayout();
        return window;
    }

    private static Project AddProject(string name)
    {
        var dir = Directory.CreateTempSubdirectory("octopus-switch-anim-" + name + "-").FullName;
        File.WriteAllText(Path.Combine(dir, name + ".txt"), name);
        return AppHost.Get<IProjectService>().AddProject(dir, name);
    }

    private static (double Y, double Scale) ReadTransform(Control control)
    {
        if (control.RenderTransform is TranslateTransform tr)
        {
            return (tr.Y, 1.0);
        }
        if (control.RenderTransform is TransformGroup group)
        {
            var y = 0.0;
            var scale = 1.0;
            foreach (var child in group.Children)
            {
                if (child is TranslateTransform t) y = t.Y;
                else if (child is ScaleTransform s) scale = s.ScaleX;
            }
            return (y, scale);
        }
        return (0.0, 1.0);
    }

    [AvaloniaFact, FreshApp]
    public void Switching_projects_crossfades_and_glides_workspace_in_rail_direction_and_settles_cleanly()
    {
        var window = Open();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var opener = AppHost.Get<IItemOpener>();
            var workspaceVm = AppHost.Get<WorkspaceViewModel>();
            var workspaceView = window.GetVisualDescendants().OfType<WorkspaceView>().Single();

            var alpha = AddProject("Alpha");
            opener.OpenTerminal();
            Frames.Pump();
            var alphaLayout = Assert.IsType<DockLayout>(workspaceVm.CurrentLayout);

            var beta = AddProject("Beta");
            opener.OpenTerminal();
            Frames.Pump();
            var betaLayout = Assert.IsType<DockLayout>(workspaceVm.CurrentLayout);

            // Start settled on Alpha.
            projects.SetCurrent(alpha.Id);
            Assert.True(Frames.Until(() => !betaLayout.IsVisible && alphaLayout.IsVisible && alphaLayout.RenderTransform is null && alphaLayout.Opacity >= 0.99));
            Frames.Pump();

            // Move down the rail: Alpha -> Beta (direction +1, single-layer incoming glide up from +Y -> 0; outgoing hidden immediately to avoid dual full-screen SaveLayer compositing).
            projects.SetCurrent(beta.Id);
            Assert.Equal(1, workspaceVm.LastLayoutSwitchDirection);
            Assert.True(betaLayout.IsVisible);
            Assert.True(betaLayout.IsHitTestVisible);
            Assert.False(alphaLayout.IsVisible);
            Assert.False(alphaLayout.IsHitTestVisible);
            Assert.Null(alphaLayout.RenderTransform);

            var sawIntermediate = false;
            var sawPositiveIncomingY = false;
            var sawAnyScaleTransform = false;
            Assert.True(Frames.Until(() => !alphaLayout.IsVisible && betaLayout.RenderTransform is null && betaLayout.Opacity >= 0.99, () =>
            {
                if (betaLayout.Opacity > 0.01 && betaLayout.Opacity < 0.99)
                {
                    sawIntermediate = true;
                }
                var (inY, inScale) = ReadTransform(betaLayout);
                if (inY > 0.5)
                {
                    sawPositiveIncomingY = true;
                }
                if (Math.Abs(inScale - 1.0) > 0.0001)
                {
                    sawAnyScaleTransform = true;
                }
            }));

            Assert.True(sawIntermediate, "Expected intermediate entrance fade frames during Alpha -> Beta switch.");
            Assert.True(sawPositiveIncomingY, "Expected incoming layout to glide upward from +Y when moving down the rail.");
            Assert.False(sawAnyScaleTransform, "Expected workspace entrance to avoid ScaleTransform resampling.");
            Assert.Equal(1.0, betaLayout.Opacity, precision: 3);
            Assert.Null(betaLayout.RenderTransform);
            Assert.Equal(0, betaLayout.ZIndex);
            Assert.False(alphaLayout.IsVisible);
            Assert.Equal(1.0, alphaLayout.Opacity, precision: 3);
            Assert.Null(alphaLayout.RenderTransform);
            Assert.Equal(0, alphaLayout.ZIndex);

            // Move up the rail: Beta -> Alpha (direction -1, incoming glides down from -Y -> 0).
            projects.SetCurrent(alpha.Id);
            Assert.Equal(-1, workspaceVm.LastLayoutSwitchDirection);
            var sawNegativeIncomingY = false;
            Assert.True(Frames.Until(() => !betaLayout.IsVisible && alphaLayout.RenderTransform is null && alphaLayout.Opacity >= 0.99, () =>
            {
                var (inY, _) = ReadTransform(alphaLayout);
                if (inY < -0.5)
                {
                    sawNegativeIncomingY = true;
                }
            }));
            Assert.True(sawNegativeIncomingY, "Expected incoming layout to glide downward from -Y when moving up the rail.");
            Assert.Null(alphaLayout.RenderTransform);
            Assert.False(betaLayout.IsVisible);
            _ = workspaceView;
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact, FreshApp]
    public void Rapid_mid_flight_project_switches_leave_only_the_final_layout_visible_and_at_rest()
    {
        var window = Open();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var opener = AppHost.Get<IItemOpener>();
            var workspaceVm = AppHost.Get<WorkspaceViewModel>();

            var alpha = AddProject("Alpha");
            opener.OpenTerminal();
            Frames.Pump();
            var alphaLayout = Assert.IsType<DockLayout>(workspaceVm.CurrentLayout);

            var beta = AddProject("Beta");
            opener.OpenTerminal();
            Frames.Pump();
            var betaLayout = Assert.IsType<DockLayout>(workspaceVm.CurrentLayout);

            var gamma = AddProject("Gamma");
            opener.OpenTerminal();
            Frames.Pump();
            var gammaLayout = Assert.IsType<DockLayout>(workspaceVm.CurrentLayout);

            projects.SetCurrent(alpha.Id);
            Assert.True(Frames.Until(() => !gammaLayout.IsVisible && alphaLayout.RenderTransform is null));

            // Kick off Alpha -> Beta, then interrupt mid-flight with Beta -> Gamma.
            projects.SetCurrent(beta.Id);
            Frames.Pump();
            projects.SetCurrent(gamma.Id);

            // Alpha must already be hidden immediately once Beta -> Gamma replaces Alpha -> Beta.
            Assert.False(alphaLayout.IsVisible);
            Assert.Null(alphaLayout.RenderTransform);
            Assert.True(gammaLayout.IsVisible);
            Assert.True(gammaLayout.IsHitTestVisible);

            Assert.True(Frames.Until(() => !betaLayout.IsVisible && gammaLayout.RenderTransform is null && gammaLayout.Opacity >= 0.99));
            Assert.False(alphaLayout.IsVisible);
            Assert.False(betaLayout.IsVisible);
            Assert.True(gammaLayout.IsVisible);
            Assert.True(gammaLayout.IsHitTestVisible);
            Assert.Equal(1.0, gammaLayout.Opacity, precision: 3);
            Assert.Null(gammaLayout.RenderTransform);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact, FreshApp]
    public void Project_panel_explorer_and_rail_chip_animate_and_settle_on_project_switch()
    {
        var window = Open();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var shell = AppHost.Get<ShellViewModel>();
            shell.IsRightPanelOpen = true;
            var main = window.GetVisualDescendants().OfType<Grid>().First(g => g.Name == "Main");
            Assert.True(Frames.Until(() => Math.Abs(main.ColumnDefinitions[4].Width.Value - shell.RightPanelWidth) < 0.01));
            Frames.Pump();

            var alpha = AddProject("Alpha");
            var beta = AddProject("Beta");
            Frames.Pump();

            projects.SetCurrent(alpha.Id);
            var panel = window.GetVisualDescendants().OfType<ProjectPanelView>().Single();
            var panelContent = panel.FindControl<Grid>("ProjectContentRoot")!;
            var explorer = window.GetVisualDescendants().OfType<ExplorerPanelView>().Single();
            var explorerStage = explorer.FindControl<Panel>("ContentStage")!;
            var chipViews = window.GetVisualDescendants().OfType<ProjectChipView>().ToList();
            var betaChipView = chipViews.Single(v => v.DataContext is ProjectChipViewModel vm && vm.Id == beta.Id);
            var alphaChipView = chipViews.Single(v => v.DataContext is ProjectChipViewModel vm && vm.Id == alpha.Id);
            var betaRing = betaChipView.FindControl<Border>("ActiveRing")!;
            var alphaRing = alphaChipView.FindControl<Border>("ActiveRing")!;

            Assert.True(Frames.Until(() =>
                panelContent.RenderTransform is null
                && explorerStage.RenderTransform is null
                && alphaRing.IsVisible && alphaRing.RenderTransform is null
                && !betaRing.IsVisible));

            // Switch Alpha -> Beta and observe animated panel, explorer, and active chip ring.
            projects.SetCurrent(beta.Id);

            var panelAnimated = panelContent.RenderTransform is TranslateTransform || panelContent.Opacity < 0.99;
            var explorerAnimated = explorerStage.RenderTransform is TranslateTransform || explorerStage.Opacity < 0.99;
            var ringAnimated = betaRing.IsVisible && (betaRing.RenderTransform is ScaleTransform || betaRing.Opacity < 0.99);

            Assert.True(Frames.Until(() =>
                panelContent.RenderTransform is null && panelContent.Opacity >= 0.99
                && explorerStage.RenderTransform is null && explorerStage.Opacity >= 0.99
                && betaRing.IsVisible && betaRing.RenderTransform is null && betaRing.Opacity >= 0.99
                && !alphaRing.IsVisible,
                () =>
                {
                    if (panelContent.RenderTransform is TranslateTransform || panelContent.Opacity < 0.99) panelAnimated = true;
                    if (explorerStage.RenderTransform is TranslateTransform || explorerStage.Opacity < 0.99) explorerAnimated = true;
                    if (betaRing.RenderTransform is ScaleTransform || (betaRing.Opacity > 0.01 && betaRing.Opacity < 0.99)) ringAnimated = true;
                }));

            Assert.True(panelAnimated, "Expected ProjectPanelView content to animate on project switch.");
            Assert.True(explorerAnimated, "Expected ExplorerPanelView content stage to animate on project switch.");
            Assert.True(ringAnimated, "Expected ProjectChipView active ring to animate on project switch.");
            Assert.Equal(1.0, panelContent.Opacity, precision: 3);
            Assert.Equal(1.0, explorerStage.Opacity, precision: 3);
            Assert.Equal(1.0, betaRing.Opacity, precision: 3);
            Assert.False(alphaRing.IsVisible);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact, FreshApp]
    public void Motion_levels_Reduced_and_Off_are_honored_during_project_switch()
    {
        var window = Open();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var opener = AppHost.Get<IItemOpener>();
            var workspaceVm = AppHost.Get<WorkspaceViewModel>();

            var alpha = AddProject("Alpha");
            opener.OpenTerminal();
            Frames.Pump();
            var alphaLayout = Assert.IsType<DockLayout>(workspaceVm.CurrentLayout);

            var beta = AddProject("Beta");
            opener.OpenTerminal();
            Frames.Pump();
            var betaLayout = Assert.IsType<DockLayout>(workspaceVm.CurrentLayout);

            // Reduced: opacity cross-fade runs, but zero TranslateTransform spatial motion.
            ArcMotion.SetLevel(window, ArcMotionLevel.Reduced);
            projects.SetCurrent(alpha.Id);
            Assert.Null(alphaLayout.RenderTransform);
            Assert.Null(betaLayout.RenderTransform);
            Assert.True(Frames.Until(() => !betaLayout.IsVisible && alphaLayout.Opacity >= 0.99, () =>
            {
                Assert.Null(alphaLayout.RenderTransform);
                Assert.Null(betaLayout.RenderTransform);
            }));

            // Off: snaps immediately with zero transition.
            ArcMotion.SetLevel(window, ArcMotionLevel.Off);
            projects.SetCurrent(beta.Id);
            Assert.False(alphaLayout.IsVisible);
            Assert.True(betaLayout.IsVisible);
            Assert.Equal(1.0, betaLayout.Opacity, precision: 3);
            Assert.Null(betaLayout.RenderTransform);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact, FreshApp]
    public void ResolveDirection_follows_visual_rail_order_with_groups()
    {
        var projects = AppHost.Get<IProjectService>();
        var a = AddProject("Alpha");
        var b = AddProject("Beta");
        var c = AddProject("Gamma");
        // Ungrouped comes first (b), then group (a, c).
        projects.AddGroup("Work", [a.Id, c.Id]);

        Assert.Equal(1, ProjectSwitchMotion.ResolveDirection(projects, b.Id, a.Id));
        Assert.Equal(1, ProjectSwitchMotion.ResolveDirection(projects, a.Id, c.Id));
        Assert.Equal(-1, ProjectSwitchMotion.ResolveDirection(projects, c.Id, b.Id));
        Assert.Equal(0, ProjectSwitchMotion.ResolveDirection(projects, a.Id, a.Id));
        Assert.Equal(0, ProjectSwitchMotion.ResolveDirection(projects, null, a.Id));
    }

    [AvaloniaFact, FreshApp]
    public void Active_project_pill_glides_smoothly_between_rail_slots()
    {
        var window = Open();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var alpha = AddProject("Alpha");
            var beta = AddProject("Beta");
            var gamma = AddProject("Gamma");
            Frames.Pump();

            projects.SetCurrent(alpha.Id);
            var railView = window.GetVisualDescendants().OfType<ProjectRailView>().Single();
            var pill = railView.FindControl<Border>("ActiveProjectPill")!;
            var pillTransform = Assert.IsType<TranslateTransform>(pill.RenderTransform);

            // Wait for the pill to settle on Alpha (top slot) before measuring Alpha -> Gamma travel.
            Assert.True(Frames.Until(() => pill.IsVisible && pillTransform.Y < 20));
            Frames.Pump();
            var startY = pillTransform.Y;

            // Switch from top project (Alpha) to bottom project (Gamma) and confirm smooth intermediate Y positions.
            projects.SetCurrent(gamma.Id);
            var ys = new List<double>();
            Assert.True(Frames.Until(() => pillTransform.Y > startY + 55, () => ys.Add(pillTransform.Y)));
            Frames.Pump();
            var endY = pillTransform.Y;

            Assert.True(endY > startY + 55, $"Expected pill to travel down from {startY} to {endY}.");
            Assert.Contains(ys, y => y > startY + 2 && y < endY - 2);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact, FreshApp]
    public void Cold_project_switch_defers_background_tab_creation_until_activated()
    {
        var window = Open();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var registry = AppHost.Get<ITabContentRegistry>();
            var workspaceVm = AppHost.Get<WorkspaceViewModel>();

            // Create Alpha as current, and Beta inactive with 3 tabs (1 active, 2 background).
            var alpha = AddProject("Alpha");
            var betaDir = Directory.CreateTempSubdirectory("octopus-switch-lazy-beta-").FullName;
            var file1 = Path.Combine(betaDir, "one.txt");
            var file2 = Path.Combine(betaDir, "two.txt");
            var file3 = Path.Combine(betaDir, "three.txt");
            File.WriteAllText(file1, "1");
            File.WriteAllText(file2, "2");
            File.WriteAllText(file3, "3");
            var beta = projects.AddProject(betaDir, "Beta", activate: false);

            var item1 = new ProjectItem { Kind = ProjectItemKind.File, FilePath = file1, Title = "one.txt" };
            var item2 = new ProjectItem { Kind = ProjectItemKind.File, FilePath = file2, Title = "two.txt" };
            var item3 = new ProjectItem { Kind = ProjectItemKind.File, FilePath = file3, Title = "three.txt" };
            beta.Items.Add(item1);
            beta.Items.Add(item2);
            beta.Items.Add(item3);
            beta.ActiveItemId = item2.Id;

            Assert.Equal(alpha.Id, projects.Current?.Id);
            Assert.Null(registry.Find(item1.Id));
            Assert.Null(registry.Find(item2.Id));
            Assert.Null(registry.Find(item3.Id));

            // Cold switch to Beta: only the active tab (item2) is materialized immediately; background tabs stay deferred.
            projects.SetCurrent(beta.Id);
            Dispatcher.UIThread.RunJobs();

            var betaLayout = Assert.IsType<DockLayout>(workspaceVm.CurrentLayout);
            Assert.NotNull(betaLayout.Workspace.FindPane(item1.Id));
            Assert.NotNull(betaLayout.Workspace.FindPane(item2.Id));
            Assert.NotNull(betaLayout.Workspace.FindPane(item3.Id));
            Assert.NotNull(registry.Find(item2.Id));
            Assert.Null(registry.Find(item1.Id));
            Assert.Null(registry.Find(item3.Id));

            // Activating a deferred background tab materializes its content on demand.
            projects.ActivateItem(item3.Id);
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(registry.Find(item3.Id));
            Assert.Null(registry.Find(item1.Id));
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact, FreshApp]
    public void Switching_back_to_cached_project_restores_file_tree_immediately_without_losing_expanded_folders()
    {
        var window = Open();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var shell = AppHost.Get<ShellViewModel>();
            shell.IsRightPanelOpen = true;
            var main = window.GetVisualDescendants().OfType<Grid>().First(g => g.Name == "Main");
            Assert.True(Frames.Until(() => Math.Abs(main.ColumnDefinitions[4].Width.Value - shell.RightPanelWidth) < 0.01));
            Frames.Pump();

            var alphaDir = Directory.CreateTempSubdirectory("octopus-switch-tree-a-").FullName;
            Directory.CreateDirectory(Path.Combine(alphaDir, "src"));
            File.WriteAllText(Path.Combine(alphaDir, "src", "App.cs"), "class App {}");
            var alpha = projects.AddProject(alphaDir, "Alpha");

            var explorer = window.GetVisualDescendants().OfType<ExplorerPanelView>().Single();
            Assert.True(Frames.Until(() => explorer.Model.Files.Roots.Any(n => n.Name == "src")));
            var srcNode = explorer.Model.Files.Roots.Single(n => n.Name == "src");
            srcNode.IsExpanded = true;

            var beta = AddProject("Beta");
            Assert.True(Frames.Until(() => explorer.Model.Files.Roots.Any(n => n.Name == "Beta.txt")));

            // Switch back to Alpha: cached FileTree restores synchronously on Frame 0 (no empty flash, keeps IsExpanded).
            projects.SetCurrent(alpha.Id);
            var restoredSrc = Assert.Single(explorer.Model.Files.Roots, n => n.Name == "src");
            Assert.Same(srcNode, restoredSrc);
            Assert.True(restoredSrc.IsExpanded);
            _ = beta;
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact, FreshApp]
    public void CollabProjectIndex_reuses_structural_snapshot_on_CurrentProject_switch()
    {
        var projects = AppHost.Get<IProjectService>();
        using var index = new Octopus.App.Collab.CollabProjectIndex(projects);
        var alpha = AddProject("Alpha");
        var beta = AddProject("Beta");

        var beforeProjects = index.Projects;
        var beforeGroups = index.Groups;
        var beforeAlphaItems = index.ItemsOf(alpha);

        projects.SetCurrent(alpha.Id);

        Assert.Same(alpha, index.Current);
        Assert.Same(beforeProjects, index.Projects);
        Assert.Same(beforeGroups, index.Groups);
        Assert.Same(beforeAlphaItems, index.ItemsOf(alpha));
        _ = beta;
    }
}
