using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.Composition;
using Octopus.App.Plugins;
using Octopus.Core.Plugins;
using Octopus.Platform;
using Octopus.Plugins.Catalog;
using Octopus.Storage;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests.Plugins;

public sealed class PluginStateStartupTests
{
    private sealed class TestPaths(string root) : IAppPaths
    {
        public string DataDirectory => Path.Combine(root, "data");
        public string CacheDirectory => Path.Combine(root, "cache");
    }

    [AvaloniaFact]
    public void Building_the_host_restores_saved_plugins_and_themes_before_the_first_update()
    {
        var original = AppHost.ConfigureOverrides;
        var root = Directory.CreateTempSubdirectory("octopus-plugin-startup-").FullName;
        var paths = new TestPaths(root);
        const string pluginId = "test.saved-theme";
        const string light = "test.saved-theme/test.saved-theme.light";
        const string dark = "test.saved-theme/test.saved-theme.dark";
        var package = Directory.CreateDirectory(Path.Combine(paths.DataDirectory, "plugins", pluginId)).FullName;
        File.WriteAllText(Path.Combine(package, "plugin.json"), """
            {"schema":1,"id":"test.saved-theme","name":"Saved theme","version":"1.0.0","engines":{"api":0},
             "contributes":{"themes":[
               {"id":"test.saved-theme.light","label":"Saved light","appearance":"light","path":"light.json"},
               {"id":"test.saved-theme.dark","label":"Saved dark","appearance":"dark","path":"dark.json"}]}}
            """);
        File.WriteAllText(Path.Combine(package, "light.json"), """{"colors":{"Accent":"#642CC2","AccentForeground":"#FFFFFF"}}""");
        File.WriteAllText(Path.Combine(package, "dark.json"), """{"colors":{"Accent":"#B89AF0","AccentForeground":"#141414"}}""");
        var statePath = Path.Combine(paths.DataDirectory, "plugins.json");
        File.WriteAllText(statePath, """
            {"version":1,"plugins":{"test.saved-theme":{"enabled":true,"source":"file","version":"1.0.0"}},
             "themes":{"light":"test.saved-theme/test.saved-theme.light","dark":"test.saved-theme/test.saved-theme.dark"}}
            """);
        AppHost.Reset();
        AppHost.ConfigureOverrides = services =>
        {
            original?.Invoke(services);
            services.Replace(ServiceDescriptor.Singleton<IAppPaths>(paths));
            services.Replace(ServiceDescriptor.Singleton<IPluginStateStore, JsonPluginStateStore>());
            services.Replace(ServiceDescriptor.Singleton(new PluginCatalogOptions()));
        };
        PluginThemes? themes = null;
        try
        {
            // Resolve the real host, without manually loading state or choosing either theme.
            var state = AppHost.Get<IPluginStateStore>();
            Assert.True(state.Current.Find(pluginId)?.Enabled);
            Assert.Equal(light, state.Current.Themes.Light);
            Assert.Equal(dark, state.Current.Themes.Dark);
            var catalog = AppHost.Get<IPluginCatalog>();
            catalog.Refresh();
            Assert.Equal(PluginStatus.Enabled, catalog.Find(pluginId)!.Status);
            themes = AppHost.Get<PluginThemes>();
            themes.Apply();
            Assert.Null(themes.Problem);
            Assert.Equal(light, themes.Choice.Light);
            Assert.Equal(dark, themes.Choice.Dark);
            ArcTheme.Apply(b => b.Appearance(ArcAppearance.Light));
            Assert.Equal("#642CC2", PluginThemes.ActiveComposed!.Colors["Accent"]);
            ArcTheme.Apply(b => b.Appearance(ArcAppearance.Dark));
            Assert.Equal("#B89AF0", PluginThemes.ActiveComposed!.Colors["Accent"]);

            // A first unrelated write must retain the loaded enablement and both selections on disk.
            state.Update(document => document.Plugins["test.first-update"] = new PluginRecord());
            var saved = JsonNode.Parse(File.ReadAllText(statePath))!;
            Assert.True(saved["plugins"]![pluginId]!["enabled"]!.GetValue<bool>());
            Assert.NotNull(saved["plugins"]!["test.first-update"]);
            Assert.Equal(light, saved["themes"]!["light"]!.GetValue<string>());
            Assert.Equal(dark, saved["themes"]!["dark"]!.GetValue<string>());
        }
        finally
        {
            // Upstream theme services outlive queued callbacks. Drain this test's work while its
            // files still exist and leave no composed preset for the next isolated application.
            if (themes is not null)
            {
                themes.Choose(ThemeAppearance.Light, null);
                themes.Choose(ThemeAppearance.Dark, null);
                themes.Apply();
                Frames.Pump();
            }
            AppHost.Reset();
            AppHost.ConfigureOverrides = original;
            Directory.Delete(root, recursive: true);
        }
    }
}
