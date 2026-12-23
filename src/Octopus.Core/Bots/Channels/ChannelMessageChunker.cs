using System.Text.RegularExpressions;

namespace Octopus.Core.Bots.Channels;

/// <summary>
/// Splits already-converted platform text into chunks respecting platform length limits with a 5% safety margin.
/// Prefers paragraph boundaries, then line boundaries; balances fenced code blocks and Telegram HTML <c>&lt;pre&gt;</c>
/// blocks across chunk splits; labels multi-chunk messages with <c>(1/N)</c>.
/// </summary>
public static partial class ChannelMessageChunker
{
    [GeneratedRegex(@"^\s*```([A-Za-z0-9_+\-.#]*)\s*$")]
    private static partial Regex MarkdownFenceRegex();

    public static IReadOnlyList<string> Chunk(string? text, int maxLength, string? format = null)
    {
        if (string.IsNullOrEmpty(text)) return [];
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        if (maxLength <= 0) maxLength = 4096;

        // Reserve 5% headroom for formatting overhead / multi-byte expansion.
        var targetLimit = Math.Max(32, (int)Math.Floor(maxLength * 0.95));
        if (normalized.Length <= targetLimit)
        {
            return [normalized];
        }

        var fmt = ChannelTextFormats.Normalize(format);
        var isTelegramHtml = fmt == ChannelTextFormats.TelegramHtml;

        // Reserve room for part marker "\n(99/99)" plus closing code fence overhead.
        const int markerReserve = 12;
        const int fenceReserve = 24;
        var bodyLimit = Math.Max(20, targetLimit - markerReserve - fenceReserve);

        var rawChunks = isTelegramHtml
            ? SplitTelegramHtml(normalized, bodyLimit)
            : SplitMarkdownOrPlain(normalized, bodyLimit);

        if (rawChunks.Count <= 1)
        {
            return rawChunks;
        }

        var total = rawChunks.Count;
        var numbered = new List<string>(total);
        for (var i = 0; i < total; i++)
        {
            var marker = $"\n({i + 1}/{total})";
            var chunk = rawChunks[i];
            if (chunk.Length + marker.Length > maxLength)
            {
                var allowed = Math.Max(1, maxLength - marker.Length);
                chunk = SafeTruncate(chunk, allowed);
            }
            numbered.Add(chunk + marker);
        }
        return numbered;
    }

    private static List<string> SplitMarkdownOrPlain(string text, int bodyLimit)
    {
        var chunks = new List<string>();
        var remaining = text;
        string? openFenceLang = null;

        while (remaining.Length > 0)
        {
            var prefix = openFenceLang is not null ? $"```{openFenceLang}\n" : string.Empty;
            var available = Math.Max(16, bodyLimit - prefix.Length);

            if (remaining.Length <= available)
            {
                var last = prefix + remaining;
                chunks.Add(last);
                break;
            }

            var splitAt = FindBestSplitIndex(remaining, available, avoidHtmlTag: false);
            var slice = remaining[..splitAt].TrimEnd('\n');
            if (slice.Length == 0)
            {
                slice = remaining[..Math.Min(available, remaining.Length)];
                splitAt = slice.Length;
            }

            // Compute fence state after this slice.
            var nextOpenLang = TrackMarkdownFenceState(openFenceLang, slice);
            var chunkText = prefix + slice;
            if (nextOpenLang is not null)
            {
                chunkText += "\n```";
            }

            chunks.Add(chunkText);
            openFenceLang = nextOpenLang;
            remaining = remaining[splitAt..].TrimStart('\n');
        }

        return chunks;
    }

    private static List<string> SplitTelegramHtml(string text, int bodyLimit)
    {
        var chunks = new List<string>();
        var remaining = text;
        string? openPreTag = null;

        while (remaining.Length > 0)
        {
            var prefix = openPreTag ?? string.Empty;
            var available = Math.Max(16, bodyLimit - prefix.Length);

            if (remaining.Length <= available)
            {
                chunks.Add(prefix + remaining);
                break;
            }

            var splitAt = FindBestSplitIndex(remaining, available, avoidHtmlTag: true);
            var slice = remaining[..splitAt].TrimEnd('\n');
            if (slice.Length == 0)
            {
                slice = SafeHtmlSlice(remaining, available);
                splitAt = slice.Length;
            }

            var nextOpenPre = TrackTelegramPreState(openPreTag, slice);
            var chunkText = prefix + slice;
            if (nextOpenPre is not null)
            {
                chunkText += nextOpenPre.Contains("<code", StringComparison.Ordinal)
                    ? "</code></pre>"
                    : "</pre>";
            }

            chunks.Add(chunkText);
            openPreTag = nextOpenPre;
            remaining = remaining[splitAt..].TrimStart('\n');
        }

        return chunks;
    }

    private static int FindBestSplitIndex(string text, int maxChars, bool avoidHtmlTag)
    {
        var limit = Math.Min(maxChars, text.Length);
        if (limit >= text.Length) return text.Length;

        if (avoidHtmlTag)
        {
            limit = AdjustOutOfHtmlTagOrEntity(text, limit);
        }

        // 1. Prefer paragraph boundary ("\n\n") in the back 60% of the window.
        var minAcceptable = Math.Max(1, limit / 3);
        var paraIdx = text.LastIndexOf("\n\n", limit - 1, StringComparison.Ordinal);
        if (paraIdx >= minAcceptable)
        {
            return paraIdx + 2;
        }

        // 2. Prefer line boundary ("\n").
        var lineIdx = text.LastIndexOf('\n', limit - 1);
        if (lineIdx >= minAcceptable)
        {
            return lineIdx + 1;
        }

        // 3. Space boundary.
        var spaceIdx = text.LastIndexOf(' ', limit - 1);
        if (spaceIdx >= minAcceptable)
        {
            return spaceIdx + 1;
        }

        // 4. Hard boundary (avoid splitting surrogate pair).
        if (limit > 1 && char.IsHighSurrogate(text[limit - 1]))
        {
            limit--;
        }
        return Math.Max(1, limit);
    }

    private static int AdjustOutOfHtmlTagOrEntity(string text, int limit)
    {
        // Don't split inside "<...>"
        var lastLt = text.LastIndexOf('<', limit - 1);
        var lastGt = text.LastIndexOf('>', limit - 1);
        if (lastLt > lastGt && lastLt > 0)
        {
            limit = lastLt;
        }

        // Don't split inside "&...;"
        var lastAmp = text.LastIndexOf('&', Math.Max(0, limit - 1));
        var lastSemi = text.LastIndexOf(';', Math.Max(0, limit - 1));
        if (lastAmp > lastSemi && limit - lastAmp <= 10 && lastAmp > 0)
        {
            limit = lastAmp;
        }

        return Math.Max(1, limit);
    }

    private static string SafeHtmlSlice(string text, int maxChars)
    {
        var limit = AdjustOutOfHtmlTagOrEntity(text, Math.Min(maxChars, text.Length));
        return SafeTruncate(text, limit);
    }

    private static string SafeTruncate(string text, int maxChars)
    {
        if (text.Length <= maxChars) return text;
        var len = maxChars;
        if (len > 1 && char.IsHighSurrogate(text[len - 1])) len--;
        return text[..Math.Max(1, len)];
    }

    private static string? TrackMarkdownFenceState(string? currentLang, string slice)
    {
        var state = currentLang;
        foreach (var line in slice.Split('\n'))
        {
            var match = MarkdownFenceRegex().Match(line);
            if (!match.Success) continue;
            if (state is null)
            {
                state = match.Groups[1].Value.Trim();
            }
            else if (string.IsNullOrEmpty(match.Groups[1].Value.Trim()))
            {
                state = null;
            }
        }
        return state;
    }

    private static string? TrackTelegramPreState(string? currentOpenTag, string slice)
    {
        var state = currentOpenTag;
        var pos = 0;
        while (pos < slice.Length)
        {
            if (state is null)
            {
                var openPre = slice.IndexOf("<pre>", pos, StringComparison.Ordinal);
                if (openPre < 0) break;
                var afterPre = openPre + 5;
                if (afterPre < slice.Length && slice.AsSpan(afterPre).StartsWith("<code", StringComparison.Ordinal))
                {
                    var closeAngle = slice.IndexOf('>', afterPre);
                    if (closeAngle > afterPre)
                    {
                        state = slice[openPre..(closeAngle + 1)];
                        pos = closeAngle + 1;
                        continue;
                    }
                }
                state = "<pre>";
                pos = afterPre;
            }
            else
            {
                var closePre = slice.IndexOf("</pre>", pos, StringComparison.Ordinal);
                if (closePre < 0) break;
                state = null;
                pos = closePre + 6;
            }
        }
        return state;
    }
}
