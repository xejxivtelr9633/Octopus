namespace Octopus.App.Plugins;

/// <summary>The host-only, validated location of a package-local animation.</summary>
internal sealed record ThemeMascotAsset(string Path, DateTime LastWriteTimeUtc)
{
    internal const int MaxBytes = 1024 * 1024;

    internal static ThemeMascotAsset? Resolve(string packageDirectory, string themePath, string relativePath, out string? warning)
    {
        warning = null;
        try
        {
            if (System.IO.Path.IsPathRooted(relativePath)
                || !string.Equals(System.IO.Path.GetExtension(relativePath), ".json", StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("lottie must be a relative .json path");
            }

            var root = RealPath(packageDirectory);
            var candidate = System.IO.Path.GetFullPath(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(themePath)!, relativePath));
            // Check both the lexical path and every symlink (including directory symlinks).
            if (!IsInside(candidate, System.IO.Path.GetFullPath(packageDirectory)))
                throw new IOException("lottie is outside the plugin package");
            var resolved = RealPath(candidate);
            if (!IsInside(resolved, root)) throw new IOException("lottie resolves outside the plugin package");
            var file = new FileInfo(resolved);
            if (!file.Exists) throw new IOException("lottie file does not exist");
            if (file.Length > MaxBytes) throw new IOException("lottie file is larger than 1 MiB");
            return new ThemeMascotAsset(resolved, file.LastWriteTimeUtc);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            warning = e.Message;
            return null;
        }
    }

    private static bool IsInside(string path, string root) =>
        path.StartsWith(System.IO.Path.TrimEndingDirectorySeparator(root) + System.IO.Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string RealPath(string path, int depth = 0)
    {
        if (depth > 40) throw new IOException("too many lottie symlinks");
        var full = System.IO.Path.GetFullPath(path);
        var current = System.IO.Path.GetPathRoot(full)!;
        foreach (var part in full[current.Length..].Split(System.IO.Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = System.IO.Path.Combine(current, part);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.LinkTarget is not null)
            {
                var target = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? throw new IOException("broken lottie symlink");
                current = RealPath(target, depth + 1);
            }
        }
        return current;
    }
}
