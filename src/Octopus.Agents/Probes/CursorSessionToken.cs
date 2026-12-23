using System.Text.Json;

namespace Octopus.Agents.Probes;

internal sealed class CursorSessionToken
{
    private CursorSessionToken(string raw, string subject, long? expiresAtMs)
    {
        Raw = raw;
        Subject = subject;
        ExpiresAtMs = expiresAtMs;
    }

    public string Raw { get; }
    public string Subject { get; }
    public long? ExpiresAtMs { get; }

    public static CursorSessionToken? Parse(string? raw)
    {
        var trimmed = raw?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        var parts = trimmed.Split('.');
        if (parts.Length < 2 || parts[1].Length == 0) return null;
        try
        {
            var base64 = parts[1].Replace('-', '+').Replace('_', '/');
            base64 += new string('=', (4 - base64.Length % 4) % 4);
            using var payload = JsonDocument.Parse(Convert.FromBase64String(base64));
            if (payload.RootElement.ValueKind != JsonValueKind.Object
                || !payload.RootElement.TryGetProperty("sub", out var subElement)
                || subElement.ValueKind != JsonValueKind.String
                || subElement.GetString() is not { } sub
                || string.IsNullOrWhiteSpace(sub))
            {
                return null;
            }
            long? expiresAtMs = null;
            if (payload.RootElement.TryGetProperty("exp", out var exp) && exp.ValueKind == JsonValueKind.Number && exp.TryGetDouble(out var seconds) && double.IsFinite(seconds))
            {
                expiresAtMs = checked((long)(seconds * 1000));
            }
            return new CursorSessionToken(trimmed, sub.Trim(), expiresAtMs);
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException or OverflowException)
        {
            return null;
        }
    }

    public bool IsExpired(DateTimeOffset now) => ExpiresAtMs is { } expires && expires <= now.ToUnixTimeMilliseconds();

    public string BuildSessionCookie() => $"WorkosCursorSessionToken={Uri.EscapeDataString(Subject)}%3A%3A{Raw}";
}
