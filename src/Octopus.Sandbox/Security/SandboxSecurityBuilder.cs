using Octopus.Core.Sandboxes;

namespace Octopus.Sandbox.Security;

/// <summary>
/// Enforces sandbox isolation guardrails: blocks mounting sensitive host directories (<c>~/.ssh</c>, <c>~/.aws</c>,
/// <c>~/.octopus</c>, keychains, etc.) and filters host environment variables through an explicit allowlist.
/// </summary>
public static class SandboxSecurityBuilder
{
    private static readonly string[] SensitiveHomeSegments =
    [
        ".ssh",
        ".aws",
        ".kube",
        ".gnupg",
        ".octopus",
        ".claude",
        ".codex",
        ".gemini",
        ".config/gh",
        ".config/gcloud",
        ".azure",
        ".docker",
        "Library/Keychains",
        "AppData/Roaming/Microsoft/Credentials",
        "AppData/Local/Microsoft/Credentials",
    ];

    private static readonly string[] SensitiveSystemPrefixes =
    [
        "/etc",
        "/private/etc",
        "/var/run/docker.sock",
        "/private/var/run/docker.sock",
        "/run/docker.sock",
    ];

    private static readonly HashSet<string> SafeDefaultHostEnvKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "TERM",
        "COLORTERM",
        "LANG",
        "LC_ALL",
        "TZ",
    };

    /// <summary>Returns true when <paramref name="hostPath"/> points to or inside a sensitive credential/system path.</summary>
    public static bool IsSensitiveHostPath(string hostPath, string? homeDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(hostPath))
        {
            return true;
        }

        var rawHome = string.IsNullOrWhiteSpace(homeDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : homeDirectory;

        string canonicalHost;
        string canonicalHome;
        try
        {
            canonicalHost = ResolveCanonicalPath(hostPath);
            canonicalHome = string.IsNullOrWhiteSpace(rawHome) ? "" : ResolveCanonicalPath(rawHome);
        }
        catch (InvalidOperationException)
        {
            // Symlink loops or unresolvable canonical paths are treated as unsafe.
            return true;
        }

        return IsNormalizedPathSensitive(NormalizeForCompare(hostPath), NormalizeForCompare(rawHome))
            || IsNormalizedPathSensitive(NormalizeForCompare(canonicalHost), NormalizeForCompare(canonicalHome));
    }

    private static bool IsNormalizedPathSensitive(string normalized, string home)
    {
        if (normalized.Length == 0)
        {
            return true;
        }

        // Reject mounting root or the entire user home directory.
        if (normalized is "/" or "c:/" or "c:")
        {
            return true;
        }

        if (!string.IsNullOrEmpty(home))
        {
            if (PathsEqual(normalized, home))
            {
                return true;
            }

            foreach (var segment in SensitiveHomeSegments)
            {
                var blocked = CombineNormalized(home, segment);
                if (IsSameOrChild(normalized, blocked))
                {
                    return true;
                }
            }
        }

        foreach (var sysPrefix in SensitiveSystemPrefixes)
        {
            if (IsSameOrChild(normalized, sysPrefix))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Builds validated mounts for a container, enforcing sensitive path blocking when enabled.</summary>
    public static IReadOnlyList<SandboxBindMount> BuildValidatedMounts(
        string workingDirectory,
        SandboxMountPolicy policy,
        IReadOnlyList<SandboxBindMount>? gitMounts = null,
        string? homeDirectory = null)
    {
        var mounts = new List<SandboxBindMount>();
        var seenContainerPaths = new HashSet<string>(StringComparer.Ordinal);

        if (policy.BlockSensitiveHostPaths && IsSensitiveHostPath(workingDirectory, homeDirectory))
        {
            throw new InvalidOperationException(
                $"Refusing to mount sensitive host directory '{workingDirectory}' into a sandbox.");
        }

        var canonicalWorkdir = ResolveMountHostPath(workingDirectory, policy.BlockSensitiveHostPaths);
        var workdir = string.IsNullOrWhiteSpace(policy.ContainerWorkdir) ? "/workspace" : policy.ContainerWorkdir.Trim();
        mounts.Add(new SandboxBindMount(canonicalWorkdir, workdir, ReadOnly: false));
        seenContainerPaths.Add(workdir);

        if (gitMounts is not null)
        {
            foreach (var mount in gitMounts)
            {
                if (policy.BlockSensitiveHostPaths && IsSensitiveHostPath(mount.HostPath, homeDirectory))
                {
                    throw new InvalidOperationException(
                        $"Refusing to mount sensitive host directory '{mount.HostPath}' into a sandbox.");
                }
                var canonicalGitHostPath = ResolveMountHostPath(mount.HostPath, policy.BlockSensitiveHostPaths);
                if (seenContainerPaths.Add(mount.ContainerPath))
                {
                    mounts.Add(mount with { HostPath = canonicalGitHostPath });
                }
            }
        }

        if (policy.ReadOnlyExtraMounts is { Count: > 0 })
        {
            foreach (var (hostPath, containerPath) in policy.ReadOnlyExtraMounts)
            {
                if (string.IsNullOrWhiteSpace(hostPath) || string.IsNullOrWhiteSpace(containerPath))
                {
                    continue;
                }
                if (policy.BlockSensitiveHostPaths && IsSensitiveHostPath(hostPath, homeDirectory))
                {
                    throw new InvalidOperationException(
                        $"Refusing to mount sensitive host directory '{hostPath}' into a sandbox.");
                }
                var canonicalExtraHostPath = ResolveMountHostPath(hostPath, policy.BlockSensitiveHostPaths);
                var target = containerPath.Trim();
                if (!target.StartsWith('/'))
                {
                    target = "/" + target;
                }
                if (seenContainerPaths.Add(target))
                {
                    mounts.Add(new SandboxBindMount(canonicalExtraHostPath, target, ReadOnly: true));
                }
            }
        }

        return mounts;
    }

    private static string ResolveMountHostPath(string hostPath, bool blockSensitiveHostPaths)
    {
        try
        {
            return ResolveCanonicalPath(hostPath);
        }
        catch (InvalidOperationException) when (!blockSensitiveHostPaths)
        {
            return Path.GetFullPath(hostPath);
        }
    }

    internal static string ResolveCanonicalPath(string path)
    {
        var trimmed = path.Trim();
        if (trimmed.Length == 0)
        {
            return "";
        }

        string current;
        try
        {
            current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return trimmed;
        }

        const int maxDepth = 40;
        for (var depth = 0; depth < maxDepth; depth++)
        {
            var root = Path.GetPathRoot(current);
            if (string.IsNullOrEmpty(root))
            {
                return current;
            }

            var relative = current[root.Length..];
            if (relative.Length == 0)
            {
                return current;
            }

            var segments = relative.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);
            var built = root;
            var redirected = false;
            for (var i = 0; i < segments.Length; i++)
            {
                built = Path.Combine(built, segments[i]);
                FileSystemInfo? target = null;
                try
                {
                    target = File.ResolveLinkTarget(built, returnFinalTarget: false);
                }
                catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
                {
                    // Remaining segments do not exist on disk; no further symlinks can exist below this point.
                    break;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // Path segment cannot be inspected; continue checking remaining segments.
                }

                if (target is not null)
                {
                    var remaining = segments.Skip(i + 1).ToArray();
                    var combined = remaining.Length > 0
                        ? Path.Combine([target.FullName, .. remaining])
                        : target.FullName;
                    current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(combined));
                    redirected = true;
                    break;
                }
            }

            if (!redirected)
            {
                return current;
            }
        }

        throw new InvalidOperationException($"Too many levels of symbolic links resolving '{path}'.");
    }

    internal static bool IsPathWithinDirectory(string candidatePath, string rootDirectory)
    {
        var canonicalCandidate = NormalizeForCompare(ResolveCanonicalPath(candidatePath));
        var canonicalRoot = NormalizeForCompare(ResolveCanonicalPath(rootDirectory));
        if (canonicalCandidate.Length == 0 || canonicalRoot.Length == 0)
        {
            return false;
        }
        return IsSameOrChild(canonicalCandidate, canonicalRoot);
    }

    internal static bool IsReparsePoint(string path)
    {
        try
        {
            if (File.ResolveLinkTarget(path, returnFinalTarget: false) is not null)
            {
                return true;
            }
            var attrs = File.GetAttributes(path);
            return attrs.HasFlag(FileAttributes.ReparsePoint);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static bool ArePathsEqual(string a, string b) =>
        PathsEqual(NormalizeForCompare(a), NormalizeForCompare(b));

    /// <summary>
    /// Filters host environment variables through the profile allowlist, merges explicit static variables,
    /// and rewrites loopback proxy URLs to <paramref name="containerHostAlias"/> when provided.
    /// </summary>
    public static Dictionary<string, string> BuildEnvironment(
        SandboxProfile profile,
        IReadOnlyDictionary<string, string>? hostEnvironment = null,
        IReadOnlyDictionary<string, string>? sessionOverrides = null,
        string? containerHostAlias = "host.docker.internal")
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["TERM"] = "xterm-256color",
            ["COLORTERM"] = "truecolor",
            ["OCTOPUS_SANDBOX"] = "1",
            ["OCTOPUS_SANDBOX_PROVIDER"] = profile.ProviderKind.ToString().ToLowerInvariant(),
        };

        var allowlist = new HashSet<string>(SafeDefaultHostEnvKeys, StringComparer.OrdinalIgnoreCase);
        foreach (var key in profile.EnvAllowlist)
        {
            if (!string.IsNullOrWhiteSpace(key))
            {
                allowlist.Add(key.Trim());
            }
        }

        if (hostEnvironment is not null)
        {
            foreach (var (key, value) in hostEnvironment)
            {
                if (allowlist.Contains(key) && value is not null)
                {
                    result[key] = value;
                }
            }
        }

        foreach (var (key, value) in profile.ExtraEnv)
        {
            if (!string.IsNullOrWhiteSpace(key))
            {
                result[key.Trim()] = value ?? "";
            }
        }

        if (sessionOverrides is not null)
        {
            foreach (var (key, value) in sessionOverrides)
            {
                if (!string.IsNullOrWhiteSpace(key) && value is not null)
                {
                    result[key.Trim()] = RewriteLoopbackForContainer(value, containerHostAlias);
                }
            }
        }

        return result;
    }

    /// <summary>Rewrites <c>http://127.0.0.1:PORT</c> or <c>http://localhost:PORT</c> URLs so containers can reach host-side local proxies.</summary>
    public static string RewriteLoopbackForContainer(string value, string? containerHostAlias)
    {
        if (string.IsNullOrWhiteSpace(value)
            || string.IsNullOrWhiteSpace(containerHostAlias)
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme is not ("http" or "https")))
        {
            return value;
        }

        if (!uri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
            && !uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return value;
        }

        var builder = new UriBuilder(uri) { Host = containerHostAlias };
        return builder.Uri.GetComponents(UriComponents.AbsoluteUri, UriFormat.Unescaped).TrimEnd('/');
    }

    private static string NormalizeForCompare(string path)
    {
        var trimmed = path.Trim();
        if (trimmed.Length == 0)
        {
            return "";
        }
        try
        {
            trimmed = Path.GetFullPath(trimmed);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // Fall back to raw trimmed string when path cannot be canonicalized.
        }
        return trimmed.Replace('\\', '/').TrimEnd('/');
    }

    private static string CombineNormalized(string root, string segment) =>
        root.TrimEnd('/') + "/" + segment.TrimStart('/');

    private static bool PathsEqual(string a, string b) =>
        string.Equals(a, b, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    private static bool IsSameOrChild(string candidate, string prefix)
    {
        var cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return candidate.Equals(prefix, cmp)
            || candidate.StartsWith(prefix + "/", cmp);
    }
}
