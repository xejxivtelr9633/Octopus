using Octopus.Platform.Windows;

namespace Octopus.Platform.Tests;

public class WindowsLoginEnvironmentTests
{
    private static string P(params string[] parts) => Path.Combine(parts);

    [Fact]
    public void Mise_directories_include_shims_bin_newest_node_and_npm_backend_tools_in_order()
    {
        var home = @"C:\Users\u";
        var local = @"C:\Users\u\AppData\Local";
        var custom = @"D:\mise";
        var mise = P(local, "mise");
        var installs = P(mise, "installs");
        var nodeRoot = P(installs, "node");
        var claudePkg = P(installs, "npm-anthropic-ai-claude-code");

        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["MISE_DATA_DIR"] = custom,
        };
        var children = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            [installs] = [nodeRoot, claudePkg],
            [nodeRoot] = [P(nodeRoot, "20.18.0"), P(nodeRoot, "22.9.0"), P(nodeRoot, "22.14.0")],
            [claudePkg] = [P(claudePkg, "2.1.0")],
        };
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            P(custom, "shims"),
            P(mise, "shims"),
            P(mise, "bin"),
            P(nodeRoot, "20.18.0"),
            P(nodeRoot, "22.9.0"),
            P(nodeRoot, "22.14.0"),
            P(claudePkg, "2.1.0", "node_modules", ".bin"),
        };

        var result = WindowsLoginEnvironment.MiseDirectories(
            home,
            local,
            name => env.GetValueOrDefault(name),
            existing.Contains,
            dir => children.GetValueOrDefault(dir) ?? []);

        Assert.Equal(
        [
            P(custom, "shims"),
            P(mise, "shims"),
            P(mise, "bin"),
            P(nodeRoot, "22.14.0"),
            P(nodeRoot, "22.9.0"),
            P(nodeRoot, "20.18.0"),
            P(claudePkg, "2.1.0", "node_modules", ".bin"),
        ], result);
    }

    [Fact]
    public void Mise_directories_deduplicate_when_env_matches_default_location()
    {
        var local = @"C:\Users\u\AppData\Local";
        var mise = P(local, "mise");
        var shims = P(mise, "shims");
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { shims };

        var result = WindowsLoginEnvironment.MiseDirectories(
            @"C:\Users\u",
            local,
            name => name == "MISE_DATA_DIR" ? mise : null,
            existing.Contains,
            _ => []);

        Assert.Equal([shims], result);
    }

    [Fact]
    public async Task GetAsync_caches_snapshot_until_RefreshAsync_replaces_it()
    {
        var env = new WindowsLoginEnvironment();
        var first = await env.GetAsync(TestContext.Current.CancellationToken);
        var second = await env.GetAsync(TestContext.Current.CancellationToken);
        Assert.Same(first, second);

        var refreshed = await env.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.NotSame(first, refreshed);

        var afterRefresh = await env.GetAsync(TestContext.Current.CancellationToken);
        Assert.Same(refreshed, afterRefresh);
    }

    [Fact]
    public void WindowsExecutableLocator_deduplicates_cached_PATH_and_handles_path_changes()
    {
        var dirA = Directory.CreateTempSubdirectory("octopus-winloc-a-").FullName;
        var dirB = Directory.CreateTempSubdirectory("octopus-winloc-b-").FullName;
        try
        {
            var exeA = Path.Combine(dirA, "demo.EXE");
            var exeB = Path.Combine(dirB, "demo.CMD");
            File.WriteAllText(exeA, "");
            File.WriteAllText(exeB, "");

            var locator = new WindowsExecutableLocator(".EXE;.CMD");
            var path1 = $"\"{dirA}\";{dirA};{dirA}/";
            var found1 = locator.FindAll("demo", path1);
            Assert.Single(found1);
            Assert.Equal(Path.GetFullPath(exeA), Path.GetFullPath(found1[0]), StringComparer.OrdinalIgnoreCase);

            // Second lookup with same PATH hits cache and returns identical match.
            var found2 = locator.FindAll("demo", path1);
            Assert.Single(found2);
            Assert.Equal(Path.GetFullPath(exeA), Path.GetFullPath(found2[0]), StringComparer.OrdinalIgnoreCase);

            // Changing PATH updates the cached directories and finds the new executable.
            var found3 = locator.FindAll("demo", $"{dirB};{dirA}");
            Assert.Equal(2, found3.Count);
            Assert.Equal(Path.GetFullPath(exeB), Path.GetFullPath(found3[0]), StringComparer.OrdinalIgnoreCase);
            Assert.Equal(Path.GetFullPath(exeA), Path.GetFullPath(found3[1]), StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(dirA, recursive: true); } catch (IOException) { }
            try { Directory.Delete(dirB, recursive: true); } catch (IOException) { }
        }
    }
}
