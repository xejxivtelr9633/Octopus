using System.Text;
using System.Text.RegularExpressions;
using Octopus.Sandbox.Security;

namespace Octopus.Sandbox.Providers.Docker;

/// <summary>
/// Pragmatic <c>.dockerignore</c> matcher: comments, blank lines, <c>!</c> negation (last match wins),
/// <c>*</c>/<c>?</c> within a path segment, <c>**</c> across segments. A match on a directory also
/// excludes everything beneath it, mirroring how the Docker builder prunes excluded directories.
/// </summary>
internal sealed class DockerIgnoreMatcher
{
    private readonly List<(Regex Pattern, bool Negated)> _patterns = [];

    public bool HasNegations { get; private set; }

    public static DockerIgnoreMatcher? Load(string contextRoot)
    {
        var path = Path.Combine(contextRoot, ".dockerignore");
        if (!File.Exists(path) || SandboxSecurityBuilder.IsReparsePoint(path))
        {
            return null;
        }

        try
        {
            return Parse(File.ReadLines(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static DockerIgnoreMatcher Parse(IEnumerable<string> lines)
    {
        var matcher = new DockerIgnoreMatcher();
        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var negated = line.StartsWith('!');
            if (negated)
            {
                line = line[1..].TrimStart();
                matcher.HasNegations = true;
            }

            line = line.Replace('\\', '/').TrimStart('/').TrimEnd('/');
            if (line.Length == 0)
            {
                continue;
            }

            matcher._patterns.Add((Compile(line), negated));
        }
        return matcher;
    }

    /// <summary>Returns true when the root-relative slash-separated path is excluded. Last matching pattern wins.</summary>
    public bool IsExcluded(string relativeSlashPath)
    {
        var excluded = false;
        var matched = false;
        foreach (var (pattern, negated) in _patterns)
        {
            if (!pattern.IsMatch(relativeSlashPath))
            {
                continue;
            }

            matched = true;
            excluded = !negated;
        }
        return matched && excluded;
    }

    private static Regex Compile(string pattern)
    {
        var builder = new StringBuilder("^");
        var i = 0;
        while (i < pattern.Length)
        {
            if (pattern[i] == '*')
            {
                var doubleStar = i + 1 < pattern.Length && pattern[i + 1] == '*';
                if (doubleStar)
                {
                    var atStart = i == 0;
                    var followedBySlash = i + 2 < pattern.Length && pattern[i + 2] == '/';
                    if (atStart && followedBySlash)
                    {
                        builder.Append("(?:.*/)?");
                        i += 3;
                        continue;
                    }
                    builder.Append(".*");
                    i += 2;
                    continue;
                }
                builder.Append("[^/]*");
                i++;
                continue;
            }
            if (pattern[i] == '?')
            {
                builder.Append("[^/]");
                i++;
                continue;
            }
            builder.Append(Regex.Escape(pattern[i].ToString()));
            i++;
        }

        // A match on a directory excludes its whole subtree, matching Docker's prune behavior.
        builder.Append("(?:/.*)?$");
        return new Regex(builder.ToString(), RegexOptions.Compiled | RegexOptions.CultureInvariant);
    }
}
