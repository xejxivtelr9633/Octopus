using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Octopus.App.Plugins;
using SkiaSharp;
using TKCode.Arc;

namespace Octopus.App.Appearance;

/// <summary>
/// Renders real-time in-app Apple Liquid Glass frosted blur (<c>SKCanvas.SaveLayer</c> backdrop filter with mild Apple
/// vibrancy saturation boost) plus a luminous top-to-bottom glass surface sheen. Scoped strictly to bounded floating
/// cards/islands so GPU memory stays well within the 48 MB Skia budget. Does zero work when no glass theme is active.
/// </summary>
public sealed class ThemeGlassBackdrop : Control
{
    public static readonly StyledProperty<double> CornerRadiusProperty =
        AvaloniaProperty.Register<ThemeGlassBackdrop, double>(nameof(CornerRadius), defaultValue: 16.0);

    public static readonly StyledProperty<double> BlurSigmaProperty =
        AvaloniaProperty.Register<ThemeGlassBackdrop, double>(nameof(BlurSigma), defaultValue: 16.0);

    public static readonly StyledProperty<double> SheenOpacityProperty =
        AvaloniaProperty.Register<ThemeGlassBackdrop, double>(nameof(SheenOpacity), defaultValue: 1.0);

    // Quantized cached backdrop filters (zero per-frame native Skia filter allocation).
    private static readonly ConcurrentDictionary<int, SKImageFilter> BlurFilters = new();

    static ThemeGlassBackdrop()
    {
        AffectsRender<ThemeGlassBackdrop>(CornerRadiusProperty, BlurSigmaProperty, SheenOpacityProperty);
    }

    public ThemeGlassBackdrop()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
    }

    public double CornerRadius
    {
        get => GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public double BlurSigma
    {
        get => GetValue(BlurSigmaProperty);
        set => SetValue(BlurSigmaProperty, value);
    }

    public double SheenOpacity
    {
        get => GetValue(SheenOpacityProperty);
        set => SetValue(SheenOpacityProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        PluginThemes.ActiveEffectsChanged += OnEffectsChanged;
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        PluginThemes.ActiveEffectsChanged -= OnEffectsChanged;
    }

    private void OnEffectsChanged(object? sender, EventArgs e) => InvalidateVisual();

    public override void Render(DrawingContext context)
    {
        if (PluginThemes.CurrentGlass is null) return;
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w < 6 || h < 6) return;

        var isDark = ArcTheme.Manager.IsDark;
        var reduceTransparency = PluginThemes.IsReduceTransparencyEnabled;
        var sigma = reduceTransparency ? 0.0 : Math.Clamp(BlurSigma, 0.0, 28.0);
        var radius = Math.Clamp(CornerRadius, 0.0, Math.Min(w, h) * 0.5);
        var sheen = Math.Clamp(SheenOpacity * (PluginThemes.IsWindowActive ? 1.0 : 0.6), 0.0, 1.5);

        context.Custom(new GlassBackdropDrawOp(new Rect(0, 0, w, h), (float)radius, (float)sigma, isDark, (float)sheen));
    }

    private static SKImageFilter GetOrCreateBackdropFilter(float sigma)
    {
        var key = Math.Clamp((int)Math.Round(sigma * 2f), 2, 60);
        return BlurFilters.GetOrAdd(key, k =>
        {
            var s = k / 2f;
            var blur = SKImageFilter.CreateBlur(s, s, SKShaderTileMode.Clamp);
            // Subtle Apple vibrancy saturation boost (~1.35x) so blurred colors stay luminous instead of muddy gray.
            const float sat = 1.35f;
            const float inv = 1f - sat;
            const float r = 0.2126f * inv;
            const float g = 0.7152f * inv;
            const float b = 0.0722f * inv;
            float[] matrix =
            [
                r + sat, g,       b,       0, 0,
                r,       g + sat, b,       0, 0,
                r,       g,       b + sat, 0, 0,
                0,       0,       0,       1, 0,
            ];
            var colorFilter = SKColorFilter.CreateColorMatrix(matrix);
            return SKImageFilter.CreateColorFilter(colorFilter, blur);
        });
    }

    private sealed class GlassBackdropDrawOp(Rect bounds, float radius, float sigma, bool isDark, float sheen) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;

        public bool Equals(ICustomDrawOperation? other) =>
            other is GlassBackdropDrawOp op
            && op.Bounds == Bounds
            && Math.Abs(op._radius - _radius) < 0.1f
            && Math.Abs(op._sigma - _sigma) < 0.1f
            && op._isDark == _isDark
            && Math.Abs(op._sheen - _sheen) < 0.01f;

        private readonly float _radius = radius;
        private readonly float _sigma = sigma;
        private readonly bool _isDark = isDark;
        private readonly float _sheen = sheen;

        public bool HitTest(Point p) => false;

        public void Dispose()
        {
        }

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature is null) return;
            using var lease = leaseFeature.Lease();
            var canvas = lease.SkCanvas;
            var skRect = new SKRect(0, 0, (float)bounds.Width, (float)bounds.Height);

            using var rrect = new SKRoundRect(skRect, _radius, _radius);
            canvas.Save();
            canvas.ClipRoundRect(rrect, SKClipOperation.Intersect, antialias: true);

            if (_sigma > 0.5f)
            {
                var filter = GetOrCreateBackdropFilter(_sigma);
                var rec = new SKCanvasSaveLayerRec
                {
                    Bounds = skRect,
                    Backdrop = filter,
                };
                canvas.SaveLayer(rec);
                canvas.Restore();
            }

            if (_sheen > 0.01f)
            {
                // Luminous vertical Liquid Glass gradient (bright overhead catch -> clear middle -> subtle bottom bounce).
                var topColor = _isDark
                    ? new SKColor(255, 255, 255, (byte)Math.Clamp((int)(22 * _sheen), 0, 90))
                    : new SKColor(255, 255, 255, (byte)Math.Clamp((int)(115 * _sheen), 0, 210));
                var midColor = _isDark
                    ? new SKColor(255, 255, 255, (byte)Math.Clamp((int)(4 * _sheen), 0, 40))
                    : new SKColor(255, 255, 255, (byte)Math.Clamp((int)(28 * _sheen), 0, 120));
                var botColor = _isDark
                    ? new SKColor(255, 255, 255, (byte)Math.Clamp((int)(14 * _sheen), 0, 70))
                    : new SKColor(255, 255, 255, (byte)Math.Clamp((int)(68 * _sheen), 0, 165));

                using var shader = SKShader.CreateLinearGradient(
                    new SKPoint(0, 0),
                    new SKPoint(0, skRect.Height),
                    [topColor, midColor, botColor],
                    [0f, 0.48f, 1f],
                    SKShaderTileMode.Clamp);
                using var paint = new SKPaint { Shader = shader, IsAntialias = true };
                canvas.DrawRoundRect(rrect, paint);
            }

            canvas.Restore();
        }
    }
}
