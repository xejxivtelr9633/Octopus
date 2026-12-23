using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.Acp.Protocol;
using Octopus.Agents.Subagents;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Localization;
using Octopus.Runtime;

namespace Octopus.App.Explorer;

/// <summary>One selectable row in the compact single-line subagent switcher dropdown.</summary>
public sealed record AwSubagentSiblingRow(
    string Id,
    string AgentType,
    string Title,
    SubagentState State,
    string MetaText,
    bool IsSelected);

/// <summary>Everything the inspector shows about one subagent, taken from a GUI session or from a terminal agent's hooks.</summary>
public sealed record AwSubagentPanelTarget(string ParentItemId, string SubagentId)
{
    /// <summary>Agent of the parent session, for the reply's icon.</summary>
    public string AgentId { get; init; } = string.Empty;

    public string AgentType { get; init; } = string.Empty;

    public string Title { get; init; } = string.Empty;

    public string WorkingDirectory { get; init; } = string.Empty;

    public SubagentState State { get; init; } = SubagentState.Running;

    public DateTimeOffset? StartedAt { get; init; }

    public string ElapsedText { get; init; } = string.Empty;

    public string ToolsText { get; init; } = string.Empty;

    public string? Model { get; init; }

    public string? WorktreeIsolation { get; init; }

    public string? Prompt { get; init; }

    public string? Summary { get; init; }

    public IReadOnlyList<AwSubagentStep> Steps { get; init; } = [];

    /// <summary>The subagent's own transcript; when it can be read, it replaces the prompt, steps and summary above.</summary>
    public string? TranscriptPath { get; init; }

    public bool CanStop { get; init; }

    /// <summary>Whether the parent session has a composer that can take a quote from here.</summary>
    public bool CanQuote { get; init; }

    public IReadOnlyList<AwSubagentSiblingRow> Siblings { get; init; } = [];
}

/// <summary>
/// Singleton right-panel subagent inspector (1:1 Avalonia <c>SubagentPanelViewModel</c>). It feeds the same timeline the
/// main conversation uses, either from the subagent's transcript, read incrementally, or from what its session reported.
/// The timeline only exists while the panel is on screen.
/// </summary>
public sealed partial class AwSubagentPanelState : ObservableObject
{
    private readonly Dictionary<string, AwToolCallStep> _toolsByCallId = new(StringComparer.Ordinal);
    private readonly Queue<AwToolCallStep> _pendingTools = new();
    private readonly HashSet<object> _viewers = [];
    private AwSubagentPanelTarget? _target;
    private AwTimelineMessageItem? _turn;
    private string? _transcriptPath;
    private long _transcriptOffset;
    private bool _hasTranscriptEvents;
    private bool _reading;
    private bool _readAgain;
    private int _version;
    private int _sequence;

    /// <summary>Backs the shared timeline component; only its messages and working directory are used.</summary>
    public AwAgentGuiTabState Conversation { get; } = new();

    public ObservableCollection<AwTimelineMessageItem> Messages => Conversation.Messages;

    public ObservableCollection<AwSubagentSiblingRow> Siblings { get; } = [];

    [ObservableProperty]
    public partial bool IsSwitcherOpen { get; set; }

    [ObservableProperty]
    public partial string? CopyableConclusion { get; private set; }

    public bool HasTarget => _target is not null;

    public string? ParentItemId => _target?.ParentItemId;

    public string? SubagentId => _target?.SubagentId;

    public string DisplayTitle => _target is null ? string.Empty
        : string.IsNullOrWhiteSpace(_target.Title) ? _target.AgentType
        : _target.Title;

    public string AgentType => _target?.AgentType ?? string.Empty;

    public string? Model => _target?.Model;

    public string? WorktreeIsolation => _target?.WorktreeIsolation;

    public string ElapsedText => _target?.ElapsedText ?? string.Empty;

    public string ToolsText => _target?.ToolsText ?? string.Empty;

    public SubagentState State => _target?.State ?? SubagentState.Running;

    public bool IsRunning => HasTarget && State == SubagentState.Running;

    public bool CanStop => IsRunning && _target!.CanStop;

    public bool CanQuote => _target?.CanQuote == true;

    public bool HasMultipleSiblings => Siblings.Count > 1;

    public bool HasCopyableConclusion => !string.IsNullOrWhiteSpace(CopyableConclusion);

    public string TabTooltip => string.IsNullOrWhiteSpace(DisplayTitle)
        ? AppLangResources.Get(AppLangResourceKind.ExplorerTabSubagent)
        : $"{AppLangResources.Get(AppLangResourceKind.ExplorerTabSubagent)} · {DisplayTitle}";

    /// <summary>The subagent moved on: steps, state or times changed without a change of target.</summary>
    public event EventHandler? Updated;

    public Action<string, string>? OnSelectSibling { get; set; }

    public Action<string, string>? OnStop { get; set; }

    public Action<string>? OnCopyText { get; set; }

    public Action<string, AwQuoteChip>? OnQuote { get; set; }

    public Action? OnClosed { get; set; }

    public Action<string, string>? OnLinkClicked { get; set; }

    public Action<AwToolCallStep>? OnOpenDiff { get; set; }

    /// <summary>Whether the panel is on screen; without a viewer nothing is read or kept in memory.</summary>
    public bool IsActive => _viewers.Count > 0;

    public void Activate(object viewer)
    {
        if (_viewers.Add(viewer) && _viewers.Count == 1)
        {
            SyncTimeline();
        }
    }

    public void Deactivate(object viewer)
    {
        if (_viewers.Remove(viewer) && _viewers.Count == 0)
        {
            IsSwitcherOpen = false;
            ReleaseTimeline();
        }
    }

    /// <summary>Shows a subagent, or refreshes the one on show.</summary>
    public void Show(AwSubagentPanelTarget target)
    {
        var previous = _target;
        var isSame = previous is not null
            && string.Equals(previous.ParentItemId, target.ParentItemId, StringComparison.Ordinal)
            && string.Equals(previous.SubagentId, target.SubagentId, StringComparison.Ordinal);
        _target = target;
        if (!isSame)
        {
            IsSwitcherOpen = false;
            ReleaseTimeline();
            Conversation.WorkingDirectory = target.WorkingDirectory;
        }

        if (!Siblings.SequenceEqual(target.Siblings))
        {
            Siblings.Clear();
            foreach (var sibling in target.Siblings)
            {
                Siblings.Add(sibling);
            }
        }

        SyncTimeline();
        if (!isSame)
        {
            OnPropertyChanged(nameof(HasTarget));
            OnPropertyChanged(nameof(DisplayTitle));
        }

        Updated?.Invoke(this, EventArgs.Empty);
    }

    public void SelectSibling(string subagentId)
    {
        IsSwitcherOpen = false;
        if (ParentItemId is { } parent && !string.Equals(subagentId, SubagentId, StringComparison.Ordinal))
        {
            OnSelectSibling?.Invoke(parent, subagentId);
        }
    }

    public void Stop()
    {
        if (CanStop)
        {
            OnStop?.Invoke(_target!.ParentItemId, _target.SubagentId);
        }
    }

    public void CopyConclusion()
    {
        if (HasCopyableConclusion)
        {
            OnCopyText?.Invoke(CopyableConclusion!);
        }
    }

    public void Close()
    {
        Clear();
        OnClosed?.Invoke();
    }

    /// <summary>Drops the subagent without reporting that the user closed the panel (a project switch).</summary>
    public void Clear()
    {
        _target = null;
        IsSwitcherOpen = false;
        Siblings.Clear();
        ReleaseTimeline();
        OnPropertyChanged(nameof(HasTarget));
        OnPropertyChanged(nameof(DisplayTitle));
        Updated?.Invoke(this, EventArgs.Empty);
    }

    // ---- Timeline ----

    private void SyncTimeline()
    {
        if (_target is null || !IsActive)
        {
            return;
        }

        if (!_hasTranscriptEvents)
        {
            SyncFromSnapshot(_target);
        }

        ReadTranscript();
        SettleTurn();
        UpdateConclusion();
    }

    private void ReleaseTimeline()
    {
        _version++;
        _transcriptPath = null;
        _transcriptOffset = 0;
        _hasTranscriptEvents = false;
        _reading = false;
        _readAgain = false;
        ClearMessages();
        CopyableConclusion = null;
    }

    private void ClearMessages()
    {
        Messages.Clear();
        _toolsByCallId.Clear();
        _pendingTools.Clear();
        _turn = null;
    }

    /// <summary>What the session reported about the subagent, until its transcript can be read (or for good, when it has none).</summary>
    private void SyncFromSnapshot(AwSubagentPanelTarget target)
    {
        var prompt = !string.IsNullOrWhiteSpace(target.Prompt) ? target.Prompt.Trim() : target.Title.Trim();
        var summary = target.Summary?.Trim() ?? string.Empty;
        var shownPrompt = Messages.Count > 0 && Messages[0].Kind == AwTimelineItemKind.User ? Messages[0].Text : string.Empty;
        var shown = Messages.Count > 0 && Messages[^1].Kind == AwTimelineItemKind.Assistant ? Messages[^1] : null;
        // Patch in place where the change only adds to the end, so expanded steps stay expanded; otherwise rebuild.
        var canPatch = string.Equals(shownPrompt, prompt, StringComparison.Ordinal)
            && (shown is null
                || (shown.ToolCalls.Count <= target.Steps.Count
                    && shown.ToolCalls.Zip(target.Steps).All(static pair => string.Equals(pair.First.Id, pair.Second.Id, StringComparison.Ordinal))
                    && (shown.MarkdownText.Length == 0 || shown.ToolCalls.Count == target.Steps.Count)
                    && summary.StartsWith(shown.MarkdownText, StringComparison.Ordinal)
                    && (shown.IsStreaming || target.State != SubagentState.Running)));
        if (!canPatch)
        {
            ClearMessages();
        }

        if (Messages.Count == 0 && prompt.Length > 0)
        {
            AddUserMessage(prompt);
        }

        if (target.Steps.Count == 0 && summary.Length == 0 && target.State != SubagentState.Running)
        {
            return;
        }

        var turn = _turn ?? (canPatch ? shown : null) ?? BeginTurn(target);
        for (var i = 0; i < target.Steps.Count; i++)
        {
            var step = target.Steps[i];
            if (i < turn.ToolCalls.Count)
            {
                Apply(turn.ToolCalls[i], step);
                continue;
            }

            var tool = new AwToolCallStep { Id = step.Id };
            Apply(tool, step);
            turn.ToolCalls.Add(tool);
            turn.AddToolStep(tool);
        }

        turn.NotifyToolStepUpdated();
        if (summary.Length > turn.MarkdownText.Length)
        {
            AppendMarkdown(turn, summary[turn.MarkdownText.Length..]);
        }

        static void Apply(AwToolCallStep tool, AwSubagentStep step)
        {
            tool.Kind = step.Kind;
            tool.Title = string.IsNullOrWhiteSpace(step.Target) ? step.ToolName : step.Target;
            tool.Description = step.Target;
            tool.Status = AwAgentTurnBridge.MapToolStatus(step.Status);
        }
    }

    /// <summary>Reads what the transcript gained since the last read, off the UI thread, one read at a time.</summary>
    private void ReadTranscript()
    {
        if (_target?.TranscriptPath is not { Length: > 0 } path || !IsActive)
        {
            return;
        }

        if (_reading)
        {
            _readAgain = true;
            return;
        }

        if (!string.Equals(_transcriptPath, path, StringComparison.Ordinal))
        {
            _transcriptPath = path;
            _transcriptOffset = 0;
        }

        _reading = true;
        var version = _version;
        var offset = _transcriptOffset;
        PendingRead = Task.Run(() => SubagentTimelineTranscript.ReadDelta(path, offset)).ContinueWith(
            read => HostDispatcher.Run(() =>
            {
                if (version != _version)
                {
                    return;
                }

                _reading = false;
                var delta = read.IsCompletedSuccessfully ? read.Result : null;
                _transcriptOffset = delta?.ToOffset ?? _transcriptOffset;
                if (_readAgain)
                {
                    _readAgain = false;
                    ReadTranscript();
                }

                if (delta is not null)
                {
                    ApplyDelta(delta);
                }
                else
                {
                    SettleTurn();
                }
            }),
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
    }

    /// <summary>The transcript read under way, for tests.</summary>
    internal Task PendingRead { get; private set; } = Task.CompletedTask;

    private void ApplyDelta(SubagentTimelineDelta delta)
    {
        if (delta.Events.Count > 0)
        {
            if (delta.Reset || !_hasTranscriptEvents)
            {
                // The transcript tells the whole story, so it replaces the snapshot instead of following it.
                _hasTranscriptEvents = true;
                ClearMessages();
                if (delta.Events[0].Kind != SubagentTranscriptEventKind.UserPrompt && !string.IsNullOrWhiteSpace(_target?.Prompt))
                {
                    AddUserMessage(_target.Prompt.Trim());
                }
            }

            foreach (var entry in delta.Events)
            {
                Apply(entry);
            }

            Conversation.NotifyStreamingChunkReceived();
        }

        SettleTurn();
        UpdateConclusion();
        Updated?.Invoke(this, EventArgs.Empty);
    }

    private void Apply(SubagentTranscriptEvent entry)
    {
        if (entry.Kind is SubagentTranscriptEventKind.UserPrompt or SubagentTranscriptEventKind.Thought or SubagentTranscriptEventKind.AssistantText
            && string.IsNullOrWhiteSpace(entry.Text))
        {
            return;
        }

        switch (entry.Kind)
        {
            case SubagentTranscriptEventKind.UserPrompt:
                CompleteTurn();
                AddUserMessage(entry.Text!);
                break;

            case SubagentTranscriptEventKind.Thought:
            {
                var turn = CurrentTurn();
                var separator = turn.ThinkingText.Length > 0 ? "\n\n" : string.Empty;
                turn.AppendThought(entry.Text!, isActive: false);
                turn.ThinkingText += separator + entry.Text;
                break;
            }

            case SubagentTranscriptEventKind.AssistantText:
            {
                var turn = CurrentTurn();
                AppendMarkdown(turn, turn.ActiveMarkdownSegment is null ? entry.Text! : "\n\n" + entry.Text);
                break;
            }

            case SubagentTranscriptEventKind.ToolCall:
                AddTool(entry);
                break;

            case SubagentTranscriptEventKind.ToolResult:
                SettleTool(entry);
                break;
        }
    }

    private void AddTool(SubagentTranscriptEvent entry)
    {
        var turn = CurrentTurn();
        var tool = new AwToolCallStep
        {
            Id = string.IsNullOrWhiteSpace(entry.ToolCallId) ? $"sa-tool-{++_sequence}" : entry.ToolCallId,
            Kind = string.IsNullOrWhiteSpace(entry.ToolKind) ? "other" : entry.ToolKind,
            Title = entry.ToolTarget ?? entry.ToolName ?? string.Empty,
            Description = entry.ToolTarget ?? string.Empty,
            CommandPreview = entry.Command ?? string.Empty,
            PrimaryPath = entry.FilePath ?? string.Empty,
            Status = "running",
        };
        if (entry.DiffOld is not null || entry.DiffNew is not null)
        {
            AwAgentTurnBridge.ApplyDiffToToolStep(tool, new AcpToolDiff
            {
                Path = entry.FilePath ?? entry.ToolTarget ?? string.Empty,
                OldText = entry.DiffOld,
                NewText = entry.DiffNew ?? string.Empty,
            });
        }

        turn.ToolCalls.Add(tool);
        turn.AddToolStep(tool);
        _toolsByCallId[tool.Id] = tool;
        _pendingTools.Enqueue(tool);
    }

    private void SettleTool(SubagentTranscriptEvent entry)
    {
        AwToolCallStep? tool = null;
        if (string.IsNullOrWhiteSpace(entry.ToolCallId) || !_toolsByCallId.TryGetValue(entry.ToolCallId, out tool))
        {
            // Antigravity results carry no id and arrive in call order.
            while (tool is not { IsRunning: true } && _pendingTools.TryDequeue(out var next))
            {
                tool = next;
            }
        }

        if (tool is null)
        {
            return;
        }

        tool.Status = entry.IsError ? "failed" : "done";
        if (!string.IsNullOrWhiteSpace(entry.Output))
        {
            if (entry.IsError)
            {
                tool.StderrOutput = entry.Output;
            }
            else
            {
                tool.TerminalOutput = entry.Output;
            }
        }

        _turn?.NotifyToolStepUpdated();
    }

    private void AddUserMessage(string text) => Messages.Add(new AwTimelineMessageItem
    {
        Id = $"sa-user-{++_sequence}",
        Kind = AwTimelineItemKind.User,
        Text = text,
    });

    private AwTimelineMessageItem CurrentTurn() => _turn ?? BeginTurn(_target!);

    private AwTimelineMessageItem BeginTurn(AwSubagentPanelTarget target)
    {
        var isFirst = !Messages.Any(static m => m.Kind == AwTimelineItemKind.Assistant);
        _turn = new AwTimelineMessageItem
        {
            Id = $"sa-turn-{++_sequence}",
            Kind = AwTimelineItemKind.Assistant,
            AgentId = target.AgentId,
            AuthorName = DisplayTitle,
            IsStreaming = target.State == SubagentState.Running,
            TurnStartedAtUtc = target.State != SubagentState.Running ? null : isFirst ? target.StartedAt : DateTimeOffset.UtcNow,
        };
        _turn.EnableSegments(startPreparing: _turn.IsStreaming);
        Messages.Add(_turn);
        return _turn;
    }

    private static void AppendMarkdown(AwTimelineMessageItem turn, string text)
    {
        turn.AppendStaticMarkdown(text);
        turn.MarkdownText += text;
    }

    private void SettleTurn()
    {
        // The end of a run is often reported before its last words were read; they still belong to this turn.
        if (!_reading && _target is { State: not SubagentState.Running })
        {
            CompleteTurn();
        }
    }

    private void CompleteTurn()
    {
        if (_turn is not { } turn)
        {
            return;
        }

        foreach (var tool in turn.ToolCalls.Where(static t => t.IsRunning))
        {
            // Only a subagent that has ended leaves tools without a result.
            tool.Status = State == SubagentState.Failed ? "failed" : "done";
        }

        var elapsed = turn.TurnStartedAtUtc is { } startedAt ? DateTimeOffset.UtcNow - startedAt : TimeSpan.Zero;
        turn.CompleteSegments(elapsed.TotalSeconds >= 1 ? AwWorkFormat.FormatShortDuration(elapsed.TotalSeconds) : null);
        turn.IsStreaming = false;
        _turn = null;
    }

    private void UpdateConclusion()
    {
        var reply = Messages.LastOrDefault(static m => m.Kind == AwTimelineItemKind.Assistant && !string.IsNullOrWhiteSpace(m.MarkdownText));
        CopyableConclusion = reply is null ? _target?.Summary
            : reply.Segments.OfType<AwMarkdownSegment>().LastOrDefault()?.Text is { Length: > 0 } last ? last.Trim()
            : reply.MarkdownText;
    }

    partial void OnCopyableConclusionChanged(string? value) => OnPropertyChanged(nameof(HasCopyableConclusion));
}
