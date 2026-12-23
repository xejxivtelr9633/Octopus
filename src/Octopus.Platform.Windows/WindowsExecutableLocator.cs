namespace Octopus.Platform.Windows;

/// <summary>
/// Finds executables the way cmd does: each PATH directory, trying every PATHEXT extension unless the name already
/// has one. Caches the parsed and deduplicated directory list for the most recent PATH string so concurrent
/// agent scans do not re-split PATH on every probe.
/// </summary>
public sealed class WindowsExecutableLocator : IExecutableLocator
{
    private const string DefaultPathExt = ".COM;.EXE;.BAT;.CMD";

    private sealed class CachedPathDirs(string raw, string[] directories)
    {
        public string Raw { get; } = raw;
        public string[] Directories { get; } = directories;
    }

    private readonly string[] _extensions;
    private volatile CachedPathDirs? _cachedPath;

    public WindowsExecutableLocator(string? pathExt = null)
    {
        pathExt ??= Environment.GetEnvironmentVariable("PATHEXT");
        if (string.IsNullOrWhiteSpace(pathExt)) pathExt = DefaultPathExt;
        _extensions = pathExt.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public IReadOnlyList<string> FindAll(string name, string? pathVariable)
    {
        if (string.IsNullOrEmpty(name)) return [];
        var names = NamesToTry(name);

        var result = new List<string>();
        HashSet<string>? seen = null;
        if (name.AsSpan().IndexOfAny('\\', '/') >= 0)
        {
            ProbeDirectory("", names, result, ref seen);
            return result;
        }

        var directories = GetDirectories(pathVariable);
        for (var i = 0; i < directories.Length; i++)
        {
            ProbeDirectory(directories[i], names, result, ref seen);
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

        var parts = pathVariable.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        List<string> list = [with(capacity: parts.Length)];
        HashSet<string> dedup = [with(StringComparer.OrdinalIgnoreCase)];
        for (var i = 0; i < parts.Length; i++)
        {
            var dir = parts[i].Trim('"');
            if (dir.Length > 0 && dedup.Add(dir.TrimEnd('\\', '/')))
            {
                list.Add(dir);
            }
        }
        var dirs = list.Count == 0 ? [] : list.ToArray();
        _cachedPath = new CachedPathDirs(pathVariable, dirs);
        return dirs;
    }

    private static void ProbeDirectory(string directory, string[] names, List<string> result, ref HashSet<string>? seen)
    {
        for (var i = 0; i < names.Length; i++)
        {
            var candidateName = names[i];
            string candidate;
            try { candidate = directory.Length == 0 ? Path.GetFullPath(candidateName) : Path.Combine(directory, candidateName); }
            catch (ArgumentException) { continue; }
            if (!File.Exists(candidate)) continue;
            seen ??= [with(StringComparer.OrdinalIgnoreCase)];
            if (seen.Add(Path.GetFullPath(candidate)))
                result.Add(candidate);
        }
    }

    private string[] NamesToTry(string name)
    {
        var extension = Path.GetExtension(name);
        if (extension.Length > 0)
        {
            for (var i = 0; i < _extensions.Length; i++)
            {
                if (string.Equals(_extensions[i], extension, StringComparison.OrdinalIgnoreCase))
                    return [name];
            }
        }
        var candidates = new string[_extensions.Length];
        for (var i = 0; i < _extensions.Length; i++)
        {
            candidates[i] = string.Concat(name, _extensions[i]);
        }
        return candidates;
    }
}
