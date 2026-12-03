using System.Net;
using System.Text;

namespace Octopus.App.Common;

/// <summary>
/// Turns the HTML a browser or editor puts on the clipboard into Markdown that keeps the links: <c>[text](url)</c>, and a bare
/// URL when the link text is the URL. Newlines, lists and code survive; fonts, colours, bold and every other style do not.
/// <para>
/// The converter never copies markup through. It reads the HTML as a stream of tags and text, and writes only text it has
/// decoded, links whose URL passed an allow-list (<c>http</c>, <c>https</c>, <c>mailto</c>), and a few Markdown markers of its
/// own — so a script, an event handler, a <c>javascript:</c> link or an <c>&lt;img&gt;</c> in the clipboard cannot reach the
/// composer as markup.
/// </para>
/// </summary>
public static class HtmlClipboardMarkdown
{
    /// <summary>Clipboard HTML larger than this is not converted (the plain text on the clipboard is pasted instead).</summary>
    public const int MaxHtmlChars = 1_000_000;

    /// <summary>A conversion whose Markdown would be longer than this is abandoned (the plain text is pasted instead).</summary>
    public const int MaxOutputChars = 400_000;

    /// <summary>Lists nested deeper than this make the conversion give up: every item is indented by its depth, so depth costs output quadratically.</summary>
    public const int MaxListDepth = 16;

    /// <summary>Inline <c>&lt;code&gt;</c> spans nested deeper than this make the conversion give up (each close re-reads its body).</summary>
    public const int MaxCodeDepth = 16;

    private const int MaxUrlChars = 4096;
    private const string StartFragment = "<!--StartFragment-->";
    private const string EndFragment = "<!--EndFragment-->";

    private static readonly HashSet<string> SkippedTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "head", "title", "script", "style", "template", "noscript", "svg", "math", "iframe", "object", "embed", "canvas", "audio", "video",
    };

    private static readonly HashSet<string> VoidTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr",
    };

    private static readonly HashSet<string> ParagraphTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "h1", "h2", "h3", "h4", "h5", "h6", "blockquote", "table", "dl", "figure", "hr",
    };

    private static readonly HashSet<string> LineTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "div", "section", "article", "header", "footer", "nav", "main", "aside", "form", "fieldset", "address", "details", "summary",
        "center", "tr", "dt", "dd", "figcaption", "caption", "thead", "tbody", "tfoot",
    };

    /// <summary>
    /// The Markdown for <paramref name="html"/>, or null when there is nothing worth converting: no link whose text differs from
    /// its URL, too much HTML, or none at all. A null result means "paste the plain text as usual".
    /// </summary>
    public static string? Convert(string? html) => ConvertCancellable(html, CancellationToken.None);

    /// <summary>
    /// <see cref="Convert(string?)"/> that stops (throwing <see cref="OperationCanceledException"/>) when
    /// <paramref name="cancellationToken"/> is cancelled, so a conversion that outlives its paste does not keep a pool thread busy.
    /// </summary>
    internal static string? ConvertCancellable(string? html, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(html) || html.Length > MaxHtmlChars) return null;
        var fragment = ExtractFragment(html);
        if (fragment.IndexOf("<a", StringComparison.OrdinalIgnoreCase) < 0) return null;

        var converter = new Converter(fragment, cancellationToken);
        string markdown;
        try
        {
            markdown = converter.Run();
        }
        catch (ConversionLimitException)
        {
            // Too deep or too long to paste as Markdown: the caller falls back to the plain text.
            return null;
        }
        return converter.WrappedLinks == 0 || markdown.Length == 0 ? null : markdown;
    }

    /// <summary>
    /// The part of a clipboard HTML payload that was actually selected. A CF_HTML payload (Windows' "HTML Format", which starts with
    /// a <c>Version:</c> header) is cut at the fragment markers, else at the header's
    /// <c>StartFragment</c>/<c>EndFragment</c> byte offsets when they are sane; when neither identifies the selection safely the result is empty, because converting the whole
    /// page could paste text the user never copied. Other HTML is returned whole, minus anything outside the fragment markers.
    /// </summary>
    public static string ExtractFragment(string html)
    {
        if (IsCfHtml(html))
        {
            return ExtractCfHtmlFragment(Encoding.UTF8.GetBytes(html), null) ?? "";
        }
        return ExtractMarkedFragment(html) ?? html;
    }

    private static bool IsCfHtml(string html) => html.StartsWith("Version:", StringComparison.OrdinalIgnoreCase);

    /// <summary>The text between the fragment markers, or null when the markers are not there.</summary>
    private static string? ExtractMarkedFragment(string html)
    {
        var start = html.IndexOf(StartFragment, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return null;
        start += StartFragment.Length;
        var end = html.IndexOf(EndFragment, start, StringComparison.OrdinalIgnoreCase);
        return end >= 0 ? html[start..end] : html[start..];
    }

    /// <summary>Whether a raw clipboard value is CF_HTML (an ASCII <c>Version:</c> header in front of the HTML).</summary>
    internal static bool IsCfHtml(ReadOnlySpan<byte> bytes) =>
        bytes.Length > 8 && bytes[..8].SequenceEqual("Version:"u8);

    /// <summary>
    /// The HTML fragment of CF_HTML <paramref name="bytes"/> as text, or null when the selection cannot be determined safely.
    /// The fragment markers (<c>&lt;!--StartFragment--&gt;</c>) are used when present — every mainstream producer writes them. Without
    /// markers the header's <c>StartFragment</c>/<c>EndFragment</c> offsets are applied. They count bytes of the original payload,
    /// so they are applied to the bytes before anything is decoded (a multibyte character or an ANSI code page would shift them in
    /// text), and trusted only when they stay inside the payload, past the header, start right after a <c>&gt;</c> and end where a
    /// tag begins (or at the end) — which also keeps them off the middle of a multibyte character. The fragment is decoded as
    /// UTF-8, or with <paramref name="ansi"/> when the bytes are not valid UTF-8 (older Windows programs).
    /// </summary>
    internal static string? ExtractCfHtmlFragment(byte[] bytes, Func<byte[], string?>? ansi)
    {
        var text = ComposerRichPaste.DecodeClipboardValue(bytes, ansi);
        if (text is null) return null;
        if (ExtractMarkedFragment(text) is { } marked) return marked;

        var headerEnd = Array.IndexOf(bytes, (byte)'<');
        var header = Encoding.ASCII.GetString(bytes, 0, headerEnd < 0 ? Math.Min(bytes.Length, 1024) : Math.Min(headerEnd, 1024));
        if (ReadHeaderOffset(header, "StartFragment:") is { } start
            && ReadHeaderOffset(header, "EndFragment:") is { } end
            && start > 0 && start < end && end <= bytes.Length
            && headerEnd >= 0 && start >= headerEnd
            && bytes[start - 1] == (byte)'>'
            && (end == bytes.Length || bytes[end] == (byte)'<'))
        {
            return ComposerRichPaste.DecodeClipboardValue(bytes[start..end], ansi);
        }
        return null;
    }

    private static int? ReadHeaderOffset(string header, string key)
    {
        var at = header.IndexOf(key, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return null;
        at += key.Length;
        var end = at;
        while (end < header.Length && char.IsAsciiDigit(header[end])) end++;
        return end > at && int.TryParse(header.AsSpan(at, end - at), out var value) ? value : null;
    }

    /// <summary>
    /// The URL to write for an <c>href</c>, or null when the link must not be kept: only absolute <c>http</c>, <c>https</c> and
    /// <c>mailto</c> addresses pass (so not <c>javascript:</c>, <c>data:</c>, <c>file:</c>, relative or fragment links).
    /// Characters that would end a Markdown link destination early are percent-encoded.
    /// </summary>
    public static string? SanitizeUrl(string? href)
    {
        if (string.IsNullOrWhiteSpace(href)) return null;
        var cleaned = new StringBuilder(href.Length);
        foreach (var ch in href.Trim())
        {
            // Browsers ignore tabs and line breaks inside a URL; "jav\tascript:" must not slip past the scheme check.
            if (ch is '\t' or '\r' or '\n' or '\0') continue;
            cleaned.Append(ch);
        }
        if (cleaned.Length is 0 or > MaxUrlChars) return null;
        var url = cleaned.ToString();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme is not ("http" or "https" or "mailto")) return null;
        if (uri.Scheme != "mailto" && string.IsNullOrEmpty(uri.Host)) return null;

        var encoded = new StringBuilder(url.Length);
        foreach (var ch in url)
        {
            if (ch <= ' ' || ch == '\u007f' || ch is '(' or ')' or '<' or '>' or '"' or '\\' or '`')
            {
                encoded.Append('%').Append(((int)ch).ToString("X2"));
            }
            else
            {
                encoded.Append(ch);
            }
        }
        return encoded.ToString();
    }

    /// <summary>Whether a link's visible text already is its URL (ignoring the scheme, <c>mailto:</c> and a trailing slash).</summary>
    internal static bool TextIsUrl(string text, string url)
    {
        static string Normalize(string value)
        {
            value = value.Trim();
            foreach (var prefix in (ReadOnlySpan<string>)["https://", "http://", "mailto:"])
            {
                if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    value = value[prefix.Length..];
                    break;
                }
            }
            return value.TrimEnd('/');
        }

        var decodedUrl = Uri.UnescapeDataString(url);
        return string.Equals(Normalize(text), Normalize(decodedUrl), StringComparison.OrdinalIgnoreCase)
            || string.Equals(Normalize(text), Normalize(url), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Thrown inside the converter when the input is nested too deeply or would produce too much output.</summary>
    private sealed class ConversionLimitException : Exception;

    private sealed class Converter(string html, CancellationToken cancellationToken)
    {
        private readonly StringBuilder _out = new();
        private readonly Stack<ListContext> _lists = new();
        private readonly Stack<LinkFrame?> _anchors = new();
        private readonly Stack<int> _codeStarts = new();
        private int _pos;
        private int _preDepth;
        private int _preStart = -1;
        private bool _pendingSpace;

        public int WrappedLinks { get; private set; }

        private int _openLinks;

        // Only one link frame is ever real at a time (links inside a link are plain text), so a counter answers "inside a link?" in O(1).
        private bool InLink => _openLinks > 0;

        public string Run()
        {
            var length = html.Length;
            var steps = 0;
            while (_pos < length)
            {
                if (_out.Length > MaxOutputChars) throw new ConversionLimitException();
                if ((++steps & 0xFF) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (html[_pos] != '<')
                {
                    var next = html.IndexOf('<', _pos);
                    if (next < 0) next = length;
                    Text(WebUtility.HtmlDecode(html[_pos..next]));
                    _pos = next;
                    continue;
                }
                ReadMarkup();
            }
            while (_anchors.Count > 0) CloseAnchor();
            if (_preDepth > 0) ClosePre();

            var text = _out.ToString().Replace("\r\n", "\n");
            return text.Trim('\n', ' ');
        }

        private void ReadMarkup()
        {
            if (string.CompareOrdinal(html, _pos, "<!--", 0, 4) == 0)
            {
                var end = html.IndexOf("-->", _pos + 4, StringComparison.Ordinal);
                _pos = end < 0 ? html.Length : end + 3;
                return;
            }
            if (string.CompareOrdinal(html, _pos, "<![CDATA[", 0, 9) == 0)
            {
                var end = html.IndexOf("]]>", _pos + 9, StringComparison.Ordinal);
                _pos = end < 0 ? html.Length : end + 3;
                return;
            }
            if (_pos + 1 < html.Length && html[_pos + 1] is '!' or '?')
            {
                var end = html.IndexOf('>', _pos);
                _pos = end < 0 ? html.Length : end + 1;
                return;
            }

            var closing = _pos + 1 < html.Length && html[_pos + 1] == '/';
            var nameStart = _pos + (closing ? 2 : 1);
            if (nameStart >= html.Length || !char.IsAsciiLetter(html[nameStart]))
            {
                // A lone "<" that does not open a tag is ordinary text.
                Text("<");
                _pos++;
                return;
            }

            var nameEnd = nameStart;
            while (nameEnd < html.Length && (char.IsAsciiLetterOrDigit(html[nameEnd]) || html[nameEnd] is ':' or '-')) nameEnd++;
            var name = html[nameStart..nameEnd].ToLowerInvariant();
            var attributes = ReadAttributes(nameEnd, out var tagEnd);
            _pos = tagEnd;

            if (closing) EndTag(name);
            else StartTag(name, attributes);
        }

        /// <summary>Reads attributes up to the closing <c>&gt;</c> (quotes respected) and leaves <paramref name="tagEnd"/> just past it.</summary>
        private Dictionary<string, string> ReadAttributes(int index, out int tagEnd)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var length = html.Length;
            while (index < length)
            {
                var ch = html[index];
                if (ch == '>')
                {
                    tagEnd = index + 1;
                    return result;
                }
                if (char.IsWhiteSpace(ch) || ch == '/')
                {
                    index++;
                    continue;
                }

                var nameStart = index;
                while (index < length && !char.IsWhiteSpace(html[index]) && html[index] is not ('=' or '>' or '/')) index++;
                var attrName = html[nameStart..index];
                while (index < length && char.IsWhiteSpace(html[index])) index++;
                var value = "";
                if (index < length && html[index] == '=')
                {
                    index++;
                    while (index < length && char.IsWhiteSpace(html[index])) index++;
                    if (index < length && html[index] is '"' or '\'')
                    {
                        var quote = html[index++];
                        var close = html.IndexOf(quote, index);
                        if (close < 0) close = length;
                        value = html[index..close];
                        index = Math.Min(close + 1, length);
                    }
                    else
                    {
                        var valueStart = index;
                        while (index < length && !char.IsWhiteSpace(html[index]) && html[index] != '>') index++;
                        value = html[valueStart..index];
                    }
                }
                if (attrName.Length > 0 && !result.ContainsKey(attrName)) result[attrName] = WebUtility.HtmlDecode(value);
            }
            tagEnd = length;
            return result;
        }

        private void StartTag(string name, Dictionary<string, string> attributes)
        {
            if (name is "script" or "style")
            {
                SkipRawText(name);
                return;
            }
            if (SkippedTags.Contains(name))
            {
                SkipElement(name);
                return;
            }

            switch (name)
            {
                case "a":
                    OpenAnchor(attributes);
                    return;
                case "br":
                    LineBreak();
                    return;
                case "img":
                    if (InLink && attributes.TryGetValue("alt", out var alt)) Text(alt);
                    return;
                case "pre":
                    OpenPre();
                    return;
                case "code":
                    OpenCode();
                    return;
                case "ul" or "ol":
                    if (_lists.Count >= MaxListDepth) throw new ConversionLimitException();
                    Block(_lists.Count == 0 ? 2 : 1);
                    _lists.Push(new ListContext(name == "ol"));
                    return;
                case "li":
                    OpenListItem();
                    return;
                case "td" or "th":
                    _pendingSpace = true;
                    return;
            }

            if (ParagraphTags.Contains(name)) Block(2);
            else if (LineTags.Contains(name)) Block(1);
        }

        private void EndTag(string name)
        {
            switch (name)
            {
                case "a":
                    CloseAnchor();
                    return;
                case "pre":
                    ClosePre();
                    return;
                case "code":
                    CloseCode();
                    return;
                case "ul" or "ol":
                    if (_lists.Count > 0) _lists.Pop();
                    Block(_lists.Count == 0 ? 2 : 1);
                    return;
                case "li":
                    Block(1);
                    return;
            }

            if (VoidTags.Contains(name)) return;
            if (ParagraphTags.Contains(name)) Block(2);
            else if (LineTags.Contains(name)) Block(1);
        }

        /// <summary>Skips the body of <c>script</c>/<c>style</c>: raw text up to the closing tag, whatever it contains.</summary>
        private void SkipRawText(string name)
        {
            var end = html.IndexOf("</" + name, _pos, StringComparison.OrdinalIgnoreCase);
            if (end < 0)
            {
                _pos = html.Length;
                return;
            }
            var close = html.IndexOf('>', end);
            _pos = close < 0 ? html.Length : close + 1;
        }

        /// <summary>Skips an element and everything in it (<c>head</c>, <c>svg</c>…), counting nested elements of the same name.</summary>
        private void SkipElement(string name)
        {
            var depth = 1;
            while (_pos < html.Length && depth > 0)
            {
                var next = html.IndexOf('<', _pos);
                if (next < 0)
                {
                    _pos = html.Length;
                    return;
                }
                _pos = next;
                if (string.CompareOrdinal(html, _pos, "<!--", 0, 4) == 0)
                {
                    var end = html.IndexOf("-->", _pos + 4, StringComparison.Ordinal);
                    _pos = end < 0 ? html.Length : end + 3;
                    continue;
                }
                var closing = _pos + 1 < html.Length && html[_pos + 1] == '/';
                var nameStart = _pos + (closing ? 2 : 1);
                var nameEnd = nameStart;
                while (nameEnd < html.Length && (char.IsAsciiLetterOrDigit(html[nameEnd]) || html[nameEnd] is ':' or '-')) nameEnd++;
                var found = html[nameStart..nameEnd];
                ReadAttributes(nameEnd, out var tagEnd);
                _pos = tagEnd;
                if (!string.Equals(found, name, StringComparison.OrdinalIgnoreCase)) continue;
                depth += closing ? -1 : 1;
            }
        }

        // ---- links ----

        private void OpenAnchor(Dictionary<string, string> attributes)
        {
            // Links inside code blocks, and links inside a link, are just text.
            if (_preDepth > 0 || InLink || !attributes.TryGetValue("href", out var href) || SanitizeUrl(href) is not { } url)
            {
                _anchors.Push(null);
                return;
            }
            FlushSpace();
            _openLinks++;
            _anchors.Push(new LinkFrame(url, _out.Length));
        }

        private void CloseAnchor()
        {
            if (_anchors.Count == 0) return;
            if (_anchors.Pop() is not { } frame) return;
            _openLinks--;

            var start = Math.Min(frame.Start, _out.Length);
            var raw = _out.ToString(start, _out.Length - start);
            var text = raw.Trim();
            // The spaces around the link text belong to the sentence, not to the link.
            var spaceBefore = raw.Length > 0 && raw[0] == ' ';
            var spaceAfter = raw.Length > 0 && raw[^1] == ' ' || _pendingSpace;
            _out.Length = start;
            _pendingSpace = spaceBefore;
            FlushSpace();
            if (text.Length == 0 || TextIsUrl(text, frame.Url))
            {
                _out.Append(frame.Url);
            }
            else
            {
                _out.Append('[').Append(text).Append("](").Append(frame.Url).Append(')');
                WrappedLinks++;
            }
            _pendingSpace = spaceAfter;
        }

        // ---- code ----

        private void OpenCode()
        {
            if (_preDepth > 0) return;
            if (_codeStarts.Count >= MaxCodeDepth) throw new ConversionLimitException();
            FlushSpace();
            _out.Append('`');
            _codeStarts.Push(_out.Length);
        }

        private void CloseCode()
        {
            if (_preDepth > 0 || _codeStarts.Count == 0) return;
            var start = _codeStarts.Pop();
            if (start > _out.Length) return;
            var body = _out.ToString(start, _out.Length - start);
            if (body.Length == 0 || body.Contains('`') || body.Contains('\n'))
            {
                // Nothing to wrap, or it would not survive as an inline code span: keep the text, drop the opening marker.
                _out.Remove(start - 1, 1);
                return;
            }
            _out.Append('`');
        }

        private void OpenPre()
        {
            if (_preDepth > 0)
            {
                _preDepth++;
                return;
            }
            Block(2);
            _preDepth = 1;
            _preStart = _out.Length;
        }

        private void ClosePre()
        {
            if (_preDepth == 0 || --_preDepth > 0) return;
            var body = _out.ToString(_preStart, _out.Length - _preStart).Trim('\n');
            _out.Length = _preStart;
            _preStart = -1;
            _pendingSpace = false;
            if (body.Trim().Length == 0) return;

            var longestRun = 0;
            var run = 0;
            foreach (var ch in body)
            {
                run = ch == '`' ? run + 1 : 0;
                longestRun = Math.Max(longestRun, run);
            }
            var fence = new string('`', Math.Max(3, longestRun + 1));
            _out.Append(fence).Append('\n').Append(body).Append('\n').Append(fence);
            Block(2);
        }

        // ---- lists ----

        private void OpenListItem()
        {
            Block(1);
            var depth = Math.Max(_lists.Count, 1);
            var marker = "- ";
            if (_lists.Count > 0 && _lists.Peek() is { } list)
            {
                list.Counter++;
                if (list.Ordered) marker = list.Counter + ". ";
            }
            _out.Append(' ', (depth - 1) * 2).Append(marker);
            _pendingSpace = false;
        }

        // ---- text and layout ----

        private void Text(string text)
        {
            if (text.Length == 0) return;
            if (_preDepth > 0)
            {
                _out.Append(text.Replace("\r\n", "\n").Replace('\r', '\n'));
                return;
            }

            var inLink = InLink;
            for (var i = 0; i < text.Length; i++)
            {
                var ch = text[i];
                if (char.IsWhiteSpace(ch) || ch is ' ' or '​')
                {
                    if (ch != '​') _pendingSpace = true;
                    continue;
                }
                FlushSpace();
                if (ch == '<' && i + 1 < text.Length && (char.IsAsciiLetter(text[i + 1]) || text[i + 1] is '/' or '!' or '?'))
                {
                    // Text that merely looks like a tag stays text: Markdown would otherwise take it as raw HTML.
                    _out.Append('\\');
                }
                else if (inLink && ch is '[' or ']' or '\\')
                {
                    _out.Append('\\');
                }
                _out.Append(ch);
            }
        }

        private void FlushSpace()
        {
            if (!_pendingSpace) return;
            _pendingSpace = false;
            if (_out.Length > 0 && _out[^1] is not ('\n' or ' ')) _out.Append(' ');
        }

        private void LineBreak()
        {
            if (_preDepth > 0)
            {
                _out.Append('\n');
                return;
            }
            if (InLink)
            {
                _pendingSpace = true;
                return;
            }
            TrimTrailingSpaces();
            _out.Append('\n');
            _pendingSpace = false;
        }

        /// <summary>Makes sure the output ends with <paramref name="breaks"/> line breaks (1 = new line, 2 = blank line); nothing at the start.</summary>
        private void Block(int breaks)
        {
            _pendingSpace = false;
            if (_out.Length == 0 || _preDepth > 0) return;
            if (InLink)
            {
                _pendingSpace = true;
                return;
            }
            TrimTrailingSpaces();
            var trailing = 0;
            for (var i = _out.Length - 1; i >= 0 && trailing < breaks && _out[i] == '\n'; i--) trailing++;
            for (; trailing < breaks; trailing++) _out.Append('\n');
        }

        private void TrimTrailingSpaces()
        {
            var end = _out.Length;
            while (end > 0 && _out[end - 1] == ' ') end--;
            _out.Length = end;
        }

        private sealed record LinkFrame(string Url, int Start);

        private sealed class ListContext(bool ordered)
        {
            public bool Ordered { get; } = ordered;
            public int Counter { get; set; }
        }
    }
}
