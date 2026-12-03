using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

/// <summary>Regression tests for Issue #98 (long-session timeline turn freezing, auto-collapse, search/jump, and diagnostics).</summary>
public sealed class TimelineLongSessionTests
{
    private static void Flush(Window window)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    private static (UserTurnItem User, AssistantTurnItem Assistant) CreateCompletedTurn(
        int index,
        int toolCount = 0,
        string? error = null,
        string? stopReason = null,
        bool withDiff = false)
    {
        var user = new UserTurnItem($"Prompt for turn {index}: inspect module_{index}.cs");
        var assistant = new AssistantTurnItem("claude", "Claude", isReplay: false);
        for (var t = 0; t < toolCount; t++)
        {
            assistant.UpsertToolCall(new AcpToolCallUpdate
            {
                ToolCallId = $"tc-{index}-{t}",
                Kind = withDiff ? "edit" : "read",
                Title = $"Tool {t} in turn {index}",
                Locations = [new AcpToolLocation { Path = $"src/module_{index}.cs" }],
                Status = "completed",
                Diffs = withDiff ? [new AcpToolDiff { Path = $"src/module_{index}.cs", OldText = "a", NewText = "b" }] : [],
            });
        }
        assistant.AppendMessage($"Response markdown for turn {index} with details.");
        assistant.Complete(error: error, showDuration: false, stopReason: stopReason);
        return (user, assistant);
    }

    [AvaloniaFact]
    public void A_new_turn_past_the_window_swaps_only_the_rows_that_change()
    {
        var history = new List<AgentTimelineItem>();
        for (var i = 0; i < AgentTimelineView.DefaultVisibleItems + 20; i++)
        {
            var (u, a) = CreateCompletedTurn(i, toolCount: i % 2);
            history.Add(u);
            history.Add(a);
        }
        var timeline = new AgentTimelineCollection();
        var announced = 0;
        timeline.CollectionChanged += (_, _) => announced++;
        timeline.AddRange(history);
        Assert.Equal(1, announced);

        var view = new AgentTimelineView { ItemsSource = timeline };
        var window = new Window { Width = 900, Height = 700, Content = view };
        window.Show();
        try
        {
            Flush(window);
            var before = view.VisibleItems.ToList();
            var changes = 0;
            view.VisibleItems.CollectionChanged += (_, _) => changes++;

            // A prompt is sent: the window moves by one turn and one more turn leaves the recent expanded ones.
            timeline.Add(new UserTurnItem("One more prompt"));
            timeline.Add(new AssistantTurnItem("claude", "Claude", isReplay: false));
            Flush(window);

            Assert.Equal(AgentTimelineView.DefaultVisibleItems + 21, view.TotalTurnCount);
            Assert.InRange(changes, 1, 8);
            var after = new HashSet<object>(view.VisibleItems, ReferenceEqualityComparer.Instance);
            Assert.True(before.Count(after.Contains) >= before.Count - 3, "rows that are still shown keep their objects");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Auto_collapses_older_completed_turns_while_keeping_recent_and_active_turns_expanded()
    {
        var timeline = new ObservableCollection<AgentTimelineItem>();
        for (var i = 0; i < 10; i++)
        {
            var (u, a) = CreateCompletedTurn(i, toolCount: i % 3);
            timeline.Add(u);
            timeline.Add(a);
        }

        // Add an active streaming turn (turn 10).
        var activeUser = new UserTurnItem("Active streaming prompt");
        var activeAssistant = new AssistantTurnItem("claude", "Claude", isReplay: false);
        activeAssistant.AppendMessage("Streaming response...");
        timeline.Add(activeUser);
        timeline.Add(activeAssistant);

        var view = new AgentTimelineView
        {
            RecentExpandedTurnCount = 4,
            ItemsSource = timeline,
        };
        var window = new Window { Width = 900, Height = 700, Content = view };
        window.Show();
        try
        {
            Flush(window);

            // 10 completed + 1 active = 11 turns total; latest 4 completed (turns 6..9) + 1 active (turn 10) = 5 expanded; 0..5 collapsed (6).
            Assert.Equal(11, view.TotalTurnCount);
            Assert.Equal(6, view.CollapsedTurnCount);
            Assert.Equal(5, view.ExpandedTurnCount);
            Assert.True(view.ShowHistoricalTurnsBar);

            var collapsed = view.VisibleItems.OfType<CollapsedTurnItem>().ToList();
            Assert.Equal(6, collapsed.Count);
            Assert.Equal("#1", collapsed[0].TurnNumberLabel);
            Assert.Contains("Prompt for turn 0", collapsed[0].PromptSnippet);
            Assert.Equal(1, collapsed[1].ToolCallCount);
            Assert.False(string.IsNullOrEmpty(collapsed[1].ToolCallBadgeText));
            Assert.Contains("1", collapsed[1].ToolCallBadgeText);

            // Older turns were frozen; active & recent turns remain unfrozen.
            for (var i = 0; i < 6; i++)
            {
                Assert.True(((AssistantTurnItem)timeline[i * 2 + 1]).IsFrozen);
            }
            Assert.False(activeAssistant.IsFrozen);
            Assert.Contains(activeAssistant, view.VisibleItems);

            // When active turn completes, turn 6 falls out of recent-4 window and auto-collapses.
            activeAssistant.Complete(showDuration: false);
            Flush(window);

            Assert.Equal(11, view.TotalTurnCount);
            Assert.Equal(7, view.CollapsedTurnCount);
            Assert.Equal(4, view.ExpandedTurnCount);
            Assert.True(((AssistantTurnItem)timeline[6 * 2 + 1]).IsFrozen);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void Manual_expand_collapse_and_expand_all_collapse_older_work_correctly()
    {
        var timeline = new ObservableCollection<AgentTimelineItem>();
        for (var i = 0; i < 8; i++)
        {
            var (u, a) = CreateCompletedTurn(i, toolCount: 2, error: i == 1 ? "boom" : null, stopReason: i == 2 ? "cancelled" : null);
            timeline.Add(u);
            timeline.Add(a);
        }

        var view = new AgentTimelineView
        {
            RecentExpandedTurnCount = 3,
            ItemsSource = timeline,
        };
        var window = new Window { Width = 900, Height = 700, Content = view };
        window.Show();
        try
        {
            Flush(window);
            Assert.Equal(5, view.CollapsedTurnCount);

            // Verify error & cancelled status labels on collapsed summary headers.
            var collapsed = view.VisibleItems.OfType<CollapsedTurnItem>().ToList();
            Assert.True(collapsed[1].HasError);
            Assert.True(collapsed[2].IsCancelled);

            // One-click expand on turn 1 via its CollapsedTurnItem command.
            collapsed[1].ExpandCommand.Execute(null);
            Flush(window);

            Assert.Equal(4, view.CollapsedTurnCount);
            Assert.Equal(4, view.ExpandedTurnCount);
            Assert.Contains(timeline[2], view.VisibleItems);
            Assert.Contains(timeline[3], view.VisibleItems);
            var banner = Assert.Single(view.VisibleItems.OfType<ExpandedTurnBannerItem>());
            Assert.Equal(1, banner.TurnIndex);

            // One-click collapse back via banner command.
            banner.CollapseCommand.Execute(null);
            Flush(window);

            Assert.Equal(5, view.CollapsedTurnCount);
            Assert.Empty(view.VisibleItems.OfType<ExpandedTurnBannerItem>());

            // Expand all turns.
            view.ExpandAllTurns();
            Flush(window);

            Assert.Equal(0, view.CollapsedTurnCount);
            Assert.Equal(8, view.ExpandedTurnCount);
            Assert.True(view.CanCollapseOlderTurns);
            Assert.False(view.CanExpandAllTurns);

            // Collapse older back to recent window.
            view.CollapseOlderTurns();
            Flush(window);

            Assert.Equal(5, view.CollapsedTurnCount);
            Assert.Equal(3, view.ExpandedTurnCount);
            Assert.False(view.CanCollapseOlderTurns);
            Assert.True(view.CanExpandAllTurns);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public void Long_session_210_turns_keeps_expanded_and_visual_markdown_count_strictly_bounded()
    {
        var timeline = new ObservableCollection<AgentTimelineItem>();
        for (var i = 0; i < 210; i++)
        {
            var (u, a) = CreateCompletedTurn(i, toolCount: 1, withDiff: i < 200);
            if (i == 5)
            {
                // Simulate an expanded work cluster / tool diff on an older turn before freezing.
                a.ToolCalls[0].IsExpanded = true;
                a.IsWorkExpanded = true;
            }
            timeline.Add(u);
            timeline.Add(a);
        }

        var view = new AgentTimelineView
        {
            RecentExpandedTurnCount = 6,
            ItemsSource = timeline,
        };
        var window = new Window { Width = 900, Height = 700, Content = view };
        window.Show();
        try
        {
            Flush(window);

            Assert.Equal(210, view.TotalTurnCount);
            Assert.Equal(204, view.CollapsedTurnCount);
            Assert.Equal(6, view.ExpandedTurnCount);

            // Turn 5's work cluster and tool diff were collapsed & frozen to save memory.
            var turn5Assistant = (AssistantTurnItem)timeline[5 * 2 + 1];
            Assert.True(turn5Assistant.IsFrozen);
            Assert.False(turn5Assistant.IsWorkExpanded);
            Assert.False(turn5Assistant.ToolCalls[0].IsExpanded);
            Assert.Empty(turn5Assistant.ToolCalls[0].DiffLines);

            // Only the 6 recent turns should instantiate BoundMarkdown controls (not 210!).
            var markdownControls = view.GetVisualDescendants().OfType<BoundMarkdown>().ToList();
            Assert.Equal(6, markdownControls.Count);

            // Diagnostic summaries exist on both timeline and individual items.
            Assert.Contains("turns=210", view.TimelineDiagnosticSummary);
            Assert.Contains("collapsed=204", view.TimelineDiagnosticSummary);
            Assert.Contains("expanded=6", view.TimelineDiagnosticSummary);
            Assert.Contains("frozen=True", turn5Assistant.DiagnosticSummary);
            Assert.Contains("User(", timeline[0].DiagnosticSummary);

            // Search & jump locates and expands a collapsed historical turn cleanly.
            var matches = view.SearchTurns("module_12.cs", expandMatches: true);
            Flush(window);
            Assert.Equal([12], matches);
            Assert.Equal("1 / 1", view.SearchMatchSummary);
            Assert.Contains(timeline[12 * 2], view.VisibleItems);
            Assert.Contains(timeline[12 * 2 + 1], view.VisibleItems);
            Assert.Equal(7, view.GetVisualDescendants().OfType<BoundMarkdown>().Count());
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }
}
