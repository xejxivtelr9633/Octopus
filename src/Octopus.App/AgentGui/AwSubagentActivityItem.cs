using System.Globalization;
using Octopus.Acp.Protocol;
using Octopus.Agents.Subagents;
using Octopus.App.Localization;

namespace Octopus.App.AgentGui;

/// <summary>One tool call made inside a subagent (1:1 with the Avalonia <c>SubagentStepViewModel</c>).</summary>
/// <param name="Status">ACP tool status: <c>pending</c>, <c>in_progress</c>, <c>completed</c> or <c>failed</c>.</param>
public sealed record AwSubagentStep(string Id, string ToolName = "", string Target = "", string Kind = "other", string Status = "in_progress")
{
    public bool IsRunning => Status is "pending" or "in_progress";

    public string ActionSummary => string.IsNullOrWhiteSpace(Target) ? ToolName : $"{ToolName} {Target}";

    /// <summary>Folds a tool-call frame in; follow-up frames usually carry only a status, so absent fields keep their value.</summary>
    public AwSubagentStep Apply(AcpToolCallUpdate update)
    {
        var kind = string.IsNullOrWhiteSpace(update.Kind) ? Kind : update.Kind;
        var name = string.IsNullOrWhiteSpace(update.Name) ? ToolName : update.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            name = kind;
        }

        var target = !string.IsNullOrWhiteSpace(update.Description) ? update.Description
            : AwWorkFormat.ToSingleLine(update.Command)
            ?? update.Locations.FirstOrDefault()?.Path
            ?? AwWorkFormat.ToSingleLine(update.Title);
        return this with
        {
            Kind = kind,
            ToolName = name,
            Status = string.IsNullOrWhiteSpace(update.Status) ? Status : update.Status,
            Target = string.IsNullOrWhiteSpace(target) || string.Equals(target, name, StringComparison.OrdinalIgnoreCase) ? Target : target,
        };
    }
}

/// <summary>
/// One subagent an agent session spawned: an immutable snapshot (1:1 with the Avalonia <c>SubagentRunViewModel</c>) shown as
/// an activity tray row, as a nested sidebar row, and as the timeline of the right-panel inspector.
/// </summary>
public sealed record AwSubagentActivityItem(string Id, string AgentType, string AgentId, DateTimeOffset StartedAt)
{
    private const int MaxSteps = 200;
    private const int MaxSummaryChars = 64 * 1024;
    private const int MaxActionChars = 100;

    public string Description { get; init; } = string.Empty;

    public string? Prompt { get; init; }

    public string? Model { get; init; }

    public string? WorktreeIsolation { get; init; }

    public SubagentState State { get; init; } = SubagentState.Running;

    public DateTimeOffset? EndedAt { get; init; }

    public string LastAction { get; init; } = string.Empty;

    /// <summary>What the subagent answered: its streamed text, or the result it reported to its parent.</summary>
    public string? Summary { get; init; }

    public IReadOnlyList<AwSubagentStep> Steps { get; init; } = [];

    public bool IsBackground { get; init; }

    /// <summary>The launch tool returned at once while the subagent keeps running (Antigravity <c>invoke_subagent</c>, Codex <c>spawnAgent</c>).</summary>
    public bool RunsAsynchronously { get; init; }

    /// <summary>Antigravity conversation id, known once the parent transcript recorded the spawn.</summary>
    public string? ConversationId { get; init; }

    /// <summary>The subagent's own transcript on this computer, when the agent writes one.</summary>
    public string? TranscriptPath { get; init; }

    /// <summary>Message id of the last streamed text, so separate messages stay separate paragraphs.</summary>
    internal string? LastMessageId { get; init; }

    internal long TranscriptOffset { get; init; }

    public bool IsRunning => State == SubagentState.Running;

    public bool IsDone => State == SubagentState.Done;

    public bool IsFailed => State == SubagentState.Failed;

    public bool IsInterrupted => State == SubagentState.Interrupted;

    public string DisplayTitle => string.IsNullOrWhiteSpace(Description) ? AgentType : Description;

    public string SubtitleText => !string.IsNullOrWhiteSpace(LastAction) ? LastAction : AwWorkFormat.ToSingleLine(Summary) ?? string.Empty;

    public string ToolCountText => FormatToolCount(Steps.Count);

    public string ElapsedText(DateTimeOffset now) => FormatElapsed((EndedAt ?? now) - StartedAt);

    public string MetaText(DateTimeOffset now) => Steps.Count > 0 ? $"{ToolCountText} · {ElapsedText(now)}" : ElapsedText(now);

    public static string FormatToolCount(int count) =>
        count > 0 ? AppLangResources.Format(AppLangResourceKind.SubagentToolCount, count) : string.Empty;

    /// <summary><c>42s</c>, <c>1m 12s</c>, <c>1h 05m</c>.</summary>
    public static string FormatElapsed(TimeSpan span)
    {
        if (span < TimeSpan.Zero)
        {
            span = TimeSpan.Zero;
        }

        return span.TotalHours >= 1 ? string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalHours}h {span.Minutes:00}m")
            : span.TotalMinutes >= 1 ? string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalMinutes}m {span.Seconds:00}s")
            : string.Create(CultureInfo.InvariantCulture, $"{(int)span.TotalSeconds}s");
    }

    /// <summary>Folds in a frame of the tool call that launched the subagent.</summary>
    public AwSubagentActivityItem ApplyLaunch(AcpToolCallUpdate update, DateTimeOffset now)
    {
        var runsAsync = RunsAsynchronously || update.SubagentRunsAsynchronously;
        var output = update.TextOutputs.Count > 0 ? string.Join("\n", update.TextOutputs)
            : !string.IsNullOrWhiteSpace(update.Stdout) ? update.Stdout
            : update.RawOutput is { ValueKind: System.Text.Json.JsonValueKind.String } raw ? raw.GetString()
            : null;
        var next = this with
        {
            AgentType = Keep(update.SubagentType, AgentType)!,
            Description = AwWorkFormat.ToSingleLine(update.Description) ?? AwWorkFormat.ToSingleLine(update.Title) ?? Description,
            Prompt = Keep(update.SubagentPrompt, Prompt),
            Model = Keep(update.SubagentModel, Model),
            WorktreeIsolation = Keep(update.WorktreeIsolation, WorktreeIsolation),
            IsBackground = IsBackground || update.IsBackground || runsAsync,
            RunsAsynchronously = runsAsync,
            Summary = Keep(output?.Trim(), Summary),
        };
        return update.Status switch
        {
            // An asynchronous launch "completes" as soon as the child exists; the child itself is still at work.
            "completed" when !runsAsync => next.Finish(SubagentState.Done, summary: null, now),
            "failed" => next.Finish(SubagentState.Failed, summary: null, now),
            "cancelled" => next.Finish(SubagentState.Interrupted, summary: null, now),
            _ => next,
        };
    }

    /// <summary>Folds in a native <c>subagent_update</c> of an agent that runs subagents in child sessions.</summary>
    public AwSubagentActivityItem ApplyUpdate(AcpSubagentUpdate update, DateTimeOffset now)
    {
        var next = this with
        {
            IsBackground = true,
            RunsAsynchronously = true,
            Description = AwWorkFormat.ToSingleLine(update.Title) ?? Description,
        };
        if (update.Description?.Trim() is { Length: > 0 } description)
        {
            if (description.Length <= 40 && !description.Contains('\n') && !description.Contains('\r'))
            {
                next = next with { AgentType = description };
            }

            if (string.IsNullOrWhiteSpace(next.Description))
            {
                next = next with { Description = AwWorkFormat.ToSingleLine(description) ?? description };
            }
        }

        if (!string.IsNullOrWhiteSpace(update.Prompt))
        {
            next = next.AppendPrompt(update.Prompt);
        }

        return update.State?.Trim().ToLowerInvariant() switch
        {
            "running" or "requires_action" => next.Resume(),
            "idle" when Is(update.StopReason, "cancelled") => next.Finish(SubagentState.Interrupted, summary: null, now),
            "idle" when Is(update.StopReason, "error") => next.Finish(SubagentState.Failed, update.ErrorMessage, now),
            "idle" or "completed" => next.Finish(SubagentState.Done, summary: null, now),
            "cancelled" or "stopped" => next.Finish(SubagentState.Interrupted, summary: null, now),
            "failed" or "error" => next.Finish(SubagentState.Failed, update.ErrorMessage, now),
            "unknown" when next.IsRunning => next.Finish(
                string.IsNullOrWhiteSpace(next.Summary) ? SubagentState.Interrupted : SubagentState.Done,
                summary: null,
                now),
            _ => next,
        };
    }

    /// <summary>Folds in the status a wait/list/close tool reported for this subagent.</summary>
    public AwSubagentActivityItem ApplyStatus(AcpSubagentStatusSnapshot snapshot, DateTimeOffset now)
    {
        var message = string.IsNullOrWhiteSpace(snapshot.Message) ? null : snapshot.Message.Trim();
        return snapshot.Status?.Trim().ToLowerInvariant() switch
        {
            "completed" => Finish(SubagentState.Done, message, now),
            "interrupted" => Finish(SubagentState.Interrupted, message, now),
            "errored" or "failed" or "shutdown" or "notfound" => Finish(SubagentState.Failed, message, now),
            "running" or "pendinginit" => (this with { LastAction = AwWorkFormat.ToSingleLine(message) ?? LastAction }).Resume(),
            _ => message is null ? this : this with { Summary = message },
        };
    }

    public AwSubagentActivityItem Resume() => this with { State = SubagentState.Running, EndedAt = null };

    public AwSubagentActivityItem Finish(SubagentState state, string? summary, DateTimeOffset now)
    {
        // Interrupting something that already ended must not rewrite how it ended.
        if (state == SubagentState.Interrupted && !IsRunning)
        {
            return this;
        }

        var settled = this with
        {
            State = state,
            EndedAt = EndedAt ?? now,
            Summary = Keep(summary?.Trim(), Summary),
        };
        return state == SubagentState.Interrupted ? settled : settled.SettleOldestSteps(Steps.Count, failed: state == SubagentState.Failed);
    }

    public AwSubagentActivityItem AppendPrompt(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0 || Prompt?.Contains(trimmed, StringComparison.Ordinal) == true)
        {
            return this;
        }

        return this with
        {
            Prompt = string.IsNullOrWhiteSpace(Prompt) ? trimmed : $"{Prompt}\n\n{trimmed}",
            Description = string.IsNullOrWhiteSpace(Description) ? Shorten(AwWorkFormat.ToSingleLine(trimmed)) : Description,
        };
    }

    public AwSubagentActivityItem AppendText(string text, string? messageId)
    {
        var current = Summary ?? string.Empty;
        var separator = current.Length > 0
            && !string.IsNullOrEmpty(messageId)
            && !string.IsNullOrEmpty(LastMessageId)
            && !string.Equals(messageId, LastMessageId, StringComparison.Ordinal)
                ? "\n\n"
                : string.Empty;
        var room = MaxSummaryChars - current.Length - separator.Length;
        return this with
        {
            LastMessageId = string.IsNullOrEmpty(messageId) ? LastMessageId : messageId,
            Summary = room <= 0 ? current : $"{current}{separator}{(text.Length <= room ? text : text[..room])}".TrimStart(),
        };
    }

    /// <summary>A thought only becomes the visible action while no tool is running.</summary>
    public AwSubagentActivityItem AppendThought(string text) =>
        Steps is [.., { IsRunning: true }] || AwWorkFormat.ToSingleLine(text) is not { } line
            ? this
            : this with { LastAction = Shorten(line) };

    public AwSubagentActivityItem UpsertStep(AcpToolCallUpdate update)
    {
        var id = string.IsNullOrWhiteSpace(update.ToolCallId) ? $"step-{Steps.Count + 1}" : update.ToolCallId;
        var steps = new List<AwSubagentStep>(Steps);
        var index = steps.FindIndex(s => string.Equals(s.Id, id, StringComparison.Ordinal));
        if (index < 0)
        {
            if (steps.Count >= MaxSteps)
            {
                steps.RemoveAt(0);
            }

            index = steps.Count;
            steps.Add(new AwSubagentStep(id));
        }

        steps[index] = steps[index].Apply(update);
        return this with { Steps = steps, LastAction = steps[index].ActionSummary };
    }

    /// <summary>Settles the oldest running steps, for agents that report results in order but without a tool id.</summary>
    public AwSubagentActivityItem SettleOldestSteps(int count, bool failed)
    {
        if (count <= 0 || !Steps.Any(static s => s.IsRunning))
        {
            return this;
        }

        var steps = new List<AwSubagentStep>(Steps);
        for (var i = 0; i < steps.Count && count > 0; i++)
        {
            if (steps[i].IsRunning)
            {
                steps[i] = steps[i] with { Status = failed ? "failed" : "completed" };
                count--;
            }
        }

        return this with { Steps = steps };
    }

    /// <summary>The snapshot shared with the sidebar and the keep-awake logic.</summary>
    public SubagentRun ToSubagentRun() => SubagentRun.CreateExternal(
        Id,
        AgentType,
        string.IsNullOrWhiteSpace(Description) ? null : Description,
        State,
        StartedAt,
        EndedAt,
        Steps.Count,
        string.IsNullOrWhiteSpace(LastAction) ? null : LastAction,
        IsBackground);

    private static string? Keep(string? value, string? current) => string.IsNullOrWhiteSpace(value) ? current : value;

    private static bool Is(string? value, string expected) => string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);

    private static string Shorten(string? line) => line is null ? string.Empty
        : line.Length > MaxActionChars ? line[..MaxActionChars] + "…"
        : line;
}
