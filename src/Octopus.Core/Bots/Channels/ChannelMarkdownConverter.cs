using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Octopus.Core.Bots.Channels;

/// <summary>
/// Converts agent Markdown into platform-specific text dialects:
/// <c>plain</c>, <c>markdown</c>, <c>telegram-html</c>, <c>lark-md</c>, <c>dingtalk-md</c>,
/// <c>wecom-md</c>, and <c>slack-mrkdwn</c>.
/// Tables are converted to key-value lists or fenced code blocks; headings are downgraded as needed.
/// </summary>
public static partial class ChannelMarkdownConverter
{
    [GeneratedRegex(@"^(\s*)(#{1,6})\s+(.+?)\s*#*\s*$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"^\s*\|?[\s:\-]+\|[\s:\-|]*$")]
    private static partial Regex TableSeparatorRegex();

    [GeneratedRegex(@"^\s*```([A-Za-z0-9_+\-.#]*)\s*$")]
    private static partial Regex CodeFenceOpenRegex();

    [GeneratedRegex(@"^\s*```\s*$")]
    private static partial Regex CodeFenceCloseRegex();

    [GeneratedRegex(@"`([^`\r\n]+)`")]
    private static partial Regex InlineCodeRegex();

    [GeneratedRegex(@"\[([^\]]+)\]\(([^)\s]+)\)")]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"\*\*(.+?)\*\*|__(.+?)__")]
    private static partial Regex BoldRegex();

    [GeneratedRegex(@"~~(.+?)~~")]
    private static partial Regex StrikeRegex();

    [GeneratedRegex(@"(?<!\*)\*(?!\s)(.+?)(?<!\s)\*(?!\*)")]
    private static partial Regex ItalicStarRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9_])_(?!\s)(.+?)(?<!\s)_(?![A-Za-z0-9_])")]
    private static partial Regex ItalicUnderscoreRegex();

    public static string Convert(string? markdown, string? format)
    {
        if (string.IsNullOrEmpty(markdown)) return string.Empty;
        var normalized = markdown.Replace("\r\n", "\n").Replace('\r', '\n');
        var fmt = ChannelTextFormats.Normalize(format);
        return fmt switch
        {
            ChannelTextFormats.Plain => ConvertToPlain(normalized),
            ChannelTextFormats.TelegramHtml => ConvertToTelegramHtml(normalized),
            ChannelTextFormats.LarkMd => ConvertToLarkMd(normalized),
            ChannelTextFormats.DingTalkMd => ConvertToDingTalkMd(normalized),
            ChannelTextFormats.WeComMd => ConvertToWeComMd(normalized),
            ChannelTextFormats.SlackMrkdwn => ConvertToSlackMrkdwn(normalized),
            _ => ConvertToNormalizedMarkdown(normalized),
        };
    }

    private static string ConvertToNormalizedMarkdown(string input)
    {
        var lines = input.Split('\n');
        var sb = new StringBuilder(input.Length);
        var inCode = false;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (!inCode && CodeFenceOpenRegex().IsMatch(line))
            {
                inCode = true;
                AppendLine(sb, line);
                continue;
            }
            if (inCode)
            {
                if (CodeFenceCloseRegex().IsMatch(line)) inCode = false;
                AppendLine(sb, line);
                continue;
            }

            if (TryConsumeTable(lines, ref i, out var headers, out var rows))
            {
                AppendLine(sb, FormatTableAsKeyValueList(headers, rows, boldKeys: true));
                continue;
            }

            var heading = HeadingRegex().Match(line);
            if (heading.Success)
            {
                AppendLine(sb, $"**{heading.Groups[3].Value.Trim()}**");
                continue;
            }

            AppendLine(sb, line);
        }

        return sb.ToString();
    }

    private static string ConvertToLarkMd(string input)
    {
        // Lark/Feishu CardKit markdown supports **bold**, *italic*, ~~strike~~, `code`, fenced code, [text](url),
        // but headings and GFM tables are safer downgraded to bold and key-value lists.
        return ConvertToNormalizedMarkdown(input);
    }

    private static string ConvertToDingTalkMd(string input)
    {
        // DingTalk AI Card & markdown messages support **bold**, *italic*, `code`, fenced code, [text](url), > quote, lists;
        // GFM tables are downgraded to key-value lists, headings to bold, and ~~strike~~ is stripped (inconsistently rendered).
        var lines = input.Split('\n');
        var sb = new StringBuilder(input.Length);
        var inCode = false;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (!inCode && CodeFenceOpenRegex().IsMatch(line))
            {
                inCode = true;
                AppendLine(sb, line);
                continue;
            }
            if (inCode)
            {
                if (CodeFenceCloseRegex().IsMatch(line)) inCode = false;
                AppendLine(sb, line);
                continue;
            }

            if (TryConsumeTable(lines, ref i, out var headers, out var rows))
            {
                AppendLine(sb, FormatTableAsKeyValueList(headers, rows, boldKeys: true));
                continue;
            }

            var heading = HeadingRegex().Match(line);
            if (heading.Success)
            {
                AppendLine(sb, $"**{StrikeRegex().Replace(heading.Groups[3].Value.Trim(), "$1")}**");
                continue;
            }

            AppendLine(sb, StrikeRegex().Replace(line, "$1"));
        }

        return sb.ToString();
    }

    private static string ConvertToWeComMd(string input)
    {
        // WeCom intelligent bot stream markdown supports #, ##, ###, **bold**, *italic*, `code`, fenced code, [text](url), > quote;
        // h4-h6 and GFM tables are downgraded cleanly so cards stay readable within 20480-byte UTF-8 streams.
        var lines = input.Split('\n');
        var sb = new StringBuilder(input.Length);
        var inCode = false;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (!inCode && CodeFenceOpenRegex().IsMatch(line))
            {
                inCode = true;
                AppendLine(sb, line);
                continue;
            }
            if (inCode)
            {
                if (CodeFenceCloseRegex().IsMatch(line)) inCode = false;
                AppendLine(sb, line);
                continue;
            }

            if (TryConsumeTable(lines, ref i, out var headers, out var rows))
            {
                AppendLine(sb, FormatTableAsKeyValueList(headers, rows, boldKeys: true));
                continue;
            }

            var heading = HeadingRegex().Match(line);
            if (heading.Success)
            {
                var level = heading.Groups[2].Value.Length;
                var text = heading.Groups[3].Value.Trim();
                AppendLine(sb, level <= 3 ? $"{new string('#', level)} {text}" : $"**{text}**");
                continue;
            }

            AppendLine(sb, line);
        }

        return sb.ToString();
    }

    private static string ConvertToSlackMrkdwn(string input)
    {
        // Slack mrkdwn: *bold*, _italic_, ~strike~, `code`, ```code``` (no lang), <url|label>, > quote.
        var lines = input.Split('\n');
        var sb = new StringBuilder(input.Length + 32);
        var inCode = false;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (!inCode && CodeFenceOpenRegex().IsMatch(line))
            {
                inCode = true;
                AppendLine(sb, "```");
                continue;
            }
            if (inCode)
            {
                if (CodeFenceCloseRegex().IsMatch(line)) inCode = false;
                AppendLine(sb, line);
                continue;
            }

            if (TryConsumeTable(lines, ref i, out var headers, out var rows))
            {
                AppendLine(sb, FormatTableAsKeyValueList(headers, rows, boldKeys: false));
                continue;
            }

            var heading = HeadingRegex().Match(line);
            if (heading.Success)
            {
                AppendLine(sb, $"*{ConvertInlineSlackMrkdwn(heading.Groups[3].Value.Trim())}*");
                continue;
            }

            AppendLine(sb, ConvertInlineSlackMrkdwn(line));
        }

        return sb.ToString();
    }

    private static string ConvertInlineSlackMrkdwn(string line)
    {
        if (string.IsNullOrEmpty(line)) return string.Empty;

        var placeholders = new List<string>();
        var s = InlineCodeRegex().Replace(line, m =>
        {
            var idx = placeholders.Count;
            placeholders.Add($"`{EscapeSlackMrkdwn(m.Groups[1].Value)}`");
            return $"\u0000SLK{idx}\u0000";
        });

        s = MarkdownLinkRegex().Replace(s, m =>
        {
            var idx = placeholders.Count;
            var label = EscapeSlackMrkdwn(m.Groups[1].Value);
            var url = EscapeSlackMrkdwn(m.Groups[2].Value);
            placeholders.Add($"<{url}|{label}>");
            return $"\u0000SLK{idx}\u0000";
        });

        s = EscapeSlackMrkdwn(s);
        // Protect bold markers before italic star replacement so *bold* doesn't turn into _bold_.
        s = BoldRegex().Replace(s, m =>
        {
            var idx = placeholders.Count;
            var inner = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            placeholders.Add($"*{inner}*");
            return $"\u0000SLK{idx}\u0000";
        });
        s = StrikeRegex().Replace(s, "~$1~");
        s = ItalicStarRegex().Replace(s, "_$1_");

        for (var i = placeholders.Count - 1; i >= 0; i--)
        {
            s = s.Replace($"\u0000SLK{i}\u0000", placeholders[i], StringComparison.Ordinal);
        }

        return s;
    }

    private static string EscapeSlackMrkdwn(string text) =>
        text.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);

    private static string ConvertToPlain(string input)
    {
        var lines = input.Split('\n');
        var sb = new StringBuilder(input.Length);
        var inCode = false;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (!inCode && CodeFenceOpenRegex().IsMatch(line))
            {
                inCode = true;
                continue;
            }
            if (inCode)
            {
                if (CodeFenceCloseRegex().IsMatch(line))
                {
                    inCode = false;
                    continue;
                }
                AppendLine(sb, line);
                continue;
            }

            if (TryConsumeTable(lines, ref i, out var headers, out var rows))
            {
                AppendLine(sb, FormatTableAsKeyValueList(headers, rows, boldKeys: false));
                continue;
            }

            var heading = HeadingRegex().Match(line);
            if (heading.Success)
            {
                AppendLine(sb, StripInlinePlain(heading.Groups[3].Value.Trim()));
                continue;
            }

            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("> ", StringComparison.Ordinal))
            {
                AppendLine(sb, "│ " + StripInlinePlain(trimmed[2..]));
                continue;
            }

            AppendLine(sb, StripInlinePlain(line));
        }

        return sb.ToString();
    }

    private static string StripInlinePlain(string line)
    {
        var s = MarkdownLinkRegex().Replace(line, m =>
        {
            var label = m.Groups[1].Value;
            var url = m.Groups[2].Value;
            return string.Equals(label, url, StringComparison.OrdinalIgnoreCase) ? url : $"{label} ({url})";
        });
        s = InlineCodeRegex().Replace(s, "$1");
        s = BoldRegex().Replace(s, m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value);
        s = StrikeRegex().Replace(s, "$1");
        s = ItalicStarRegex().Replace(s, "$1");
        s = ItalicUnderscoreRegex().Replace(s, "$1");
        return s;
    }

    private static string ConvertToTelegramHtml(string input)
    {
        var lines = input.Split('\n');
        var sb = new StringBuilder(input.Length + 64);
        var inCode = false;
        var codeLang = "";
        var codeBuf = new StringBuilder();
        var quoteLines = new List<string>();

        void FlushQuote()
        {
            if (quoteLines.Count == 0) return;
            AppendLine(sb, $"<blockquote>{string.Join('\n', quoteLines)}</blockquote>");
            quoteLines.Clear();
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (!inCode)
            {
                var openMatch = CodeFenceOpenRegex().Match(line);
                if (openMatch.Success)
                {
                    FlushQuote();
                    inCode = true;
                    codeLang = openMatch.Groups[1].Value.Trim();
                    codeBuf.Clear();
                    continue;
                }
            }
            else
            {
                if (CodeFenceCloseRegex().IsMatch(line))
                {
                    inCode = false;
                    var escapedCode = EscapeHtml(codeBuf.ToString());
                    var block = string.IsNullOrEmpty(codeLang)
                        ? $"<pre><code>{escapedCode}</code></pre>"
                        : $"<pre><code class=\"language-{EscapeHtml(codeLang)}\">{escapedCode}</code></pre>";
                    AppendLine(sb, block);
                    codeLang = "";
                    codeBuf.Clear();
                    continue;
                }
                if (codeBuf.Length > 0) codeBuf.Append('\n');
                codeBuf.Append(line);
                continue;
            }

            if (TryConsumeTable(lines, ref i, out var headers, out var rows))
            {
                FlushQuote();
                var kvText = FormatTableAsKeyValueList(headers, rows, boldKeys: false);
                AppendLine(sb, $"<pre>{EscapeHtml(kvText)}</pre>");
                continue;
            }

            var trimmedStart = line.TrimStart();
            if (trimmedStart.StartsWith("> ", StringComparison.Ordinal) || trimmedStart == ">")
            {
                var content = trimmedStart.Length > 1 ? trimmedStart[2..] : "";
                quoteLines.Add(ConvertInlineTelegramHtml(content));
                continue;
            }
            FlushQuote();

            var heading = HeadingRegex().Match(line);
            if (heading.Success)
            {
                AppendLine(sb, $"<b>{ConvertInlineTelegramHtml(heading.Groups[3].Value.Trim())}</b>");
                continue;
            }

            AppendLine(sb, ConvertInlineTelegramHtml(line));
        }

        if (inCode)
        {
            var escapedCode = EscapeHtml(codeBuf.ToString());
            var block = string.IsNullOrEmpty(codeLang)
                ? $"<pre><code>{escapedCode}</code></pre>"
                : $"<pre><code class=\"language-{EscapeHtml(codeLang)}\">{escapedCode}</code></pre>";
            AppendLine(sb, block);
        }

        FlushQuote();
        return sb.ToString();
    }

    private static string ConvertInlineTelegramHtml(string line)
    {
        if (string.IsNullOrEmpty(line)) return string.Empty;

        // Protect inline code spans with placeholders first so HTML escaping and formatting don't touch them.
        var placeholders = new List<string>();
        var protectedLine = InlineCodeRegex().Replace(line, m =>
        {
            var idx = placeholders.Count;
            placeholders.Add($"<code>{EscapeHtml(m.Groups[1].Value)}</code>");
            return $"\u0000CODE{idx}\u0000";
        });

        // Protect links next so URL characters aren't broken by italic underscores.
        protectedLine = MarkdownLinkRegex().Replace(protectedLine, m =>
        {
            var idx = placeholders.Count;
            var label = EscapeHtml(m.Groups[1].Value);
            var url = EscapeHtml(m.Groups[2].Value);
            placeholders.Add($"<a href=\"{url}\">{label}</a>");
            return $"\u0000CODE{idx}\u0000";
        });

        var escaped = EscapeHtml(protectedLine);
        escaped = BoldRegex().Replace(escaped, m =>
            $"<b>{(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value)}</b>");
        escaped = StrikeRegex().Replace(escaped, "<s>$1</s>");
        escaped = ItalicStarRegex().Replace(escaped, "<i>$1</i>");
        escaped = ItalicUnderscoreRegex().Replace(escaped, "<i>$1</i>");

        // Restore in reverse order so nested placeholders such as [`code`](url) expand outer links first, then inner code spans.
        for (var i = placeholders.Count - 1; i >= 0; i--)
        {
            escaped = escaped.Replace($"\u0000CODE{i}\u0000", placeholders[i], StringComparison.Ordinal);
        }

        return escaped;
    }

    private static bool TryConsumeTable(string[] lines, ref int index, out List<string> headers, out List<List<string>> rows)
    {
        headers = [];
        rows = [];
        if (index + 1 >= lines.Length) return false;
        var headerLine = lines[index];
        var sepLine = lines[index + 1];
        if (!headerLine.Contains('|') || !TableSeparatorRegex().IsMatch(sepLine)) return false;

        var parsedHeaders = SplitTableRow(headerLine);
        if (parsedHeaders.Count == 0) return false;

        var parsedRows = new List<List<string>>();
        var j = index + 2;
        while (j < lines.Length && lines[j].Contains('|') && !string.IsNullOrWhiteSpace(lines[j]))
        {
            parsedRows.Add(SplitTableRow(lines[j]));
            j++;
        }

        headers = parsedHeaders;
        rows = parsedRows;
        index = j - 1;
        return true;
    }

    private static List<string> SplitTableRow(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.StartsWith('|')) trimmed = trimmed[1..];
        if (trimmed.EndsWith('|')) trimmed = trimmed[..^1];
        var cells = trimmed.Split('|');
        List<string> result = [with(capacity: cells.Length)];
        foreach (var cell in cells)
        {
            result.Add(cell.Trim());
        }
        return result;
    }

    private static string FormatTableAsKeyValueList(List<string> headers, List<List<string>> rows, bool boldKeys)
    {
        if (rows.Count == 0)
        {
            return string.Join(" | ", headers);
        }

        var sb = new StringBuilder();
        for (var r = 0; r < rows.Count; r++)
        {
            if (r > 0) sb.Append('\n');
            var row = rows[r];
            if (headers.Count == 2)
            {
                var k = row.Count > 0 ? row[0] : "";
                var v = row.Count > 1 ? row[1] : "";
                sb.Append(boldKeys ? $"- **{k}**：{v}" : $"- {k}：{v}");
            }
            else
            {
                List<string> parts = [with(capacity: headers.Count)];
                for (var c = 0; c < headers.Count; c++)
                {
                    var key = headers[c];
                    var val = c < row.Count ? row[c] : "";
                    parts.Add(boldKeys ? $"**{key}**：{val}" : $"{key}：{val}");
                }
                sb.Append("- ").Append(string.Join(" · ", parts));
            }
        }
        return sb.ToString();
    }

    private static string EscapeHtml(string text) =>
        WebUtility.HtmlEncode(text).Replace("&#39;", "'", StringComparison.Ordinal);

    private static void AppendLine(StringBuilder sb, string line)
    {
        if (sb.Length > 0) sb.Append('\n');
        sb.Append(line);
    }
}
