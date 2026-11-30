using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Octopus.App.Composition;
using Octopus.App.Plugins;
using Octopus.App.Settings.Terminal;
using Octopus.Core.Plugins;
using Octopus.Terminal.Avalonia;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Verifies terminal.selection rendering overrides and independent plugin terminal theme selection.</summary>
public class TerminalThemePluginTests
{
    [Fact]
    public void TerminalPalettes_Normalizes_SelectionColor_Alpha_And_Restores_Default()
    {
        try
        {
            // Opaque #RRGGBB gets semi-transparent 0x70 alpha so underlying text remains readable.
            var opaque = Color.FromRgb(0x26, 0x4F, 0x78);
            // Explicit alpha (#RRGGBBAA) is preserved verbatim.
            var translucent = Color.FromArgb(0x99, 0xF4, 0x3F, 0x5E);

            TerminalPalettes.SetCustomOverrides(
                light: null,
                dark: null,
                lightSelection: opaque,
                darkSelection: translucent);

            Assert.Equal(Color.FromArgb(0x70, 0x26, 0x4F, 0x78), TerminalPalettes.SelectionColorFor(dark: false));
            Assert.Equal(translucent, TerminalPalettes.SelectionColorFor(dark: true));

            TerminalPalettes.SetCustomOverrides(null, null);
            Assert.Equal(TerminalPalettes.DefaultSelectionColor, TerminalPalettes.SelectionColorFor(dark: false));
            Assert.Equal(TerminalPalettes.DefaultSelectionColor, TerminalPalettes.SelectionColorFor(dark: true));
        }
        finally
        {
            TerminalPalettes.SetCustomOverrides(null, null);
        }
    }

    [AvaloniaFact, FreshApp]
    public void PluginThemes_Applies_SelectionColor_And_Independent_TerminalTheme_Overrides()
    {
        var themes = AppHost.Get<PluginThemes>();
        try
        {
            var uiLightDef = JsonNode.Parse("""
                {
                  "name": "Paper Light",
                  "appearance": "light",
                  "colors": { "Background": "#FFFFFF", "Surface": "#F6F8FA", "Foreground": "#111827" },
                  "terminal": {
                    "foreground": "#111827",
                    "background": "#F6F8FA",
                    "cursor": "#2563EB",
                    "selection": "#38BDF8"
                  }
                }
                """);
            var termDarkDef = JsonNode.Parse("""
                {
                  "name": "Midnight Terminal",
                  "appearance": "dark",
                  "colors": { "Background": "#0B0F17", "Surface": "#101622", "Foreground": "#E5E7EB" },
                  "terminal": {
                    "foreground": "#E2E8F0",
                    "background": "#0A0E17",
                    "cursor": "#F59E0B",
                    "selection": "#EC489988"
                  }
                }
                """);

            themes.Register("acme.themes", "paper", uiLightDef, "Paper Light");
            themes.Register("acme.themes", "midnight", termDarkDef, "Midnight Terminal");

            // 1. UI theme = Paper Light, Terminal = follow UI theme -> uses Paper Light's terminal colors & selection.
            themes.Choose(ThemeAppearance.Light, "acme.themes/paper");
            themes.ChooseTerminal(ThemeAppearance.Light, null);
            themes.Apply();

            var lightFollow = TerminalPalettes.For(dark: false);
            Assert.Equal(0xF6, lightFollow.Background.R);
            Assert.Equal(0xF8, lightFollow.Background.G);
            Assert.Equal(0xFA, lightFollow.Background.B);
            Assert.Equal(Color.FromArgb(0x70, 0x38, 0xBD, 0xF8), TerminalPalettes.SelectionColorFor(dark: false));

            // 2. Independent cross-appearance override: Light UI + Midnight Dark Terminal!
            themes.ChooseTerminal(ThemeAppearance.Light, "acme.themes/midnight");
            themes.Apply();

            var lightCustom = TerminalPalettes.For(dark: false);
            Assert.Equal(0x0A, lightCustom.Background.R);
            Assert.Equal(0x0E, lightCustom.Background.G);
            Assert.Equal(0x17, lightCustom.Background.B);
            Assert.Equal(0xF5, lightCustom.Cursor!.Value.R);
            Assert.Equal(Color.FromArgb(0x88, 0xEC, 0x48, 0x99), TerminalPalettes.SelectionColorFor(dark: false));
            // UI theme itself remains Paper Light!
            Assert.Equal("acme.themes/paper", themes.Choice.Light);

            // 3. BuiltinDefaultTerminalKey forces Octopus's built-in Light terminal palette while keeping UI theme.
            themes.ChooseTerminal(ThemeAppearance.Light, PluginThemes.BuiltinDefaultTerminalKey);
            themes.Apply();

            Assert.Equal(TerminalPalettes.Light.Background, TerminalPalettes.For(dark: false).Background);
            Assert.Equal(TerminalPalettes.DefaultSelectionColor, TerminalPalettes.SelectionColorFor(dark: false));

            // 4. TerminalSettingsViewModel lists both themes and syncs selection.
            using var termVm = AppHost.Get<TerminalSettingsViewModel>();
            Assert.True(termVm.HasPluginThemes);
            Assert.Contains(termVm.TerminalLightThemes, o => Equals(o.Value, "acme.themes/midnight"));
            Assert.Equal(PluginThemes.BuiltinDefaultTerminalKey, termVm.TerminalLightTheme);
        }
        finally
        {
            themes.Forget("acme.themes");
            TerminalPalettes.SetCustomOverrides(null, null);
        }
    }
}
