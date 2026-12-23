using System.Globalization;
using System.Text;
using Octopus.App.Localization;
using StreamMark.AwAUI;

namespace Octopus.App.AgentGui;

/// <summary>Kind of one step inside an assistant work cluster.</summary>
public enum AwWorkStepKind
{
    Thought,
    Tool,
}

/// <summary>
/// One pure-text step inside a work cluster (a reasoning burst or a tool call), 1:1 with the Avalonia
/// <c>WorkStepViewModel</c>: verbs come from the ACP tool kind, targets from the tool display title, and a
/// thought keeps its own text so reasoning interleaves with tools in arrival order.
/// </summary>
public sealed class AwWorkStep
{
    private const int MaxThoughtChars = 64 * 1024;
    private const int ThoughtPreviewMaxChars = 110;

    private readonly TimeProvider _timeProvider;
    private readonly long _thoughtStartedTimestamp;
    private StringBuilder? _thoughtBuffer;
    private string _thoughtText = string.Empty;
    private string _thoughtPreview = string.Empty;
    private bool _isThoughtActive;
    private bool _hasNonWhitespaceThought;
    private double? _thoughtElapsedSeconds;
    private bool _isThoughtExpanded;

    private AwWorkStep(string key, AwWorkStepKind kind, AwToolCallStep? tool, TimeProvider timeProvider, long startedTimestamp)
    {
        Key = key;
        Kind = kind;
        Tool = tool;
        _timeProvider = timeProvider;
        _thoughtStartedTimestamp = startedTimestamp;
    }

    public static AwWorkStep CreateThought(string key, string initialText, bool isActive, TimeProvider? timeProvider = null)
    {
        var clock = timeProvider ?? TimeProvider.System;
        var step = new AwWorkStep(key, AwWorkStepKind.Thought, null, clock, isActive ? clock.GetTimestamp() : 0)
        {
            _isThoughtActive = isActive,
        };
        step.AppendThought(initialText);
        return step;
    }

    public static AwWorkStep CreateTool(AwToolCallStep tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        return new AwWorkStep(tool.Id, AwWorkStepKind.Tool, tool, TimeProvider.System, 0);
    }

    /// <summary>Stable key used for keyed rendering and ticker slot identity.</summary>
    public string Key { get; }

    public AwWorkStepKind Kind { get; }

    public AwToolCallStep? Tool { get; }

    public bool IsThought => Kind == AwWorkStepKind.Thought;

    public bool IsTool => Kind == AwWorkStepKind.Tool;

    public bool IsRunning => Tool is { } tool ? tool.IsRunning : _isThoughtActive;

    public bool IsFailed => Tool is { IsFailed: true };

    public bool IsCompleted => !IsRunning && !IsFailed;

    public bool IsExpanded
    {
        get => Tool is { } tool ? tool.IsExpanded : _isThoughtExpanded;
        set
        {
            if (Tool is { } tool)
            {
                tool.IsExpanded = value;
            }
            else
            {
                _isThoughtExpanded = value;
            }
        }
    }

    public bool CanExpand => Tool is { } tool ? tool.HasDetails : _hasNonWhitespaceThought;

    public string ThoughtText
    {
        get
        {
            if (_thoughtBuffer is not null && _thoughtText.Length != _thoughtBuffer.Length)
            {
                _thoughtText = _thoughtBuffer.ToString();
            }

            return _thoughtText;
        }
    }

    public int ThoughtCharLength => _thoughtBuffer?.Length ?? _thoughtText.Length;

    public bool HasThoughtContent => _hasNonWhitespaceThought;

    /// <summary>Base verb shown in the expanded step list (e.g. "Read", "Run", "Think").</summary>
    public string Verb => IsThought
        ? AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbThink)
        : ResolveToolVerb(Tool?.Kind, active: false, done: false);

    /// <summary>Progressive verb shown on a running ticker row (e.g. "Reading", "Thinking").</summary>
    public string ActiveVerb => IsThought
        ? AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbThinkActive)
        : ResolveToolVerb(Tool?.Kind, active: true, done: false);

    /// <summary>Past-tense verb shown on a settled ticker row (e.g. "Read", "Thought").</summary>
    public string DoneVerb => IsThought
        ? AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbThinkDone)
        : ResolveToolVerb(Tool?.Kind, active: false, done: true);

    public string Target => Tool is { } tool ? tool.DisplayTitle : _thoughtPreview;

    public bool HasAddedStats => Tool is { AddedLineCount: > 0 };

    public bool HasRemovedStats => Tool is { RemovedLineCount: > 0 };

    public string AddedStatsText => Tool?.AddedStatsText ?? string.Empty;

    public string RemovedStatsText => Tool?.RemovedStatsText ?? string.Empty;

    /// <summary>Right-aligned stat on a ticker row (diff stats, failed exit code, duration, or thought length).</summary>
    public string TickerStatText
    {
        get
        {
            if (Tool is { } tool)
            {
                if (tool.HasDiffStats)
                {
                    return tool.DiffStatsText;
                }

                if (tool.IsFailed && tool.HasExitCode)
                {
                    return tool.ExitCodeText;
                }

                return tool.IsRunning ? string.Empty : tool.DurationText;
            }

            if (!_isThoughtActive)
            {
                return ThoughtMetaText;
            }

            return string.Empty;
        }
    }

    /// <summary>Muted meta text on an expanded step row.</summary>
    public string MetaText
    {
        get
        {
            if (IsRunning)
            {
                return AppLangResources.Get(AppLangResourceKind.AgentGuiToolRunning);
            }

            if (Tool is { } tool)
            {
                return tool.IsFailed && tool.HasExitCode ? tool.ExitCodeText : tool.DurationText;
            }

            return ThoughtMetaText;
        }
    }

    public bool HasMeta => !string.IsNullOrEmpty(MetaText);

    private string ThoughtMetaText => _thoughtElapsedSeconds is >= 0.1
        ? AwWorkFormat.FormatShortDuration(_thoughtElapsedSeconds.Value)
        : ThoughtCharLength.ToString(CultureInfo.InvariantCulture);

    /// <summary>Appends a reasoning delta without raising change notifications (callers coalesce repaints).</summary>
    public void AppendThought(string delta)
    {
        if (string.IsNullOrEmpty(delta) || !IsThought)
        {
            return;
        }

        _thoughtBuffer ??= new StringBuilder(_thoughtText, Math.Max(256, _thoughtText.Length + delta.Length));
        if (_thoughtBuffer.Length < MaxThoughtChars)
        {
            var remaining = MaxThoughtChars - _thoughtBuffer.Length;
            _thoughtBuffer.Append(delta.Length <= remaining ? delta : delta[..remaining]);
        }

        if (!_hasNonWhitespaceThought && !string.IsNullOrWhiteSpace(delta))
        {
            _hasNonWhitespaceThought = true;
        }

        _thoughtPreview = BuildThoughtPreview(_thoughtBuffer);
    }

    public void FinishThought()
    {
        if (!_isThoughtActive)
        {
            return;
        }

        _isThoughtActive = false;
        if (_thoughtStartedTimestamp != 0 && _thoughtElapsedSeconds is null)
        {
            _thoughtElapsedSeconds = _timeProvider.GetElapsedTime(_thoughtStartedTimestamp).TotalSeconds;
        }
    }

    public void Seal()
    {
        FinishThought();
        if (_thoughtBuffer is null)
        {
            return;
        }

        _thoughtText = _thoughtBuffer.ToString();
        _thoughtPreview = BuildThoughtPreview(_thoughtBuffer);
        _thoughtBuffer = null;
    }

    /// <summary>Replaces the whole thought text (derived/remote mirrors), keeping the step identity.</summary>
    public void SyncThought(string text, bool isActive)
    {
        if (!IsThought)
        {
            return;
        }

        var bounded = text.Length <= MaxThoughtChars ? text : text[..MaxThoughtChars];
        if (!string.Equals(ThoughtText, bounded, StringComparison.Ordinal))
        {
            _thoughtBuffer = null;
            _thoughtText = bounded;
            _hasNonWhitespaceThought = !string.IsNullOrWhiteSpace(bounded);
            _thoughtPreview = BuildThoughtPreview(new StringBuilder(bounded));
        }

        _isThoughtActive = isActive;
    }

    internal static string BuildThoughtPreview(StringBuilder sb)
    {
        var end = sb.Length;
        while (end > 0 && char.IsWhiteSpace(sb[end - 1]))
        {
            end--;
        }

        if (end == 0)
        {
            return string.Empty;
        }

        // Prefer the latest non-empty line so the live ticker reflects reasoning progress.
        var lineStart = end;
        while (lineStart > 0 && sb[lineStart - 1] != '\n')
        {
            lineStart--;
        }

        var trimStart = lineStart;
        while (trimStart < end && char.IsWhiteSpace(sb[trimStart]))
        {
            trimStart++;
        }

        if (trimStart >= end)
        {
            trimStart = 0;
            while (trimStart < end && char.IsWhiteSpace(sb[trimStart]))
            {
                trimStart++;
            }
        }

        var len = end - trimStart;
        if (len <= 0)
        {
            return string.Empty;
        }

        return len <= ThoughtPreviewMaxChars
            ? sb.ToString(trimStart, len)
            : string.Concat(sb.ToString(trimStart, ThoughtPreviewMaxChars), "…");
    }

    internal static string ResolveToolVerb(string? kind, bool active, bool done) => (kind, active, done) switch
    {
        ("ScheduleWakeup", _, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiClaudeScheduleWakeup),
        ("Workflow", _, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiClaudeWorkflow),
        ("Monitor", _, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiClaudeMonitor),
        ("CronCreate", _, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiClaudeCronCreate),
        ("CronDelete", _, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiClaudeCronDelete),
        ("CronList", _, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiClaudeCronList),

        ("read", true, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbReadActive),
        ("read", false, true) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbReadDone),
        ("read", _, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbRead),

        ("search", true, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbSearchActive),
        ("search", false, true) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbSearchDone),
        ("search", _, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbSearch),

        ("edit", true, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbEditActive),
        ("edit", false, true) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbEditDone),
        ("edit", _, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbEdit),

        ("delete", true, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbDeleteActive),
        ("delete", false, true) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbDeleteDone),
        ("delete", _, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbDelete),

        ("move", true, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbMoveActive),
        ("move", false, true) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbMoveDone),
        ("move", _, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbMove),

        ("execute", true, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbExecActive),
        ("execute", false, true) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbExecDone),
        ("execute", _, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbExec),

        ("fetch", true, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbFetchActive),
        ("fetch", false, true) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbFetchDone),
        ("fetch", _, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbFetch),

        ("think", true, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbThinkActive),
        ("think", false, true) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbThinkDone),
        ("think", _, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbThink),

        ("image", true, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbImageActive),
        ("image", false, true) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbImageDone),
        ("image", _, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbImage),

        (_, true, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbOtherActive),
        (_, false, true) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbOtherDone),
        _ => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbOther),
    };
}

/// <summary>One chronological block inside an assistant turn (Scheme A interleaved block stream).</summary>
public abstract class AwAssistantSegment
{
    public required string Id { get; init; }
}

/// <summary>
/// A run of consecutive work steps rendered as one collapsible work area. While it is the active cluster of a
/// streaming turn it shows the 5-line live ticker; once prose starts below it, it seals to a one-line summary.
/// </summary>
public sealed class AwWorkClusterSegment : AwAssistantSegment
{
    private readonly List<AwWorkStep> _steps = [];

    public IReadOnlyList<AwWorkStep> Steps => _steps;

    public int StepCount => _steps.Count;

    public bool CanExpand => _steps.Count > 0;

    public bool IsActive { get; set; }

    public bool IsWaitingForInput { get; set; }

    public bool IsExpanded { get; set; }

    public string DurationText { get; set; } = string.Empty;

    /// <summary>UTC timestamp when this work cluster began, used to compute its independent duration.</summary>
    public DateTimeOffset? StartedAtUtc { get; set; }

    /// <summary>UTC timestamp when this work cluster stopped active work; null while still active.</summary>
    public DateTimeOffset? CompletedAtUtc { get; set; }

    public bool HasDuration => !string.IsNullOrEmpty(DurationText);

    public bool ShowLiveTicker => IsActive && !IsExpanded && !IsWaitingForInput;

    public bool ShowWaitingBadge => IsActive && IsWaitingForInput;

    public AwWorkSummary Summary => AwWorkSummary.Format(_steps, IsActive);

    public void AddStep(AwWorkStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        _steps.Add(step);
    }

    public void SyncSteps(IReadOnlyList<AwWorkStep> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        _steps.Clear();
        _steps.AddRange(steps);
    }

    public bool HasAnyRunningTool()
    {
        foreach (var step in _steps)
        {
            if (step.IsTool && step.IsRunning)
            {
                return true;
            }
        }

        return false;
    }

    public void Seal(string? durationText = null)
    {
        if (durationText is not null)
        {
            DurationText = durationText;
        }

        IsWaitingForInput = false;
        IsActive = false;
        IsExpanded = false;
        foreach (var step in _steps)
        {
            step.Seal();
        }
    }
}

/// <summary>An interleaved Markdown prose block that stays at its exact chronological position.</summary>
public sealed class AwMarkdownSegment : AwAssistantSegment
{
    public string Text { get; set; } = string.Empty;

    public MarkdownStream? Stream { get; set; }

    public bool IsSealed { get; set; }

    public bool HasContent => Stream is not null || !string.IsNullOrEmpty(Text);

    // Cached rendered height of the MarkdownView so ItemsRepeater recycling does not measure 0px on frame 1
    // before MarkdownView.OnMount populates its block views (which would cause large negative scroll jumps).
    internal double LastMeasuredHeight { get; set; }
}

/// <summary>Header title / counts / failure text of a work cluster (Avalonia <c>FormatWorkSummary</c>).</summary>
public readonly record struct AwWorkSummary(string Title, string Counts, string FailedText)
{
    public bool HasCounts => !string.IsNullOrEmpty(Counts);

    public bool HasFailures => !string.IsNullOrEmpty(FailedText);

    public static AwWorkSummary Format(IReadOnlyList<AwWorkStep> steps, bool isStreaming)
    {
        ArgumentNullException.ThrowIfNull(steps);
        int exec = 0, search = 0, read = 0, edit = 0, fetch = 0, think = 0, image = 0, other = 0, failed = 0;
        foreach (var step in steps)
        {
            if (step.IsFailed)
            {
                failed++;
            }

            if (step.IsThought)
            {
                think++;
                continue;
            }

            switch (step.Tool?.Kind)
            {
                case "execute": exec++; break;
                case "search": search++; break;
                case "read": read++; break;
                case "edit" or "delete" or "move": edit++; break;
                case "fetch": fetch++; break;
                case "think": think++; break;
                case "image": image++; break;
                default: other++; break;
            }
        }

        var counted = exec + search + read + edit + fetch + think + image + other;
        string title;
        string counts;
        var parts = new List<string>(6);
        if (isStreaming)
        {
            title = AppLangResources.Get(AppLangResourceKind.AgentGuiWorkAreaLabel);
            AddPart(parts, exec, AppLangResourceKind.AgentGuiWorkCountExec);
            AddPart(parts, search, AppLangResourceKind.AgentGuiWorkCountSearch);
            AddPart(parts, read, AppLangResourceKind.AgentGuiWorkCountRead);
            AddPart(parts, edit, AppLangResourceKind.AgentGuiWorkCountEdit);
            AddPart(parts, fetch, AppLangResourceKind.AgentGuiWorkCountFetch);
            AddPart(parts, image, AppLangResourceKind.AgentGuiWorkCountImage);
            AddPart(parts, think, AppLangResourceKind.AgentGuiWorkCountThink);
            AddPart(parts, other, AppLangResourceKind.AgentGuiWorkCountOther);
            counts = parts.Count > 0
                ? string.Join(" · ", parts)
                : AppLangResources.Get(AppLangResourceKind.AgentGuiWorkPreparing);
        }
        else
        {
            title = counted switch
            {
                0 => AppLangResources.Get(AppLangResourceKind.AgentGuiWorkAreaLabel),
                1 => AppLangResources.Get(AppLangResourceKind.AgentGuiWorkCompletedSingleStep),
                _ => AppLangResources.Format(AppLangResourceKind.AgentGuiWorkCompletedSteps, counted),
            };
            AddPart(parts, exec, AppLangResourceKind.AgentGuiWorkShortExec);
            AddPart(parts, search, AppLangResourceKind.AgentGuiWorkShortSearch);
            AddPart(parts, read, AppLangResourceKind.AgentGuiWorkShortRead);
            AddPart(parts, edit, AppLangResourceKind.AgentGuiWorkShortEdit);
            AddPart(parts, fetch, AppLangResourceKind.AgentGuiWorkShortFetch);
            AddPart(parts, image, AppLangResourceKind.AgentGuiWorkShortImage);
            AddPart(parts, think, AppLangResourceKind.AgentGuiWorkShortThink);
            AddPart(parts, other, AppLangResourceKind.AgentGuiWorkShortOther);
            counts = parts.Count > 0 ? "· " + string.Join(" · ", parts) : string.Empty;
        }

        var failedText = failed > 0
            ? "· " + AppLangResources.Format(AppLangResourceKind.AgentGuiWorkFailedCount, failed)
            : string.Empty;
        return new AwWorkSummary(title, counts, failedText);
    }

    private static void AddPart(List<string> parts, int count, AppLangResourceKind kind)
    {
        if (count > 0)
        {
            parts.Add(AppLangResources.Format(kind, count));
        }
    }
}

/// <summary>Duration / elapsed formatting shared by work clusters, steps and the live status bar.</summary>
public static class AwWorkFormat
{
    /// <summary>Avalonia <c>FormatShortDuration</c>: "4.2s" below a minute, "3m 7s" above.</summary>
    public static string FormatShortDuration(double seconds) =>
        seconds < 60
            ? string.Create(CultureInfo.InvariantCulture, $"{seconds:0.#}s")
            : string.Create(CultureInfo.InvariantCulture, $"{(int)seconds / 60}m {(int)seconds % 60}s");

    /// <summary>Live elapsed text ticked once per second: empty under 1s, "12s", then "4m 08s".</summary>
    public static string FormatLiveElapsed(TimeSpan elapsed)
    {
        var secs = (int)Math.Max(0, elapsed.TotalSeconds);
        return secs switch
        {
            < 1 => string.Empty,
            < 60 => string.Create(CultureInfo.InvariantCulture, $"{secs}s"),
            _ => string.Create(CultureInfo.InvariantCulture, $"{secs / 60}m {secs % 60:00}s"),
        };
    }

    public static string? ToSingleLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? null : string.Join(' ', parts);
    }

    public static string? BuildSingleLineCommandPreview(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        var lines = command.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0)
        {
            return null;
        }

        if (lines.Length == 1)
        {
            return lines[0];
        }

        var first = lines[0];
        return first.Length <= 20 ? $"{first} {lines[1]}" : first;
    }
}

/// <summary>The rotating whimsical live-status phrases shown while a turn is working.</summary>
public static class AwWorkingPhrases
{
    public const int RotateIntervalSeconds = 4;

    private static readonly AppLangResourceKind[] Phrases =
    [
        AppLangResourceKind.AgentGuiWorkingPhrase01,
        AppLangResourceKind.AgentGuiWorkingPhrase02,
        AppLangResourceKind.AgentGuiWorkingPhrase03,
        AppLangResourceKind.AgentGuiWorkingPhrase04,
        AppLangResourceKind.AgentGuiWorkingPhrase05,
        AppLangResourceKind.AgentGuiWorkingPhrase06,
        AppLangResourceKind.AgentGuiWorkingPhrase07,
        AppLangResourceKind.AgentGuiWorkingPhrase08,
        AppLangResourceKind.AgentGuiWorkingPhrase09,
        AppLangResourceKind.AgentGuiWorkingPhrase10,
        AppLangResourceKind.AgentGuiWorkingPhrase11,
        AppLangResourceKind.AgentGuiWorkingPhrase12,
    ];

    public static int Count => Phrases.Length;

    public static string Get(int index) => AppLangResources.Get(Phrases[((index % Phrases.Length) + Phrases.Length) % Phrases.Length]);

    public static IReadOnlyList<string> All => [.. Phrases.Select(static p => AppLangResources.Get(p))];
}

/// <summary>One immutable row snapshot inside the 5-line live ticker.</summary>
public readonly record struct AwTickerLine(
    object Key,
    bool IsRunning,
    bool IsFailed,
    bool IsThought,
    string Verb,
    string Target,
    string StatText)
{
    public bool IsCompleted => !IsRunning && !IsFailed;

    public bool IsActiveThought => IsThought && IsRunning;
}

/// <summary>
/// Fixed 5-slot live ticker window (Avalonia <c>WorkTickerViewModel</c>): keeps the latest five steps in strict
/// creation order, reports the upward shift so the viewport can spring rows up, and snapshots exiting rows.
/// </summary>
public sealed class AwWorkTickerModel
{
    public const int MaxLines = 5;

    private static readonly object PreparingKey = new();

    private readonly AwTickerLine[] _lines = new AwTickerLine[MaxLines];
    private readonly AwTickerLine[] _exits = new AwTickerLine[MaxLines];
    private readonly bool[] _exitValid = new bool[MaxLines];
    private readonly object?[] _prevKeys = new object?[MaxLines];
    private readonly object?[] _nextKeys = new object?[MaxLines];
    private bool _hasSynced;
    private int _count;

    public int VisibleCount => _count;

    public AwTickerLine GetLine(int index) => _lines[index];

    public bool TryGetExit(int index, out AwTickerLine line)
    {
        line = _exits[index];
        return _exitValid[index];
    }

    public void ClearExiting() => Array.Clear(_exitValid);

    /// <summary>Re-syncs the window from <paramref name="steps"/> and returns the upward row shift (0..5).</summary>
    public int Sync(IReadOnlyList<AwWorkStep> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        Array.Clear(_nextKeys);
        var count = 0;
        var selected = new AwWorkStep?[MaxLines];
        if (steps.Count == 0)
        {
            count = 1;
            _nextKeys[0] = PreparingKey;
        }
        else
        {
            var skip = Math.Max(0, steps.Count - MaxLines);
            for (var i = skip; i < steps.Count && count < MaxLines; i++)
            {
                selected[count] = steps[i];
                _nextKeys[count] = steps[i];
                count++;
            }
        }

        var shift = _hasSynced ? AwWorkTickerShift.Compute(_prevKeys, _count, _nextKeys, count) : 0;
        if (shift > 0)
        {
            ShiftExiting(shift);
        }

        if (steps.Count == 0)
        {
            _lines[0] = new AwTickerLine(
                PreparingKey,
                IsRunning: true,
                IsFailed: false,
                IsThought: true,
                AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbThinkActive),
                AppLangResources.Get(AppLangResourceKind.AgentGuiWorkPreparing),
                string.Empty);
        }
        else
        {
            for (var i = 0; i < count; i++)
            {
                var step = selected[i]!;
                var running = step.IsRunning;
                _lines[i] = new AwTickerLine(
                    step,
                    running,
                    step.IsFailed,
                    step.IsThought,
                    running ? step.ActiveVerb : step.DoneVerb,
                    step.Target,
                    step.TickerStatText);
            }
        }

        _hasSynced = true;
        _count = count;
        Array.Copy(_nextKeys, _prevKeys, MaxLines);
        return shift;
    }

    private void ShiftExiting(int shift)
    {
        var clamped = Math.Clamp(shift, 1, MaxLines);
        for (var dst = MaxLines - 1; dst >= clamped; dst--)
        {
            _exits[dst] = _exits[dst - clamped];
            _exitValid[dst] = _exitValid[dst - clamped];
        }

        for (var i = 0; i < clamped; i++)
        {
            var valid = i < _count;
            _exits[clamped - 1 - i] = valid ? _lines[i] : default;
            _exitValid[clamped - 1 - i] = valid;
        }
    }
}

/// <summary>Shared upward-shift detector (Avalonia <c>WorkTickerShift</c>).</summary>
public static class AwWorkTickerShift
{
    public static int Compute(ReadOnlySpan<object?> prev, int prevCount, ReadOnlySpan<object?> next, int nextCount)
    {
        if (prevCount <= 0 || nextCount <= 0)
        {
            return 0;
        }

        // 1. Exact suffix-of-prev == prefix-of-next match.
        for (var shift = 0; shift < prevCount; shift++)
        {
            var overlap = Math.Min(prevCount - shift, nextCount);
            var match = true;
            for (var i = 0; i < overlap; i++)
            {
                if (!ReferenceEquals(prev[shift + i], next[i]))
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return shift;
            }
        }

        // 2. Fallback: count leading items from prev that are no longer present in next.
        var dropped = 0;
        for (var i = 0; i < prevCount; i++)
        {
            if (Contains(prev[i], next, nextCount))
            {
                break;
            }

            dropped++;
        }

        return dropped;
    }

    /// <summary>
    /// Continuous opacity profile (1 row [1.00]; 5 rows [0.28, 0.40, 0.56, 0.76, 1.00]) that fades exiting rows out
    /// at the top edge and entering rows in from below.
    /// </summary>
    public static double ComputeRowOpacity(double visualRow, double visibleRows)
    {
        const double epsilon = 0.001;
        var v = Math.Clamp(visibleRows, 0.0, AwWorkTickerModel.MaxLines);
        if (v <= epsilon)
        {
            return 0.0;
        }

        if (visualRow < 0.0)
        {
            return visualRow <= -1.0 ? 0.0 : OpacityAtDistance(Math.Max(0.0, v - 1.0)) * (1.0 + visualRow);
        }

        var bottomSlot = Math.Max(0.0, v - 1.0);
        if (visualRow > bottomSlot)
        {
            var below = visualRow - bottomSlot;
            return below >= 1.0 ? 0.0 : 1.0 - below;
        }

        return OpacityAtDistance(bottomSlot - visualRow);
    }

    private static readonly double[] DistanceOpacities = [1.00, 0.76, 0.56, 0.40, 0.28];

    private static double OpacityAtDistance(double distFromBottom)
    {
        var maxIdx = DistanceOpacities.Length - 1;
        var clamped = Math.Clamp(distFromBottom, 0.0, maxIdx);
        var lo = (int)Math.Floor(clamped);
        if (lo >= maxIdx)
        {
            return DistanceOpacities[maxIdx];
        }

        var frac = clamped - lo;
        return DistanceOpacities[lo] + ((DistanceOpacities[lo + 1] - DistanceOpacities[lo]) * frac);
    }

    private static bool Contains(object? key, ReadOnlySpan<object?> items, int count)
    {
        for (var i = 0; i < count; i++)
        {
            if (ReferenceEquals(key, items[i]))
            {
                return true;
            }
        }

        return false;
    }
}
