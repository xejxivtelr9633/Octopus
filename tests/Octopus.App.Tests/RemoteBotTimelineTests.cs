using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.Acp.Dialects;
using Octopus.App.AgentGui;
using Octopus.App.Bots.Remote;
using Octopus.Core.Agents;
using Octopus.Remote.Protocol;
using Xunit;

namespace Octopus.App.Tests;

public class RemoteBotTimelineTests
{
    [Fact]
    public void An_update_that_overtakes_attach_is_applied_after_the_snapshot()
    {
        var timeline = new RemoteBotTimeline();
        Assert.True(timeline.Apply(new AcpUpdateMessage { Sequence = 12, Upserts = [Entry("new", after: "old")] }));
        Assert.True(timeline.ApplySnapshot(new AcpSnapshotMessage { Sequence = 11, Entries = [Entry("old")] }));
        Assert.Equal(["old", "new"], timeline.Entries.Select(e => e.Id));
        Assert.Equal(12, timeline.Sequence);
        Assert.True(timeline.Apply(new AcpUpdateMessage { Sequence = 12, Removed = ["old"] }));
        Assert.Equal(2, timeline.Entries.Count);
    }

    [AvaloniaFact]
    public void V2_bot_replays_interleaved_blocks_and_applies_a_streaming_delta_once()
    {
        var snapshot = new AcpEntryMessage
        {
            Id = "reply",
            Text = "answer",
            IsStreaming = true,
            Tools = [new() { Id = "tool", Title = "Inspect" }],
            Blocks =
            [
                new() { Id = "intro", Text = "checking" },
                new() { Id = "action", Kind = AcpBlockKinds.Tool, ToolId = "tool" },
                new() { Id = "answer", Text = "answer", IsStreaming = true },
            ],
        };
        var timeline = new RemoteBotTimeline();
        timeline.ApplySnapshot(new AcpSnapshotMessage { Sequence = 4, Entries = [snapshot] });
        using var presentation = new RemoteBotTurnPresentation(_ => { }, _ => { });
        presentation.Update(timeline.Entries.Single());
        var turn = Assert.IsType<AssistantTurnItem>(presentation.Item);
        var opening = Assert.IsType<MarkdownSegment>(turn.Segments[0]);
        var delta = new AcpUpdateMessage
        {
            Sequence = 5,
            BlockDeltas =
            [
                new() { EntryId = "reply", BlockId = "reason", AfterBlockId = "action", Kind = AcpBlockKinds.Thought, AppendText = "working" },
                new() { EntryId = "reply", BlockId = "answer", AppendText = " ready", IsStreaming = false },
            ],
        };
        Assert.True(timeline.Apply(delta));
        Assert.True(timeline.Apply(delta));
        var updated = Assert.Single(timeline.Entries);
        Assert.Equal("answer ready", updated.Text);
        Assert.Equal("answer", snapshot.Blocks![2].Text);
        Assert.Equal(3, snapshot.Blocks.Count);
        presentation.Update(updated);
        Assert.Same(turn, presentation.Item);
        Assert.Same(opening, turn.Segments[0]);
        Assert.IsType<WorkClusterSegment>(turn.Segments[1]);
        Assert.Equal([WorkStepKind.Tool, WorkStepKind.Thought], turn.WorkSteps.Select(s => s.StepKind));
        Assert.Equal("answer ready", Assert.IsType<MarkdownSegment>(turn.Segments[2]).Block.Text);
    }

    [Fact]
    public void A_delta_without_its_base_entry_requests_a_new_snapshot()
    {
        var timeline = new RemoteBotTimeline();
        timeline.ApplySnapshot(new AcpSnapshotMessage { Sequence = 1 });
        Assert.False(timeline.Apply(new AcpUpdateMessage
        {
            Sequence = 2,
            BlockDeltas = [new() { EntryId = "missing", BlockId = "answer", AppendText = "suffix" }],
        }));
        Assert.False(timeline.HasSnapshot);
    }

    [Fact]
    public void A_gap_requires_a_fresh_snapshot_and_does_not_apply_partial_data()
    {
        var timeline = new RemoteBotTimeline();
        timeline.ApplySnapshot(new AcpSnapshotMessage { Sequence = 1, Entries = [Entry("old")] });
        Assert.False(timeline.Apply(new AcpUpdateMessage { Sequence = 3, Removed = ["old"] }));
        Assert.False(timeline.HasSnapshot);
        Assert.Single(timeline.Entries);
        timeline.ApplySnapshot(new AcpSnapshotMessage { Sequence = 3, Entries = [Entry("replacement")] });
        Assert.Equal("replacement", Assert.Single(timeline.Entries).Id);
    }

    [Fact]
    public void Older_pages_do_not_resurrect_deleted_entries_or_overwrite_live_edits()
    {
        var timeline = new RemoteBotTimeline();
        timeline.ApplySnapshot(new AcpSnapshotMessage { Sequence = 1, Entries = [Entry("last")], HasEarlier = true });
        timeline.Apply(new AcpUpdateMessage { Sequence = 2, Removed = ["removed"], Upserts = [Entry("edited", "new value")] });
        timeline.Prepend(new AcpHistoryMessage { Entries = [Entry("first"), Entry("removed"), Entry("edited", "stale value")], HasEarlier = false });
        Assert.Equal(["first", "edited", "last"], timeline.Entries.Select(e => e.Id));
        Assert.Equal("new value", timeline.Entries[1].Text);
        Assert.False(timeline.HasEarlier);
    }

    [Fact]
    public void A_live_edit_to_an_unloaded_old_entry_takes_its_correct_place_when_its_page_arrives()
    {
        var timeline = new RemoteBotTimeline();
        timeline.ApplySnapshot(new AcpSnapshotMessage
        {
            Sequence = 1,
            Entries = [.. Enumerable.Range(41, 40).Select(i => Entry(i.ToString()))],
            HasEarlier = true,
        });
        timeline.Apply(new AcpUpdateMessage { Sequence = 2, Upserts = [Entry("20", "updated tool output", "19")] });
        Assert.Equal("80", timeline.Entries.Last().Id);
        timeline.Prepend(new AcpHistoryMessage { Entries = [.. Enumerable.Range(1, 40).Select(i => Entry(i.ToString()))] });
        Assert.Equal(Enumerable.Range(1, 80).Select(i => i.ToString()), timeline.Entries.Select(e => e.Id));
        Assert.Equal("updated tool output", timeline.Entries[19].Text);
    }

    [Fact]
    public void Reset_discards_updates_from_the_previous_connection()
    {
        var timeline = new RemoteBotTimeline();
        timeline.Apply(new AcpUpdateMessage { Sequence = 100, Upserts = [Entry("stale")] });
        timeline.Reset();
        Assert.True(timeline.ApplySnapshot(new AcpSnapshotMessage { Sequence = 1, Entries = [Entry("current")] }));
        Assert.Equal("current", Assert.Single(timeline.Entries).Id);
    }

    [Fact]
    public void Composer_updates_preserve_unchanged_host_choices_and_queue_count()
    {
        var timeline = new RemoteBotTimeline();
        timeline.ApplySnapshot(new AcpSnapshotMessage
        {
            Sequence = 1,
            Composer = new AcpComposerMessage { Model = "first", Models = [new() { Id = "first", Label = "First" }] },
            QueuedCount = 2,
        });
        timeline.Apply(new AcpUpdateMessage { Sequence = 2, Upserts = [Entry("answer")] });
        Assert.Equal("first", timeline.Composer.Model);
        Assert.Equal(2, timeline.QueuedCount);
        timeline.Apply(new AcpUpdateMessage { Sequence = 3, Composer = new AcpComposerMessage { Model = "second" }, QueuedCount = 0 });
        Assert.Equal("second", timeline.Composer.Model);
        Assert.Equal(0, timeline.QueuedCount);
    }

    [Fact]
    public void Prompt_history_preserves_drafts_and_ignores_multiline_edits_like_the_local_composer()
    {
        var history = new RemoteBotPromptHistory();
        history.Sync([("first", "First task"), ("second", "Second task")]);
        Assert.True(history.Navigate("draft", older: true, out var input));
        Assert.Equal("Second task", input);
        Assert.True(history.Navigate(input, older: true, out input));
        Assert.Equal("First task", input);
        Assert.True(history.Navigate(input, older: false, out input));
        Assert.Equal("Second task", input);
        Assert.True(history.Navigate(input, older: false, out input));
        Assert.Equal("draft", input);
        Assert.False(history.Navigate("line one\nline two", older: true, out _));
        history.ResetNavigation();
        Assert.False(history.Navigate("edited draft", older: false, out _));
    }

    [Fact]
    public void Prompt_history_keeps_accepted_queue_entries_once_and_resets_when_switching_host_or_chat()
    {
        var history = new RemoteBotPromptHistory();
        history.Sync([("first", "First task")]);
        history.RememberAccepted("Queued task", new HashSet<string>(StringComparer.Ordinal) { "first" });
        Assert.True(history.Navigate("draft", older: true, out var input));
        Assert.Equal("Queued task", input);
        history.Sync([("first", "First task"), ("queued", "Queued task")]);
        Assert.True(history.Navigate(input, older: true, out input));
        Assert.Equal("First task", input);
        history.ResetNavigation();
        Assert.True(history.Navigate("", older: true, out input));
        Assert.Equal("Queued task", input);
        Assert.True(history.Navigate(input, older: true, out input));
        Assert.Equal("First task", input);
        history.Clear();
        Assert.False(history.Navigate("", older: true, out _));
        history.Sync([("first", "Another host's prompt")]);
        Assert.True(history.Navigate("other draft", older: true, out input));
        Assert.Equal("Another host's prompt", input);
        Assert.True(history.Navigate(input, older: false, out input));
        Assert.Equal("other draft", input);
    }

    [AvaloniaFact]
    public void Remote_reply_snapshots_append_only_the_delta_and_replace_revised_text()
    {
        using var presentation = new RemoteBotTurnPresentation(_ => { }, _ => { });
        presentation.Update(new AcpEntryMessage { Id = "reply", Text = "Hello", IsStreaming = true });
        var first = Assert.IsType<AssistantTurnItem>(presentation.Item);
        presentation.Update(new AcpEntryMessage { Id = "reply", Text = "Hello **world**", IsStreaming = true });
        Assert.Same(first, presentation.Item);
        Assert.Equal("Hello **world**", first.MarkdownText);
        presentation.Update(new AcpEntryMessage { Id = "reply", Text = "Hello **world**", Duration = "3s" });
        presentation.Update(new AcpEntryMessage { Id = "reply", Text = "Hello **world**", Duration = "3s" });
        Assert.Same(first, presentation.Item);
        Assert.Equal("Hello **world**", first.CopyReplyValue);
        Assert.Equal("3s", first.DurationText);
        presentation.Update(new AcpEntryMessage { Id = "reply", Text = "Revised answer" });
        Assert.NotSame(first, presentation.Item);
        Assert.Equal("Revised answer", Assert.IsType<AssistantTurnItem>(presentation.Item).MarkdownText);
    }

    [AvaloniaFact]
    public void Remote_tool_snapshots_keep_work_order_expansion_and_exact_output_without_local_file_actions()
    {
        ToolCallItemViewModel? opened = null;
        using var presentation = new RemoteBotTurnPresentation(_ => { }, tool => opened = tool);
        static AcpEntryMessage Snapshot(string output) => new()
        {
            Id = "reply",
            Text = "Final answer",
            Thought = "Thinking",
            Tools = [new() { Id = "tool", Title = "Inspect", Command = "line1\nline2\nline3\nline4", Output = output, Status = "completed", Diff = [" unchanged", "-before", "+after"] }],
            Notes = [new() { Text = "Before tool", BeforeToolIndex = 0 }, new() { Text = "After tool", BeforeToolIndex = 1 }],
        };
        presentation.Update(Snapshot("first"));
        var first = Assert.IsType<AssistantTurnItem>(presentation.Item);
        first.IsWorkExpanded = true;
        first.WorkSteps.Single(s => s.IsTool).IsExpanded = true;
        presentation.Update(Snapshot("first\nsecond"));
        var current = Assert.IsType<AssistantTurnItem>(presentation.Item);
        Assert.Equal([WorkStepKind.Thought, WorkStepKind.Text, WorkStepKind.Tool, WorkStepKind.Text], current.WorkSteps.Select(s => s.StepKind));
        Assert.Equal("Final answer", current.MarkdownText);
        Assert.True(current.IsWorkExpanded);
        Assert.True(current.WorkSteps.Single(s => s.IsTool).IsExpanded);
        var tool = Assert.Single(current.ToolCalls);
        Assert.Equal("first\nsecond", tool.OutputText);
        Assert.Equal([" unchanged", "-before", "+after"], tool.DiffLines.Select(l => l.Prefix + l.Text));
        Assert.False(tool.CanOpenFile);
        Assert.False(tool.CanOpenDiff);
        tool.OpenScriptPreviewCommand.Execute(null);
        Assert.Same(tool, opened);
    }

    [AvaloniaFact]
    public void Remote_view_uses_the_desktop_user_bubble_and_markdown_templates()
    {
        string? reused = null;
        using var user = new RemoteBotEntryViewModel(new AcpEntryMessage { Id = "user", Kind = AcpEntryKinds.User, Text = "Shared prompt", Attachments = ["notes.txt"] },
            _ => Task.FromResult(true), text => reused = text, _ => { });
        using var reply = new RemoteBotEntryViewModel(new AcpEntryMessage { Id = "reply", Text = "**Shared reply**" },
            _ => Task.FromResult(true), _ => { }, _ => { });
        var view = new RemoteBotConversationView();
        var original = new AgentGuiTabView();
        var remoteComposer = view.FindControl<AgentComposerView>("ComposerView");
        Assert.NotNull(remoteComposer);
        Assert.NotNull(original.FindControl<TextBox>("ComposerInput"));
        Assert.Same(remoteComposer.Input, remoteComposer.FindControl<TextBox>("ComposerInput"));
        Assert.NotNull(original.FindControl<TKCode.Arc.Button>("SendButton"));
        Assert.NotNull(remoteComposer.FindControl<TKCode.Arc.Button>("SendButton"));
        Assert.Single(original.GetLogicalDescendants().OfType<AgentConversationHeaderView>());
        Assert.Single(view.GetLogicalDescendants().OfType<AgentConversationHeaderView>());
        Assert.Single(original.GetLogicalDescendants().OfType<AgentConversationEmptyView>());
        Assert.Single(view.GetLogicalDescendants().OfType<AgentConversationEmptyView>());
        view.FindControl<AgentTimelineView>("TimelineView")!.ItemsSource = new[] { user, reply };
        var window = new Window { Width = 800, Height = 600, Content = view };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(view.GetVisualDescendants().OfType<SelectableTextBlock>(), t => t.Text == "Shared prompt");
            Assert.Contains(view.GetVisualDescendants().OfType<TKCode.Arc.Markdown>(), t => t.Text == "**Shared reply**");
            var turn = Assert.IsType<UserTurnItem>(user.DisplayItem);
            Assert.Single(turn.Attachments);
            turn.ReuseCommand.Execute(null);
            Assert.Equal("Shared prompt", reused);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void Host_composer_choices_use_original_pickers_and_emit_only_host_supported_commands()
    {
        var changes = new List<(string Kind, string Value)>();
        Task Changed(string kind, string value)
        {
            changes.Add((kind, value));
            return Task.CompletedTask;
        }
        var composer = new AgentComposerCapabilities(new AgentDefinition { Id = "remote", Name = "Bot" }, GenericAcpDialect.Instance,
            PermissionModes.Default, null, null, null,
            onModeChanged: value => Changed("mode", value),
            onModelChanged: value => Changed("model", value), onConfigSelectChanged: Changed);
        composer.UpdateFromRemote(new AcpComposerMessage
        {
            Model = "1",
            Models = [.. Enumerable.Range(1, 7).Select(i => new AcpOptionMessage { Id = i.ToString(), Label = "Model " + i })],
            Mode = "read",
            Modes = [new() { Id = "read", Label = "Read" }, new() { Id = "write", Label = "Write" }],
            Effort = "low",
            Efforts = [new() { Id = "low", Label = "Low" }, new() { Id = "high", Label = "High" }],
        });
        Assert.Empty(changes);
        Assert.True(composer.ShowModelSearch);
        Assert.False(composer.SupportsFileMentions);
        Assert.False(composer.SupportsSlashCommands);
        Assert.False(composer.SupportsImageAttachments);
        Assert.False(composer.ShowPermissionSelector);
        composer.ModelSearchQuery = "Model 7";
        Assert.Single(composer.FilteredModelChoices);
        Assert.True(composer.CommitModelSearch());
        composer.ModeChoices[1].SelectCommand.Execute(null);
        composer.EffortChoices[1].SelectCommand.Execute(null);
        Assert.Equal([("model", "7"), ("mode", "write"), ("effort", "high")], changes);
        composer.UpdateFromRemote(new AcpComposerMessage());
        Assert.False(composer.ShowModelSelector);
        Assert.False(composer.ShowModeSelector);
        Assert.False(composer.ShowEffortSelector);
        Assert.Equal(3, changes.Count);
    }

    private static AcpEntryMessage Entry(string id, string? text = null, string? after = null) =>
        new() { Id = id, Text = text, AfterId = after };
}
