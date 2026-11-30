using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Octopus.App.Plugins;
using Octopus.Core.Plugins;
using Octopus.Plugins.Themes;
using TKCode.Arc;

namespace Octopus.App.Appearance;

/// <summary>
/// Renders declarative background layers behind the workspace:
/// - Sci-fi grid / dot matrix when <see cref="AmbientGridEffect"/> is active,
/// - Apple Liquid Glass fallback atmospheric mesh (when OS backdrop blur is unavailable), pre-baked frost micro-noise
///   grain, and inactive-window matte breathing veil when <see cref="GlassEffect"/> is active.
/// Zero cost when neither effect is enabled.
/// </summary>
public sealed class ThemeAmbientGridOverlay : Control
{
    private static WriteableBitmap? s_sharedNoiseTile;

    private DrawingBrush? _cachedDotsBrush;
    private Pen? _cachedGridPen;
    private Color _cachedColor;
    private ImageBrush? _cachedNoiseBrush;
    private double _cachedNoiseOpacity = -1;

    private bool? _cachedMeshDark;
    private LinearGradientBrush? _meshBaseBrush;
    private RadialGradientBrush? _meshOrbA;
    private RadialGradientBrush? _meshOrbB;
    private RadialGradientBrush? _meshOrbC;

    public ThemeAmbientGridOverlay()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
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

    private void OnEffectsChanged(object? sender, EventArgs e)
    {
        _cachedDotsBrush = null;
        _cachedGridPen = null;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var fx = PluginThemes.CurrentEffects;
        if (fx is null) return;

        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w < 8 || h < 8) return;

        if (fx.Glass is { } glass)
        {
            RenderGlassBackdrop(context, new Rect(0, 0, w, h), glass);
        }

        var grid = fx.AmbientGrid;
        if (grid is null || grid.Opacity <= 0.001) return;

        var tint = Color.FromRgb(0x38, 0xBD, 0xF8);
        if (ThemeColor.TryParse(PluginThemes.CurrentAccentHex, out var acc))
        {
            tint = Color.FromRgb(acc.R, acc.G, acc.B);
        }

        var alpha = (byte)Math.Clamp((int)Math.Round(255 * grid.Opacity), 1, 80);
        var color = Color.FromArgb(alpha, tint.R, tint.G, tint.B);
        if (color != _cachedColor)
        {
            _cachedDotsBrush = null;
            _cachedGridPen = null;
            _cachedColor = color;
        }

        if (string.Equals(grid.Pattern, "dots", StringComparison.OrdinalIgnoreCase))
        {
            var dotsBrush = _cachedDotsBrush ??= CreateDotsTileBrush(color);
            context.FillRectangle(dotsBrush, new Rect(0, 0, w, h));
            return;
        }

        const double cell = 28.0;
        var pen = _cachedGridPen ??= new Pen(new SolidColorBrush(color), 1.0);
        for (var x = cell; x < w; x += cell)
        {
            context.DrawLine(pen, new Point(x, 0), new Point(x, h));
        }
        for (var y = cell; y < h; y += cell)
        {
            context.DrawLine(pen, new Point(0, y), new Point(w, y));
        }
    }

    private void RenderGlassBackdrop(DrawingContext context, Rect rect, GlassEffect glass)
    {
        var isDark = ArcTheme.Manager.IsDark;
        var reduceTransparency = PluginThemes.IsReduceTransparencyEnabled;
        var nativeBackdrop = PluginThemes.IsNativeGlassBackdropActive;

        // 1. Graceful fallback when OS compositor blur is unavailable (Linux X11, Remote Desktop, Simulated mode):
        //    paint a calm Apple-style atmospheric wallpaper mesh behind the translucent glass panels.
        if (!nativeBackdrop)
        {
            if (reduceTransparency || !glass.FallbackMesh)
            {
                var flat = isDark ? Color.FromRgb(0x14, 0x17, 0x20) : Color.FromRgb(0xE6, 0xEC, 0xF5);
                context.FillRectangle(new SolidColorBrush(flat), rect);
            }
            else
            {
                EnsureMeshBrushes(isDark);
                context.FillRectangle(_meshBaseBrush!, rect);
                context.FillRectangle(_meshOrbA!, rect);
                context.FillRectangle(_meshOrbB!, rect);
                context.FillRectangle(_meshOrbC!, rect);
            }
        }

        // 2. Subtle frosted micro-noise grain (single shared 128x128 tile across the whole app, ~64 KB).
        if (glass.FrostNoiseOpacity > 0.001 && !reduceTransparency)
        {
            var opacity = Math.Clamp(glass.FrostNoiseOpacity, 0.0, 0.10);
            if (_cachedNoiseBrush is null || Math.Abs(_cachedNoiseOpacity - opacity) > 0.0005)
            {
                _cachedNoiseOpacity = opacity;
                _cachedNoiseBrush = new ImageBrush(GetOrCreateNoiseTile())
                {
                    TileMode = TileMode.Tile,
                    Stretch = Stretch.None,
                    SourceRect = new RelativeRect(0, 0, 128, 128, RelativeUnit.Absolute),
                    DestinationRect = new RelativeRect(0, 0, 128, 128, RelativeUnit.Absolute),
                    Opacity = opacity,
                };
            }
            context.FillRectangle(_cachedNoiseBrush, rect);
        }

        // 3. Authentic macOS inactive-window breathing: slightly calmer matte veil when unfocused.
        if (!PluginThemes.IsWindowActive && nativeBackdrop && !reduceTransparency)
        {
            var veilColor = isDark
                ? Color.FromArgb(24, 20, 23, 32)
                : Color.FromArgb(32, 240, 244, 250);
            context.FillRectangle(new SolidColorBrush(veilColor), rect);
        }
    }

    private void EnsureMeshBrushes(bool isDark)
    {
        if (_cachedMeshDark == isDark && _meshBaseBrush is not null) return;
        _cachedMeshDark = isDark;
        if (isDark)
        {
            _meshBaseBrush = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops =
                [
                    new GradientStop(Color.FromRgb(0x0C, 0x15, 0x2B), 0.0),
                    new GradientStop(Color.FromRgb(0x14, 0x1E, 0x3B), 0.52),
                    new GradientStop(Color.FromRgb(0x0E, 0x14, 0x26), 1.0),
                ],
            };
            _meshOrbA = CreateMeshOrb(0.18, 0.16, 0.62, Color.FromArgb(72, 0x38, 0xBD, 0xF8));
            _meshOrbB = CreateMeshOrb(0.84, 0.22, 0.56, Color.FromArgb(62, 0x81, 0x8C, 0xF8));
            _meshOrbC = CreateMeshOrb(0.50, 0.90, 0.68, Color.FromArgb(54, 0x0E, 0xA5, 0xE9));
        }
        else
        {
            _meshBaseBrush = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops =
                [
                    new GradientStop(Color.FromRgb(0xDC, 0xEC, 0xFD), 0.0),
                    new GradientStop(Color.FromRgb(0xE8, 0xEA, 0xFC), 0.52),
                    new GradientStop(Color.FromRgb(0xD8, 0xF0, 0xF8), 1.0),
                ],
            };
            _meshOrbA = CreateMeshOrb(0.16, 0.18, 0.62, Color.FromArgb(95, 0x7D, 0xD3, 0xFC));
            _meshOrbB = CreateMeshOrb(0.84, 0.18, 0.58, Color.FromArgb(88, 0xC4, 0xB5, 0xFD));
            _meshOrbC = CreateMeshOrb(0.54, 0.90, 0.66, Color.FromArgb(82, 0x67, 0xE8, 0xF9));
        }
    }

    private static RadialGradientBrush CreateMeshOrb(double cx, double cy, double radius, Color color) =>
        new()
        {
            Center = new RelativePoint(cx, cy, RelativeUnit.Relative),
            GradientOrigin = new RelativePoint(cx, cy, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(radius, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(radius, RelativeUnit.Relative),
            GradientStops =
            [
                new GradientStop(color, 0.0),
                new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 1.0),
            ],
        };

    private static WriteableBitmap GetOrCreateNoiseTile()
    {
        if (s_sharedNoiseTile is not null) return s_sharedNoiseTile;
        const int size = 128;
        var bitmap = new WriteableBitmap(new PixelSize(size, size), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var fb = bitmap.Lock())
        {
            var buffer = new byte[size * size * 4];
            // Deterministic lightweight xorshift32 monochrome grain (avoids banding on large glass surfaces).
            uint state = 0x5EED1234;
            for (var i = 0; i < buffer.Length; i += 4)
            {
                state ^= state << 13;
                state ^= state >> 17;
                state ^= state << 5;
                var v = (byte)(state & 0xFF);
                buffer[i] = v;
                buffer[i + 1] = v;
                buffer[i + 2] = v;
                buffer[i + 3] = 255;
            }
            System.Runtime.InteropServices.Marshal.Copy(buffer, 0, fb.Address, buffer.Length);
        }
        s_sharedNoiseTile = bitmap;
        return bitmap;
    }

    private static DrawingBrush CreateDotsTileBrush(Color color)
    {
        const double tileSize = 24.0;
        var drawing = new GeometryDrawing
        {
            Brush = new SolidColorBrush(color),
            Geometry = new EllipseGeometry(new Rect(tileSize * 0.5 - 1.0, tileSize * 0.5 - 1.0, 2.0, 2.0)),
        };
        return new DrawingBrush(drawing)
        {
            TileMode = TileMode.Tile,
            SourceRect = new RelativeRect(0, 0, tileSize, tileSize, RelativeUnit.Absolute),
            DestinationRect = new RelativeRect(0, 0, tileSize, tileSize, RelativeUnit.Absolute),
            Stretch = Stretch.None,
        };
    }
}
