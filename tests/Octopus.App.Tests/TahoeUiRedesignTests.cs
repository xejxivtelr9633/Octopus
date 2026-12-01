using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.Acp.Dialects;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Regression tests for the macOS Tahoe focus redesign: stepped pill slider, split model/effort capsule,
/// attention-tiered concurrency indicators, ultra-simplified collapsed capsule, and left-edge peek card.</summary>
public class TahoeUiRedesignTests
{
    [AvaloniaFact, FreshApp]
    public void SteppedPillSlider_supports_keyboard_stepping_and_clamping()
    {
        var slider = new SteppedPillSlider
        {
            Labels = ["Low", "Med", "High", "XHigh"],
            SelectedIndex = 1,
            Width = 260,
        };
        var window = new Window { Width = 360, Height = 120, Content = slider };
        window.Show();
        Frames.Pump();
        window.UpdateLayout();
        try
        {
            Assert.True(slider.Bounds.Height >= 40);
            slider.Focus();
            slider.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Right });
            Assert.Equal(2, slider.SelectedIndex);

            slider.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.End });
            Assert.Equal(3, slider.SelectedIndex);

            // Clamped at upper bound.
            slider.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Right });
            Assert.Equal(3, slider.SelectedIndex);

            slider.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Home });
            Assert.Equal(0, slider.SelectedIndex);

            // Clamped at lower bound.
            slider.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Left });
            Assert.Equal(0, slider.SelectedIndex);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact, FreshApp]
    public void Composer_split_capsule_effort_cycling_keyboard_nav_and_model_pinning()
    {
        var catalog = AppHost.Get<IAgentCatalog>();
        var dialects = AppHost.Get<AcpDialectRegistry>();
        var composer = new AgentComposerCapabilities(
            catalog.Find("cursor")!,
            dialects.Resolve("cursor"),
            PermissionModes.Default,
            null,
            null,
            null);

        composer.UpdateFromSession(
            new AcpInitializeResult(),
            modes: null,
            models: new AcpSessionModelState
            {
                CurrentModelId = "anthropic/claude-opus-4",
                AvailableModels =
                [
                    new AcpModelInfo { ModelId = "anthropic/claude-opus-4", Name = "Claude Opus 4" },
                    new AcpModelInfo { ModelId = "google/gemini-3-pro", Name = "Gemini 3 Pro" },
                    new AcpModelInfo { ModelId = "openai/gpt-5.4", Name = "GPT-5.4" },
                ],
            },
            configOptions:
            [
                new AcpSessionConfigOption
                {
                    Id = "thought_level",
                    Category = "thought_level",
                    Name = "Reasoning Effort",
                    Type = "select",
                    CurrentValue = "low",
                    Options =
                    [
                        new() { Value = "low", Name = "Low" },
                        new() { Value = "med", Name = "Med" },
                        new() { Value = "high", Name = "High" },
                        new() { Value = "xhigh", Name = "XHigh" },
                    ],
                },
            ],
            commands: []);

        Assert.True(composer.ShowSplitEffortInCapsule);
        Assert.False(composer.ShowStandaloneEffortSelector);
        Assert.Equal(["Low", "Med", "High", "XHigh"], composer.EffortStepLabels);
        Assert.Equal(0, composer.SelectedEffortIndex);
        Assert.Equal(1, composer.EffortBarLevel);
        Assert.True(composer.IsEffortBar1On);
        Assert.False(composer.IsEffortBar2On);

        // 1-click cycle effort through all steps and wrap around.
        composer.CycleEffortCommand.Execute(null);
        Assert.Equal("med", composer.SelectedEffortId);
        Assert.Equal(1, composer.SelectedEffortIndex);
        Assert.Equal(2, composer.EffortBarLevel);
        Assert.True(composer.IsEffortBar2On);

        composer.CycleEffortCommand.Execute(null);
        Assert.Equal("high", composer.SelectedEffortId);
        Assert.Equal(3, composer.EffortBarLevel);

        composer.CycleEffortCommand.Execute(null);
        Assert.Equal("xhigh", composer.SelectedEffortId);
        Assert.Equal(4, composer.EffortBarLevel);
        Assert.True(composer.IsEffortBar4On);

        composer.CycleEffortCommand.Execute(null);
        Assert.Equal("low", composer.SelectedEffortId);

        // Left/Right stepping clamps cleanly.
        Assert.False(composer.StepEffort(-1));
        Assert.True(composer.StepEffort(1));
        Assert.Equal("med", composer.SelectedEffortId);

        // Pinning/unpinning favorite models.
        var targetModel = composer.FilteredModelChoices.First(c => c.Id == "openai/gpt-5.4");
        targetModel.TogglePinCommand.Execute(null);
        Assert.True(targetModel.IsPinned);
        Assert.True(composer.HasPinnedModels);
        Assert.Contains(composer.PinnedModelChoices, m => m.Id == "openai/gpt-5.4");

        targetModel.TogglePinCommand.Execute(null);
        Assert.False(targetModel.IsPinned);
        Assert.DoesNotContain(composer.PinnedModelChoices, m => m.Id == "openai/gpt-5.4");

        // Up/Down keyboard navigation + Enter commit.
        composer.IsModelPickerOpen = true;
        Assert.True(composer.MoveModelHighlight(1));
        var focused = Assert.Single(composer.FilteredModelChoices, c => c.IsKeyboardFocused);
        Assert.True(composer.CommitHighlightedOrSearchModel());
        Assert.Equal(focused.Id, composer.SelectedModelId);
        Assert.False(composer.IsModelPickerOpen);
    }

    [AvaloniaFact, FreshApp]
    public void Collapsed_capsule_attention_tiers_and_left_edge_peek_do_not_reflow_workspace()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-tahoe-").FullName;
        var window = new MainWindow();
        window.Show();
        Frames.Pump();
        window.UpdateLayout();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var activity = AppHost.Get<IItemActivityService>();
            var shell = AppHost.Get<ShellViewModel>();
            var shellView = window.GetVisualDescendants().OfType<ShellView>().Single();
            var main = shellView.FindControl<Grid>("Main")!;
            var leftClip = shellView.FindControl<Border>("LeftClip")!;
            var sidebarIsland = shellView.FindControl<Border>("SidebarIsland")!;
            var edgeZone = shellView.FindControl<Border>("LeftEdgePeekZone")!;
            var attentionPip = shellView.FindControl<Ellipse>("CollapsedAttentionPip")!;

            var project = projects.AddProject(dir, "Octopus");
            var first = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "claude",
                Surface = AgentSurface.Gui,
                Title = "程序调试与性能优化",
            };
            var second = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "codex",
                Surface = AgentSurface.Terminal,
                Title = "后台任务测试",
            };
            projects.AddItem(project, first);
            projects.AddItem(project, second);
            projects.ActivateItem(first.Id);
            Frames.Pump();

            // Attention tiers: active working item vs quiet background working item, plus live animated indicators on rows & project chip.
            activity.ReportStatus(first.Id, ItemActivity.Working);
            activity.ReportStatus(second.Id, ItemActivity.Working);
            Frames.Pump();
            window.UpdateLayout();

            var firstRow = shell.Panel.Items.Single(r => r.Id == first.Id);
            var secondRow = shell.Panel.Items.Single(r => r.Id == second.Id);
            Assert.True(firstRow.IsFocusedWorking);
            Assert.False(firstRow.IsBackgroundWorking);
            Assert.False(secondRow.IsFocusedWorking);
            Assert.True(secondRow.IsBackgroundWorking);

            var projectChip = window.GetVisualDescendants().OfType<ProjectChipView>()
                .Single(v => (v.DataContext as ProjectChipViewModel)?.Id == project.Id);
            Assert.Contains(
                projectChip.GetVisualDescendants().OfType<CalmActivityIndicator>(),
                ind => ind.Mode == CalmActivityMode.Ring && ind.IsVisible);

            var rowViews = window.GetVisualDescendants().OfType<ItemRowView>().ToList();
            var firstRowView = rowViews.Single(v => (v.DataContext as ItemRowViewModel)?.Id == first.Id);
            var secondRowView = rowViews.Single(v => (v.DataContext as ItemRowViewModel)?.Id == second.Id);
            Assert.Contains(
                firstRowView.GetVisualDescendants().OfType<CalmActivityIndicator>(),
                ind => ind.Mode == CalmActivityMode.PulseDot && ind.IsVisible);
            Assert.Contains(
                secondRowView.GetVisualDescendants().OfType<CalmActivityIndicator>(),
                ind => ind.Mode == CalmActivityMode.ShimmerBar && ind.IsVisible);

            // Collapse left card completely.
            shell.IsSidebarCollapsed = true;
            Assert.True(Frames.Until(() => main.ColumnDefinitions[0].Width.Value < 0.01));
            Frames.Pump();
            window.UpdateLayout();

            // Ultra-simplified collapsed capsule shows active session title + CLI/protocol meta.
            Assert.Equal("程序调试与性能优化", shell.CollapsedLeadTitle);
            Assert.Contains("ACP", shell.CollapsedLeadSubtitle);
            Assert.True(shell.HasCollapsedLeadSubtitle);
            Assert.False(shell.HasSidebarAttention);
            Assert.False(attentionPip.IsVisible);
            Assert.True(edgeZone.IsVisible);

            // Background session requests approval -> tiny silent amber attention pip appears on expand button.
            activity.ReportStatus(second.Id, ItemActivity.Waiting);
            Frames.Pump();
            Assert.True(shell.HasSidebarAttention);
            Assert.True(attentionPip.IsVisible);

            // Hovering left edge floats the unified left card as an overlay WITHOUT widening column 0.
            shellView.SetLeftPeekOpen(true);
            Frames.Pump();
            window.UpdateLayout();

            Assert.True(shellView.IsLeftPeekOpen);
            Assert.True(leftClip.IsVisible);
            Assert.Equal(3, Grid.GetColumnSpan(leftClip));
            Assert.Contains("peeking", sidebarIsland.Classes);
            Assert.True(main.ColumnDefinitions[0].Width.Value < 0.01);

            // Dismissing peek cleanly restores docked collapsed state.
            shellView.SetLeftPeekOpen(false);
            Assert.True(Frames.Until(() => !shellView.IsLeftPeekOpen && !leftClip.IsVisible));
            Frames.Pump();
            window.UpdateLayout();

            Assert.Equal(1, Grid.GetColumnSpan(leftClip));
            Assert.DoesNotContain("peeking", sidebarIsland.Classes);
            Assert.True(main.ColumnDefinitions[0].Width.Value < 0.01);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }
}
