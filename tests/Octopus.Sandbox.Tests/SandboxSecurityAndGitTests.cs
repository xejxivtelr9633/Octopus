using Octopus.Core.Sandboxes;
using Octopus.Sandbox.Git;
using Octopus.Sandbox.Security;
using Xunit;

namespace Octopus.Sandbox.Tests;

public sealed class SandboxSecurityAndGitTests
{
    [Theory]
    [InlineData(".ssh")]
    [InlineData(".aws")]
    [InlineData(".kube")]
    [InlineData(".gnupg")]
    [InlineData(".octopus")]
    [InlineData(".claude")]
    [InlineData(".codex")]
    [InlineData("Library/Keychains")]
    public void IsSensitiveHostPath_BlocksCredentialDirectories(string relativeSegment)
    {
        var home = Path.Combine(Path.GetTempPath(), "fake-home");
        var candidate = Path.Combine(home, relativeSegment);

        Assert.True(SandboxSecurityBuilder.IsSensitiveHostPath(candidate, home));
        Assert.True(SandboxSecurityBuilder.IsSensitiveHostPath(Path.Combine(candidate, "nested"), home));
    }

    [Fact]
    public void IsSensitiveHostPath_BlocksHomeRootAndDockerSocket_AllowsProjectFolder()
    {
        var home = Path.Combine(Path.GetTempPath(), "fake-home");
        var projectDir = Path.Combine(home, "code", "my-app");

        Assert.True(SandboxSecurityBuilder.IsSensitiveHostPath(home, home));
        // Windows resolves this Unix-only socket path against its current drive.
        if (!OperatingSystem.IsWindows())
        {
            Assert.True(SandboxSecurityBuilder.IsSensitiveHostPath("/var/run/docker.sock", home));
        }

        Assert.False(SandboxSecurityBuilder.IsSensitiveHostPath(projectDir, home));
    }

    [Fact]
    public void IsSensitiveHostPath_BlocksEtcAndPrivateEtc()
    {
        var home = Path.Combine(Path.GetTempPath(), "fake-home");

        if (!OperatingSystem.IsWindows())
        {
            Assert.True(SandboxSecurityBuilder.IsSensitiveHostPath("/etc", home));
            Assert.True(SandboxSecurityBuilder.IsSensitiveHostPath("/etc/passwd", home));
            Assert.True(SandboxSecurityBuilder.IsSensitiveHostPath("/private/etc", home));
            Assert.True(SandboxSecurityBuilder.IsSensitiveHostPath("/private/etc/hosts", home));
        }
    }

    [Fact]
    public void BuildValidatedMounts_RejectsSymlinksTargetingSensitivePaths()
    {
        var root = Path.Combine(Path.GetTempPath(), "octopus-sbx-symlink-" + Guid.NewGuid().ToString("N"));
        var home = Path.Combine(root, "home");
        var sshDir = Path.Combine(home, ".ssh");
        var projectDir = Path.Combine(home, "code", "my-app");
        var linkToSsh = Path.Combine(projectDir, "link-ssh");
        var linkToEtc = Path.Combine(projectDir, "link-etc");
        Directory.CreateDirectory(sshDir);
        Directory.CreateDirectory(projectDir);

        try
        {
            Directory.CreateSymbolicLink(linkToSsh, sshDir);

            // Symlink as ReadOnlyExtraMounts
            var extraPolicy = new SandboxMountPolicy
            {
                ContainerWorkdir = "/workspace",
                BlockSensitiveHostPaths = true,
                ReadOnlyExtraMounts = new Dictionary<string, string>
                {
                    [linkToSsh] = "/mnt/ssh",
                },
            };
            Assert.Throws<InvalidOperationException>(() =>
                SandboxSecurityBuilder.BuildValidatedMounts(projectDir, extraPolicy, null, home));

            // Symlink as workingDirectory
            var basicPolicy = new SandboxMountPolicy
            {
                ContainerWorkdir = "/workspace",
                BlockSensitiveHostPaths = true,
            };
            Assert.Throws<InvalidOperationException>(() =>
                SandboxSecurityBuilder.BuildValidatedMounts(linkToSsh, basicPolicy, null, home));

            // Symlink as gitMount
            var injectedGitMounts = new[] { new SandboxBindMount(linkToSsh, "/mnt/git", ReadOnly: false) };
            Assert.Throws<InvalidOperationException>(() =>
                SandboxSecurityBuilder.BuildValidatedMounts(projectDir, basicPolicy, injectedGitMounts, home));

            if (!OperatingSystem.IsWindows())
            {
                Directory.CreateSymbolicLink(linkToEtc, "/etc");
                Assert.True(SandboxSecurityBuilder.IsSensitiveHostPath(linkToEtc, home));
                Assert.Throws<InvalidOperationException>(() =>
                    SandboxSecurityBuilder.BuildValidatedMounts(linkToEtc, basicPolicy, null, home));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void BuildValidatedMounts_RejectsSensitiveExtraMount()
    {
        var home = Path.Combine(Path.GetTempPath(), "fake-home");
        var projectDir = Path.Combine(home, "code", "my-app");
        var policy = new SandboxMountPolicy
        {
            ContainerWorkdir = "/workspace",
            BlockSensitiveHostPaths = true,
            ReadOnlyExtraMounts = new Dictionary<string, string>
            {
                [Path.Combine(home, ".ssh")] = "/root/.ssh",
            },
        };

        Assert.Throws<InvalidOperationException>(() =>
            SandboxSecurityBuilder.BuildValidatedMounts(projectDir, policy, null, home));
    }

    [Fact]
    public void BuildEnvironment_FiltersThroughAllowlistAndRewritesLoopback()
    {
        var profile = new SandboxProfile
        {
            ProviderKind = SandboxProviderKind.Docker,
            EnvAllowlist = ["HTTP_PROXY"],
            ExtraEnv = new Dictionary<string, string> { ["NODE_ENV"] = "development" },
        };
        var hostEnv = new Dictionary<string, string>
        {
            ["AWS_SECRET_ACCESS_KEY"] = "super-secret",
            ["HTTP_PROXY"] = "http://127.0.0.1:7890",
            ["LANG"] = "en_US.UTF-8",
        };
        var sessionOverrides = new Dictionary<string, string>
        {
            ["ANTHROPIC_BASE_URL"] = "http://127.0.0.1:43210/v1",
        };

        var env = SandboxSecurityBuilder.BuildEnvironment(profile, hostEnv, sessionOverrides, "host.docker.internal");

        Assert.False(env.ContainsKey("AWS_SECRET_ACCESS_KEY"));
        Assert.Equal("http://127.0.0.1:7890", env["HTTP_PROXY"]);
        Assert.Equal("development", env["NODE_ENV"]);
        Assert.Equal("http://host.docker.internal:43210/v1", env["ANTHROPIC_BASE_URL"]);
        Assert.Equal("1", env["OCTOPUS_SANDBOX"]);
    }

    [Fact]
    public void ResolveWorktreeGitMounts_ResolvesMainGitDir_AndRespectsHostGitOnly()
    {
        var root = Path.Combine(Path.GetTempPath(), "octopus-git-mount-" + Guid.NewGuid().ToString("N"));
        var mainGit = Path.Combine(root, "repo", ".git");
        var worktreeGitDir = Path.Combine(mainGit, "worktrees", "feat-a");
        var worktreeDir = Path.Combine(root, "workspaces", "feat-a");
        Directory.CreateDirectory(worktreeGitDir);
        Directory.CreateDirectory(worktreeDir);
        File.WriteAllText(Path.Combine(worktreeGitDir, "commondir"), "../..");
        File.WriteAllText(Path.Combine(worktreeDir, ".git"), $"gitdir: {worktreeGitDir}\n");

        try
        {
            var enabledMounts = SandboxGitMountHelper.ResolveWorktreeGitMounts(worktreeDir, SandboxGitMountMode.WorktreeGitEnabled);
            var gitMount = Assert.Single(enabledMounts);
            Assert.Equal(Path.GetFullPath(mainGit), Path.GetFullPath(gitMount.HostPath));
            Assert.False(gitMount.ReadOnly);

            var hostOnlyMounts = SandboxGitMountHelper.ResolveWorktreeGitMounts(worktreeDir, SandboxGitMountMode.HostGitOnly);
            Assert.Empty(hostOnlyMounts);

            // Valid worktree git mount is accepted by BuildValidatedMounts.
            var policy = new SandboxMountPolicy { ContainerWorkdir = "/workspace", BlockSensitiveHostPaths = true };
            var validated = SandboxSecurityBuilder.BuildValidatedMounts(
                worktreeDir,
                policy,
                enabledMounts,
                Path.Combine(root, "fake-home"));
            Assert.Equal(2, validated.Count);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ResolveWorktreeGitMounts_RejectsArbitraryPathsAndInvalidCommondir()
    {
        var root = Path.Combine(Path.GetTempPath(), "octopus-git-reject-" + Guid.NewGuid().ToString("N"));
        var worktreeDir = Path.Combine(root, "ws");
        var arbitraryDir = Path.Combine(root, "arbitrary");
        var missingCommondirWt = Path.Combine(root, "repo1", ".git", "worktrees", "wt1");
        var badCommondirWt = Path.Combine(root, "repo2", ".git", "worktrees", "wt2");
        var notDotGitWt = Path.Combine(root, "repo3", "notgit", "worktrees", "wt3");

        Directory.CreateDirectory(worktreeDir);
        Directory.CreateDirectory(arbitraryDir);
        Directory.CreateDirectory(missingCommondirWt);
        Directory.CreateDirectory(badCommondirWt);
        Directory.CreateDirectory(notDotGitWt);
        File.WriteAllText(Path.Combine(badCommondirWt, "commondir"), arbitraryDir);
        File.WriteAllText(Path.Combine(notDotGitWt, "commondir"), "../..");

        try
        {
            // Arbitrary host directories (e.g. /etc or arbitrary folder) must be rejected.
            if (!OperatingSystem.IsWindows())
            {
                File.WriteAllText(Path.Combine(worktreeDir, ".git"), "gitdir: /etc\n");
                Assert.Empty(SandboxGitMountHelper.ResolveWorktreeGitMounts(worktreeDir, SandboxGitMountMode.WorktreeGitEnabled));
            }

            File.WriteAllText(Path.Combine(worktreeDir, ".git"), $"gitdir: {arbitraryDir}\n");
            Assert.Empty(SandboxGitMountHelper.ResolveWorktreeGitMounts(worktreeDir, SandboxGitMountMode.WorktreeGitEnabled));

            // .git/worktrees/<name> without commondir must be rejected.
            File.WriteAllText(Path.Combine(worktreeDir, ".git"), $"gitdir: {missingCommondirWt}\n");
            Assert.Empty(SandboxGitMountHelper.ResolveWorktreeGitMounts(worktreeDir, SandboxGitMountMode.WorktreeGitEnabled));

            // .git/worktrees/<name> whose commondir does not resolve back to <repo>/.git must be rejected.
            File.WriteAllText(Path.Combine(worktreeDir, ".git"), $"gitdir: {badCommondirWt}\n");
            Assert.Empty(SandboxGitMountHelper.ResolveWorktreeGitMounts(worktreeDir, SandboxGitMountMode.WorktreeGitEnabled));

            // Parent directory other than .git must be rejected.
            File.WriteAllText(Path.Combine(worktreeDir, ".git"), $"gitdir: {notDotGitWt}\n");
            Assert.Empty(SandboxGitMountHelper.ResolveWorktreeGitMounts(worktreeDir, SandboxGitMountMode.WorktreeGitEnabled));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ResolveWorktreeGitMounts_RejectsSymlinkEscapes()
    {
        var root = Path.Combine(Path.GetTempPath(), "octopus-git-symlink-" + Guid.NewGuid().ToString("N"));
        var repoGit = Path.Combine(root, "repo", ".git");
        var worktreesDir = Path.Combine(repoGit, "worktrees");
        var outsideTarget = Path.Combine(root, "outside-secret");
        var symlinkedWt = Path.Combine(worktreesDir, "evil");
        var realWt = Path.Combine(worktreesDir, "real");
        var symlinkedDotGitWt = Path.Combine(root, "ws-symlink-dotgit");
        var ws = Path.Combine(root, "ws");

        Directory.CreateDirectory(worktreesDir);
        Directory.CreateDirectory(outsideTarget);
        Directory.CreateDirectory(realWt);
        Directory.CreateDirectory(ws);
        Directory.CreateDirectory(symlinkedDotGitWt);
        File.WriteAllText(Path.Combine(outsideTarget, "commondir"), "../..");
        File.WriteAllText(Path.Combine(realWt, "commondir"), "../..");

        try
        {
            // Symlinked worktree dir inside .git/worktrees/<name> -> outsideTarget
            Directory.CreateSymbolicLink(symlinkedWt, outsideTarget);
            File.WriteAllText(Path.Combine(ws, ".git"), $"gitdir: {symlinkedWt}\n");
            Assert.Empty(SandboxGitMountHelper.ResolveWorktreeGitMounts(ws, SandboxGitMountMode.WorktreeGitEnabled));

            // Symlinked .git pointer file
            var realDotGitFile = Path.Combine(root, "real-dotgit");
            File.WriteAllText(realDotGitFile, $"gitdir: {realWt}\n");
            File.CreateSymbolicLink(Path.Combine(symlinkedDotGitWt, ".git"), realDotGitFile);
            Assert.Empty(SandboxGitMountHelper.ResolveWorktreeGitMounts(symlinkedDotGitWt, SandboxGitMountMode.WorktreeGitEnabled));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SandboxRemoteGitBootstrap_SanitizesCredentialsFromOriginUrl()
    {
        Assert.Equal(
            "https://github.com/AIDotNet/Octopus.git",
            SandboxRemoteGitBootstrap.SanitizeRemoteUrl("https://token:ghp_secret123@github.com/AIDotNet/Octopus.git"));
        Assert.Equal(
            "git@github.com:AIDotNet/Octopus.git",
            SandboxRemoteGitBootstrap.SanitizeRemoteUrl("git@github.com:AIDotNet/Octopus.git"));

        var root = Path.Combine(Path.GetTempPath(), "octopus-rgit-" + Guid.NewGuid().ToString("N"));
        var gitDir = Path.Combine(root, ".git");
        Directory.CreateDirectory(gitDir);
        File.WriteAllText(
            Path.Combine(gitDir, "config"),
            "[remote \"origin\"]\n\turl = https://user:secret@github.com/AIDotNet/Octopus.git\n");
        try
        {
            var ctx = SandboxRemoteGitBootstrap.Resolve(root, "feat/sandbox");
            Assert.Equal("https://github.com/AIDotNet/Octopus.git", ctx.SanitizedOriginUrl);
            Assert.Equal("feat/sandbox", ctx.Branch);

            var cloneCmd = SandboxRemoteGitBootstrap.BuildAutoCloneInitCommand(ctx, "/workspace");
            Assert.NotNull(cloneCmd);
            Assert.Contains("git clone --depth 1 --branch 'feat/sandbox'", cloneCmd);
            Assert.Contains("'https://github.com/AIDotNet/Octopus.git'", cloneCmd);
            Assert.DoesNotContain("secret", cloneCmd);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
