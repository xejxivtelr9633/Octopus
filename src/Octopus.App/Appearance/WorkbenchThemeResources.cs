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
        // Preserve each original role when a theme does not supply a status bar foreground.
        new("statusBar.foreground", "OctopusThemeStatusBarMutedForeground", ArcDesignTokenKind.TextMuted),
        new("statusBar.foreground", "OctopusThemeStatusBarHoverForeground", ArcDesignTokenKind.Foreground),
        new("statusBar.foreground", "OctopusThemeStatusBarAccentForeground", ArcDesignTokenKind.AccentStrong),
        new("statusBar.border", "OctopusThemeStatusBarBorder", ArcDesignTokenKind.BorderSubtle),
        new("splitter.background", "OctopusThemeSplitterBackground", ArcDesignTokenKind.SurfaceMuted),
        new("composer.background", "OctopusThemeComposerBackground", ArcDesignTokenKind.Surface),
        new("composer.border", "OctopusThemeComposerBorder", ArcDesignTokenKind.Border),
        new("composer.focusBorder", "OctopusThemeComposerFocusBorder", ArcDesignTokenKind.Accent),
        new("capsule.background", "OctopusThemeCapsuleBackground", ArcDesignTokenKind.Surface),
        new("capsule.border", "OctopusThemeCapsuleBorder", ArcDesignTokenKind.Border),
        new("input.background", "OctopusThemeInputBackground", ArcDesignTokenKind.Surface),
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
        var glass = theme?.Effects?.Glass;
        var nativeBackdrop = PluginThemes.IsNativeGlassBackdropActive;

        foreach (var mapping in ColorMappings)
        {
            IBrush brush;
            if (workbench is not null
                && workbench.TryGetValue(mapping.WorkbenchKey, out var hex)
                && ThemeColor.TryParse(hex, out var tc))
            {
                var alpha = tc.A;
                var r = tc.R;
                var g = tc.G;
                var b = tc.B;
                if (reduceTransparency && alpha > 0 && alpha < 0xD8 && IsSurfaceKey(mapping.WorkbenchKey))
                {
                    // The color was authored as a translucent tint over the desktop. Raising the alpha alone turns a
                    // black veil (e.g. input.background #0000000B) into a solid black slab, so first composite it over
                    // the opaque backdrop the theme assumes, then apply the opaque-ified alpha to that mixture.
                    var t = alpha / 255.0;
                    var backdrop = theme?.Appearance == ThemeAppearance.Dark ? 0 : 255;
                    r = (byte)Math.Round(r * t + backdrop * (1 - t));
                    g = (byte)Math.Round(g * t + backdrop * (1 - t));
                    b = (byte)Math.Round(b * t + backdrop * (1 - t));
                    alpha = 0xE6;
                }
                else if (glass is not null && !nativeBackdrop && alpha > 0 && IsGlassSurfaceKey(mapping.WorkbenchKey))
                {
                    var minimumOpacity = mapping.WorkbenchKey == "workspace.background" ? glass.WorkspaceOpacity : glass.TintOpacity;
                    alpha = Math.Max(alpha, OpacityByte(minimumOpacity));
                }
                brush = new ImmutableSolidColorBrush(Color.FromArgb(alpha, r, g, b));
            }
            else if (mapping.TransparentFallback)
            {
                brush = Brushes.Transparent;
            }
            else
            {
                brush = ResolveArcBrush(app, mapping.FallbackToken);
            }
            Set(resources, mapping.ResourceKey, brush);
        }

        // The global hover fill may have poor contrast on an independently colored status bar.
        var statusHover = ResolveArcBrush(app, ArcDesignTokenKind.BorderSubtle);
        if (workbench is not null && workbench.TryGetValue("statusBar.foreground", out var statusForeground)
            && ThemeColor.TryParse(statusForeground, out var foreground))
        {
            statusHover = new ImmutableSolidColorBrush(Color.FromArgb(
                (byte)Math.Round(foreground.A * 0.12), foreground.R, foreground.G, foreground.B));
        }
        Set(resources, "OctopusThemeStatusBarHoverBackground", statusHover);

        ApplyChromeMetrics(app, resources, theme?.Chrome);
    }

    private static void ApplyChromeMetrics(Application app, IResourceDictionary resources, ThemeChrome? chrome)
    {
        var floatingIslands = chrome?.Layout == ThemeChromeLayout.FloatingIslands;
        var margin = floatingIslands ? Math.Clamp(chrome?.IslandMargin ?? 8.0, 0.0, 16.0) : 0.0;
        var islandRadius = floatingIslands ? Math.Clamp(chrome?.IslandRadius ?? 16.0, 0.0, 24.0) : 0.0;
        var statusBarFloating = chrome?.StatusBarStyle == ThemeStatusBarStyle.Floating;
        var topInset = floatingIslands && !OperatingSystem.IsMacOS() ? margin : 0.0;
        var bottomInset = statusBarFloating ? Math.Max(2, margin * 0.5) : margin;

        Set(resources, "OctopusThemeSidebarIslandMargin", floatingIslands
            ? new Thickness(margin, topInset, 0, margin)
            : new Thickness(0));
        Set(resources, "OctopusThemeWorkspaceIslandMargin", floatingIslands
            ? new Thickness(margin, topInset, margin, bottomInset)
            : new Thickness(0));
        Set(resources, "OctopusThemeRightIslandMargin", floatingIslands
            ? new Thickness(0, topInset, margin, margin)
            : new Thickness(0));
        Set(resources, "OctopusThemeTopRightMargin", floatingIslands
            ? new Thickness(0, topInset, margin + 6, 0)
            : new Thickness(0, 0, 6, 0));
        Set(resources, "OctopusThemeCollapsedLeadMargin", floatingIslands
            ? new Thickness(margin, topInset, 0, 0)
            : new Thickness(0));

        Set(resources, "OctopusThemeIslandCornerRadius", new CornerRadius(islandRadius));
        Set(resources, "OctopusThemeIslandRadiusValue", islandRadius);
        Set(resources, "OctopusThemeIslandBorderThickness", floatingIslands ? new Thickness(1) : new Thickness(0));

        var composerRadius = Math.Clamp(chrome?.ComposerRadius ?? 10.0, 4.0, 28.0);
        Set(resources, "OctopusThemeComposerCornerRadius", new CornerRadius(composerRadius));
        Set(resources, "OctopusThemeComposerRadiusValue", composerRadius);

        var defaultRowCorner = ResolveArcCornerRadius(app, ArcDesignTokenKind.RadiusControl, new CornerRadius(6));
        Set(resources, "OctopusThemeRowCornerRadius", chrome?.RowRadius is { } rowRadius
            ? new CornerRadius(Math.Clamp(rowRadius, 0.0, 16.0))
            : defaultRowCorner);

        Set(resources, "OctopusThemeStatusBarBorderThickness", statusBarFloating
            ? new Thickness(0)
            : new Thickness(0, 1, 0, 0));

        Set(resources, "OctopusThemeTabCornerRadius", chrome?.TabStyle == ThemeTabStyle.Pill
            ? new CornerRadius(999)
            : defaultRowCorner);
    }

    /// <summary>
    /// Stores <paramref name="value"/> unless the dictionary already holds an equal one. Avalonia announces every write
    /// to the whole UI, equal or not (each dynamic resource looks its key up again): rewriting all of these when nothing
    /// changed cost ~25 ms per 1000 elements, and it happened on every window focus change.
    /// </summary>
    private static void Set(IResourceDictionary resources, string key, object value)
    {
        if (resources.ContainsKey(key) && resources.TryGetValue(key, out var current) && Equals(current, value)) return;
        resources[key] = value;
    }

    private static bool IsSurfaceKey(string key) =>
        key is "sideBar.background" or "activityBar.background" or "panel.background" or "workspace.background" or "composer.background"
            or "capsule.background" or "input.background" or "tooltip.background" or "settings.background" or "settings.sideBarBackground";

    private static bool IsGlassSurfaceKey(string key) =>
        key is "sideBar.background" or "activityBar.background" or "panel.background" or "workspace.background" or "composer.background"
            or "settings.background" or "settings.sideBarBackground";

    private static byte OpacityByte(double opacity) =>
        (byte)Math.Round(Math.Clamp(opacity, 0.0, 1.0) * 255.0);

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
