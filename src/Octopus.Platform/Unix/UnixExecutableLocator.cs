namespace Octopus.Platform.Unix;

/// <summary>
/// Lists every executable of a given name along PATH. All matches are returned because the first one may be a
/// stale shim; duplicates are folded by real path so that a symlinked directory on PATH does not list a file twice.
/// </summary>
public sealed class UnixExecutableLocator : IExecutableLocator
{
    private sealed class CachedPathDirs(string raw, string[] directories)
    {
        public string Raw { get; } = raw;
        public string[] Directories { get; } = directories;
    }

    private volatile CachedPathDirs? _cachedPath;

    public IReadOnlyList<string> FindAll(string name, string? pathVariable)
    {
        if (string.IsNullOrEmpty(name)) return [];
        if (name.Contains('/'))
            return UnixFile.IsExecutableFile(name) ? [Path.GetFullPath(name)] : [];

        var directories = GetDirectories(pathVariable);
        if (directories.Length == 0) return [];

        var result = new List<string>();
        HashSet<string>? seen = null;
        for (var i = 0; i < directories.Length; i++)
        {
            string candidate;
            try { candidate = Path.Combine(directories[i], name); }
            catch (ArgumentException) { continue; }
            if (!UnixFile.IsExecutableFile(candidate)) continue;
            seen ??= [with(StringComparer.Ordinal)];
            if (seen.Add(UnixFile.ResolveRealPath(candidate)))
                result.Add(candidate);
        }
        return result;
    }

    private string[] GetDirectories(string? pathVariable)
    {
        if (string.IsNullOrEmpty(pathVariable)) return [];
        var cached = _cachedPath;
        if (cached is not null && (ReferenceEquals(cached.Raw, pathVariable) || string.Equals(cached.Raw, pathVariable, StringComparison.Ordinal)))
        {
            return cached.Directories;
        }
        var parts = pathVariable.Split(':', StringSplitOptions.RemoveEmptyEntries);
        List<string> list = [with(capacity: parts.Length)];
        HashSet<string> dedup = [with(StringComparer.Ordinal)];
        for (var i = 0; i < parts.Length; i++)
        {
            if (dedup.Add(parts[i]))
            {
                list.Add(parts[i]);
            }
        }
        var dirs = list.Count == 0 ? [] : list.ToArray();
        _cachedPath = new CachedPathDirs(pathVariable, dirs);
        return dirs;
    }
}
