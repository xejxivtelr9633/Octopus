using System.Buffers;
using System.Text;

namespace Octopus.Plugins.Skills;

public sealed record SkillMarkdownDocument(
    string Name,
    string Description,
    string Version,
    string Source,
    string Body);

/// <summary>
/// Dependency-free, NativeAOT-safe YAML frontmatter parser and writer for <c>SKILL.md</c> files.
/// </summary>
public static class SkillMarkdownCodec
{
    public static SkillMarkdownDocument Parse(string content, string fallbackName = "untitled-skill")
    {
        // Strip a leading UTF-8 BOM (\uFEFF) — it survives Encoding.UTF8.GetString and would hide
        // the frontmatter marker when SKILL.md arrives as raw bytes (e.g. a remote download).
        var normalized = (content ?? "").TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n');
        var name = fallbackName;
        var description = "";
        var version = "1.0.0";
        var source = "local";
        var body = normalized;

        if (normalized.StartsWith("---\n", StringComparison.Ordinal))
        {
            var closingIndex = normalized.IndexOf("\n---", 4, StringComparison.Ordinal);
            if (closingIndex > 0)
            {
                var frontmatter = normalized[4..closingIndex];
                var afterClosing = closingIndex + 4;
                if (afterClosing < normalized.Length && normalized[afterClosing] == '\n') afterClosing++;
                body = normalized[afterClosing..].TrimStart('\n');

                var lines = frontmatter.Split('\n');
                for (var lineIndex = 0; lineIndex < lines.Length; lineIndex++)
                {
                    var line = lines[lineIndex].Trim();
                    if (line.Length == 0 || line.StartsWith('#')) continue;
                    var colon = line.IndexOf(':');
                    if (colon <= 0) continue;
                    var key = line[..colon].Trim().ToLowerInvariant();
                    var rawValue = line[(colon + 1)..].Trim();
                    string value;
                    if (rawValue is ">" or ">-" or ">+" or "|" or "|-" or "|+" && key == "description")
                    {
                        var block = new List<string>();
                        while (lineIndex + 1 < lines.Length)
                        {
                            var next = lines[lineIndex + 1];
                            if (next.Length > 0 && !char.IsWhiteSpace(next[0])) break;
                            lineIndex++;
                            block.Add(next.Trim());
                        }
                        value = rawValue.StartsWith('|', StringComparison.Ordinal)
                            ? string.Join('\n', block).TrimEnd('\n')
                            : string.Join(' ', block.Where(static l => l.Length > 0));
                        if (rawValue.EndsWith('+') && block.Count > 0)
                        {
                            var lastContent = block.FindLastIndex(static line => line.Length > 0);
                            value += new string('\n', block.Count - Math.Max(0, lastContent));
                        }
                    }
                    else
                    {
                        value = Unquote(rawValue);
                    }
                    switch (key)
                    {
                        case "name" when value.Length > 0:
                            name = value;
                            break;
                        case "description":
                            description = value;
                            break;
                        case "version" when value.Length > 0:
                            version = value;
                            break;
                        case "source" when value.Length > 0:
                            source = value;
                            break;
                    }
                }
            }
        }

        return new SkillMarkdownDocument(name, description, version, source, body.TrimEnd());
    }

    public static string Format(SkillMarkdownDocument doc)
    {
        var sb = new StringBuilder();
        sb.AppendLine("---");
        sb.Append("name: ").AppendLine(QuoteIfNeeded(doc.Name.Trim()));
        sb.Append("description: ").AppendLine(QuoteIfNeeded((doc.Description ?? "").Trim()));
        if (!string.IsNullOrWhiteSpace(doc.Version))
        {
            sb.Append("version: ").AppendLine(QuoteIfNeeded(doc.Version.Trim()));
        }
        if (!string.IsNullOrWhiteSpace(doc.Source))
        {
            sb.Append("source: ").AppendLine(QuoteIfNeeded(doc.Source.Trim()));
        }
        sb.AppendLine("---");
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(doc.Body))
        {
            sb.AppendLine(doc.Body.Replace("\r\n", "\n").TrimEnd());
        }
        return sb.ToString();
    }

    public static string NormalizeSlug(string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return "";
        var sb = new StringBuilder(rawName.Length);
        var lastDash = false;
        foreach (var ch in rawName.Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(ch);
                lastDash = false;
            }
            else if ((ch is '-' or '_' or ' ' or '.') && sb.Length > 0 && !lastDash)
            {
                sb.Append('-');
                lastDash = true;
            }
        }
        var slug = sb.ToString().Trim('-');
        return slug is "" or "." or ".." ? "" : slug;
    }

    private static string Unquote(string value)
    {
        if (value.Length < 2) return value;
        if (value[0] == '\'' && value[^1] == '\'')
        {
            // YAML single-quoted scalar: a single quote escapes itself as ''.
            return value[1..^1].Replace("''", "'", StringComparison.Ordinal);
        }
        return value[0] == '"' && value[^1] == '"' ? UnescapeDoubleQuoted(value[1..^1]) : value;
    }

    private static string UnescapeDoubleQuoted(string inner)
    {
        if (!inner.Contains('\\')) return inner;
        var sb = new StringBuilder(inner.Length);
        for (var i = 0; i < inner.Length; i++)
        {
            var ch = inner[i];
            if (ch != '\\')
            {
                sb.Append(ch);
                continue;
            }
            if (++i >= inner.Length)
            {
                sb.Append('\\');
                break;
            }
            switch (inner[i])
            {
                case '0': sb.Append('\0'); break;
                case 'a': sb.Append('\a'); break;
                case 'b': sb.Append('\b'); break;
                case 't': sb.Append('\t'); break;
                case 'n': sb.Append('\n'); break;
                case 'v': sb.Append('\v'); break;
                case 'f': sb.Append('\f'); break;
                case 'r': sb.Append('\r'); break;
                case 'e': sb.Append('\x1B'); break;
                case 'x' or 'u' or 'U': i = AppendHexEscape(sb, inner, i); break;
                default: sb.Append(inner[i]); break; // \" \\ \/ \␣ and unknown escapes keep the literal char
            }
        }
        return sb.ToString();
    }

    private static int AppendHexEscape(StringBuilder sb, string inner, int escapeIndex)
    {
        var digits = inner[escapeIndex] switch { 'x' => 2, 'u' => 4, _ => 8 };
        var code = 0;
        if (escapeIndex + digits < inner.Length)
        {
            var ok = true;
            for (var d = 1; d <= digits && ok; d++)
            {
                var h = inner[escapeIndex + d];
                var v = h switch
                {
                    >= '0' and <= '9' => h - '0',
                    >= 'a' and <= 'f' => h - 'a' + 10,
                    >= 'A' and <= 'F' => h - 'A' + 10,
                    _ => -1,
                };
                if (v < 0) ok = false;
                else code = (code << 4) + v;
            }
            if (ok)
            {
                sb.Append(code >= 0 && code <= 0x10FFFF && !char.IsSurrogate((char)(code & 0xFFFF))
                    ? char.ConvertFromUtf32(code)
                    : "\uFFFD");
                return escapeIndex + digits;
            }
        }
        sb.Append(inner[escapeIndex - 1]).Append(inner[escapeIndex]);
        return escapeIndex;
    }

    // Characters that force quoting anywhere in a frontmatter scalar (our own parser and plain-YAML
    // scalars alike): both quote kinds, mapping/comment/flow indicators, and line-breaking controls.
    private static readonly SearchValues<char> QuotableChars = SearchValues.Create("'\":#,[]{},\n\r\t");

    private static string QuoteIfNeeded(string value)
    {
        if (value.Length == 0) return "''";
        var needsQuote =
            char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]) ||
            "-!&*?|>%@`".Contains(value[0]) ||
            value.AsSpan().ContainsAny(QuotableChars);
        if (!needsQuote) return value;
        // Single-quoted YAML scalar: backslashes stay literal and ' escapes as '', so the value
        // round-trips through Parse unchanged (unlike double quoting, which escapes \ again).
        return "'" + value.Replace('\r', ' ').Replace('\n', ' ').Replace("'", "''", StringComparison.Ordinal) + "'";
    }
}
