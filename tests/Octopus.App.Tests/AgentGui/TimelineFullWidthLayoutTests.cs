using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

/// <summary>
/// Regression tests for GitHub Issue #182: Agent GUI replies and composer must fill the available
/// container width with consistent horizontal padding instead of capping at a narrow centered column,
/// while preserving user-bubble sizing, narrow-pane responsiveness, and local/remote parity.
/// </summary>
public sealed class TimelineFullWidthLayoutTests
{
    private static void Flush(Window window)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static AssistantTurnItem CreateRichAssistantTurn(bool complete)
    {
        var assistant = new AssistantTurnItem("claude", "Claude Code", isReplay: false);
        assistant.UpsertToolCall(new AcpToolCallUpdate
        {
            ToolCallId = "tc-1",
            Kind = "read",
            Title = "Read AgentTimelineView.axaml",
            Locations = [new AcpToolLocation { Path = "src/Octopus.App/AgentGui/AgentTimelineView.axaml" }],
            Status = "completed",
        });
        assistant.AppendMessage(
            "Here is a wide prose paragraph explaining the full-width layout fix across local and remote GUI sessions.\n\n" +
            "```csharp\n" +
            "public static readonly StyledProperty<double> MaxContentWidthProperty = AvaloniaProperty.Register<AgentTimelineView, double>(nameof(MaxContentWidth), double.PositiveInfinity);\n" +
            "```\n\n" +
            "| Column A | Column B | Column C | Column D |\n" +
            "| --- | --- | --- | --- |\n" +
            "| Alpha | Beta | Gamma | Delta |\n");
        if (complete)
        {
            assistant.Complete(error: null, showDuration: false, stopReason: "end_turn");
        }
        return assistant;
    }

    [AvaloniaFact]
    public void Assistant_reply_and_markdown_fill_wide_viewport_during_streaming_and_after_completion()
    {
        var user = new UserTurnItem("Please summarize the deployment steps and output a summary table.");
        var assistant = CreateRichAssistantTurn(complete: false);

        var timeline = new AgentTimelineView
        {
            StreamPadding = new Thickness(18, 12, 18, 16),
            ItemsSource = new AgentTimelineItem[] { user, assistant },
        };

        Assert.True(double.IsPositiveInfinity(timeline.MaxContentWidth));

        var window = new Window { Width = 1800, Height = 900, Content = timeline };
        window.Show();
        try
        {
            Flush(window);
            Frames.Pump();
            Flush(window);

            var expectedContentWidth = 1800.0 - 18.0 - 18.0; // 1764

            var boundMarkdown = timeline.GetVisualDescendants().OfType<BoundMarkdown>().Single();
            var arcMarkdown = Assert.IsType<Markdown>(boundMarkdown.Child);

            // Streaming reply must fill the available width (no 860px cap / huge left-right whitespace).
            Assert.InRange(boundMarkdown.Bounds.Width, expectedContentWidth - 24, expectedContentWidth + 1);
            Assert.InRange(arcMarkdown.Bounds.Width, expectedContentWidth - 24, expectedContentWidth + 1);

            var workHeader = timeline.GetVisualDescendants()
                .OfType<Avalonia.Controls.Button>()
                .Single(b => b.Classes.Contains("workHeader"));
            Assert.InRange(workHeader.Bounds.Width, expectedContentWidth - 24, expectedContentWidth + 1);

            var boundOrigin = boundMarkdown.TranslatePoint(default, window);
            Assert.NotNull(boundOrigin);
            Assert.InRange(boundOrigin!.Value.X, 16, 22);

            // User message bubble stays right-aligned and compact (MaxWidth=640).
            var userTurnPanel = timeline.GetVisualDescendants()
                .OfType<StackPanel>()
                .Single(p => p.Classes.Contains("userTurn"));
            Assert.InRange(userTurnPanel.Bounds.Width, 100, 640.5);
            var userOrigin = userTurnPanel.TranslatePoint(new Point(userTurnPanel.Bounds.Width, 0), window);
            Assert.NotNull(userOrigin);
            Assert.InRange(userOrigin!.Value.X, 1800 - 40, 1800 - 16);

            // Completing / sealing the turn preserves full width.
            assistant.Complete(error: null, showDuration: false, stopReason: "end_turn");
            Frames.Pump();
            Flush(window);

            Assert.InRange(boundMarkdown.Bounds.Width, expectedContentWidth - 24, expectedContentWidth + 1);
            Assert.InRange(arcMarkdown.Bounds.Width, expectedContentWidth - 24, expectedContentWidth + 1);

            // Resizing down to a narrow pane adapts cleanly without horizontal overflow.
            window.Width = 480;
            Flush(window);
            Frames.Pump();
            Flush(window);

            var narrowContentWidth = 480.0 - 18.0 - 18.0; // 444
            Assert.InRange(boundMarkdown.Bounds.Width, narrowContentWidth - 24, narrowContentWidth + 1);
            Assert.True(userTurnPanel.Bounds.Width <= narrowContentWidth + 1,
                $"User bubble width {userTurnPanel.Bounds.Width} exceeded narrow content width {narrowContentWidth}.");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Explicit_MaxContentWidth_is_still_respected_when_configured()
    {
        var assistant = CreateRichAssistantTurn(complete: true);
        var timeline = new AgentTimelineView
        {
            StreamPadding = new Thickness(14, 10, 14, 12),
            MaxContentWidth = 760,
            ItemsSource = new AgentTimelineItem[] { assistant },
        };

        var window = new Window { Width = 1600, Height = 800, Content = timeline };
        window.Show();
        try
        {
            Flush(window);
            Frames.Pump();
            Flush(window);

            var boundMarkdown = timeline.GetVisualDescendants().OfType<BoundMarkdown>().Single();
            Assert.InRange(boundMarkdown.Bounds.Width, 740, 761);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact, FreshApp]
    public void Local_AgentGuiTabView_timeline_and_composer_fill_wide_window_and_align()
    {
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(
            Directory.CreateTempSubdirectory("octopus-fullwidth-local-").FullName,
            "FullWidthLocal");
        var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Main", Surface = AgentSurface.Gui };
        projects.AddItem(project, item);

        var tabRegistry = AppHost.Get<ITabContentRegistry>();
        var existingControl = Assert.IsType<AgentGuiTabView>(tabRegistry.GetOrCreate(project, item));
        var vm = Assert.IsType<AgentGuiTabViewModel>(existingControl.DataContext);

        // First verify the empty state stays centered before any messages exist.
        var emptyWindow = new Window { Width = 1800, Height = 900, Content = existingControl };
        emptyWindow.Show();
        try
        {
            Flush(emptyWindow);
            Frames.Pump();
            Flush(emptyWindow);

            var emptyView = existingControl.GetVisualDescendants().OfType<AgentConversationEmptyView>().Single();
            Assert.True(emptyView.IsVisible);
            var emptyStack = emptyView.GetVisualDescendants().OfType<StackPanel>().First();
            Assert.True(emptyStack.Bounds.Width <= 860.5,
                $"Empty state should stay comfortably bounded/centered, got {emptyStack.Bounds.Width:F1}px.");
        }
        finally
        {
            emptyWindow.Close();
        }

        // Now populate the timeline and mount a fresh AgentGuiTabView bound to the populated VM.
        vm.Timeline.Add(new UserTurnItem("Check full width"));
        vm.Timeline.Add(CreateRichAssistantTurn(complete: true));
        var control = new AgentGuiTabView { DataContext = vm };

        var window = new Window { Width = 1800, Height = 900, Content = control };
        window.Show();
        try
        {
            Flush(window);
            Frames.Pump();
            Flush(window);

            var timelineView = control.FindControl<AgentTimelineView>("TimelineView");
            var composerCard = control.FindControl<Border>("ComposerCard");
            Assert.NotNull(timelineView);
            Assert.NotNull(composerCard);
            Assert.True(timelineView!.IsVisible);

            var boundMarkdown = timelineView.GetVisualDescendants().OfType<BoundMarkdown>().Single();

            // Both the assistant reply and composer card should span well beyond the old 860px cap.
            Assert.True(boundMarkdown.Bounds.Width > 1700,
                $"Expected full-width reply > 1700px in 1800px window, got {boundMarkdown.Bounds.Width:F1}px.");
            Assert.True(composerCard!.Bounds.Width > 1700,
                $"Expected full-width composer > 1700px in 1800px window, got {composerCard.Bounds.Width:F1}px.");

            // Left and right edges of reply stream and composer align cleanly.
            var replyLeft = boundMarkdown.TranslatePoint(default, window)!.Value.X;
            var composerLeft = composerCard.TranslatePoint(default, window)!.Value.X;
            Assert.InRange(Math.Abs(replyLeft - composerLeft), 0, 2);

            var replyRight = boundMarkdown.TranslatePoint(new Point(boundMarkdown.Bounds.Width, 0), window)!.Value.X;
            var composerRight = composerCard.TranslatePoint(new Point(composerCard.Bounds.Width, 0), window)!.Value.X;
            Assert.InRange(Math.Abs(replyRight - composerRight), 0, 20);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact, FreshApp]
    public void Remote_AgentGuiTabView_timeline_and_composer_fill_wide_window_and_align()
    {
        var view = new RemoteAgentGuiTabView();
        var timelineView = view.FindControl<AgentTimelineView>("TimelineView");
        var composerCard = view.FindControl<Border>("ComposerCard");
        Assert.NotNull(timelineView);
        Assert.NotNull(composerCard);

        timelineView!.ItemsSource = new AgentTimelineItem[]
        {
            new UserTurnItem("Remote prompt"),
            CreateRichAssistantTurn(complete: true),
        };

        var window = new Window { Width = 1800, Height = 900, Content = view };
        window.Show();
        try
        {
            Flush(window);
            Frames.Pump();
            Flush(window);

            var boundMarkdown = timelineView.GetVisualDescendants().OfType<BoundMarkdown>().Single();

            Assert.True(boundMarkdown.Bounds.Width > 1700,
                $"Expected remote full-width reply > 1700px in 1800px window, got {boundMarkdown.Bounds.Width:F1}px.");
            Assert.True(composerCard!.Bounds.Width > 1700,
                $"Expected remote full-width composer > 1700px in 1800px window, got {composerCard.Bounds.Width:F1}px.");

            var replyLeft = boundMarkdown.TranslatePoint(default, window)!.Value.X;
            var composerLeft = composerCard.TranslatePoint(default, window)!.Value.X;
            Assert.InRange(Math.Abs(replyLeft - composerLeft), 0, 2);

            var replyRight = boundMarkdown.TranslatePoint(new Point(boundMarkdown.Bounds.Width, 0), window)!.Value.X;
            var composerRight = composerCard.TranslatePoint(new Point(composerCard.Bounds.Width, 0), window)!.Value.X;
            Assert.InRange(Math.Abs(replyRight - composerRight), 0, 20);
        }
        finally
        {
            window.Close();
        }
    }
}
