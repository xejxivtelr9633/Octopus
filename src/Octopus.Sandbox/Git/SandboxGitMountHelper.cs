using Octopus.Core.Sandboxes;
using Octopus.Sandbox.Security;

namespace Octopus.Sandbox.Git;

/// <summary>
/// Resolves Git worktree metadata mounts so <c>git status / diff / commit</c> work cleanly inside local containers
/// when <see cref="SandboxGitMountMode.WorktreeGitEnabled"/> is selected, or stays isolated on the host under
/// <see cref="SandboxGitMountMode.HostGitOnly"/>.
/// </summary>
public static class SandboxGitMountHelper
{
    /// <summary>
    /// Computes any extra bind mounts needed for Git inside a local container for <paramref name="workingDirectory"/>.
    /// For a Git worktree, the <c>.git</c> file contains <c>gitdir: &lt;mainRepo&gt;/.git/worktrees/&lt;name&gt;</c>.
    /// Mounting the main <c>.git</c> directory at its identical absolute POSIX path allows Git inside the container to
    /// resolve the worktree pointer without exposing any other host files outside <c>.git</c>.
    /// </summary>
    public static IReadOnlyList<SandboxBindMount> ResolveWorktreeGitMounts(
        string workingDirectory,
        SandboxGitMountMode mode)
    {
        if (mode == SandboxGitMountMode.HostGitOnly || string.IsNullOrWhiteSpace(workingDirectory))
        {
            return [];
        }

        var dotGitPath = Path.Combine(workingDirectory, ".git");
        if (!File.Exists(dotGitPath) || SandboxSecurityBuilder.IsReparsePoint(dotGitPath))
        {
            // Regular repository (.git is a directory inside workingDirectory), symlinked .git file, or non-git folder.
            return [];
        }

        var gitDir = TryReadGitDirPointer(dotGitPath, workingDirectory);
        if (string.IsNullOrWhiteSpace(gitDir))
        {
            return [];
        }

        // A worktree gitdir lives at <mainRepo>/.git/worktrees/<name>; its commondir must resolve back to <mainRepo>/.git.
        var commonGitDir = ResolveCommonGitDir(gitDir);
        if (string.IsNullOrWhiteSpace(commonGitDir) || !Directory.Exists(commonGitDir))
        {
            return [];
        }

        var containerPath = ToContainerPosixPath(commonGitDir);
        return [new SandboxBindMount(commonGitDir, containerPath, ReadOnly: false)];
    }

    internal static string? TryReadGitDirPointer(string dotGitFilePath, string baseDirectory)
    {
        try
        {
            foreach (var rawLine in File.ReadLines(dotGitFilePath))
            {
                var line = rawLine.Trim();
                if (!line.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var target = line["gitdir:".Length..].Trim();
                if (target.Length == 0)
                {
                    return null;
                }

                var resolved = Path.IsPathFullyQualified(target)
                    ? Path.GetFullPath(target)
                    : Path.GetFullPath(Path.Combine(baseDirectory, target));
                return Path.TrimEndingDirectorySeparator(resolved);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        return null;
    }

    internal static string? ResolveCommonGitDir(string gitDir)
    {
        if (string.IsNullOrWhiteSpace(gitDir))
        {
            return null;
        }

        string normalizedGitDir;
        string canonicalGitDir;
        try
        {
            normalizedGitDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(gitDir));
            if (!Directory.Exists(normalizedGitDir) || SandboxSecurityBuilder.IsReparsePoint(normalizedGitDir))
            {
                return null;
            }

            canonicalGitDir = SandboxSecurityBuilder.ResolveCanonicalPath(normalizedGitDir);
            if (!Directory.Exists(canonicalGitDir))
            {
                return null;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        // Semantic validation: gitdir must live at <repo>/.git/worktrees/<name> without symlink escapes.
        var worktreesDir = Directory.GetParent(normalizedGitDir);
        var repoGitDir = worktreesDir?.Parent;
        var canonicalWorktreesDir = Directory.GetParent(canonicalGitDir);
        var canonicalRepoGitDir = canonicalWorktreesDir?.Parent;

        if (worktreesDir is null
            || repoGitDir is null
            || canonicalWorktreesDir is null
            || canonicalRepoGitDir is null
            || !string.Equals(worktreesDir.Name, "worktrees", StringComparison.Ordinal)
            || !string.Equals(repoGitDir.Name, ".git", StringComparison.Ordinal)
            || !string.Equals(canonicalWorktreesDir.Name, "worktrees", StringComparison.Ordinal)
            || !string.Equals(canonicalRepoGitDir.Name, ".git", StringComparison.Ordinal)
            || SandboxSecurityBuilder.IsReparsePoint(worktreesDir.FullName)
            || SandboxSecurityBuilder.IsReparsePoint(repoGitDir.FullName)
            || SandboxSecurityBuilder.IsReparsePoint(canonicalWorktreesDir.FullName)
            || SandboxSecurityBuilder.IsReparsePoint(canonicalRepoGitDir.FullName))
        {
            return null;
        }

        // Require a real commondir file inside gitdir that resolves back to the same <repo>/.git directory.
        var commondirFile = Path.Combine(canonicalGitDir, "commondir");
        if (!File.Exists(commondirFile) || SandboxSecurityBuilder.IsReparsePoint(commondirFile))
        {
            return null;
        }

        try
        {
            var relative = File.ReadAllText(commondirFile).Trim();
            if (string.IsNullOrWhiteSpace(relative))
            {
                return null;
            }

            var resolvedCommon = Path.TrimEndingDirectorySeparator(
                Path.IsPathFullyQualified(relative)
                    ? Path.GetFullPath(relative)
                    : Path.GetFullPath(Path.Combine(normalizedGitDir, relative)));

            if (!Directory.Exists(resolvedCommon) || SandboxSecurityBuilder.IsReparsePoint(resolvedCommon))
            {
                return null;
            }

            var canonicalCommon = SandboxSecurityBuilder.ResolveCanonicalPath(resolvedCommon);
            if (!Directory.Exists(canonicalCommon))
            {
                return null;
            }

            if (!SandboxSecurityBuilder.ArePathsEqual(canonicalCommon, canonicalRepoGitDir.FullName)
                || !SandboxSecurityBuilder.ArePathsEqual(resolvedCommon, repoGitDir.FullName))
            {
                return null;
            }

            if (SandboxSecurityBuilder.IsSensitiveHostPath(canonicalCommon))
            {
                return null;
            }

            return resolvedCommon;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static string ToContainerPosixPath(string hostPath)
    {
        var normalized = hostPath.Replace('\\', '/');
        if (normalized.Length >= 2 && normalized[1] == ':')
        {
            // Windows drive path (e.g. C:/repo/.git -> /mnt/c/repo/.git).
            var drive = char.ToLowerInvariant(normalized[0]);
            return $"/mnt/{drive}{normalized[2..]}";
        }
        return normalized.StartsWith('/') ? normalized : "/" + normalized;
    }
}
