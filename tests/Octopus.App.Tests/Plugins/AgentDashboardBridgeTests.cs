using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.App.Composition;
using Octopus.App.Plugins;
using Octopus.Core.Plugins;
using Octopus.Platform;
using Octopus.Plugins;
using Octopus.Plugins.Catalog;
using Octopus.Plugins.Jaunt;
using Octopus.Plugins.Runtime;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.Plugins;

public sealed class AgentDashboardBridgeTests
{
    private sealed class EmptyPaths : IAppPaths
    {
        public string DataDirectory { get; } = Path.Combine(Path.GetTempPath(), "octopus-dashboard-bridge-" + Guid.NewGuid().ToString("N"));
        public string CacheDirectory => Path.Combine(DataDirectory, "cache");
    }

    [Fact]
    public void SessionStateChanged_ExposesDashboardFields()
    {
        var paths = new EmptyPaths();
        var stateStore = new JsonPluginStateStore(paths);
        var catalog = new PluginCatalog(
            new PluginPaths(paths),
            stateStore,
            PluginHostInfo.Current(new SemanticVersion(1, 0, 0)),
            new PluginCatalogOptions());
        using var manager = new PluginManager(catalog, stateStore, new JauntPluginRuntimeFactory(), [], new PluginPaths(paths));

        var bridge = new PluginAgentBridge(manager);
        JsonObject? received = null;
        bridge.SessionStateChanged += (_, payload) => received = payload;

        bridge.NotifySessionStateChanged(
            itemId: "item-1",
            agentId: "claude",
            state: "waiting",
            phase: "plangate",
            statusDetail: "Waiting for plan approval",
            activeTool: "Run bash",
            isWaitingApproval: true);

        Assert.NotNull(received);
        Assert.Equal("item-1", received!["itemId"]?.GetValue<string>());
        Assert.Equal("claude", received["agentId"]?.GetValue<string>());
        Assert.Equal("waiting", received["state"]?.GetValue<string>());
        Assert.Equal("plangate", received["phase"]?.GetValue<string>());
        Assert.Equal("Run bash", received["activeTool"]?.GetValue<string>());
        Assert.True(received["isWaitingApproval"]?.GetValue<bool>());
    }

    [AvaloniaFact, FreshApp]
    public void AppHost_DiscoversBuiltinAgentDashboard_AndRegistersContributions()
    {
        var catalog = AppHost.Get<IPluginCatalog>();
        var statusBar = AppHost.Get<PluginStatusBar>();
        var panels = AppHost.Get<PluginPanels>();
        var bridge = AppHost.Get<PluginAgentBridge>();

        Assert.NotNull(bridge);
        catalog.Refresh();
        var package = catalog.Find("octopus.agent-dashboard");
        Assert.NotNull(package);
        Assert.Equal(PluginSource.Builtin, package!.Source);
        Assert.NotNull(package.Manifest);
        Assert.Contains(package.Manifest!.Contributes.Views, v => v.Id == "octopus.agent-dashboard.board");
        Assert.Contains(package.Manifest.Contributes.StatusBar, s => s.Id == "octopus.agent-dashboard.summary");
        Assert.Contains(package.Manifest.Contributes.Panels, p => p.Id == "octopus.agent-dashboard.panel");
        Assert.NotNull(statusBar);
        Assert.NotNull(panels);
    }
}
