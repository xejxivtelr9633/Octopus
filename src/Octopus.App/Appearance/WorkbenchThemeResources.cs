using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Octopus.App.Plugins;
using Octopus.Core.Plugins;
using Octopus.Plugins.Themes;
using TKCode.Arc.DesignTokens;

namespace Octopus.App.Appearance;

/// <summary>
/// Projects fine-grained VS Code-style <c>workbench</c> color tokens and <c>chrome</c> structural geometry metrics from
/// the active <see cref="ComposedTheme"/> into <see cref="Application.Resources"/> as <c>OctopusTheme*</c> dynamic
/// resources. Any token omitted by a theme falls back seamlessly to the corresponding Arc design token, preserving 100%
/// backwards compatibility for existing and built-in themes.
/// </summary>
public static class WorkbenchThemeResources
{
    private readonly record struct TokenMapping(string WorkbenchKey, string ResourceKey, ArcDesignTokenKind FallbackToken, bool TransparentFallback = false);

    private static readonly TokenMapping[] ColorMappings =
    [
        new("window.background", "OctopusThemeWindowBackground", ArcDesignTokenKind.SurfaceMuted),
        new("activityBar.background", "OctopusThemeActivityBarBackground", ArcDesignTokenKind.SurfaceMuted),
        new("activityBar.border", "OctopusThemeActivityBarBorder", ArcDesignTokenKind.BorderSubtle),
        new("sideBar.background", "OctopusThemeSideBarBackground", ArcDesignTokenKind.SurfaceMuted),
        new("sideBar.border", "OctopusThemeSideBarBorder", ArcDesignTokenKind.BorderSubtle),
        new("sideBar.foreground", "OctopusThemeSideBarForeground", ArcDesignTokenKind.Foreground),
        new("panel.background", "OctopusThemePanelBackground", ArcDesignTokenKind.SurfaceMuted),
        new("panel.border", "OctopusThemePanelBorder", ArcDesignTokenKind.BorderSubtle),
        new("workspace.background", "OctopusThemeWorkspaceBackground", ArcDesignTokenKind.Background),
        new("workspace.border", "OctopusThemeWorkspaceBorder", ArcDesignTokenKind.BorderSubtle),
        new("titleBar.background", "OctopusThemeTitleBarBackground", ArcDesignTokenKind.SurfaceMuted, TransparentFallback: true),
        new("tab.activeBackground", "OctopusThemeTabActiveBackground", ArcDesignTokenKind.Surface),
        new("tab.activeBorder", "OctopusThemeTabActiveBorder", ArcDesignTokenKind.Border),
        new("tab.hoverBackground", "OctopusThemeTabHoverBackground", ArcDesignTokenKind.BorderSubtle),
        new("tab.inactiveForeground", "OctopusThemeTabInactiveForeground", ArcDesignTokenKind.TextSecondary),
        new("list.hoverBackground", "OctopusThemeListHoverBackground", ArcDesignTokenKind.BorderSubtle),
        new("list.activeSelectionBackground", "OctopusThemeListActiveBackground", ArcDesignTokenKind.Border),
        new("list.activeSelectionForeground", "OctopusThemeListActiveForeground", ArcDesignTokenKind.Foreground),
        new("statusBar.background", "OctopusThemeStatusBarBackground", ArcDesignTokenKind.SurfaceMuted),
        new("statusBar.foreground", "OctopusThemeStatusBarForeground", ArcDesignTokenKind.TextSecondary),
        new("statusBar.border", "OctopusThemeStatusBarBorder", ArcDesignTokenKind.BorderSubtle),
        new("splitter.background", "OctopusThemeSplitterBackground", ArcDesignTokenKind.SurfaceMuted),
        new("composer.background", "OctopusThemeComposerBackground", ArcDesignTokenKind.Surface),
        new("composer.border", "OctopusThemeComposerBorder", ArcDesignTokenKind.Border),
        new("composer.focusBorder", "OctopusThemeComposerFocusBorder", ArcDesignTokenKind.Accent),
        new("capsule.background", "OctopusThemeCapsuleBackground", ArcDesignTokenKind.Surface),
        new("capsule.border", "OctopusThemeCapsuleBorder", ArcDesignTokenKind.Border),
        new("input.background", "OctopusThemeInputBackground", ArcDesignTokenKind.ControlFill),
        new("input.border", "OctopusThemeInputBorder", ArcDesignTokenKind.Border),
        new("tooltip.background", "OctopusThemeTooltipBackground", ArcDesignTokenKind.Surface),
        new("tooltip.border", "OctopusThemeTooltipBorder", ArcDesignTokenKind.Border),
        new("overlay.background", "OctopusThemeOverlayBackground", ArcDesignTokenKind.Scrim),
        new("settings.background", "OctopusThemeSettingsBackground", ArcDesignTokenKind.Background),
        new("settings.sideBarBackground", "OctopusThemeSettingsSideBarBackground", ArcDesignTokenKind.SurfaceMuted),
        new("button.primaryBackground", "OctopusThemeButtonPrimaryBackground", ArcDesignTokenKind.Accent),
        new("button.primaryForeground", "OctopusThemeButtonPrimaryForeground", ArcDesignTokenKind.AccentForeground),
    ];

    /// <summary>Updates all <c>OctopusTheme*</c> brushes and chrome metrics in <paramref name="app"/>.</summary>
    public static void Apply(Application? app, ComposedTheme? theme)
    {
        if (app is null) return;
        var resources = app.Resources;
        var workbench = theme?.Workbench;
        var reduceTransparency = PluginThemes.IsReduceTransparencyEnabled;

        foreach (var mapping in ColorMappings)
        {
            IBrush brush;
            if (workbench is not null
                && workbench.TryGetValue(mapping.WorkbenchKey, out var hex)
                && ThemeColor.TryParse(hex, out var tc))
            {
                var alpha = tc.A;
                if (reduceTransparency && alpha > 0 && alpha < 0xD8 && IsSurfaceKey(mapping.WorkbenchKey))
                {
                    alpha = 0xE6;
                }
                brush = new ImmutableSolidColorBrush(Color.FromArgb(alpha, tc.R, tc.G, tc.B));
            }
            else if (mapping.TransparentFallback)
            {
                brush = Brushes.Transparent;
            }
            else
            {
                brush = ResolveArcBrush(app, mapping.FallbackToken);
            }
            resources[mapping.ResourceKey] = brush;
        }

        ApplyChromeMetrics(app, resources, theme?.Chrome);
    }

    private static void ApplyChromeMetrics(Application app, IResourceDictionary resources, ThemeChrome? chrome)
    {
        var floatingIslands = chrome?.Layout == ThemeChromeLayout.FloatingIslands;
        var margin = floatingIslands ? Math.Clamp(chrome?.IslandMargin ?? 8.0, 0.0, 16.0) : 0.0;
        var islandRadius = floatingIslands ? Math.Clamp(chrome?.IslandRadius ?? 16.0, 0.0, 24.0) : 0.0;
        var statusBarFloating = chrome?.StatusBarStyle == ThemeStatusBarStyle.Floating;

        resources["OctopusThemeSidebarIslandMargin"] = floatingIslands
            ? new Thickness(margin, margin, 0, statusBarFloating ? Math.Max(2, margin * 0.5) : margin)
            : new Thickness(0);
        resources["OctopusThemeWorkspaceIslandMargin"] = floatingIslands
            ? new Thickness(margin, margin, margin, statusBarFloating ? Math.Max(2, margin * 0.5) : margin)
            : new Thickness(0);
        resources["OctopusThemeRightIslandMargin"] = floatingIslands
            ? new Thickness(0, margin, margin, statusBarFloating ? Math.Max(2, margin * 0.5) : margin)
            : new Thickness(0);

        resources["OctopusThemeIslandCornerRadius"] = new CornerRadius(islandRadius);
        resources["OctopusThemeIslandRadiusValue"] = islandRadius;
        resources["OctopusThemeIslandBorderThickness"] = floatingIslands ? new Thickness(1) : new Thickness(0);

        var composerRadius = Math.Clamp(chrome?.ComposerRadius ?? 10.0, 4.0, 28.0);
        resources["OctopusThemeComposerCornerRadius"] = new CornerRadius(composerRadius);
        resources["OctopusThemeComposerRadiusValue"] = composerRadius;

        var defaultRowCorner = ResolveArcCornerRadius(app, ArcDesignTokenKind.RadiusControl, new CornerRadius(6));
        resources["OctopusThemeRowCornerRadius"] = chrome?.RowRadius is { } rowRadius
            ? new CornerRadius(Math.Clamp(rowRadius, 0.0, 16.0))
            : defaultRowCorner;

        resources["OctopusThemeStatusBarBorderThickness"] = statusBarFloating
            ? new Thickness(0)
            : new Thickness(0, 1, 0, 0);

        resources["OctopusThemeTabCornerRadius"] = chrome?.TabStyle == ThemeTabStyle.Pill
            ? new CornerRadius(999)
            : defaultRowCorner;
    }

    private static bool IsSurfaceKey(string key) =>
        key is "sideBar.background" or "activityBar.background" or "panel.background" or "workspace.background" or "composer.background";

    private static IBrush ResolveArcBrush(Application app, ArcDesignTokenKind kind)
    {
        if (app.TryGetResource(ArcDesignTokens.Key(kind), app.ActualThemeVariant, out var value))
        {
            if (value is IBrush b) return b;
            if (value is Color c) return new ImmutableSolidColorBrush(c);
        }
        return Brushes.Transparent;
    }

    private static CornerRadius ResolveArcCornerRadius(Application app, ArcDesignTokenKind kind, CornerRadius fallback)
    {
        if (app.TryGetResource(ArcDesignTokens.Key(kind), app.ActualThemeVariant, out var value))
        {
            if (value is CornerRadius cr) return cr;
            if (value is double d) return new CornerRadius(d);
        }
        return fallback;
    }
}
