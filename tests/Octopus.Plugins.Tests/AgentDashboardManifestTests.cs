using Octopus.Core.Plugins;
using Octopus.Plugins.Manifests;
using Xunit;

namespace Octopus.Plugins.Tests;

public sealed class AgentDashboardManifestTests
{
    [Fact]
    public void Builtin_AgentDashboard_PluginManifest_IsValid_And_Compatible()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var pluginDir = Path.Combine(repoRoot, "src", "Octopus.App", "BuiltinPlugins", "octopus.agent-dashboard");
        Assert.True(Directory.Exists(pluginDir), $"Expected builtin plugin directory at {pluginDir}");

        var result = PluginManifestReader.ReadPackage(pluginDir, PluginSource.Builtin, requireDirectoryName: true);
        Assert.True(result.IsValid, string.Join("\n", result.Issues));
        Assert.Empty(result.Issues);

        var manifest = result.Manifest!;
        Assert.Equal("octopus.agent-dashboard", manifest.Id);
        Assert.True(manifest.Builtin);
        Assert.Contains("onStartup", manifest.Activation);

        var host = PluginHostInfo.Current(new SemanticVersion(1, 0, 0));
        Assert.Null(PluginCompatibility.Check(manifest, host));

        Assert.Contains(manifest.Permissions.Requests, r => r.Key == "agents.sessions.read");
        Assert.Contains(manifest.Permissions.Requests, r => r.Key == "agents.sessions.control");

        var statusItem = Assert.Single(manifest.Contributes.StatusBar);
        Assert.Equal("octopus.agent-dashboard.summary", statusItem.Id);
        Assert.Equal(StatusBarAlignment.Left, statusItem.Alignment);

        var view = Assert.Single(manifest.Contributes.Views);
        Assert.Equal("octopus.agent-dashboard.board", view.Id);
        Assert.True(view.Launcher);

        var panel = Assert.Single(manifest.Contributes.Panels);
        Assert.Equal("octopus.agent-dashboard.panel", panel.Id);

        Assert.Equal(2, manifest.Contributes.Commands.Count);
        Assert.Equal(2, manifest.Contributes.Configuration.Count);

        // Regression: ui.badge takes text as first argument, never an object literal.
        var mainJs = File.ReadAllText(Path.Combine(pluginDir, "main.js"));
        Assert.DoesNotContain("ui.badge({", mainJs, StringComparison.Ordinal);
    }
}
