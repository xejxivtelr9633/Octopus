using Avalonia;
using Avalonia.Headless.XUnit;
using Octopus.App.Appearance;
using Octopus.App.Plugins;
using Octopus.Core.Plugins;
using Octopus.Plugins.Themes;
using Xunit;

namespace Octopus.App.Tests;

public class WorkbenchThemeResourcesTests
{
    private static ComposedTheme Theme(ThemeAppearance appearance, string inputBackground) =>
        new(appearance, null, 0.4, ThemeDensity.Comfortable, 1.0,
            new Dictionary<string, string>(),
            new Dictionary<string, IReadOnlyDictionary<string, string>>(),
            null, new Dictionary<string, string>(), new Dictionary<string, string>(),
            null, null, [],
            Workbench: new Dictionary<string, string> { ["input.background"] = inputBackground });

    [AvaloniaFact, FreshApp]
    public void Reduce_transparency_does_not_turn_black_tinted_input_background_into_a_black_slab()
    {
        PluginThemes.UpdateWindowGlassRuntime(nativeBackdropActive: false, windowActive: true, reduceTransparency: true, reduceMotion: false);
        try
        {
            WorkbenchThemeResources.Apply(Application.Current, Theme(ThemeAppearance.Light, "#0000000B"));
            var light = Assert.IsType<Avalonia.Media.Immutable.ImmutableSolidColorBrush>(Application.Current!.Resources["OctopusThemeInputBackground"]);
            Assert.True(light.Color.R > 0xC0, $"light theme input.background should stay light, got {light.Color}");

            WorkbenchThemeResources.Apply(Application.Current, Theme(ThemeAppearance.Dark, "#FFFFFF14"));
            var dark = Assert.IsType<Avalonia.Media.Immutable.ImmutableSolidColorBrush>(Application.Current!.Resources["OctopusThemeInputBackground"]);
            Assert.True(dark.Color.R < 0x60, $"dark theme input.background should stay dark, got {dark.Color}");
        }
        finally
        {
            PluginThemes.UpdateWindowGlassRuntime(nativeBackdropActive: false, windowActive: true, reduceTransparency: false, reduceMotion: false);
        }
    }

    [AvaloniaFact, FreshApp]
    public void Floating_islands_give_full_height_side_islands_symmetric_outer_bottom_margin()
    {
        var chrome = new ThemeChrome(
            Layout: ThemeChromeLayout.FloatingIslands,
            IslandMargin: 6,
            IslandRadius: 14,
            TabStyle: ThemeTabStyle.Pill,
            ComposerRadius: 18,
            RowRadius: 8,
            InputStyle: ThemeInputStyle.Pill,
            StatusBarStyle: ThemeStatusBarStyle.Floating);
        var theme = new ComposedTheme(
            ThemeAppearance.Light, null, 0.95, ThemeDensity.Comfortable, 1.0,
            new Dictionary<string, string>(),
            new Dictionary<string, IReadOnlyDictionary<string, string>>(),
            null, new Dictionary<string, string>(), new Dictionary<string, string>(),
            null, null, [],
            Chrome: chrome);

        try
        {
            WorkbenchThemeResources.Apply(Application.Current, theme);
            var expectedTop = OperatingSystem.IsMacOS() ? 0.0 : 6.0;
            Assert.Equal(new Thickness(6, expectedTop, 0, 6), Application.Current!.Resources["OctopusThemeSidebarIslandMargin"]);
            Assert.Equal(new Thickness(0, expectedTop, 6, 6), Application.Current!.Resources["OctopusThemeRightIslandMargin"]);
            Assert.Equal(new Thickness(6, expectedTop, 6, 3), Application.Current!.Resources["OctopusThemeWorkspaceIslandMargin"]);
        }
        finally
        {
            WorkbenchThemeResources.Apply(Application.Current, null);
        }
    }
}
