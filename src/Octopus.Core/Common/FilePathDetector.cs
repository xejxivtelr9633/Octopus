namespace Octopus.Core.Common;

/// <summary>A file path found in plain message text, with an optional 1-based line number.</summary>
public sealed record FilePathReference(string Token, string Path, int? Line = null);

/// <summary>
/// Recognizes file paths in plain text without relying on the UI or the file system. A bare path is not a markdown
/// link, so this is the shared first step for turning one into quick actions (copy, reveal, open).
/// </summary>
public static class FilePathDetector
{
    private static readonly char[] Delimiters =
    [
        ' ', '\t', '\r', '\n', '"', '\'', '`', '<', '>', '(', ')', '[', ']',
        '　', '，', '。', '：', '；', '！', '？', '、', '（', '）', '【', '】', '“', '”', '‘', '’', '《', '》',
    ];
    private static readonly char[] TrailingPunctuation = ['.', ',', ';', '!', '?', ')', ']', '}'];

    /// <summary>Returns the first resolved path accepted by the optional existence check.</summary>
    public static FilePathReference? FindFirst(string? text, string? workingDirectory, Func<string, bool>? exists = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        // First scan explicit Markdown links `[label](target)` so `file://` URIs and bare relative filenames
        // emitted in streaming agent output are resolved accurately (#409).
        if (FindFirstMarkdownLinkPath(text, workingDirectory, exists) is { } mdMatch)
        {
            return mdMatch;
        }

        var index = 0;
        while (index < text.Length)
        {
            while (index < text.Length && Array.IndexOf(Delimiters, text[index]) >= 0) index++;
            var start = index;
            while (index < text.Length && Array.IndexOf(Delimiters, text[index]) < 0) index++;
            if (index > start)
            {
                var token = text[start..index].TrimEnd(TrailingPunctuation);
                if (LooksLikePath(token) && TryResolve(token, workingDirectory, out var path, out var line) &&
                    (exists is null || exists(path)))
                {
                    return new FilePathReference(token, path, line);
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Resolves a single explicit link target (e.g. a hovered Markdown link URL or <c>file://</c> URI) to a local
    /// file path reference when it is not an external web/mail/anchor URL and passes <paramref name="exists"/>.
    /// </summary>
    public static FilePathReference? ResolveTarget(string? rawTarget, string? workingDirectory, Func<string, bool>? exists = null)
    {
        if (string.IsNullOrWhiteSpace(rawTarget))
        {
            return null;
        }

        var target = rawTarget.Trim();
        // Strip optional markdown title: `(path "title")` or `<path>`
        if (target.StartsWith('<') && target.EndsWith('>') && target.Length > 2)
        {
            target = target[1..^1].Trim();
        }
        else if (target.IndexOf(" \"", StringComparison.Ordinal) is > 0 and var titleIdx)
        {
            target = target[..titleIdx].Trim();
        }

        if (target.Length == 0
            || target.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || target.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || target.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
            || target.StartsWith('#'))
        {
            return null;
        }

        if (TryResolve(target, workingDirectory, out var resolvedPath, out var line)
            && (exists is null || exists(resolvedPath)))
        {
            var displayToken = Path.GetFileName(resolvedPath);
            return new FilePathReference(
                string.IsNullOrEmpty(displayToken) ? target : displayToken,
                resolvedPath,
                line);
        }

        return null;
    }

    private static FilePathReference? FindFirstMarkdownLinkPath(string text, string? workingDirectory, Func<string, bool>? exists)
    {
        var search = 0;
        while (search < text.Length)
        {
            var marker = text.IndexOf("](", search, StringComparison.Ordinal);
            if (marker < 0)
            {
                break;
            }

            var targetStart = marker + 2;
            var targetEnd = text.IndexOf(')', targetStart);
            if (targetEnd < 0)
            {
                break;
            }

            search = targetEnd + 1;
            var rawTarget = text[targetStart..targetEnd];
            if (ResolveTarget(rawTarget, workingDirectory, exists) is { } matched)
            {
                return matched;
            }
        }

        return null;
    }

    private static bool LooksLikePath(string token)
    {
        if (token.Length == 0) return false;
        if (token.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) return true;
        if (token.Contains("://", StringComparison.Ordinal)) return false;
        // "/", "//", "../", "./" are prose ("A / B") or comment markers ("// note"), not paths; they would resolve to a
        // root or the working directory, which always exist.
        if (token.All(static c => c is '/' or '\\' or '.')) return false;
        if (token.Contains('/') || token.Contains('\\')) return true;
        return token.Length > 2 && token[1] == ':' && char.IsAsciiLetter(token[0]);
    }

    private static bool TryResolve(string token, string? workingDirectory, out string path, out int? line)
    {
        path = "";
        line = null;

        if (token.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(token, UriKind.Absolute, out var fileUri)
            && fileUri.IsFile)
        {
            var localPath = fileUri.LocalPath;
            if (string.IsNullOrWhiteSpace(localPath) || IsRoot(localPath))
            {
                return false;
            }

            if (!string.IsNullOrEmpty(fileUri.Fragment))
            {
                line = ParseLineFragment(fileUri.Fragment);
            }

            path = Path.GetFullPath(localPath);
            return !IsRoot(path);
        }

        var end = token.Length;
        var hash = token.IndexOf('#');
        if (hash > 0)
        {
            line = ParseLineFragment(token[hash..]);
            end = hash;
        }

        var colon = token.LastIndexOf(':', end - 1);
        if (colon > 1 && colon + 1 < end && token[(colon + 1)..end].All(char.IsAsciiDigit))
        {
            if (!int.TryParse(token[(colon + 1)..end], out var parsed) || parsed <= 0) return false;
            line = parsed;
            end = colon;
        }
        var raw = Uri.UnescapeDataString(token[..end]);
        if (raw.Length == 0) return false;

        try
        {
            if (Path.IsPathRooted(raw))
            {
                path = Path.GetFullPath(raw);
            }
            else if (string.IsNullOrWhiteSpace(workingDirectory))
            {
                // Nothing to resolve a relative path against: the process's current directory ("/" when launched from
                // Finder) would turn "usr/bin" into "/usr/bin".
                return false;
            }
            else
            {
                path = Path.GetFullPath(Path.Combine(workingDirectory, raw));
            }
            // A filesystem root ("/", "C:\") is never the file a message points at, and it always exists.
            return !IsRoot(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static int? ParseLineFragment(string fragment)
    {
        var span = fragment.AsSpan().TrimStart('#');
        if (span.Length > 0 && (span[0] == 'L' || span[0] == 'l'))
        {
            span = span[1..];
        }

        var dash = span.IndexOf('-');
        if (dash > 0)
        {
            span = span[..dash];
        }

        return int.TryParse(span, out var parsed) && parsed > 0 ? parsed : null;
    }

    private static bool IsRoot(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath);
        return !string.IsNullOrEmpty(root)
            && string.Equals(Path.TrimEndingDirectorySeparator(fullPath), Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase);
    }
}
