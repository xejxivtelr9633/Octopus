using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.Remote.Protocol;

namespace Octopus.App.Bots.Remote;

/// <summary>Orders a host timeline and merges older pages without overwriting newer live changes.</summary>
internal sealed class RemoteBotTimeline
{
    private readonly List<AcpUpdateMessage> _early = [];
    private readonly HashSet<string> _removed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AcpEntryMessage> _unplaced = new(StringComparer.Ordinal);

    public List<AcpEntryMessage> Entries { get; } = [];
    public long Sequence { get; private set; }
    public bool HasSnapshot { get; private set; }
    public bool HasEarlier { get; private set; }
    public string State { get; private set; } = AcpStates.Connecting;
    public string? Detail { get; private set; }
    public string? Error { get; private set; }
    public AcpComposerMessage Composer { get; private set; } = new();
    public int QueuedCount { get; private set; }

    public void Reset()
    {
        HasSnapshot = false;
        _early.Clear();
        _removed.Clear();
        _unplaced.Clear();
    }

    public bool ApplySnapshot(AcpSnapshotMessage snapshot)
    {
        Entries.Clear();
        Entries.AddRange(snapshot.Entries.DistinctBy(e => e.Id));
        _removed.Clear();
        _unplaced.Clear();
        Sequence = snapshot.Sequence;
        HasSnapshot = true;
        HasEarlier = snapshot.HasEarlier;
        State = snapshot.State;
        Detail = snapshot.StatusDetail;
        Error = snapshot.ErrorText;
        Composer = snapshot.Composer;
        QueuedCount = snapshot.QueuedCount;
        var pending = _early.OrderBy(u => u.Sequence).ToList();
        _early.Clear();
        foreach (var update in pending)
        {
            if (!Apply(update)) return false;
        }
        return true;
    }

    /// <summary>False means a fresh snapshot is needed; duplicate updates are harmless.</summary>
    public bool Apply(AcpUpdateMessage update)
    {
        if (!HasSnapshot)
        {
            if (_early.Count >= 512) _early.Clear();
            _early.Add(update);
            return true;
        }
        if (update.Sequence <= Sequence) return true;
        if (update.Sequence != Sequence + 1)
        {
            Reset();
            return false;
        }
        Sequence = update.Sequence;
        foreach (var id in update.Removed)
        {
            _removed.Add(id);
            _unplaced.Remove(id);
            Entries.RemoveAll(e => e.Id == id);
        }
        foreach (var entry in update.Upserts)
        {
            _removed.Remove(entry.Id);
            var index = Entries.FindIndex(e => e.Id == entry.Id);
            if (index >= 0)
            {
                Entries[index] = entry;
            }
            else
            {
                var after = Entries.FindIndex(e => e.Id == entry.AfterId);
                // A dirty entry before the loaded window is not a new turn at the bottom. Keep its newest
                // content until its history page supplies the ordering context.
                if (HasEarlier && after < 0)
                {
                    _unplaced[entry.Id] = entry;
                    continue;
                }
                _unplaced.Remove(entry.Id);
                Entries.Insert(after >= 0 ? after + 1 : Entries.Count, entry);
            }
        }
        foreach (var delta in update.BlockDeltas ?? [])
        {
            if (_removed.Contains(delta.EntryId)) continue;
            var index = Entries.FindIndex(e => e.Id == delta.EntryId);
            var entry = index >= 0 ? Entries[index] : _unplaced.GetValueOrDefault(delta.EntryId);
            if (ApplyBlockDelta(entry, delta) is not { } next)
            {
                Reset();
                return false;
            }
            if (index >= 0) Entries[index] = next;
            else _unplaced[delta.EntryId] = next;
        }
        if (update.State is { } state)
        {
            State = state;
            Detail = update.StatusDetail;
            if (state != AcpStates.Error) Error = null;
        }
        if (update.StatusDetail is not null) Detail = update.StatusDetail;
        if (update.ErrorText is not null) Error = update.ErrorText;
        if (update.Composer is not null) Composer = update.Composer;
        if (update.QueuedCount is { } queued) QueuedCount = queued;
        return true;
    }

    private static AcpEntryMessage? ApplyBlockDelta(AcpEntryMessage? entry, AcpBlockDeltaMessage delta)
    {
        if (entry?.Blocks is not { } original || string.IsNullOrEmpty(delta.BlockId)
            || delta.Kind is not (AcpBlockKinds.Markdown or AcpBlockKinds.Thought))
        {
            return null;
        }

        var blocks = new List<AcpBlockMessage>(original);
        var index = blocks.FindIndex(b => b.Id == delta.BlockId);
        var previous = index >= 0 ? blocks[index] : null;
        if (previous is not null && previous.Kind != delta.Kind) return null;
        var updated = new AcpBlockMessage
        {
            Id = delta.BlockId,
            Kind = delta.Kind,
            Text = string.Concat(previous?.Text, delta.AppendText),
            IsStreaming = delta.IsStreaming ?? previous?.IsStreaming ?? entry.IsStreaming,
        };
        if (index >= 0)
        {
            blocks[index] = updated;
        }
        else if (delta.AfterBlockId is { } after)
        {
            var anchor = blocks.FindIndex(b => b.Id == after);
            if (anchor < 0) return null;
            blocks.Insert(anchor + 1, updated);
        }
        else
        {
            blocks.Add(updated);
        }

        // Snapshots are shared by multiple subscribers. Replace only the changed entry and block.
        var next = entry.WithBlocks(blocks);
        if (delta.Kind == AcpBlockKinds.Markdown)
        {
            // The host projects the last nonempty Markdown block as the group conversation's reply.
            next.Text = blocks.LastOrDefault(b => b.Kind == AcpBlockKinds.Markdown && !string.IsNullOrWhiteSpace(b.Text))?.Text;
        }
        return next;
    }

    public void Prepend(AcpHistoryMessage page)
    {
        var known = Entries.ToDictionary(e => e.Id, StringComparer.Ordinal);
        var older = page.Entries.Where(e => !_removed.Contains(e.Id)).DistinctBy(e => e.Id)
            .Select(e => known.GetValueOrDefault(e.Id) ?? _unplaced.GetValueOrDefault(e.Id) ?? e).ToList();
        var pageIds = older.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var id in pageIds) _unplaced.Remove(id);
        Entries.RemoveAll(e => pageIds.Contains(e.Id));
        Entries.InsertRange(0, older);
        HasEarlier = page.HasEarlier;
    }
}

/// <summary>Adapts host snapshots to the desktop's presentation-only timeline models; never owns an agent.</summary>
internal sealed class RemoteBotTurnPresentation(Action<string> reuse, Action<ToolCallItemViewModel> openScript) : IDisposable
{
    private AcpEntryMessage? _previous;
    public AgentTimelineItem? Item { get; private set; }

    public void Update(AcpEntryMessage message)
    {
        if (ReferenceEquals(message, _previous)) return;
        var previous = _previous;
        _previous = message;
        if (message.Kind == AcpEntryKinds.User)
        {
            if (Item is UserTurnItem user && previous is not null
                && (message.Attachments ?? []).SequenceEqual(previous.Attachments ?? [])
                && (message.Text ?? "").StartsWith(user.Text, StringComparison.Ordinal))
            {
                user.Append((message.Text ?? "")[user.Text.Length..]);
                return;
            }
            Replace(new UserTurnItem(message.Text ?? "", message.Attachments?.Select(name =>
                new AcpPromptAttachment { Path = name, DisplayName = name }).ToList(), reuse));
            return;
        }
        if (message.Kind != AcpEntryKinds.Assistant)
        {
            Replace(null);
            return;
        }

        if (message.Blocks is { Count: > 0 })
        {
            if (Item is not AssistantTurnItem turn || previous?.Blocks is not { Count: > 0 })
            {
                turn = new AssistantTurnItem("remote", "Bot", openScript: openScript, isReplay: true);
                Replace(turn);
            }
            turn.SyncFromRemote(message);
            return;
        }

        // Keep the Markdown renderer and its frozen paragraphs while the response grows. Whole-entry
        // snapshots are not text deltas: reapplying them must never duplicate text or tool output.
        if (Item is AssistantTurnItem current && previous is not null && SameWork(previous, message)
            && current.MarkdownText == (previous.Text ?? "")
            && previous.ErrorText == message.ErrorText
            && (message.Text ?? "").StartsWith(previous.Text ?? "", StringComparison.Ordinal)
            && (previous.IsStreaming || !message.IsStreaming))
        {
            current.AppendMessage((message.Text ?? "")[(previous.Text?.Length ?? 0)..]);
            current.ErrorText = message.ErrorText;
            current.DurationText = message.Duration ?? "";
            if (!message.IsStreaming)
            {
                var expanded = current.IsWorkExpanded;
                current.Complete(message.ErrorText, showDuration: false);
                current.IsWorkExpanded = expanded;
            }
            return;
        }

        var old = Item as AssistantTurnItem;
        var expandedSteps = old?.WorkSteps.Where(s => s.IsExpanded).Select(StepKey).ToHashSet(StringComparer.Ordinal);
        var assistant = new AssistantTurnItem("remote", "Bot", openScript: openScript, isReplay: true)
        {
            IsStreaming = message.IsStreaming,
            DurationText = message.Duration ?? "",
        };
        assistant.AppendThought(message.Thought ?? "");
        var tools = message.Tools ?? [];
        var notes = message.Notes ?? [];
        for (var i = 0; i <= tools.Count; i++)
        {
            foreach (var note in notes.Where(n => Math.Clamp(n.BeforeToolIndex, 0, tools.Count) == i))
            {
                assistant.AppendWorkNote(note.Text);
            }
            if (i == tools.Count) break;
            var tool = tools[i];
            var id = string.IsNullOrEmpty(tool.Id) ? $"remote-tool-{i}" : tool.Id;
            assistant.UpsertToolCall(new AcpToolCallUpdate
            {
                ToolCallId = id,
                Title = tool.Title,
                Kind = tool.Kind,
                Status = tool.Status,
                Command = tool.Command,
                ExitCode = tool.ExitCode,
                TextOutputs = string.IsNullOrEmpty(tool.Output) ? [] : [tool.Output],
                Locations = string.IsNullOrEmpty(tool.Path) ? [] : [new AcpToolLocation { Path = tool.Path }],
            });
            var display = assistant.ToolCalls[^1];
            display.SyncFromRemote(tool);
            assistant.UpsertToolCall(new AcpToolCallUpdate { ToolCallId = id });
        }
        if (message.Plan is { Count: > 0 })
        {
            assistant.SetPlan(message.Plan.Select(p => new AcpPlanEntry { Content = p.Content, Status = p.Status }).ToList(), null);
        }
        assistant.AppendMessage(message.Text ?? "");
        if (!message.IsStreaming) assistant.Complete(message.ErrorText, showDuration: false);
        else assistant.ErrorText = message.ErrorText;
        assistant.IsWorkExpanded = old?.IsWorkExpanded == true;
        foreach (var step in assistant.WorkSteps)
        {
            step.IsExpanded = expandedSteps?.Contains(StepKey(step)) == true;
        }
        Replace(assistant);
    }

    private static string StepKey(WorkStepViewModel step) => step.Tool?.ToolCallId ?? step.StepKind.ToString();

    private static bool SameWork(AcpEntryMessage a, AcpEntryMessage b) => a.Thought == b.Thought
        && (a.Tools ?? []).Select(t => (t.Id, t.Title, t.Kind, t.Status, t.Command, t.Path, t.Added, t.Removed, t.ExitCode, t.Output, Diff: string.Join('\n', t.Diff ?? [])))
            .SequenceEqual((b.Tools ?? []).Select(t => (t.Id, t.Title, t.Kind, t.Status, t.Command, t.Path, t.Added, t.Removed, t.ExitCode, t.Output, Diff: string.Join('\n', t.Diff ?? []))))
        && (a.Notes ?? []).Select(n => (n.Text, n.BeforeToolIndex)).SequenceEqual((b.Notes ?? []).Select(n => (n.Text, n.BeforeToolIndex)))
        && (a.Plan ?? []).Select(p => (p.Content, p.Status)).SequenceEqual((b.Plan ?? []).Select(p => (p.Content, p.Status)));

    private void Replace(AgentTimelineItem? item)
    {
        (Item as IDisposable)?.Dispose();
        Item = item;
    }

    public void Dispose() => Replace(null);
}
