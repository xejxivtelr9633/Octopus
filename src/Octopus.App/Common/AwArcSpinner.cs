using AwA.Arc;
using AwA.Arc.Motion;
using AwAUI.Graphics;
using AwAUI.UI;

namespace Octopus.App.Common;

/// <summary>
/// 1:1 AwAUI port of Arc's Avalonia <c>ArcSpinner</c> (the loading ring used by the agent timeline): a 1.5px ring with
/// one open quarter in the foreground colour, spinning once every 0.7s (linear). Under reduced motion it rests at its
/// angle and breathes in opacity (1 → 0.45 → 1 every 1.8s); with motion off it is still. Ticks on the shared
/// <see cref="ArcCoalescedClock"/> only while mounted, so idle timelines keep zero timers.
/// </summary>
public sealed class AwArcSpinner : Component
{
    /// <summary>One turn in seconds (Arc: 0.7s).</summary>
    public const double TurnSeconds = 0.7;

    private const double PulsePeriodSeconds = 1.8;

    private readonly Ref<Element> _surfaceRef = new();
    private readonly PathBuilder _arcBuilder = new();
    private Action<DrawingSurfacePaintContext>? _drawDelegate;
    private Action? _tickDelegate;
    private IDisposable? _subscription;
    private TimeSpan _lastTick;
    private bool _hasLastTick;
    private double _angle;
    private double _pulse;

    /// <summary>Square size in DIPs (the Avalonia timeline uses 10 for step rows and 11 for the live status bar).</summary>
    public float Size { get; set; } = 10f;

    public float Thickness { get; set; } = 1.5f;

    /// <summary>Current rotation in degrees (exposed for tests).</summary>
    public double Angle => _angle;

    protected override bool PropsEqual(Component other) =>
        other is AwArcSpinner o && Size.Equals(o.Size) && Thickness.Equals(o.Thickness);

    protected override void AdoptProps(Component other)
    {
        var o = (AwArcSpinner)other;
        Size = o.Size;
        Thickness = o.Thickness;
    }

    protected override void OnMount() => SyncSubscription();

    protected override void OnUnmount() => StopSubscription();

    protected override Node Build()
    {
        _drawDelegate ??= Paint;
        var surface = new DrawingSurface(_drawDelegate)
        {
            Ref = _surfaceRef,
            Width = Size,
            Height = Size,
            ClipToBounds = false,
            Style = FormattableString.Invariant(
                $"display:block;flex-shrink:0;width:{Size:0.##}px;height:{Size:0.##}px;pointer-events:none;"),
        };
        surface.Attributes["data-slot"] = "arc-spinner";
        return surface;
    }

    private void SyncSubscription()
    {
        if (ArcThemeManager.MotionLevel == ArcMotionLevel.Off)
        {
            StopSubscription();
            return;
        }

        if (_subscription is not null || Root is not { Clock: { } clock } root)
        {
            return;
        }

        _lastTick = clock.Now;
        _hasLastTick = true;
        _tickDelegate ??= OnTick;
        _subscription = ArcCoalescedClock.Subscribe(root, _tickDelegate);
    }

    private void StopSubscription()
    {
        _subscription?.Dispose();
        _subscription = null;
        _hasLastTick = false;
    }

    private void OnTick()
    {
        if (!IsMounted)
        {
            StopSubscription();
            return;
        }

        var dt = 1.0 / 60.0;
        if (Root?.Clock is { } clock)
        {
            var now = clock.Now;
            if (_hasLastTick)
            {
                dt = Math.Clamp((now - _lastTick).TotalSeconds, 0.0, 0.05);
            }

            _lastTick = now;
            _hasLastTick = true;
        }

        if (ArcThemeManager.MotionLevel == ArcMotionLevel.Full)
        {
            _angle = (_angle + (dt / TurnSeconds * 360.0)) % 360.0;
        }
        else
        {
            _pulse = (_pulse + dt) % PulsePeriodSeconds;
        }

        (_surfaceRef.Current as DrawingSurfaceElement)?.InvalidatePaint();
    }

    /// <summary>Arc <c>ArcBusyPulse.Opacity</c>: 1 at 0, 0.45 half a period in, sine ease in and out.</summary>
    internal static double PulseOpacity(double seconds)
    {
        if (!(seconds > 0.0) || !double.IsFinite(seconds))
        {
            return 1.0;
        }

        var phase = seconds % PulsePeriodSeconds / PulsePeriodSeconds;
        var tri = phase < 0.5 ? phase * 2.0 : (1.0 - phase) * 2.0;
        return 1.0 - (0.55 * (1.0 - Math.Cos(Math.PI * tri)) / 2.0);
    }

    private void Paint(DrawingSurfacePaintContext ctx)
    {
        var box = ctx.ContentBox;
        if (box.Width <= 1f || box.Height <= 1f)
        {
            return;
        }

        var tokens = ArcThemeManager.PeekTokens();
        var color = tokens.Foreground;
        var level = ArcThemeManager.MotionLevel;
        if (level == ArcMotionLevel.Reduced)
        {
            color = color.WithAlpha(color.A * (float)PulseOpacity(_pulse));
        }

        var thickness = Math.Max(0.5f, Thickness);
        var radius = (MathF.Min(box.Width, box.Height) - thickness) / 2f;
        if (radius <= 0.5f)
        {
            return;
        }

        // Avalonia draws a 270° arc from +45° (bottom-right) clockwise to -45° (top-right) and rotates it by Angle.
        var start = (float)((Math.PI / 4.0) + (_angle * Math.PI / 180.0));
        _arcBuilder.Clear();
        _arcBuilder.AddArc(box.Center, radius, radius, start, (float)(Math.PI * 1.5));
        ctx.DrawingContext.StrokePath(_arcBuilder.ToPathShared(), color, new Stroke(thickness));
    }
}
