using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Octopus.Agents.Sessions;

/// <summary>
/// Reads Pi / Oh My Pi (<c>omp</c>, <c>pi</c>) saved conversations stored as JSONL trees under
/// <c>&lt;agentDir&gt;/sessions/&lt;encoded-cwd&gt;/&lt;timestamp&gt;_&lt;uuid&gt;.jsonl</c> (or directly under
/// <c>PI_CODING_AGENT_SESSION_DIR</c>). Extracts human-readable titles, last assistant reply previews,
/// message counts, and <c>provider/model</c> identifiers with <c>(Length, LastWriteTimeUtc)</c> caching.
/// </summary>
public sealed class PiSessionSource : ISessionSource
{
    public const string OmpId = "omp";
    public const string PiId = "pi";

    public const int MaxTitleLength = 100;
    public const int MaxSummaryLength = 180;
    private const int MaxToolInputLength = 200;
    private const int MaxToolOutputLength = 4 * 1024;
    private const int FastProbeLength = 320;

    private static readonly EnumerationOptions SessionFileEnumerationOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        MaxRecursionDepth = 3,
    };

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsMacOS() || OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly string[] WrapperPrefixes =
    [
        "<system-reminder>", "<environment_context>", "<user_instructions>",
        "<local-command-caveat>", "<command-name>",
    ];

    private sealed record CachedScan(
        long Length,
        long WriteTicks,
        string SessionId,
        string? Cwd,
        string? Title,
        string? Summary,
        string? SummaryRole,
        DateTimeOffset? StartedAt,
        DateTimeOffset? UpdatedAt,
        int MessageCount,
        string? Model,
        string? GitBranch);

    private readonly ConcurrentDictionary<string, CachedScan> _cache = new(StringComparer.Ordinal);
    private int _fullScans;

    public PiSessionSource(string agentId = OmpId)
    {
        AgentId = string.IsNullOrWhiteSpace(agentId) ? OmpId : agentId;
    }

    public string AgentId { get; }

    /// <summary>How many session files were parsed from disk (for cache hit tests).</summary>
    internal int FullScans => Volatile.Read(ref _fullScans);

    public string? DefaultDirectory(string home)
    {
        var envDir = Environment.GetEnvironmentVariable("PI_CODING_AGENT_DIR");
        if (!string.IsNullOrWhiteSpace(envDir) && Directory.Exists(envDir))
        {
            return envDir;
        }
        return AgentId == OmpId
            ? Path.Combine(home, ".omp", "agent")
            : Path.Combine(home, ".pi", "agent");
    }

    public Task<IReadOnlyList<AgentSessionInfo>> ListAsync(string accountDirectory, string projectPath, CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<AgentSessionInfo>>(() => ListInternal(accountDirectory, projectPath, cancellationToken), cancellationToken);

    public Task<IReadOnlyList<AgentSessionInfo>> ListAllAsync(string accountDirectory, CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<AgentSessionInfo>>(() => ListInternal(accountDirectory, projectPath: null, cancellationToken), cancellationToken);

    public Task<SessionTranscript> ReadAsync(AgentSessionInfo session, CancellationToken cancellationToken = default) =>
        Task.Run(() => new SessionTranscript(session, ReadTurnsFromFile(session.FilePath, cancellationToken)), cancellationToken);

    /// <summary>Reads conversation turns directly from a Pi / OMP session <c>.jsonl</c> file.</summary>
    public static IReadOnlyList<SessionTurn> ReadTurnsFromFile(string filePath, CancellationToken cancellationToken = default)
    {
        var turns = new List<TurnBuilder>();
        var toolsById = new Dictionary<string, TurnBuilder>(StringComparer.Ordinal);
        ReadJsonlLines(filePath, cancellationToken, root =>
        {
            var type = Str(root, "type");
            if (type != "message") return;
            if (!root.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object) return;
            var role = Str(msg, "role");
            var at = ParseTime(Str(root, "timestamp")) ?? ParseTime(Str(msg, "timestamp"));

            if (role == "user")
            {
                var text = ExtractMessageText(msg, includeThinking: false);
                text = CleanUserText(text);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    turns.Add(new TurnBuilder(SessionTurnRole.User, at) { Text = text });
                }
                return;
            }

            if (role == "assistant")
            {
                var text = ExtractMessageText(msg, includeThinking: false);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    turns.Add(new TurnBuilder(SessionTurnRole.Assistant, at) { Text = text.Trim() });
                }
                if (msg.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                {
                    foreach (var block in content.EnumerateArray())
                    {
                        if (block.ValueKind != JsonValueKind.Object) continue;
                        var blockType = Str(block, "type");
                        if (blockType is not ("toolCall" or "tool_use" or "tool-call")) continue;
                        var name = Str(block, "name") ?? "tool";
                        var args = block.TryGetProperty("arguments", out var a) ? a
                            : block.TryGetProperty("input", out var i) ? i : default;
                        var tool = new TurnBuilder(SessionTurnRole.Tool, at)
                        {
                            ToolName = name,
                            Text = args.ValueKind == JsonValueKind.Object ? SummarizeArgs(args) : "",
                            Files = args.ValueKind == JsonValueKind.Object ? FilesOf(name, args) : null,
                        };
                        turns.Add(tool);
                        var callId = Str(block, "id") ?? Str(block, "toolCallId");
                        if (!string.IsNullOrEmpty(callId)) toolsById[callId] = tool;
                    }
                }
                return;
            }

            if (role is "toolResult" or "tool")
            {
                var callId = Str(msg, "toolCallId") ?? Str(msg, "tool_call_id");
                var output = ExtractMessageText(msg, includeThinking: false);
                if (!string.IsNullOrEmpty(callId) && !string.IsNullOrWhiteSpace(output) && toolsById.TryGetValue(callId, out var tool))
                {
                    tool.Output = Cut(output.Trim(), MaxToolOutputLength);
                }
            }
        });
        return turns.ConvertAll(static t => t.Build());
    }

    private List<AgentSessionInfo> ListInternal(string accountDirectory, string? projectPath, CancellationToken ct)
    {
        var sessionRoots = ResolveSessionRoots(accountDirectory);
        if (sessionRoots.Count == 0) return [];

        var targetProject = string.IsNullOrWhiteSpace(projectPath) ? null : NormalizePath(projectPath);
        Dictionary<string, AgentSessionInfo> bySessionId = [with(StringComparer.Ordinal)];

        foreach (var root in sessionRoots)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(root, "*.jsonl", SessionFileEnumerationOptions))
                {
                    ct.ThrowIfCancellationRequested();
                    var scan = ScanCached(file, ct);
                    if (scan is null) continue;
                    if (targetProject is not null && !SamePath(scan.Cwd, targetProject)) continue;

                    var fallbackTime = new DateTimeOffset(scan.WriteTicks, TimeSpan.Zero);
                    var info = new AgentSessionInfo(
                        AgentId,
                        accountDirectory,
                        scan.SessionId,
                        scan.Title ?? scan.SessionId,
                        scan.StartedAt ?? scan.UpdatedAt ?? fallbackTime,
                        scan.UpdatedAt ?? fallbackTime,
                        scan.MessageCount,
                        scan.Model,
                        scan.GitBranch,
                        file,
                        WorkingDirectory: scan.Cwd,
                        Summary: scan.Summary,
                        SummaryRole: scan.SummaryRole);

                    if (!bySessionId.TryGetValue(info.SessionId, out var existing) || info.UpdatedAt > existing.UpdatedAt)
                    {
                        bySessionId[info.SessionId] = info;
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }

        var list = bySessionId.Values.ToList();
        list.Sort(static (a, b) => b.UpdatedAt.CompareTo(a.UpdatedAt));
        return list;
    }

    private static List<string> ResolveSessionRoots(string accountDirectory)
    {
        List<string> roots = [with(capacity: 2)];
        var seen = new HashSet<string>(PathKey.Comparer);

        void TryAdd(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            var normalized = NormalizePath(dir);
            if (Directory.Exists(normalized) && seen.Add(normalized))
            {
                roots.Add(normalized);
            }
        }

        if (!string.IsNullOrWhiteSpace(accountDirectory))
        {
            var nested = Path.Combine(accountDirectory, "sessions");
            if (Directory.Exists(nested))
            {
                TryAdd(nested);
            }
            else if (Directory.Exists(accountDirectory) && LooksLikeDirectSessionsDirectory(accountDirectory))
            {
                // Only scan accountDirectory directly when it is an explicit sessions directory
                // (e.g. PI_CODING_AGENT_SESSION_DIR or a folder named "sessions"), avoiding full walks of ~/.pi/agent/node_modules.
                TryAdd(accountDirectory);
            }
        }

        return roots;
    }

    private static bool LooksLikeDirectSessionsDirectory(string directory)
    {
        var trimmed = NormalizePath(directory);
        var leaf = Path.GetFileName(trimmed.TrimEnd('/', '\\'));
        if (string.Equals(leaf, "sessions", StringComparison.OrdinalIgnoreCase)) return true;

        var envSessions = Environment.GetEnvironmentVariable("PI_CODING_AGENT_SESSION_DIR");
        if (!string.IsNullOrWhiteSpace(envSessions) && SamePath(trimmed, envSessions)) return true;

        try
        {
            if (Directory.EnumerateFiles(trimmed, "*.jsonl", SearchOption.TopDirectoryOnly).Any()) return true;
            foreach (var sub in Directory.EnumerateDirectories(trimmed, "--*--", SearchOption.TopDirectoryOnly))
            {
                if (Directory.EnumerateFiles(sub, "*.jsonl", SearchOption.TopDirectoryOnly).Any()) return true;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        return false;
    }

    private CachedScan? ScanCached(string path, CancellationToken ct)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0) return null;
            var length = info.Length;
            var ticks = info.LastWriteTimeUtc.Ticks;
            if (_cache.TryGetValue(path, out var cached) && cached.Length == length && cached.WriteTicks == ticks)
            {
                return cached.MessageCount > 0 || !string.IsNullOrWhiteSpace(cached.Title) ? cached : null;
            }
            Interlocked.Increment(ref _fullScans);
            var scan = ScanFile(path, length, ticks, ct);
            _cache[path] = scan;
            return scan.MessageCount > 0 || !string.IsNullOrWhiteSpace(scan.Title) ? scan : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static CachedScan ScanFile(string path, long length, long ticks, CancellationToken ct)
    {
        string? sessionId = null;
        string? cwd = null;
        string? headerTitle = null;
        string? infoTitle = null;
        string? firstPrompt = null;
        string? firstAssistant = null;
        string? lastUser = null;
        string? lastAssistant = null;
        string? model = null;
        string? gitBranch = null;
        DateTimeOffset? started = null;
        DateTimeOffset? updated = null;
        var messageCount = 0;

        ReadJsonlLines(path, ct, skipToolResults: true, root =>
        {
            var type = Str(root, "type");
            if (ParseTime(Str(root, "timestamp")) is { } ts)
            {
                started ??= ts;
                if (updated is null || ts > updated) updated = ts;
            }

            switch (type)
            {
                case "session":
                    sessionId ??= Str(root, "id") ?? Str(root, "sessionId");
                    cwd ??= Str(root, "cwd") ?? Str(root, "workingDirectory");
                    headerTitle ??= NonEmpty(Str(root, "title")) ?? NonEmpty(Str(root, "name"));
                    gitBranch ??= NonEmpty(Str(root, "gitBranch")) ?? NonEmpty(Str(root, "branch"));
                    break;

                case "session_info":
                    var named = NonEmpty(Str(root, "name")) ?? NonEmpty(Str(root, "title"));
                    if (named is not null) infoTitle = named;
                    break;

                case "model_change":
                    var changedModel = FormatProviderModel(
                        Str(root, "provider") ?? Str(root, "providerId"),
                        Str(root, "modelId") ?? Str(root, "model"));
                    if (changedModel is not null) model = changedModel;
                    break;

                case "message":
                    if (!root.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object) return;
                    if (ParseTime(Str(msg, "timestamp")) is { } msgTs)
                    {
                        started ??= msgTs;
                        if (updated is null || msgTs > updated) updated = msgTs;
                    }
                    var role = Str(msg, "role");
                    if (role == "user")
                    {
                        var text = CleanUserText(ExtractMessageText(msg, includeThinking: false));
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            messageCount++;
                            firstPrompt ??= Shorten(text, MaxTitleLength);
                            lastUser = Shorten(text, MaxSummaryLength);
                        }
                    }
                    else if (role == "assistant")
                    {
                        var msgModel = FormatProviderModel(
                            Str(msg, "provider") ?? Str(msg, "providerId"),
                            Str(msg, "model") ?? Str(msg, "modelId"));
                        if (msgModel is not null) model = msgModel;

                        var text = ExtractMessageText(msg, includeThinking: false);
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            messageCount++;
                            firstAssistant ??= Shorten(text, MaxTitleLength);
                            lastAssistant = Shorten(text, MaxSummaryLength);
                        }
                        else if (HasToolCall(msg))
                        {
                            messageCount++;
                        }
                    }
                    break;
            }
        });

        var resolvedId = !string.IsNullOrWhiteSpace(sessionId) ? sessionId! : ExtractSessionIdFromFileName(path);
        var title = infoTitle ?? headerTitle ?? firstPrompt ?? firstAssistant;
        string? summary = null;
        string? summaryRole = null;
        if (!string.IsNullOrWhiteSpace(lastAssistant))
        {
            summary = lastAssistant;
            summaryRole = "assistant";
        }
        else if (!string.IsNullOrWhiteSpace(lastUser) && !string.Equals(lastUser, title, StringComparison.Ordinal))
        {
            summary = lastUser;
            summaryRole = "user";
        }

        return new CachedScan(
            length,
            ticks,
            resolvedId,
            cwd,
            title,
            summary,
            summaryRole,
            started,
            updated,
            messageCount,
            model,
            gitBranch);
    }

    internal static string ExtractSessionIdFromFileName(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrWhiteSpace(stem)) return "";
        // Common Pi / OMP format: 2026-06-06T12-00-00-000Z_<uuid>
        var underscore = stem.LastIndexOf('_');
        if (underscore >= 0 && underscore < stem.Length - 1)
        {
            var suffix = stem[(underscore + 1)..];
            if (suffix.Length >= 8) return suffix;
        }
        return stem;
    }

    private static void ReadJsonlLines(string path, CancellationToken ct, Action<JsonElement> handle) =>
        ReadJsonlLines(path, ct, skipToolResults: false, handle);

    private static void ReadJsonlLines(string path, CancellationToken ct, bool skipToolResults, Action<JsonElement> handle)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 64 * 1024);
        var lines = 0;
        while (reader.ReadLine() is { } line)
        {
            if ((++lines & 63) == 0) ct.ThrowIfCancellationRequested();
            if (line.Length == 0 || line[0] != '{') continue;
            if (skipToolResults && IsSkippableScanLine(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    handle(doc.RootElement);
                }
            }
            catch (JsonException)
            {
            }
        }
    }

    internal static bool IsSkippableScanLine(string line)
    {
        var probe = line.Length <= FastProbeLength ? line : line[..FastProbeLength];
        if (probe.Contains("\"role\":\"toolResult\"", StringComparison.Ordinal)
            || probe.Contains("\"role\": \"toolResult\"", StringComparison.Ordinal)
            || probe.Contains("\"role\":\"tool\"", StringComparison.Ordinal)
            || probe.Contains("\"role\": \"tool\"", StringComparison.Ordinal))
        {
            return true;
        }
        // Skip compaction / custom / branch bookkeeping records that cannot carry title, model, or user/assistant messages.
        if (probe.Contains("\"type\":\"compaction\"", StringComparison.Ordinal)
            || probe.Contains("\"type\": \"compaction\"", StringComparison.Ordinal))
        {
            return true;
        }
        return false;
    }

    private static string? ExtractMessageText(JsonElement message, bool includeThinking)
    {
        if (!message.TryGetProperty("content", out var content)) return null;
        if (content.ValueKind == JsonValueKind.String)
        {
            return content.GetString();
        }
        if (content.ValueKind != JsonValueKind.Array) return null;

        StringBuilder? sb = null;
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind == JsonValueKind.String)
            {
                AppendText(ref sb, block.GetString());
                continue;
            }
            if (block.ValueKind != JsonValueKind.Object) continue;
            var blockType = Str(block, "type");
            if (blockType is "text" or "output_text" or "input_text" or null)
            {
                AppendText(ref sb, Str(block, "text"));
            }
            else if (includeThinking && blockType == "thinking")
            {
                AppendText(ref sb, Str(block, "thinking") ?? Str(block, "text"));
            }
        }
        return sb?.ToString();
    }

    private static bool HasToolCall(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) return false;
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind == JsonValueKind.Object
                && Str(block, "type") is "toolCall" or "tool_use" or "tool-call")
            {
                return true;
            }
        }
        return false;
    }

    private static void AppendText(ref StringBuilder? sb, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        sb ??= new StringBuilder();
        if (sb.Length > 0) sb.Append('\n');
        sb.Append(text.Trim());
    }

    private static string? CleanUserText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = StripBlock(raw, "<system-reminder>", "</system-reminder>").Trim();
        if (text.Length == 0) return null;
        foreach (var prefix in WrapperPrefixes)
        {
            if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        }
        return text;
    }

    private static string StripBlock(string text, string open, string close)
    {
        var idx = text.IndexOf(open, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return text;
        var sb = new StringBuilder(text.Length);
        var pos = 0;
        while (idx >= 0)
        {
            sb.Append(text, pos, idx - pos);
            var end = text.IndexOf(close, idx + open.Length, StringComparison.OrdinalIgnoreCase);
            if (end < 0)
            {
                pos = text.Length;
                break;
            }
            pos = end + close.Length;
            idx = text.IndexOf(open, pos, StringComparison.OrdinalIgnoreCase);
        }
        if (pos < text.Length) sb.Append(text, pos, text.Length - pos);
        return sb.ToString();
    }

    private static string? FormatProviderModel(string? provider, string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return null;
        var m = model.Trim();
        if (string.IsNullOrWhiteSpace(provider) || m.Contains('/')) return m;
        return $"{provider.Trim()}/{m}";
    }

    private static string? NonEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var v)
        && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static DateTimeOffset? ParseTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
        {
            return dto;
        }
        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var num) && num > 0)
        {
            try
            {
                return num >= 100_000_000_000L
                    ? DateTimeOffset.FromUnixTimeMilliseconds(num)
                    : DateTimeOffset.FromUnixTimeSeconds(num);
            }
            catch (ArgumentOutOfRangeException)
            {
            }
        }
        return null;
    }

    internal static string NormalizePath(string path, bool? isWindowsOverride = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var trimmed = path.Trim();
        var isWindows = isWindowsOverride ?? (OperatingSystem.IsWindows() || LooksLikeWindowsDrivePath(trimmed));
        if (isWindows)
        {
            trimmed = trimmed.Replace('/', '\\');
        }
        if (trimmed.Length <= 1) return trimmed;
        var withoutTrailing = trimmed.TrimEnd('/', '\\');
        if (withoutTrailing.Length == 0) return trimmed[..1];
        if (isWindows && withoutTrailing.Length == 2 && withoutTrailing[1] == ':')
        {
            return withoutTrailing + "\\";
        }
        return withoutTrailing;
    }

    private static bool LooksLikeWindowsDrivePath(string path) =>
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && (path[2] == '\\' || path[2] == '/');

    internal static bool SamePath(string? a, string b, bool? isWindowsOverride = null)
    {
        if (string.IsNullOrWhiteSpace(a)) return false;
        var na = NormalizePath(a, isWindowsOverride);
        var nb = NormalizePath(b, isWindowsOverride);
        var cmp = isWindowsOverride == true || LooksLikeWindowsDrivePath(na) || LooksLikeWindowsDrivePath(nb)
            ? StringComparison.OrdinalIgnoreCase
            : PathComparison;
        return string.Equals(na, nb, cmp);
    }

    private static string Shorten(string text, int max)
    {
        foreach (var line in text.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var sb = new StringBuilder(Math.Min(line.Length, max + 2));
            var space = false;
            foreach (var ch in line)
            {
                if (char.IsWhiteSpace(ch))
                {
                    space = sb.Length > 0;
                    continue;
                }
                if (space) sb.Append(' ');
                space = false;
                sb.Append(ch);
                if (sb.Length > max) break;
            }
            return Cut(sb.ToString(), max);
        }
        return "";
    }

    private static string Cut(string text, int max)
    {
        if (text.Length <= max) return text;
        var cut = max;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut].TrimEnd() + "…";
    }

    private static string SummarizeArgs(JsonElement args)
    {
        foreach (var key in (string[])["command", "path", "file_path", "pattern", "query", "url"])
        {
            if (Str(args, key) is { Length: > 0 } val) return Shorten(val, MaxToolInputLength);
        }
        return Shorten(args.GetRawText(), MaxToolInputLength);
    }

    private static IReadOnlyList<string>? FilesOf(string toolName, JsonElement args)
    {
        if (!toolName.Contains("edit", StringComparison.OrdinalIgnoreCase)
            && !toolName.Contains("write", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var path = Str(args, "path") ?? Str(args, "file_path");
        return string.IsNullOrWhiteSpace(path) ? null : [path];
    }

    private sealed class TurnBuilder(SessionTurnRole role, DateTimeOffset? time)
    {
        public string Text { get; set; } = "";
        public string? ToolName { get; set; }
        public string? Output { get; set; }
        public IReadOnlyList<string>? Files { get; set; }

        public SessionTurn Build() => new(role, Text, time, ToolName, Output, Files);
    }
}
