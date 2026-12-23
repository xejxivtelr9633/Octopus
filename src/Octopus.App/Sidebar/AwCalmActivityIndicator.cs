using AwA.Arc;
using AwA.Arc.Motion;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;

namespace Octopus.App.Sidebar;

internal enum AwCalmIndicatorKind : byte
{
    Ring,
    PulseDot,
    ShimmerBar,
}

/// <summary>
/// Coalesced GPU-SDF sidebar activity indicator driven by <see cref="ArcCoalescedClock"/> instead of
/// 60 Hz CSS infinite keyframe animations. Avoids waking the full window at 60 fps and avoids CSS
/// opacity offscreen GPU layers (<c>HoistIndependentLayers</c>) during multi-agent streaming.
/// </summary>
internal sealed class AwCalmActivityIndicator : Component
{
    private readonly Ref<Element> _surfaceRef = new();
    private IDisposable? _subscription;
    private Action<DrawingSurfacePaintContext>? _drawDelegate;
    private Action? _tickDelegate;
    private TimeSpan _startTime;
    private TimeSpan _currentTime;
    private bool _hasStartTime;

    public AwCalmIndicatorKind Kind { get; set; }

    public bool IsWaiting { get; set; }

    public bool ReducedMotion { get; set; }

    public float WidthPx { get; set; } = 12f;

    public float HeightPx { get; set; } = 12f;

    protected override bool PropsEqual(Component other) =>
        other is AwCalmActivityIndicator o
        && Kind == o.Kind
        && IsWaiting == o.IsWaiting
        && ReducedMotion == o.ReducedMotion
        && WidthPx.Equals(o.WidthPx)
        && HeightPx.Equals(o.HeightPx);

    protected override void AdoptProps(Component other)
    {
        var o = (AwCalmActivityIndicator)other;
        Kind = o.Kind;
        IsWaiting = o.IsWaiting;
        ReducedMotion = o.ReducedMotion;
        WidthPx = o.WidthPx;
        HeightPx = o.HeightPx;
        if (IsMounted)
        {
            SyncSubscription();
        }
    }

    protected override void OnMount()
    {
        SyncSubscription();
    }

    protected override void OnUnmount()
    {
        StopSubscription();
    }

    private void SyncSubscription()
    {
        if (ReducedMotion || ArcThemeManager.MotionLevel == ArcMotionLevel.Off)
        {
            StopSubscription();
            return;
        }

        if (_subscription is not null || Root is not { Clock: { } clock } root)
        {
            return;
        }

        _startTime = clock.Now;
        _currentTime = _startTime;
        _hasStartTime = true;
        _tickDelegate ??= OnTick;
        _subscription = ArcCoalescedClock.Subscribe(root, _tickDelegate);
    }

    private void StopSubscription()
    {
        _subscription?.Dispose();
        _subscription = null;
        _hasStartTime = false;
    }

    private void OnTick()
    {
        if (!IsMounted)
        {
            StopSubscription();
            return;
        }

        if (Root?.Clock is { } clock)
        {
            if (!_hasStartTime)
            {
                _startTime = clock.Now;
                _hasStartTime = true;
            }

            _currentTime = clock.Now;
        }

        (_surfaceRef.Current as DrawingSurfaceElement)?.InvalidatePaint();
    }

    protected override Node Build()
    {
        _drawDelegate ??= PaintSurface;
        return new DrawingSurface(_drawDelegate)
        {
            Ref = _surfaceRef,
            Width = WidthPx,
            Height = HeightPx,
            ClipToBounds = false,
            Style = FormattableString.Invariant($"display:block;width:{WidthPx:0.##}px;height:{HeightPx:0.##}px;pointer-events:none;"),
        };
    }

    private void PaintSurface(DrawingSurfacePaintContext ctx)
    {
        var box = ctx.ContentBox;
        if (box.Width <= 1f || box.Height <= 1f)
        {
            return;
        }

        var dc = ctx.DrawingContext;
        var tokens = ArcThemeManager.PeekTokens();
        var accent = IsWaiting ? tokens.Warning : tokens.Accent;
        var elapsed = _hasStartTime ? Math.Max(0.0, (_currentTime - _startTime).TotalSeconds) : 0.0;

        switch (Kind)
        {
            case AwCalmIndicatorKind.PulseDot:
            {
                var center = box.Center;
                var coreRadius = MathF.Min(box.Width, box.Height) * 0.25f;
                if (ReducedMotion || ArcThemeManager.MotionLevel == ArcMotionLevel.Off)
                {
                    dc.FillCircle(center, MathF.Min(box.Width, box.Height) * 0.45f, accent.WithAlpha(0.22f));
                }
                else
                {
                    var phase = (elapsed % 1.8) / 1.8;
                    var wave = 0.5 - 0.5 * Math.Cos(phase * Math.PI * 2.0);
                    var haloRadius = MathF.Min(box.Width, box.Height) * (0.28f + 0.20f * (float)wave);
                    var haloAlpha = (float)(0.42 - 0.30 * wave);
                    dc.FillCircle(center, haloRadius, accent.WithAlpha(haloAlpha));
                }

                dc.FillCircle(center, coreRadius, accent);
                break;
            }

            case AwCalmIndicatorKind.ShimmerBar:
            {
                var barRadius = box.Height * 0.5f;
                dc.FillRoundRect(new RoundRect(box, barRadius), tokens.ControlTrack);
                var glowW = MathF.Min(box.Width * 0.5f, 8f);
                if (ReducedMotion || ArcThemeManager.MotionLevel == ArcMotionLevel.Off)
                {
                    var gx = box.X + (box.Width - glowW) * 0.5f;
                    dc.FillRoundRect(new RoundRect(new Rect(gx, box.Y, glowW, box.Height), barRadius), accent.WithAlpha(0.65f));
                }
                else
                {
                    var phase = (elapsed % 1.65) / 1.65;
                    var wave = 0.5 - 0.5 * Math.Cos(phase * Math.PI * 2.0);
                    var gx = box.X + (box.Width - glowW) * (float)wave;
                    var alpha = (float)(0.50 + 0.42 * Math.Sin(phase * Math.PI));
                    dc.FillRoundRect(new RoundRect(new Rect(gx, box.Y, glowW, box.Height), barRadius), accent.WithAlpha(alpha));
                }

                break;
            }

            case AwCalmIndicatorKind.Ring:
            {
                var side = MathF.Min(box.Width, box.Height);
                var strokeW = 1.5f;
                var radius = MathF.Max(1f, (side - strokeW) * 0.5f);
                var center = box.Center;
                var trackRect = new Rect(center.X - radius, center.Y - radius, radius * 2f, radius * 2f);
                dc.StrokeRoundRect(new RoundRect(trackRect, radius), tokens.ControlTrack, new Stroke(strokeW));

                // Orbiting accent bead on GPU SDF circle — zero StrokePath capsule tessellation.
                var angle = ReducedMotion || ArcThemeManager.MotionLevel == ArcMotionLevel.Off
                    ? -MathF.PI * 0.25f
                    : (float)((elapsed / 1.15) * Math.PI * 2.0 - Math.PI * 0.5);
                var dotX = center.X + MathF.Cos(angle) * radius;
                var dotY = center.Y + MathF.Sin(angle) * radius;
                dc.FillCircle(new Point(dotX, dotY), strokeW * 0.85f, accent);
                break;
            }
        }
    }
}
