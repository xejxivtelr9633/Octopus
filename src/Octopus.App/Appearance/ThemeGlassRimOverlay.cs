using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Octopus.App.Plugins;
using TKCode.Arc;

namespace Octopus.App.Appearance;

/// <summary>
/// Renders Apple Liquid Glass double-rim specular highlights (outer hairline silhouette + directional Fresnel white
/// specular edge + soft inner top sheen + optional pointer-following glint) on floating cards, capsules, and modals.
/// Strictly event-driven (zero timers, zero idle CPU/GPU cost) and does zero work when no glass theme is active.
/// </summary>
public sealed class ThemeGlassRimOverlay : Control
{
    public static readonly StyledProperty<double> CornerRadiusProperty =
        AvaloniaProperty.Register<ThemeGlassRimOverlay, double>(nameof(CornerRadius), defaultValue: 12.0);

    public static readonly StyledProperty<double> IntensityScaleProperty =
        AvaloniaProperty.Register<ThemeGlassRimOverlay, double>(nameof(IntensityScale), defaultValue: 1.0);

    private Control? _trackedParent;
    private Point? _pointerNorm;

    static ThemeGlassRimOverlay()
    {
        AffectsRender<ThemeGlassRimOverlay>(CornerRadiusProperty, IntensityScaleProperty);
    }

    public ThemeGlassRimOverlay()
    {
        IsHitTestVisible = false;
        ClipToBounds = false;
    }

    public double CornerRadius
    {
        get => GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public double IntensityScale
    {
        get => GetValue(IntensityScaleProperty);
        set => SetValue(IntensityScaleProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        PluginThemes.ActiveEffectsChanged += OnEffectsChanged;
        AttachPointerTracker();
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        PluginThemes.ActiveEffectsChanged -= OnEffectsChanged;
        DetachPointerTracker();
    }

    private void OnEffectsChanged(object? sender, EventArgs e)
    {
        AttachPointerTracker();
        InvalidateVisual();
    }

    private void AttachPointerTracker()
    {
        var rim = PluginThemes.CurrentGlass?.SpecularRim;
        var wantsPointer = rim is { Enabled: true, PointerFollow: true } && !PluginThemes.IsReduceMotionEnabled;
        if (!wantsPointer)
        {
            DetachPointerTracker();
            return;
        }
        var target = Parent as Control;
        if (ReferenceEquals(_trackedParent, target)) return;
        DetachPointerTracker();
        if (target is null) return;
        _trackedParent = target;
        _trackedParent.PointerMoved += OnParentPointerMoved;
        _trackedParent.PointerExited += OnParentPointerExited;
    }

    private void DetachPointerTracker()
    {
        if (_trackedParent is not null)
        {
            _trackedParent.PointerMoved -= OnParentPointerMoved;
            _trackedParent.PointerExited -= OnParentPointerExited;
            _trackedParent = null;
        }
        _pointerNorm = null;
    }

    private void OnParentPointerMoved(object? sender, PointerEventArgs e)
    {
        if (Bounds.Width < 8 || Bounds.Height < 8) return;
        var pos = e.GetPosition(this);
        var nx = Math.Clamp(pos.X / Bounds.Width, 0.0, 1.0);
        var ny = Math.Clamp(pos.Y / Bounds.Height, 0.0, 1.0);
        if (_pointerNorm is { } prev && Math.Abs(prev.X - nx) < 0.015 && Math.Abs(prev.Y - ny) < 0.015) return;
        _pointerNorm = new Point(nx, ny);
        InvalidateVisual();
    }

    private void OnParentPointerExited(object? sender, PointerEventArgs e)
    {
        if (_pointerNorm is null) return;
        _pointerNorm = null;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var rim = PluginThemes.CurrentGlass?.SpecularRim;
        if (rim is null || !rim.Enabled || rim.Intensity <= 0.001) return;
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w < 6 || h < 6) return;

        var isDark = ArcTheme.Manager.IsDark;
        var inactiveScale = PluginThemes.IsWindowActive ? 1.0 : 0.55;
        var intensity = Math.Clamp(rim.Intensity * IntensityScale * inactiveScale, 0.0, 1.0);
        var radius = Math.Clamp(CornerRadius, 0.0, Math.Min(w, h) * 0.5);
        DrawDoubleRim(context, new Rect(0, 0, w, h), radius, isDark, intensity, _pointerNorm);
    }

    /// <summary>
    /// Draws Apple Liquid Glass double-rim geometry:
    /// 1) 0.75px outer dark silhouette hairline (keeps pills legible on pure-white wallpapers),
    /// 2) 1.25px directional Fresnel bright white specular edge (top-left + bottom-right refraction),
    /// 3) Subtle inner top sheen,
    /// 4) Optional cursor-tracking specular glint.
    /// </summary>
    internal static void DrawDoubleRim(
        DrawingContext context,
        Rect rect,
        double radius,
        bool isDark,
        double intensity,
        Point? pointerNorm,
        bool boosted = false)
    {
        if (intensity <= 0.01) return;

        // 1. Outer hairline contour for crisp separation against bright or busy desktop wallpapers.
        var outerAlpha = (byte)Math.Clamp((int)Math.Round((isDark ? 92 : 34) * Math.Max(0.45, intensity)), 12, 130);
        var outerPen = new Pen(new SolidColorBrush(Color.FromArgb(outerAlpha, 0, 0, 0)), 0.85);
        context.DrawRectangle(null, outerPen, new RoundedRect(rect.Inflate(0.35), radius + 0.35));

        // 2. Inner top specular sheen (subtle curved glass overhead reflection).
        var sheenAlpha = (byte)Math.Clamp((int)Math.Round((isDark ? 26 : 96) * intensity), 4, 130);
        var sheenRect = new Rect(rect.X + 1, rect.Y + 1, Math.Max(0, rect.Width - 2), Math.Max(0, rect.Height * 0.42));
        if (sheenRect.Width > 4 && sheenRect.Height > 3)
        {
            var sheenBrush = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0.5, 0.0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0.5, 1.0, RelativeUnit.Relative),
                GradientStops =
                [
                    new GradientStop(Color.FromArgb(sheenAlpha, 255, 255, 255), 0.0),
                    new GradientStop(Color.FromArgb(0, 255, 255, 255), 1.0),
                ],
            };
            using (context.PushClip(new RoundedRect(rect.Deflate(0.75), Math.Max(0, radius - 0.75))))
            {
                context.FillRectangle(sheenBrush, sheenRect);
            }
        }

        // 3. Directional Fresnel white specular rim (bright top-left & bottom-right glass catch).
        var peakAlpha = (byte)Math.Clamp((int)Math.Round((isDark ? 168 : 235) * intensity * (boosted ? 1.15 : 1.0)), 18, 250);
        var midAlpha = (byte)Math.Clamp((int)Math.Round((isDark ? 34 : 90) * intensity), 8, 120);
        var tailAlpha = (byte)Math.Clamp((int)Math.Round((isDark ? 110 : 185) * intensity), 14, 220);

        var fresnelBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0.0, 0.0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1.0, 1.0, RelativeUnit.Relative),
            GradientStops =
            [
                new GradientStop(Color.FromArgb(peakAlpha, 255, 255, 255), 0.00),
                new GradientStop(Color.FromArgb(midAlpha, 255, 255, 255), 0.34),
                new GradientStop(Color.FromArgb((byte)(midAlpha / 2), 255, 255, 255), 0.64),
                new GradientStop(Color.FromArgb(tailAlpha, 255, 255, 255), 1.00),
            ],
        };
        var rimThickness = boosted ? 1.5 : 1.2;
        var fresnelPen = new Pen(fresnelBrush, rimThickness);
        context.DrawRectangle(null, fresnelPen, new RoundedRect(rect.Deflate(0.5), Math.Max(0, radius - 0.5)));

        // 4. Optional cursor-following specular glint along the glass rim (event-driven, zero timer).
        if (pointerNorm is { } pt)
        {
            var glintAlpha = (byte)Math.Clamp((int)Math.Round((isDark ? 215 : 255) * intensity), 24, 255);
            var glintBrush = new RadialGradientBrush
            {
                Center = new RelativePoint(pt.X, pt.Y, RelativeUnit.Relative),
                GradientOrigin = new RelativePoint(pt.X, pt.Y, RelativeUnit.Relative),
                RadiusX = new RelativeScalar(0.42, RelativeUnit.Relative),
                RadiusY = new RelativeScalar(0.85, RelativeUnit.Relative),
                GradientStops =
                [
                    new GradientStop(Color.FromArgb(glintAlpha, 255, 255, 255), 0.0),
                    new GradientStop(Color.FromArgb((byte)(glintAlpha / 4), 255, 255, 255), 0.52),
                    new GradientStop(Color.FromArgb(0, 255, 255, 255), 1.0),
                ],
            };
            var glintPen = new Pen(glintBrush, boosted ? 1.75 : 1.45);
            context.DrawRectangle(null, glintPen, new RoundedRect(rect.Deflate(0.5), Math.Max(0, radius - 0.5)));
        }
    }
}
