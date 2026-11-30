using System.Buffers;

namespace Octopus.Core.Agents;

/// <summary>
/// Matches an effective launch executable against the names an agent definition expects. Used before a private MCP
/// route is inferred, so a profile command that replaces the agent with another program gets no attachment.
/// </summary>
public static class AgentExecutables
{
    private static readonly SearchValues<char> PathSeparators = SearchValues.Create("/\\");

    public static bool IsRecognized(AgentDefinition? definition, string? effectiveExecutable)
    {
        if (string.IsNullOrWhiteSpace(effectiveExecutable)
            || definition?.Detect?.Executables is not { Count: > 0 } executables)
        {
            return false;
        }

        var name = FileName(effectiveExecutable.Trim());
        if (name.Length == 0)
        {
            return false;
        }
        var stem = WithoutKnownExtension(name);
        foreach (var expected in executables)
        {
            if (string.IsNullOrWhiteSpace(expected))
            {
                continue;
            }
            var expectedName = FileName(expected.Trim());
            if (expectedName.Length == 0)
            {
                continue;
            }
            if (string.Equals(name, expectedName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (string.Equals(stem, WithoutKnownExtension(expectedName), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// True when an explicit profile command names the same file the scanner probed, so that the probe's version is
    /// evidence for the executable this launch will run. A bare name is not enough: PATH may resolve another program
    /// with that name, so a route with a minimum version fails closed rather than borrowing the probed file's version.
    /// </summary>
    public static bool IsSameExecutable(string? scannedPath, string? effectiveExecutable)
    {
        if (string.IsNullOrWhiteSpace(scannedPath) || string.IsNullOrWhiteSpace(effectiveExecutable))
        {
            return false;
        }

        var candidate = effectiveExecutable.Trim();
        if (!candidate.Contains('/') && !candidate.Contains('\\'))
        {
            return false;
        }

        try
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(CanonicalPath(scannedPath.Trim()), CanonicalPath(candidate), comparison);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>True for a name the shell must resolve through PATH, with no directory part of its own.</summary>
    public static bool IsBareName(string? executable) =>
        !string.IsNullOrWhiteSpace(executable)
        && !Path.IsPathRooted(executable)
        && !executable.Contains('/')
        && !executable.Contains('\\');

    /// <summary>
    /// Resolves the file a terminal child will actually start: an absolute path as written, a relative path against the
    /// child's working directory, and a bare name against the child's PATH (relative PATH entries also use that
    /// directory). Returns null when the name cannot be resolved, so a version floor fails closed.
    /// </summary>
    public static string? ResolveLaunchExecutable(
        string? executable,
        string? workingDirectory,
        IReadOnlyDictionary<string, string>? environment)
    {
        if (string.IsNullOrWhiteSpace(executable))
        {
            return null;
        }

        var name = executable.Trim();

        try
        {
            var baseDirectory = Path.GetFullPath(string.IsNullOrWhiteSpace(workingDirectory)
                ? Directory.GetCurrentDirectory()
                : workingDirectory);

            if (Path.IsPathRooted(name) || name.Contains('/') || name.Contains('\\'))
            {
                return ExistingCanonicalPath(Path.IsPathRooted(name) ? name : Path.Combine(baseDirectory, name));
            }

            var path = EnvironmentValue(environment, "PATH") ?? Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrWhiteSpace(path))
            {
                return null;
            }

            var extensions = OperatingSystem.IsWindows() ? WindowsExtensions(environment) : [""];
            foreach (var rawDirectory in path.Split(Path.PathSeparator, StringSplitOptions.TrimEntries))
            {
                var directory = rawDirectory.Trim('"');
                if (directory.Length == 0)
                {
                    directory = baseDirectory;
                }
                else if (!Path.IsPathRooted(directory))
                {
                    directory = Path.Combine(baseDirectory, directory);
                }

                foreach (var extension in extensions)
                {
                    var candidate = Path.Combine(directory, name + extension);
                    if (IsExecutableFile(candidate))
                    {
                        return CanonicalPath(candidate);
                    }
                }
            }
            return null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? ExistingCanonicalPath(string path)
    {
        var canonical = CanonicalPath(path);
        return File.Exists(canonical) ? canonical : null;
    }

    private static string? EnvironmentValue(IReadOnlyDictionary<string, string>? environment, string name)
    {
        if (environment is null)
        {
            return null;
        }
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var (key, value) in environment)
        {
            if (string.Equals(key, name, comparison))
            {
                return value;
            }
        }
        return null;
    }

    private static string[] WindowsExtensions(IReadOnlyDictionary<string, string>? environment)
    {
        var configured = EnvironmentValue(environment, "PATHEXT") ?? Environment.GetEnvironmentVariable("PATHEXT");
        var extensions = (configured ?? ".COM;.EXE;.BAT;.CMD")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(extension => extension.StartsWith('.'))
            .ToList();
        // An exact, extensionless name is tried before the PATHEXT alternatives.
        extensions.Insert(0, "");
        return [.. extensions];
    }

    /// <summary>The shell skips a PATH entry it cannot execute; match that before calling the file the child's target.</summary>
    private static bool IsExecutableFile(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }
        if (OperatingSystem.IsWindows())
        {
            return true;
        }
        try
        {
            const UnixFileMode anyExecute =
                UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            return (File.GetUnixFileMode(path) & anyExecute) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static string CanonicalPath(string path)
    {
        var full = Path.GetFullPath(path);
        try
        {
            return File.ResolveLinkTarget(full, returnFinalTarget: true)?.FullName ?? full;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return full;
        }
    }

    /// <summary>Last path segment, for either slash spelling. A profile command may name a Windows path on any OS.</summary>
    private static string FileName(string path)
    {
        var slash = path.AsSpan().LastIndexOfAny(PathSeparators);
        return slash >= 0 ? path[(slash + 1)..] : path;
    }

    /// <summary>Drops only executable extensions; a renamed wrapper such as <c>claude.sh</c> stays a different program.</summary>
    private static string WithoutKnownExtension(string name)
    {
        var dot = name.LastIndexOf('.');
        if (dot <= 0)
        {
            return name;
        }
        return name[(dot + 1)..].ToLowerInvariant() switch
        {
            "exe" or "cmd" or "bat" or "com" or "ps1" => name[..dot],
            _ => name,
        };
    }
}
