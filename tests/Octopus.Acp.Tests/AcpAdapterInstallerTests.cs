using Octopus.Acp.Process;
using Octopus.Core.Agents;
using Octopus.Platform;

namespace Octopus.Acp.Tests;

public sealed class AcpAdapterInstallerTests
{
    private sealed class TempAppPaths : IAppPaths, IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"octopus-acp-installer-tests-{Guid.NewGuid():N}");
        public string DataDirectory => Path.Combine(_root, "data");
        public string CacheDirectory => Path.Combine(_root, "cache");
        public void Dispose() { try { Directory.Delete(_root, true); } catch { } }
    }

    [Fact]
    public void IsIncompatibleNativeExecutableError_MatchesOldClaudeCodeExecutableMessage()
    {
        const string message = "The Claude Code that CLAUDE_CODE_EXECUTABLE names (/Users/token/.local/bin/claude) is too old: it cannot take a session's MCP servers and settings over stdin.";
        Assert.True(AcpAdapterInstaller.IsIncompatibleNativeExecutableError(message));
        Assert.False(AcpAdapterInstaller.IsIncompatibleNativeExecutableError("Authentication required"));
    }

    [Fact]
    public void IsNpmCachePermissionError_MatchesRootOwnedCacacheEaccesAndEexist()
    {
        const string stderr = """
            npm error syscall mkdir
            npm error path /Users/token/.npm/_cacache/content-v2/sha512/6f/26
            npm error errno EEXIST
            npm error Invalid response body while trying to fetch https://registry.npmjs.org/@anthropic-ai%2fsdk: EACCES: permission denied, mkdir '/Users/token/.npm/_cacache/content-v2/sha512/6f/26'
            npm error File exists: /Users/token/.npm/_cacache/content-v2/sha512/6f/26
            """;

        Assert.True(AcpAdapterInstaller.IsNpmCachePermissionError(stderr));
    }

    [Theory]
    [InlineData("")]
    [InlineData("npm error code E404\nnpm error 404 Not Found")]
    [InlineData("npm error code EEXIST\nnpm error path /tmp/some-other-file")]
    public void IsNpmCachePermissionError_IgnoresUnrelatedErrors(string stderr) =>
        Assert.False(AcpAdapterInstaller.IsNpmCachePermissionError(stderr));

    [Fact]
    public async Task EnsureNpmAdapterAsync_RetriesWithIsolatedCacheOnCacachePermissionError()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var paths = new TempAppPaths();
        Directory.CreateDirectory(paths.CacheDirectory);

        var scriptPath = Path.Combine(paths.CacheDirectory, "fake-npm.sh");
        var markerPath = Path.Combine(paths.CacheDirectory, "retry-cache-arg.txt");
        await File.WriteAllTextAsync(
            scriptPath,
            $$"""
            #!/bin/sh
            cache_dir=""
            prefix_dir=""
            while [ $# -gt 0 ]; do
              case "$1" in
                --cache)
                  cache_dir="$2"
                  shift 2
                  ;;
                --prefix)
                  prefix_dir="$2"
                  shift 2
                  ;;
                *)
                  shift
                  ;;
              esac
            done
            if [ -z "$cache_dir" ]; then
              echo "npm error syscall mkdir" >&2
              echo "npm error path /Users/token/.npm/_cacache/content-v2/sha512/6f/26" >&2
              echo "npm error errno EEXIST" >&2
              echo "npm error EACCES: permission denied, mkdir '/Users/token/.npm/_cacache/content-v2/sha512/6f/26'" >&2
              exit 1
            fi
            printf '%s' "$cache_dir" > "{{markerPath}}"
            mkdir -p "$prefix_dir/node_modules/.bin"
            printf '#!/bin/sh\n' > "$prefix_dir/node_modules/.bin/claude-agent-acp"
            chmod +x "$prefix_dir/node_modules/.bin/claude-agent-acp"
            """,
            TestContext.Current.CancellationToken);
        File.SetUnixFileMode(
            scriptPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var installer = new AcpAdapterInstaller(paths, new AcpRegistryClient(paths));
        var adapter = new AgentAcpAdapterSpec
        {
            NpxPackage = "@agentclientprotocol/claude-agent-acp",
            Executables = ["claude-agent-acp"],
        };
        var progress = new List<string>();

        var executable = await installer.EnsureNpmAdapterAsync(
            "claude",
            adapter,
            scriptPath,
            new Dictionary<string, string>(),
            omitOptional: true,
            onProgress: progress.Add,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(File.Exists(executable));
        Assert.True(File.Exists(markerPath));
        var usedCacheDir = await File.ReadAllTextAsync(markerPath, TestContext.Current.CancellationToken);
        Assert.StartsWith(installer.AdapterRoot("claude"), usedCacheDir, StringComparison.Ordinal);
        Assert.False(Directory.Exists(usedCacheDir));
        Assert.Contains(progress, static p => p.Contains("isolated npm cache", StringComparison.OrdinalIgnoreCase));
    }
}
