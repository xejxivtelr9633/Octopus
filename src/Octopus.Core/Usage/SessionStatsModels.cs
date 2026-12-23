using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Octopus.Core.Usage;

/// <summary>Terminal or active exit state of a tracked agent session.</summary>
public static class SessionExitReasons
{
    public const string Active = "active";
    public const string Completed = "completed";
    public const string Cancelled = "cancelled";
    public const string Error = "error";

    public static bool IsValid(string? value) =>
        value is Active or Completed or Cancelled or Error;

    public static string Normalize(string? value) =>
        IsValid(value) ? value! : Active;
}

/// <summary>Persisted cumulative statistics for a single agent session.</summary>
public sealed record SessionStatsRecord
{
    public required string SessionId { get; init; }
    public string? ProjectId { get; init; }
    public required string AgentId { get; init; }
    public string? AccountId { get; init; }
    public string? Model { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? EndedAt { get; init; }
    public long DurationMs { get; init; }
    public long InputTokens { get; init; }
    public long OutputTokens { get; init; }
    public long CachedTokens { get; init; }
    public long ThoughtTokens { get; init; }
    public long TotalTokens { get; init; }
    public double? EstimatedCostUsd { get; init; }
    public int TotalToolCalls { get; init; }
    public string ToolCountsByCategoryJson { get; init; } = "{}";
    public int FailedToolCalls { get; init; }
    public int TurnCount { get; init; }
    public int RetryCount { get; init; }
    public string ExitReason { get; init; } = SessionExitReasons.Active;
    public DateTimeOffset? UpdatedAt { get; init; }

    /// <summary>
    /// Total tokens across the session. Uses <see cref="TotalTokens"/> when explicitly recorded
    /// (to avoid double-counting providers where cached tokens are a subset of input tokens),
    /// otherwise sums the token breakdown fields.
    /// </summary>
    public long EffectiveTotalTokens => TotalTokens > 0
        ? TotalTokens
        : Math.Max(0, InputTokens) + Math.Max(0, OutputTokens) + Math.Max(0, CachedTokens) + Math.Max(0, ThoughtTokens);

    /// <summary>Parses <see cref="ToolCountsByCategoryJson"/> into a category-to-count dictionary without reflection.</summary>
    public IReadOnlyDictionary<string, int> GetToolCountsByCategory() =>
        ParseToolCounts(ToolCountsByCategoryJson);

    public static IReadOnlyDictionary<string, int> ParseToolCounts(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            }
            Dictionary<string, int> result = [with(StringComparer.OrdinalIgnoreCase)];
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out var count) && count > 0)
                {
                    result[prop.Name] = count;
                }
            }
            return result;
        }
        catch (JsonException)
        {
            return new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public static string SerializeToolCounts(IReadOnlyDictionary<string, int>? counts)
    {
        if (counts is null || counts.Count == 0) return "{}";
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            foreach (var (key, value) in counts.OrderBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(key) && value > 0)
                {
                    writer.WriteNumber(key, value);
                }
            }
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}

/// <summary>Incremental turn delta applied atomically to a session's persisted statistics.</summary>
public sealed record SessionTurnStatsUpdate
{
    public required string SessionId { get; init; }
    public string? ProjectId { get; init; }
    public required string AgentId { get; init; }
    public string? AccountId { get; init; }
    public string? Model { get; init; }
    public DateTimeOffset? Timestamp { get; init; }
    public long DurationMsDelta { get; init; }
    public long InputTokensDelta { get; init; }
    public long OutputTokensDelta { get; init; }
    public long CachedTokensDelta { get; init; }
    public long ThoughtTokensDelta { get; init; }
    public long TotalTokensDelta { get; init; }
    public double? EstimatedCostUsdTotal { get; init; }
    public double? EstimatedCostUsdDelta { get; init; }
    public IReadOnlyDictionary<string, int>? ToolCallsDeltaByCategory { get; init; }
    public int FailedToolCallsDelta { get; init; }
    public int TurnCountDelta { get; init; } = 1;
    public int RetryCountDelta { get; init; }
    public string? ExitReason { get; init; }
}

/// <summary>Shared AOT-safe formatting helpers for cumulative session statistics.</summary>
public static class SessionStatsFormatting
{
    public static string FormatTokens(long tokens)
    {
        if (tokens < 0) tokens = 0;
        return tokens switch
        {
            >= 1_000_000 => string.Create(CultureInfo.InvariantCulture, $"{tokens / 1_000_000.0:0.#}M"),
            >= 1_000 => string.Create(CultureInfo.InvariantCulture, $"{tokens / 1_000.0:0.#}K"),
            _ => tokens.ToString(CultureInfo.InvariantCulture),
        };
    }

    public static string FormatCost(double? amount, string? currency = null)
    {
        if (amount is not > 0) return "";
        var symbol = string.IsNullOrWhiteSpace(currency) || string.Equals(currency, "USD", StringComparison.OrdinalIgnoreCase)
            ? "$"
            : $"{currency} ";
        return amount.Value >= 0.01
            ? string.Create(CultureInfo.InvariantCulture, $"{symbol}{amount.Value:0.00}")
            : string.Create(CultureInfo.InvariantCulture, $"{symbol}{amount.Value:0.00##}");
    }

    public static string FormatDuration(long durationMs)
    {
        if (durationMs <= 0) return "";
        var totalSeconds = Math.Max(1, (long)Math.Round(durationMs / 1000.0));
        var hours = totalSeconds / 3600;
        var minutes = (totalSeconds % 3600) / 60;
        var seconds = totalSeconds % 60;
        if (hours > 0)
        {
            return minutes > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{hours}h{minutes}m")
                : string.Create(CultureInfo.InvariantCulture, $"{hours}h");
        }
        if (minutes > 0)
        {
            return seconds > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{minutes}m{seconds}s")
                : string.Create(CultureInfo.InvariantCulture, $"{minutes}m");
        }
        return string.Create(CultureInfo.InvariantCulture, $"{seconds}s");
    }

    /// <summary>
    /// Formats a compact one-line summary for session rows and header chips,
    /// e.g. <c>12.3K tokens · $0.42 · 8m12s · 24 tools</c>.
    /// </summary>
    public static string FormatSummary(
        long totalTokens,
        double? estimatedCostUsd,
        long durationMs,
        int totalToolCalls,
        int failedToolCalls = 0,
        string? currency = null)
    {
        List<string> parts = [with(capacity: 5)];
        if (totalTokens > 0)
        {
            parts.Add($"{FormatTokens(totalTokens)} tokens");
        }
        if (estimatedCostUsd is > 0)
        {
            parts.Add(FormatCost(estimatedCostUsd, currency));
        }
        if (durationMs > 0)
        {
            parts.Add(FormatDuration(durationMs));
        }
        if (totalToolCalls > 0)
        {
            parts.Add(totalToolCalls == 1
                ? "1 tool"
                : string.Create(CultureInfo.InvariantCulture, $"{totalToolCalls} tools"));
        }
        if (failedToolCalls > 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{failedToolCalls} failed"));
        }
        return string.Join(" · ", parts);
    }

    public static string FormatSummary(SessionStatsRecord? record) => record is null
        ? ""
        : FormatSummary(
            record.EffectiveTotalTokens,
            record.EstimatedCostUsd,
            record.DurationMs,
            record.TotalToolCalls,
            record.FailedToolCalls);
}
