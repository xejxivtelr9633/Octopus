using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Octopus.Agents.Sessions;

namespace Octopus.App.AgentGui;

public enum SessionExportFormat
{
    Markdown,
    Json,
    Html,
}

public enum SessionExportToolOutputMode
{
    Summary,
    Full,
    None,
}

public sealed record SessionExportOptions(
    SessionExportFormat Format = SessionExportFormat.Markdown,
    bool RedactSecrets = true,
    bool MaskHomeDirectory = true,
    SessionExportToolOutputMode ToolOutputMode = SessionExportToolOutputMode.Summary,
    bool IncludeDiffs = true,
    bool IncludeThoughts = false,
    string? HomeDirectory = null);

public sealed record SessionExportMetadata(
    string Title,
    string? SessionId = null,
    string? Project = null,
    string? WorkingDirectory = null,
    string? GitBranch = null,
    string? AgentId = null,
    string? AgentName = null,
    string? Model = null,
    DateTimeOffset? StartedAt = null,
    DateTimeOffset? UpdatedAt = null,
    DateTimeOffset? ExportedAt = null,
    long? ContextUsedTokens = null,
    long? ContextSizeTokens = null,
    double? CostAmount = null,
    string? CostCurrency = null);

public sealed record SessionExportToolCall(
    string? ToolCallId,
    string Title,
    string Kind,
    string Status,
    string? Command = null,
    int? ExitCode = null,
    string? InputSummary = null,
    string? OutputSummary = null,
    string? FullOutput = null,
    string? Diff = null,
    string? PrimaryPath = null,
    int AddedLines = 0,
    int RemovedLines = 0,
    IReadOnlyList<string>? Files = null);

public sealed record SessionExportTurn(
    string Role,
    string Text,
    DateTimeOffset? Timestamp = null,
    string? Thought = null,
    string? Plan = null,
    IReadOnlyList<SessionExportToolCall>? ToolCalls = null,
    string? Error = null);

public sealed record SessionExportDocument(
    SessionExportMetadata Metadata,
    IReadOnlyList<SessionExportTurn> Turns,
    int SchemaVersion = 1);

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SessionExportDocument))]
internal sealed partial class AwSessionExportJsonContext : JsonSerializerContext;

/// <summary>
/// 1:1 Avalonia <c>SessionTranscriptExporter</c>: exports live <see cref="AwTimelineMessageItem"/> conversations
/// and saved <see cref="SessionTranscript"/> records to Markdown, structured JSON, or self-contained HTML
/// with default secret redaction and home-directory masking.
/// </summary>
public static partial class AwSessionTranscriptExporter
{
    private const int SummaryOutputMaxChars = 600;

    /// <summary>Builds a <see cref="SessionExportDocument"/> from a live AwAUI Agent GUI timeline.</summary>
    public static SessionExportDocument FromTimeline(
        SessionExportMetadata metadata,
        IEnumerable<AwTimelineMessageItem> timeline,
        DateTimeOffset? exportedAt = null,
        bool includeFullToolOutput = true,
        bool includeDiffs = true)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(timeline);

        var turns = new List<SessionExportTurn>();
        foreach (var item in timeline)
        {
            switch (item.Kind)
            {
                case AwTimelineItemKind.User:
                {
                    var userText = !string.IsNullOrWhiteSpace(item.Text) ? item.VisibleUserText : item.MarkdownText;
                    if (item.Attachments.Count > 0)
                    {
                        var names = string.Join(", ", item.Attachments.Select(static a => a.Label).Where(static l => !string.IsNullOrWhiteSpace(l)));
                        if (!string.IsNullOrWhiteSpace(names))
                        {
                            userText = string.IsNullOrWhiteSpace(userText)
                                ? $"[Attachments: {names}]"
                                : $"{userText}\n\n[Attachments: {names}]";
                        }
                    }

                    turns.Add(new SessionExportTurn("user", userText ?? string.Empty));
                    break;
                }

                case AwTimelineItemKind.Assistant:
                {
                    List<SessionExportToolCall>? tools = null;
                    if (item.ToolCalls.Count > 0)
                    {
                        tools = new List<SessionExportToolCall>(item.ToolCalls.Count);
                        foreach (var tool in item.ToolCalls)
                        {
                            var fullOutput = includeFullToolOutput ? ReadToolFullOutput(tool) : null;
                            var summaryOutput = BuildToolOutputSummary(tool);
                            int added;
                            int removed;
                            string? diffText;
                            if (includeDiffs)
                            {
                                diffText = BuildToolDiffText(tool, out added, out removed);
                            }
                            else
                            {
                                diffText = null;
                                CountDiffStats(tool, out added, out removed);
                            }

                            var primaryPath = !string.IsNullOrWhiteSpace(tool.DiffFilePath)
                                ? tool.DiffFilePath
                                : (!string.IsNullOrWhiteSpace(tool.PrimaryPath) ? tool.PrimaryPath : null);
                            IReadOnlyList<string>? files = !string.IsNullOrWhiteSpace(primaryPath) ? [primaryPath] : null;

                            tools.Add(new SessionExportToolCall(
                                ToolCallId: tool.Id,
                                Title: string.IsNullOrWhiteSpace(tool.DisplayTitle) ? tool.Kind : tool.DisplayTitle,
                                Kind: tool.Kind,
                                Status: tool.Status,
                                Command: string.IsNullOrWhiteSpace(tool.CommandPreview) ? null : tool.CommandPreview,
                                ExitCode: tool.ExitCode,
                                InputSummary: string.IsNullOrWhiteSpace(tool.CommandPreview) && !string.IsNullOrWhiteSpace(tool.Target)
                                    ? tool.Target
                                    : null,
                                OutputSummary: summaryOutput,
                                FullOutput: fullOutput,
                                Diff: diffText,
                                PrimaryPath: primaryPath,
                                AddedLines: added,
                                RemovedLines: removed,
                                Files: files));
                        }
                    }

                    var body = !string.IsNullOrWhiteSpace(item.MarkdownText) ? item.MarkdownText : item.Text;
                    var thought = string.IsNullOrWhiteSpace(item.ThinkingText) ? null : item.ThinkingText;
                    turns.Add(new SessionExportTurn(
                        "assistant",
                        body ?? string.Empty,
                        Thought: thought,
                        ToolCalls: tools));
                    break;
                }

                case AwTimelineItemKind.Error:
                {
                    var errText = !string.IsNullOrWhiteSpace(item.Text) ? item.Text : item.MarkdownText;
                    turns.Add(new SessionExportTurn("system", string.Empty, Error: errText));
                    break;
                }

                case AwTimelineItemKind.Approval:
                {
                    var approvalText = item.Approval is { } approval
                        ? $"{approval.Title}: {approval.Description}".Trim(':', ' ')
                        : (!string.IsNullOrWhiteSpace(item.Text) ? item.Text : item.MarkdownText);
                    turns.Add(new SessionExportTurn("decision", approvalText ?? string.Empty));
                    break;
                }

                default:
                {
                    var body = !string.IsNullOrWhiteSpace(item.Text) ? item.Text : item.MarkdownText;
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        turns.Add(new SessionExportTurn("system", body));
                    }

                    break;
                }
            }
        }

        var stamped = metadata with { ExportedAt = metadata.ExportedAt ?? exportedAt ?? DateTimeOffset.UtcNow };
        return new SessionExportDocument(stamped, turns);
    }

    /// <summary>Builds a <see cref="SessionExportDocument"/> from a saved <see cref="SessionTranscript"/>.</summary>
    public static SessionExportDocument FromTranscript(
        SessionTranscript transcript,
        string? projectName = null,
        string? workingDirectory = null,
        string? agentName = null,
        DateTimeOffset? exportedAt = null)
    {
        ArgumentNullException.ThrowIfNull(transcript);

        var s = transcript.Session;
        var metadata = new SessionExportMetadata(
            Title: s.Title,
            SessionId: s.SessionId,
            Project: projectName ?? (!string.IsNullOrWhiteSpace(workingDirectory) ? Path.GetFileName(workingDirectory.TrimEnd('/', '\\')) : null),
            WorkingDirectory: workingDirectory,
            GitBranch: s.GitBranch,
            AgentId: s.AgentId,
            AgentName: agentName ?? s.AgentId,
            Model: s.Model,
            StartedAt: s.StartedAt,
            UpdatedAt: s.UpdatedAt,
            ExportedAt: exportedAt ?? DateTimeOffset.UtcNow);

        var turns = new List<SessionExportTurn>();
        List<SessionExportToolCall>? pendingTools = null;

        void FlushOrphanTools()
        {
            if (pendingTools is not { Count: > 0 })
            {
                return;
            }

            if (turns.Count > 0 && turns[^1].Role == "assistant")
            {
                var last = turns[^1];
                var merged = last.ToolCalls is { Count: > 0 } existing
                    ? [.. existing, .. pendingTools]
                    : pendingTools.ToList();
                turns[^1] = last with { ToolCalls = merged };
            }
            else
            {
                turns.Add(new SessionExportTurn("assistant", string.Empty, ToolCalls: pendingTools));
            }

            pendingTools = null;
        }

        foreach (var step in transcript.Turns)
        {
            switch (step.Role)
            {
                case SessionTurnRole.User:
                    FlushOrphanTools();
                    turns.Add(new SessionExportTurn("user", step.Text, Timestamp: step.Timestamp));
                    break;

                case SessionTurnRole.Assistant:
                {
                    var attached = pendingTools;
                    pendingTools = null;
                    if (turns.Count > 0 && turns[^1].Role == "assistant" && string.IsNullOrEmpty(turns[^1].Text) && attached is not null)
                    {
                        var prev = turns[^1];
                        var combined = prev.ToolCalls is { Count: > 0 } ex ? [.. ex, .. attached] : attached;
                        turns[^1] = prev with { Text = step.Text, Timestamp = prev.Timestamp ?? step.Timestamp, ToolCalls = combined };
                    }
                    else
                    {
                        turns.Add(new SessionExportTurn("assistant", step.Text, Timestamp: step.Timestamp, ToolCalls: attached));
                    }

                    break;
                }

                case SessionTurnRole.Tool:
                {
                    var toolName = string.IsNullOrWhiteSpace(step.ToolName) ? "Tool" : step.ToolName;
                    var kind = InferToolKind(toolName);
                    var outputSummary = string.IsNullOrEmpty(step.Output) ? null : TruncateSummary(step.Output, SummaryOutputMaxChars);
                    var toolCall = new SessionExportToolCall(
                        ToolCallId: null,
                        Title: toolName,
                        Kind: kind,
                        Status: "completed",
                        Command: string.Equals(kind, "execute", StringComparison.Ordinal) ? step.Text : null,
                        InputSummary: string.Equals(kind, "execute", StringComparison.Ordinal) ? null : step.Text,
                        OutputSummary: outputSummary,
                        FullOutput: step.Output,
                        PrimaryPath: step.Files is { Count: > 0 } ? step.Files[0] : null,
                        Files: step.Files);

                    if (turns.Count > 0 && turns[^1].Role == "assistant")
                    {
                        var last = turns[^1];
                        var list = last.ToolCalls is { Count: > 0 } existing ? [.. existing, toolCall] : new List<SessionExportToolCall> { toolCall };
                        turns[^1] = last with { ToolCalls = list };
                    }
                    else
                    {
                        pendingTools ??= [];
                        pendingTools.Add(toolCall);
                    }

                    break;
                }
            }
        }

        FlushOrphanTools();
        return new SessionExportDocument(metadata, turns);
    }

    /// <summary>Exports <paramref name="document"/> according to <paramref name="options"/>.</summary>
    public static string Export(SessionExportDocument document, SessionExportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        var effective = options ?? new SessionExportOptions();
        var sanitized = PrepareForExport(document, effective);

        return effective.Format switch
        {
            SessionExportFormat.Markdown => ExportMarkdown(sanitized, effective),
            SessionExportFormat.Json => ExportJson(sanitized),
            SessionExportFormat.Html => ExportHtml(sanitized, effective),
            _ => throw new ArgumentOutOfRangeException(nameof(options), effective.Format, "Unsupported export format."),
        };
    }

    /// <summary>Redacts common secret patterns (API keys, tokens, Bearer headers, PEM blocks) and optionally masks home directory paths.</summary>
    public static string SanitizeText(string? text, bool redactSecrets = true, bool maskHomeDirectory = true, string? homeDirectory = null)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        var current = text;
        if (redactSecrets)
        {
            current = PemPrivateKeyRegex().Replace(current, "[REDACTED PRIVATE KEY]");
            current = BearerTokenRegex().Replace(current, "Bearer [REDACTED]");
            current = GitHubTokenRegex().Replace(current, "[REDACTED]");
            current = AwsAccessKeyRegex().Replace(current, "[REDACTED]");
            current = OpenAiSkRegex().Replace(current, "[REDACTED]");
            current = SlackTokenRegex().Replace(current, "[REDACTED]");
            current = GoogleApiKeyRegex().Replace(current, "[REDACTED]");
        }

        if (maskHomeDirectory)
        {
            var home = string.IsNullOrWhiteSpace(homeDirectory)
                ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                : homeDirectory;
            current = MaskHomePath(current, home);
        }

        return current;
    }

    internal static string SanitizeFileName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "session";
        }

        var sb = new StringBuilder(Math.Min(raw.Length, 64));
        foreach (var ch in raw.Trim())
        {
            if (sb.Length >= 64)
            {
                break;
            }

            sb.Append(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '-');
        }

        var cleaned = sb.ToString().Trim('-', '.');
        return string.IsNullOrEmpty(cleaned) ? "session" : cleaned;
    }

    private static string? ReadToolFullOutput(AwToolCallStep tool)
    {
        if (!string.IsNullOrWhiteSpace(tool.FullOutputFilePath) && File.Exists(tool.FullOutputFilePath))
        {
            try
            {
                return File.ReadAllText(tool.FullOutputFilePath);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }

        var parts = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(tool.TerminalOutput))
        {
            parts.Add(tool.TerminalOutput);
        }

        if (!string.IsNullOrWhiteSpace(tool.StderrOutput))
        {
            parts.Add(tool.StderrOutput);
        }

        return parts.Count > 0 ? string.Join("\n", parts) : null;
    }

    private static string? BuildToolOutputSummary(AwToolCallStep tool)
    {
        var parts = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(tool.TerminalOutput))
        {
            parts.Add(TruncateSummary(tool.TerminalOutput, SummaryOutputMaxChars));
        }

        if (!string.IsNullOrWhiteSpace(tool.StderrOutput))
        {
            parts.Add(TruncateSummary(tool.StderrOutput, SummaryOutputMaxChars));
        }

        return parts.Count > 0 ? string.Join("\n", parts) : null;
    }

    private static void CountDiffStats(AwToolCallStep tool, out int added, out int removed)
    {
        added = 0;
        removed = 0;
        foreach (var line in tool.DiffLines)
        {
            if (line.Kind == AwDiffLineKind.Add)
            {
                added++;
            }
            else if (line.Kind == AwDiffLineKind.Remove)
            {
                removed++;
            }
        }
    }

    private static string? BuildToolDiffText(AwToolCallStep tool, out int added, out int removed)
    {
        CountDiffStats(tool, out added, out removed);
        if (tool.DiffLines.Count > 0)
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(tool.DiffFilePath))
            {
                sb.Append("--- a/").AppendLine(tool.DiffFilePath);
                sb.Append("+++ b/").AppendLine(tool.DiffFilePath);
            }

            foreach (var line in tool.DiffLines)
            {
                var prefix = line.Kind switch
                {
                    AwDiffLineKind.Add => "+",
                    AwDiffLineKind.Remove => "-",
                    _ => " ",
                };
                sb.Append(prefix).AppendLine(line.Text);
            }

            return sb.ToString().TrimEnd();
        }

        if (tool.DiffOriginal is not null || tool.DiffModified is not null)
        {
            var sb = new StringBuilder();
            var path = string.IsNullOrWhiteSpace(tool.DiffFilePath) ? "file" : tool.DiffFilePath;
            sb.Append("--- a/").AppendLine(path);
            sb.Append("+++ b/").AppendLine(path);
            if (!string.IsNullOrEmpty(tool.DiffOriginal))
            {
                foreach (var line in tool.DiffOriginal.Replace("\r\n", "\n").Split('\n'))
                {
                    removed++;
                    sb.Append('-').AppendLine(line);
                }
            }

            if (!string.IsNullOrEmpty(tool.DiffModified))
            {
                foreach (var line in tool.DiffModified.Replace("\r\n", "\n").Split('\n'))
                {
                    added++;
                    sb.Append('+').AppendLine(line);
                }
            }

            return sb.ToString().TrimEnd();
        }

        return null;
    }

    private static SessionExportDocument PrepareForExport(SessionExportDocument doc, SessionExportOptions options)
    {
        string? S(string? value) => value is null ? null : SanitizeText(value, options.RedactSecrets, options.MaskHomeDirectory, options.HomeDirectory);
        string SReq(string value) => SanitizeText(value, options.RedactSecrets, options.MaskHomeDirectory, options.HomeDirectory);

        var m = doc.Metadata;
        var cleanMeta = new SessionExportMetadata(
            Title: SReq(m.Title),
            SessionId: S(m.SessionId),
            Project: S(m.Project),
            WorkingDirectory: S(m.WorkingDirectory),
            GitBranch: S(m.GitBranch),
            AgentId: S(m.AgentId),
            AgentName: S(m.AgentName),
            Model: S(m.Model),
            StartedAt: m.StartedAt,
            UpdatedAt: m.UpdatedAt,
            ExportedAt: m.ExportedAt ?? DateTimeOffset.UtcNow,
            ContextUsedTokens: m.ContextUsedTokens,
            ContextSizeTokens: m.ContextSizeTokens,
            CostAmount: m.CostAmount,
            CostCurrency: S(m.CostCurrency));

        var cleanTurns = new List<SessionExportTurn>(doc.Turns.Count);
        foreach (var t in doc.Turns)
        {
            List<SessionExportToolCall>? cleanTools = null;
            if (t.ToolCalls is { Count: > 0 })
            {
                cleanTools = new List<SessionExportToolCall>(t.ToolCalls.Count);
                foreach (var tc in t.ToolCalls)
                {
                    string? outputSummary = null;
                    string? fullOutput = null;
                    if (options.ToolOutputMode == SessionExportToolOutputMode.Summary)
                    {
                        var rawSummary = tc.OutputSummary ?? (tc.FullOutput is not null ? TruncateSummary(tc.FullOutput, SummaryOutputMaxChars) : null);
                        outputSummary = S(rawSummary);
                    }
                    else if (options.ToolOutputMode == SessionExportToolOutputMode.Full)
                    {
                        fullOutput = S(tc.FullOutput ?? tc.OutputSummary);
                        outputSummary = S(tc.OutputSummary);
                    }

                    var cleanDiff = options.IncludeDiffs ? S(tc.Diff) : null;
                    var cleanFiles = tc.Files is { Count: > 0 } ? tc.Files.Select(SReq).ToList() : null;

                    cleanTools.Add(new SessionExportToolCall(
                        tc.ToolCallId,
                        SReq(tc.Title),
                        tc.Kind,
                        tc.Status,
                        Command: S(tc.Command),
                        ExitCode: tc.ExitCode,
                        InputSummary: S(tc.InputSummary),
                        OutputSummary: outputSummary,
                        FullOutput: fullOutput,
                        Diff: cleanDiff,
                        PrimaryPath: S(tc.PrimaryPath),
                        AddedLines: tc.AddedLines,
                        RemovedLines: tc.RemovedLines,
                        Files: cleanFiles));
                }
            }

            cleanTurns.Add(new SessionExportTurn(
                t.Role,
                SReq(t.Text),
                Timestamp: t.Timestamp,
                Thought: options.IncludeThoughts ? S(t.Thought) : null,
                Plan: S(t.Plan),
                ToolCalls: cleanTools,
                Error: S(t.Error)));
        }

        return new SessionExportDocument(cleanMeta, cleanTurns, doc.SchemaVersion);
    }

    private static string ExportJson(SessionExportDocument document) =>
        JsonSerializer.Serialize(document, AwSessionExportJsonContext.Default.SessionExportDocument);

    private static string ExportMarkdown(SessionExportDocument doc, SessionExportOptions options)
    {
        var sb = new StringBuilder(4096);
        var m = doc.Metadata;
        sb.Append("# ").AppendLine(string.IsNullOrWhiteSpace(m.Title) ? "Session Transcript" : m.Title);
        sb.AppendLine();

        sb.AppendLine("| Field | Value |");
        sb.AppendLine("| --- | --- |");
        if (!string.IsNullOrWhiteSpace(m.Project)) sb.Append("| Project | ").Append(EscapeMdCell(m.Project)).AppendLine(" |");
        if (!string.IsNullOrWhiteSpace(m.WorkingDirectory)) sb.Append("| Directory | `").Append(EscapeMdCell(m.WorkingDirectory)).AppendLine("` |");
        if (!string.IsNullOrWhiteSpace(m.GitBranch)) sb.Append("| Branch | `").Append(EscapeMdCell(m.GitBranch)).AppendLine("` |");
        var agentLabel = !string.IsNullOrWhiteSpace(m.AgentName) ? m.AgentName : m.AgentId;
        if (!string.IsNullOrWhiteSpace(agentLabel)) sb.Append("| Agent | ").Append(EscapeMdCell(agentLabel)).AppendLine(" |");
        if (!string.IsNullOrWhiteSpace(m.Model)) sb.Append("| Model | `").Append(EscapeMdCell(m.Model)).AppendLine("` |");
        if (!string.IsNullOrWhiteSpace(m.SessionId)) sb.Append("| Session ID | `").Append(EscapeMdCell(m.SessionId)).AppendLine("` |");
        if (m.StartedAt.HasValue) sb.Append("| Started | ").Append(FormatTimestamp(m.StartedAt.Value)).AppendLine(" |");
        if (m.UpdatedAt.HasValue) sb.Append("| Updated | ").Append(FormatTimestamp(m.UpdatedAt.Value)).AppendLine(" |");
        if (m.ExportedAt.HasValue) sb.Append("| Exported | ").Append(FormatTimestamp(m.ExportedAt.Value)).AppendLine(" |");
        if (FormatTokensAndCost(m) is { Length: > 0 } usage) sb.Append("| Usage / Cost | ").Append(EscapeMdCell(usage)).AppendLine(" |");
        sb.AppendLine();

        foreach (var turn in doc.Turns)
        {
            sb.AppendLine("---");
            sb.AppendLine();
            var heading = turn.Role switch
            {
                "user" => "## User",
                "assistant" => "## Assistant",
                "decision" => "## Decision",
                _ => $"## {turn.Role}",
            };
            if (turn.Timestamp.HasValue)
            {
                sb.Append(heading).Append(" · ").AppendLine(FormatTimestamp(turn.Timestamp.Value));
            }
            else
            {
                sb.AppendLine(heading);
            }

            sb.AppendLine();

            if (!string.IsNullOrWhiteSpace(turn.Thought))
            {
                sb.AppendLine("<details>");
                sb.AppendLine("<summary>Reasoning</summary>");
                sb.AppendLine();
                sb.AppendLine(turn.Thought.TrimEnd());
                sb.AppendLine();
                sb.AppendLine("</details>");
                sb.AppendLine();
            }

            if (!string.IsNullOrWhiteSpace(turn.Plan))
            {
                sb.AppendLine("### Plan");
                sb.AppendLine();
                sb.AppendLine(turn.Plan.TrimEnd());
                sb.AppendLine();
            }

            if (!string.IsNullOrWhiteSpace(turn.Text))
            {
                sb.AppendLine(turn.Text.TrimEnd());
                sb.AppendLine();
            }

            if (turn.ToolCalls is { Count: > 0 })
            {
                sb.AppendLine("### Tool Calls");
                sb.AppendLine();
                foreach (var tool in turn.ToolCalls)
                {
                    sb.Append("- **").Append(tool.Title).Append("**");
                    if (!string.IsNullOrWhiteSpace(tool.Status)) sb.Append(" (").Append(tool.Status);
                    if (tool.ExitCode.HasValue) sb.Append(", exit ").Append(tool.ExitCode.Value);
                    if (!string.IsNullOrWhiteSpace(tool.Status)) sb.Append(')');
                    if (tool.AddedLines > 0 || tool.RemovedLines > 0)
                    {
                        sb.Append($" `+{tool.AddedLines} -{tool.RemovedLines}`");
                    }

                    sb.AppendLine();

                    if (!string.IsNullOrWhiteSpace(tool.Command))
                    {
                        sb.AppendLine();
                        sb.AppendLine(Fence(tool.Command, "bash"));
                    }
                    else if (!string.IsNullOrWhiteSpace(tool.InputSummary))
                    {
                        sb.AppendLine();
                        sb.AppendLine(Fence(tool.InputSummary, "text"));
                    }

                    var outputBody = options.ToolOutputMode switch
                    {
                        SessionExportToolOutputMode.Full => tool.FullOutput ?? tool.OutputSummary,
                        SessionExportToolOutputMode.Summary => tool.OutputSummary,
                        _ => null,
                    };
                    if (!string.IsNullOrWhiteSpace(outputBody))
                    {
                        sb.AppendLine();
                        sb.AppendLine(Fence(outputBody, "text"));
                    }

                    if (options.IncludeDiffs && !string.IsNullOrWhiteSpace(tool.Diff))
                    {
                        sb.AppendLine();
                        sb.AppendLine(Fence(tool.Diff, "diff"));
                    }

                    sb.AppendLine();
                }
            }

            if (!string.IsNullOrWhiteSpace(turn.Error))
            {
                sb.AppendLine("> **Error:** " + turn.Error.Replace("\n", "\n> "));
                sb.AppendLine();
            }
        }

        return sb.ToString();
    }

    private static string ExportHtml(SessionExportDocument doc, SessionExportOptions options)
    {
        var m = doc.Metadata;
        var title = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(m.Title) ? "Session Transcript" : m.Title);
        var sb = new StringBuilder(8192);
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"en\">");
        sb.AppendLine("<head>");
        sb.AppendLine("<meta charset=\"utf-8\">");
        sb.AppendLine("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        sb.Append("<title>").Append(title).AppendLine("</title>");
        sb.AppendLine("<style>");
        sb.AppendLine(HtmlStylesheet);
        sb.AppendLine("</style>");
        sb.AppendLine("</head>");
        sb.AppendLine("<body>");
        sb.AppendLine("<main class=\"container\">");

        sb.AppendLine("<header class=\"meta-header\">");
        sb.Append("<h1>").Append(title).AppendLine("</h1>");
        sb.AppendLine("<dl class=\"meta-grid\">");
        AppendMetaItem(sb, "Project", m.Project);
        AppendMetaItem(sb, "Directory", m.WorkingDirectory, mono: true);
        AppendMetaItem(sb, "Branch", m.GitBranch, mono: true);
        AppendMetaItem(sb, "Agent", !string.IsNullOrWhiteSpace(m.AgentName) ? m.AgentName : m.AgentId);
        AppendMetaItem(sb, "Model", m.Model, mono: true);
        AppendMetaItem(sb, "Session ID", m.SessionId, mono: true);
        if (m.StartedAt.HasValue) AppendMetaItem(sb, "Started", FormatTimestamp(m.StartedAt.Value), mono: true);
        if (m.UpdatedAt.HasValue) AppendMetaItem(sb, "Updated", FormatTimestamp(m.UpdatedAt.Value), mono: true);
        if (m.ExportedAt.HasValue) AppendMetaItem(sb, "Exported", FormatTimestamp(m.ExportedAt.Value), mono: true);
        AppendMetaItem(sb, "Usage / Cost", FormatTokensAndCost(m), mono: true);
        sb.AppendLine("</dl>");
        sb.AppendLine("</header>");

        foreach (var turn in doc.Turns)
        {
            var roleClass = turn.Role switch
            {
                "user" => "turn user",
                "assistant" => "turn assistant",
                "decision" => "turn decision",
                _ => "turn",
            };
            var roleLabel = turn.Role switch
            {
                "user" => "User",
                "assistant" => "Assistant",
                "decision" => "Decision",
                _ => turn.Role,
            };

            sb.Append("<section class=\"").Append(roleClass).AppendLine("\">");
            sb.Append("<div class=\"turn-header\"><span class=\"role-badge\">")
                .Append(WebUtility.HtmlEncode(roleLabel))
                .Append("</span>");
            if (turn.Timestamp.HasValue)
            {
                sb.Append("<time class=\"timestamp\">")
                    .Append(WebUtility.HtmlEncode(FormatTimestamp(turn.Timestamp.Value)))
                    .Append("</time>");
            }

            sb.AppendLine("</div>");

            if (!string.IsNullOrWhiteSpace(turn.Thought))
            {
                sb.AppendLine("<details class=\"thought\"><summary>Reasoning</summary><div class=\"thought-body\">");
                sb.Append(RenderSimpleMarkdownToHtml(turn.Thought));
                sb.AppendLine("</div></details>");
            }

            if (!string.IsNullOrWhiteSpace(turn.Plan))
            {
                sb.AppendLine("<div class=\"plan-block\"><div class=\"sub-title\">Plan</div>");
                sb.Append(RenderSimpleMarkdownToHtml(turn.Plan));
                sb.AppendLine("</div>");
            }

            if (!string.IsNullOrWhiteSpace(turn.Text))
            {
                sb.AppendLine("<div class=\"turn-body\">");
                sb.Append(RenderSimpleMarkdownToHtml(turn.Text));
                sb.AppendLine("</div>");
            }

            if (turn.ToolCalls is { Count: > 0 })
            {
                sb.AppendLine("<div class=\"tool-list\">");
                foreach (var tool in turn.ToolCalls)
                {
                    sb.AppendLine("<details class=\"tool-card\" open>");
                    sb.Append("<summary class=\"tool-summary\">");
                    sb.Append("<span class=\"tool-title\">").Append(WebUtility.HtmlEncode(tool.Title)).Append("</span>");
                    sb.Append("<span class=\"tool-badges\">");
                    if (!string.IsNullOrWhiteSpace(tool.Status))
                    {
                        sb.Append("<span class=\"pill\">").Append(WebUtility.HtmlEncode(tool.Status)).Append("</span>");
                    }

                    if (tool.ExitCode.HasValue)
                    {
                        var exitCls = tool.ExitCode.Value == 0 ? "pill ok" : "pill fail";
                        sb.Append("<span class=\"").Append(exitCls).Append("\">exit ").Append(tool.ExitCode.Value).Append("</span>");
                    }

                    if (tool.AddedLines > 0 || tool.RemovedLines > 0)
                    {
                        sb.Append("<span class=\"pill diff-stat\"><span class=\"add\">+").Append(tool.AddedLines)
                            .Append("</span> <span class=\"del\">-").Append(tool.RemovedLines).Append("</span></span>");
                    }

                    sb.AppendLine("</span></summary>");
                    sb.AppendLine("<div class=\"tool-body\">");

                    if (!string.IsNullOrWhiteSpace(tool.Command))
                    {
                        sb.Append("<pre class=\"code-block\"><code>$ ")
                            .Append(WebUtility.HtmlEncode(tool.Command))
                            .AppendLine("</code></pre>");
                    }
                    else if (!string.IsNullOrWhiteSpace(tool.InputSummary))
                    {
                        sb.Append("<pre class=\"code-block\"><code>")
                            .Append(WebUtility.HtmlEncode(tool.InputSummary))
                            .AppendLine("</code></pre>");
                    }

                    var outputBody = options.ToolOutputMode switch
                    {
                        SessionExportToolOutputMode.Full => tool.FullOutput ?? tool.OutputSummary,
                        SessionExportToolOutputMode.Summary => tool.OutputSummary,
                        _ => null,
                    };
                    if (!string.IsNullOrWhiteSpace(outputBody))
                    {
                        sb.Append("<pre class=\"output-block\"><code>")
                            .Append(WebUtility.HtmlEncode(outputBody))
                            .AppendLine("</code></pre>");
                    }

                    if (options.IncludeDiffs && !string.IsNullOrWhiteSpace(tool.Diff))
                    {
                        sb.AppendLine("<div class=\"diff-block\">");
                        foreach (var line in tool.Diff.Replace("\r\n", "\n").Split('\n'))
                        {
                            var cls = line.StartsWith("+++", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal)
                                ? "diff-line diff-hdr"
                                : line.StartsWith("@@", StringComparison.Ordinal)
                                    ? "diff-line diff-hunk"
                                    : line.StartsWith('+')
                                        ? "diff-line diff-add"
                                        : line.StartsWith('-')
                                            ? "diff-line diff-del"
                                            : "diff-line";
                            sb.Append("<div class=\"").Append(cls).Append("\">")
                                .Append(WebUtility.HtmlEncode(line.Length == 0 ? " " : line))
                                .AppendLine("</div>");
                        }

                        sb.AppendLine("</div>");
                    }

                    sb.AppendLine("</div></details>");
                }

                sb.AppendLine("</div>");
            }

            if (!string.IsNullOrWhiteSpace(turn.Error))
            {
                sb.Append("<div class=\"error-banner\"><strong>Error:</strong> ")
                    .Append(WebUtility.HtmlEncode(turn.Error))
                    .AppendLine("</div>");
            }

            sb.AppendLine("</section>");
        }

        sb.AppendLine("</main>");
        sb.AppendLine("</body>");
        sb.AppendLine("</html>");
        return sb.ToString();
    }

    private static void AppendMetaItem(StringBuilder sb, string label, string? value, bool mono = false)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        sb.Append("<div class=\"meta-item\"><dt>").Append(WebUtility.HtmlEncode(label)).Append("</dt><dd")
            .Append(mono ? " class=\"mono\"" : string.Empty).Append('>')
            .Append(WebUtility.HtmlEncode(value)).AppendLine("</dd></div>");
    }

    private static string? FormatTokensAndCost(SessionExportMetadata m)
    {
        var parts = new List<string>(2);
        if (m.ContextUsedTokens.HasValue || m.ContextSizeTokens.HasValue)
        {
            if (m.ContextUsedTokens.HasValue && m.ContextSizeTokens is > 0)
            {
                parts.Add($"{m.ContextUsedTokens.Value:N0} / {m.ContextSizeTokens.Value:N0} tokens");
            }
            else if (m.ContextUsedTokens.HasValue)
            {
                parts.Add($"{m.ContextUsedTokens.Value:N0} tokens");
            }
            else if (m.ContextSizeTokens.HasValue)
            {
                parts.Add($"{m.ContextSizeTokens.Value:N0} context");
            }
        }

        if (m.CostAmount.HasValue)
        {
            var cur = string.IsNullOrWhiteSpace(m.CostCurrency) ? "USD" : m.CostCurrency;
            parts.Add($"{m.CostAmount.Value:0.####} {cur}");
        }

        return parts.Count > 0 ? string.Join(" · ", parts) : null;
    }

    private static string TruncateSummary(string text, int maxChars)
    {
        if (text.Length <= maxChars) return text;
        var cut = maxChars;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;
        return string.Concat(text.AsSpan(0, cut), "\n… (truncated)");
    }

    private static string InferToolKind(string toolName)
    {
        var lower = toolName.ToLowerInvariant();
        if (lower.Contains("bash", StringComparison.Ordinal)
            || lower.Contains("shell", StringComparison.Ordinal)
            || lower.Contains("exec", StringComparison.Ordinal)
            || lower.Contains("command", StringComparison.Ordinal))
        {
            return "execute";
        }

        if (lower.Contains("edit", StringComparison.Ordinal)
            || lower.Contains("write", StringComparison.Ordinal)
            || lower.Contains("patch", StringComparison.Ordinal))
        {
            return "edit";
        }

        if (lower.Contains("read", StringComparison.Ordinal) || lower.Contains("view", StringComparison.Ordinal))
        {
            return "read";
        }

        if (lower.Contains("search", StringComparison.Ordinal)
            || lower.Contains("grep", StringComparison.Ordinal)
            || lower.Contains("glob", StringComparison.Ordinal)
            || lower.Contains("find", StringComparison.Ordinal))
        {
            return "search";
        }

        return "other";
    }

    private static string FormatTimestamp(DateTimeOffset value) =>
        value.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);

    private static string EscapeMdCell(string value) =>
        value.Replace("|", "\\|", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal);

    private static string Fence(string body, string language)
    {
        var longest = 0;
        var run = 0;
        foreach (var c in body)
        {
            run = c == '`' ? run + 1 : 0;
            if (run > longest) longest = run;
        }

        var fence = new string('`', Math.Max(3, longest + 1));
        return $"{fence}{language}\n{body.TrimEnd()}\n{fence}";
    }

    private static string MaskHomePath(string text, string? home)
    {
        if (string.IsNullOrWhiteSpace(home)) return text;
        var trimmed = home.TrimEnd('/', '\\');
        if (trimmed.Length <= 1) return text;

        var candidates = new List<string>(2) { trimmed };
        var alt = trimmed.Replace('\\', '/');
        if (!string.Equals(alt, trimmed, StringComparison.Ordinal))
        {
            candidates.Add(alt);
        }

        var result = text;
        foreach (var candidate in candidates)
        {
            var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            var idx = 0;
            while (idx < result.Length)
            {
                var found = result.IndexOf(candidate, idx, comparison);
                if (found < 0) break;
                var after = found + candidate.Length;
                var validEnd = after == result.Length
                    || result[after] is '/' or '\\'
                    || char.IsWhiteSpace(result[after])
                    || result[after] is '"' or '\'' or ')' or ']' or '>' or ',' or ';' or ':';
                var validStart = found == 0
                    || char.IsWhiteSpace(result[found - 1])
                    || result[found - 1] is '"' or '\'' or '(' or '[' or '<' or '=' or ':' or '`';
                if (validStart && validEnd)
                {
                    result = string.Concat(result.AsSpan(0, found), "~", result.AsSpan(after));
                    idx = found + 1;
                }
                else
                {
                    idx = after;
                }
            }
        }

        return result;
    }

    internal static string RenderSimpleMarkdownToHtml(string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var sb = new StringBuilder(markdown.Length + 256);
        var inCode = false;
        string? codeFence = null;
        var inList = false;

        void CloseList()
        {
            if (inList)
            {
                sb.AppendLine("</ul>");
                inList = false;
            }
        }

        foreach (var line in lines)
        {
            var trimmed = line.TrimStart();
            if (!inCode && trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                CloseList();
                var tickCount = 0;
                while (tickCount < trimmed.Length && trimmed[tickCount] == '`') tickCount++;
                codeFence = new string('`', tickCount);
                var lang = trimmed[tickCount..].Trim();
                sb.Append("<pre class=\"code-block\"><code");
                if (!string.IsNullOrWhiteSpace(lang))
                {
                    sb.Append(" data-lang=\"").Append(WebUtility.HtmlEncode(lang)).Append('"');
                }

                sb.Append('>');
                inCode = true;
                continue;
            }

            if (inCode)
            {
                if (codeFence is not null && trimmed == codeFence)
                {
                    sb.AppendLine("</code></pre>");
                    inCode = false;
                    codeFence = null;
                }
                else
                {
                    sb.Append(WebUtility.HtmlEncode(line)).Append('\n');
                }

                continue;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                CloseList();
                continue;
            }

            if (trimmed.StartsWith("### ", StringComparison.Ordinal))
            {
                CloseList();
                sb.Append("<h4>").Append(RenderInlineMarkdown(trimmed[4..])).AppendLine("</h4>");
            }
            else if (trimmed.StartsWith("## ", StringComparison.Ordinal))
            {
                CloseList();
                sb.Append("<h3>").Append(RenderInlineMarkdown(trimmed[3..])).AppendLine("</h3>");
            }
            else if (trimmed.StartsWith("# ", StringComparison.Ordinal))
            {
                CloseList();
                sb.Append("<h2>").Append(RenderInlineMarkdown(trimmed[2..])).AppendLine("</h2>");
            }
            else if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                if (!inList)
                {
                    sb.AppendLine("<ul>");
                    inList = true;
                }

                sb.Append("<li>").Append(RenderInlineMarkdown(trimmed[2..])).AppendLine("</li>");
            }
            else if (trimmed.StartsWith("> ", StringComparison.Ordinal))
            {
                CloseList();
                sb.Append("<blockquote>").Append(RenderInlineMarkdown(trimmed[2..])).AppendLine("</blockquote>");
            }
            else
            {
                CloseList();
                sb.Append("<p>").Append(RenderInlineMarkdown(line)).AppendLine("</p>");
            }
        }

        if (inCode) sb.AppendLine("</code></pre>");
        CloseList();
        return sb.ToString();
    }

    private static string RenderInlineMarkdown(string text)
    {
        var encoded = WebUtility.HtmlEncode(text);
        encoded = InlineCodeRegex().Replace(encoded, "<code>$1</code>");
        encoded = BoldRegex().Replace(encoded, "<strong>$1</strong>");
        encoded = MarkdownLinkRegex().Replace(encoded, m =>
        {
            var label = m.Groups[1].Value;
            var rawUrl = WebUtility.HtmlDecode(m.Groups[2].Value).Trim();
            if (rawUrl.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
            {
                return label;
            }

            return $"<a href=\"{WebUtility.HtmlEncode(rawUrl)}\">{label}</a>";
        });
        return encoded;
    }

    [GeneratedRegex(@"sk-(?:proj-|ant-|or-)?[A-Za-z0-9_-]{12,}")]
    private static partial Regex OpenAiSkRegex();

    [GeneratedRegex(@"(?:(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{16,}|github_pat_[A-Za-z0-9_]{20,})")]
    private static partial Regex GitHubTokenRegex();

    [GeneratedRegex(@"AKIA[0-9A-Z]{16}")]
    private static partial Regex AwsAccessKeyRegex();

    [GeneratedRegex(@"\bBearer\s+[A-Za-z0-9\-._~+/]{8,}=*", RegexOptions.IgnoreCase)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"xox[baprs]-[A-Za-z0-9-]{10,}")]
    private static partial Regex SlackTokenRegex();

    [GeneratedRegex(@"AIza[0-9A-Za-z\-_]{30,}")]
    private static partial Regex GoogleApiKeyRegex();

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z ]*PRIVATE KEY-----")]
    private static partial Regex PemPrivateKeyRegex();

    [GeneratedRegex(@"`([^`\n]+)`")]
    private static partial Regex InlineCodeRegex();

    [GeneratedRegex(@"\*\*([^\*\n]+)\*\*")]
    private static partial Regex BoldRegex();

    [GeneratedRegex(@"\[([^\]]+)\]\(([^)\s]+)\)")]
    private static partial Regex MarkdownLinkRegex();

    private const string HtmlStylesheet = """
        :root {
            color-scheme: light dark;
            --bg: #f8fafc;
            --surface: #ffffff;
            --surface-muted: #f1f5f9;
            --border: #e2e8f0;
            --fg: #0f172a;
            --muted: #64748b;
            --accent: #2563eb;
            --user-bg: #eff6ff;
            --user-border: #bfdbfe;
            --code-bg: #0f172a;
            --code-fg: #e2e8f0;
            --add-bg: rgba(34, 197, 94, 0.14);
            --add-fg: #15803d;
            --del-bg: rgba(239, 68, 68, 0.14);
            --del-fg: #b91c1c;
            --err-bg: rgba(239, 68, 68, 0.12);
            --err-fg: #b91c1c;
        }
        @media (prefers-color-scheme: dark) {
            :root {
                --bg: #0b1120;
                --surface: #111827;
                --surface-muted: #1e293b;
                --border: #334155;
                --fg: #f1f5f9;
                --muted: #94a3b8;
                --accent: #60a5fa;
                --user-bg: #172554;
                --user-border: #1d4ed8;
                --code-bg: #020617;
                --code-fg: #e2e8f0;
                --add-bg: rgba(34, 197, 94, 0.16);
                --add-fg: #4ade80;
                --del-bg: rgba(239, 68, 68, 0.16);
                --del-fg: #f87171;
                --err-bg: rgba(239, 68, 68, 0.16);
                --err-fg: #fca5a5;
            }
        }
        * { box-sizing: border-box; }
        body { margin: 0; background: var(--bg); color: var(--fg); font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, Helvetica, Arial, sans-serif; font-size: 14px; line-height: 1.6; }
        .container { max-width: 960px; margin: 0 auto; padding: 28px 20px 64px; }
        .meta-header { background: var(--surface); border: 1px solid var(--border); border-radius: 12px; padding: 20px 22px; margin-bottom: 20px; }
        .meta-header h1 { margin: 0 0 14px; font-size: 20px; line-height: 1.3; }
        .meta-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(220px, 1fr)); gap: 10px 18px; margin: 0; }
        .meta-item dt { font-size: 11px; text-transform: uppercase; letter-spacing: 0.04em; color: var(--muted); }
        .meta-item dd { margin: 2px 0 0; font-size: 13px; word-break: break-word; }
        .mono, code, pre { font-family: ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, monospace; }
        .turn { background: var(--surface); border: 1px solid var(--border); border-radius: 12px; padding: 16px 18px; margin-bottom: 14px; }
        .turn.user { background: var(--user-bg); border-color: var(--user-border); }
        .turn-header { display: flex; align-items: center; justify-content: space-between; margin-bottom: 10px; }
        .role-badge { font-size: 11px; font-weight: 700; text-transform: uppercase; letter-spacing: 0.05em; color: var(--accent); }
        .timestamp { font-size: 11.5px; color: var(--muted); }
        .turn-body p { margin: 0 0 10px; }
        .turn-body p:last-child { margin-bottom: 0; }
        .turn-body h2, .turn-body h3, .turn-body h4 { margin: 14px 0 8px; }
        .turn-body ul { margin: 6px 0 10px; padding-left: 20px; }
        .turn-body blockquote { margin: 8px 0; padding: 4px 12px; border-left: 3px solid var(--border); color: var(--muted); }
        .turn-body code { background: var(--surface-muted); padding: 1px 5px; border-radius: 4px; font-size: 12.5px; }
        pre.code-block, pre.output-block { background: var(--code-bg); color: var(--code-fg); border-radius: 8px; padding: 12px 14px; overflow-x: auto; font-size: 12px; line-height: 1.5; margin: 8px 0; }
        pre.code-block code, pre.output-block code { background: transparent; padding: 0; color: inherit; }
        .tool-list { margin-top: 12px; display: flex; flex-direction: column; gap: 8px; }
        .tool-card { border: 1px solid var(--border); border-radius: 8px; background: var(--surface-muted); overflow: hidden; }
        .tool-summary { cursor: pointer; padding: 8px 12px; display: flex; align-items: center; justify-content: space-between; gap: 8px; font-weight: 600; font-size: 12.5px; }
        .tool-badges { display: inline-flex; gap: 6px; align-items: center; }
        .pill { font-size: 11px; font-weight: 500; padding: 1px 7px; border-radius: 999px; background: var(--surface); border: 1px solid var(--border); color: var(--muted); }
        .pill.ok { color: var(--add-fg); }
        .pill.fail { color: var(--del-fg); }
        .pill .add { color: var(--add-fg); }
        .pill .del { color: var(--del-fg); }
        .tool-body { padding: 0 12px 10px; }
        .diff-block { border: 1px solid var(--border); border-radius: 8px; overflow-x: auto; background: var(--surface); font-family: ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, monospace; font-size: 12px; line-height: 1.45; margin-top: 8px; }
        .diff-line { padding: 1px 10px; white-space: pre; }
        .diff-hdr { color: var(--muted); font-weight: 600; }
        .diff-hunk { color: var(--accent); background: var(--surface-muted); }
        .diff-add { background: var(--add-bg); color: var(--add-fg); }
        .diff-del { background: var(--del-bg); color: var(--del-fg); }
        .thought { margin-bottom: 10px; border-left: 2px solid var(--border); padding-left: 10px; color: var(--muted); }
        .thought summary { cursor: pointer; font-size: 12px; font-weight: 600; }
        .plan-block { background: var(--surface-muted); border: 1px solid var(--border); border-radius: 8px; padding: 10px 12px; margin-bottom: 10px; }
        .sub-title { font-size: 11.5px; font-weight: 700; text-transform: uppercase; color: var(--muted); margin-bottom: 6px; }
        .error-banner { margin-top: 10px; padding: 8px 12px; border-radius: 8px; background: var(--err-bg); color: var(--err-fg); font-size: 12.5px; }
        """;
}
