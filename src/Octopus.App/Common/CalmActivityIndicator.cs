using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;
using TKCode.Arc.Motion;

namespace Octopus.App.Common;

/// <summary>Visual style for <see cref="CalmActivityIndicator"/>.</summary>
public enum CalmActivityMode
{
    /// <summary>Unhurried smooth orbital loading arc for project chips, groups, and corner status badges.</summary>
    Ring,

    /// <summary>Gentle breathing dot with soft expanding/fading halo for focused active sessions and subagents.</summary>
    PulseDot,

    /// <summary>Calm indeterminate gliding capsule bar for background working sessions (alive yet zero spinner clutter).</summary>
    ShimmerBar,

    /// <summary>Calm 3-bar fluid thinking wave for the active session header.</summary>
    Wave,
}

/// <summary>
/// Lightweight, shared-clock calm loading indicator for Octopus sessions, projects, and badges.
/// Uses a single shared <see cref="DispatcherTimer"/> across the entire app that runs ONLY while at least one
/// indicator is effectively visible (it and every ancestor) in an unminimized window under Full motion — zero idle CPU/GPU cost.
/// </summary>
public sealed class CalmActivityIndicator : Control
{
    public static readonly StyledProperty<CalmActivityMode> ModeProperty =
        AvaloniaProperty.Register<CalmActivityIndicator, CalmActivityMode>(nameof(Mode), defaultValue: CalmActivityMode.Ring);

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        AvaloniaProperty.Register<CalmActivityIndicator, IBrush?>(nameof(Foreground));

    private static readonly TimeSpan ActiveInterval = TimeSpan.FromMilliseconds(1000.0 / 24);
    private static readonly TimeSpan InactiveInterval = TimeSpan.FromMilliseconds(1000.0 / 8);

    private static readonly HashSet<CalmActivityIndicator> ActiveIndicators = [];
    private static readonly System.Diagnostics.Stopwatch SharedClock = new();
    private static DispatcherTimer? s_timer;
    private static bool s_windowVisible = true;
    private static bool s_windowActive = true;

    private bool _isRegistered;
    private bool _isEffectivelyVisible;
    private Visual? _watchedAncestor;

    static CalmActivityIndicator()
    {
        ClipToBoundsProperty.OverrideDefaultValue<CalmActivityIndicator>(false);
        IsHitTestVisibleProperty.OverrideDefaultValue<CalmActivityIndicator>(false);
        AffectsRender<CalmActivityIndicator>(ModeProperty, ForegroundProperty);
    }

    public CalmActivityMode Mode
    {
        get => GetValue(ModeProperty);
        set => SetValue(ModeProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    /// <summary>For tests: whether the indicator is registered with the shared animation timer.</summary>
    internal bool IsRegisteredForTests => _isRegistered;

    /// <summary>For tests: runs one tick of the shared timer now.</summary>
    internal static void TickForTests() => OnSharedTick(null, EventArgs.Empty);

    /// <summary>Synchronizes animation cadence with the host window's visibility and focus state.</summary>
    internal static void SetWindowState(bool visible, bool active)
    {
        if (s_windowVisible == visible && s_windowActive == active) return;
        s_windowVisible = visible;
        s_windowActive = active;
        UpdateSharedTimer();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ArcTheme.Manager.StateChanged += OnThemeChanged;
        RefreshRegistration();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        ArcTheme.Manager.StateChanged -= OnThemeChanged;
        WatchHiddenAncestor(null);
        Unregister();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty || change.Property == OpacityProperty)
        {
            RefreshRegistration();
        }
    }

    private void OnThemeChanged(object? sender, ArcThemeChangedEventArgs e) => InvalidateVisual();

    private void OnWatchedAncestorChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty) RefreshRegistration();
    }

    /// <summary>The nearest ancestor that is hidden, if any: the indicator is not on screen while it is.</summary>
    private Visual? FirstHiddenAncestor()
    {
        for (var cur = this.GetVisualParent(); cur is not null; cur = cur.GetVisualParent())
        {
            if (!cur.IsVisible) return cur;
        }
        return null;
    }

    /// <summary>
    /// Listens to the hidden ancestor's IsVisible, so the indicator registers again when it shows. Most indicators are
    /// shown by a parent (a status badge's Border bound to IsWorking): without this, a hidden one kept the shared
    /// 24 Hz timer running forever.
    /// </summary>
    private void WatchHiddenAncestor(Visual? ancestor)
    {
        if (ReferenceEquals(ancestor, _watchedAncestor)) return;
        _watchedAncestor?.PropertyChanged -= OnWatchedAncestorChanged;
        _watchedAncestor = ancestor;
        ancestor?.PropertyChanged += OnWatchedAncestorChanged;
    }

    private void RefreshRegistration()
    {
        var attached = this.IsAttachedToVisualTree();
        WatchHiddenAncestor(attached && IsVisible ? FirstHiddenAncestor() : null);
        var shouldAnimate = attached
            && IsVisible
            && _watchedAncestor is null
            && Opacity > 0.01
            && ArcMotion.GetEffectiveLevel(this) == ArcMotionLevel.Full;

        _isEffectivelyVisible = shouldAnimate;
        if (shouldAnimate)
        {
            if (!_isRegistered)
            {
                _isRegistered = true;
                ActiveIndicators.Add(this);
                UpdateSharedTimer();
            }
        }
        else
        {
            Unregister();
        }
        InvalidateVisual();
    }

    private void Unregister()
    {
        _isEffectivelyVisible = false;
        if (!_isRegistered) return;
        _isRegistered = false;
        ActiveIndicators.Remove(this);
        UpdateSharedTimer();
    }

    private static void UpdateSharedTimer()
    {
        var shouldRun = ActiveIndicators.Count > 0 && s_windowVisible;
        if (!shouldRun)
        {
            if (s_timer is { IsEnabled: true })
            {
                s_timer.Stop();
            }
            SharedClock.Stop();
            return;
        }

        if (s_timer is null)
        {
            s_timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = ActiveInterval };
            s_timer.Tick += OnSharedTick;
        }

        var desiredInterval = s_windowActive ? ActiveInterval : InactiveInterval;
        if (s_timer.Interval != desiredInterval)
        {
            s_timer.Interval = desiredInterval;
        }
        if (!SharedClock.IsRunning)
        {
            SharedClock.Start();
        }
        if (!s_timer.IsEnabled)
        {
            s_timer.Start();
        }
    }

    private static void OnSharedTick(object? sender, EventArgs e)
    {
        if (ActiveIndicators.Count == 0 || !s_windowVisible)
        {
            UpdateSharedTimer();
            return;
        }

        List<CalmActivityIndicator>? toPrune = null;
        foreach (var indicator in ActiveIndicators)
        {
            // A hidden ancestor drops it too: it registers again when it becomes visible (IsEffectivelyVisibleChanged).
            if (!indicator.IsAttachedToVisualTree() || !indicator.IsEffectivelyVisible)
            {
                toPrune ??= [];
                toPrune.Add(indicator);
                continue;
            }
            indicator.InvalidateVisual();
        }

        if (toPrune is not null)
        {
            foreach (var dead in toPrune)
            {
                dead._isRegistered = false;
                dead._isEffectivelyVisible = false;
                ActiveIndicators.Remove(dead);
                // Hidden by an ancestor: wait for that ancestor to show again instead of ticking.
                if (dead.IsAttachedToVisualTree()) dead.RefreshRegistration();
            }
            UpdateSharedTimer();
        }
    }

    public override void Render(DrawingContext context)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= 0.5 || h <= 0.5) return;

        var accent = ResolveAccentColor();
        var elapsedSec = _isEffectivelyVisible ? SharedClock.Elapsed.TotalSeconds : 0.25;

        switch (Mode)
        {
            case CalmActivityMode.Ring:
                RenderRing(context, w, h, accent, elapsedSec);
                break;
            case CalmActivityMode.PulseDot:
                RenderPulseDot(context, w, h, accent, elapsedSec);
                break;
            case CalmActivityMode.ShimmerBar:
                RenderShimmerBar(context, w, h, accent, elapsedSec);
                break;
            case CalmActivityMode.Wave:
                RenderWave(context, w, h, accent, elapsedSec);
                break;
        }
    }

    private static void RenderRing(DrawingContext context, double w, double h, Color accent, double elapsedSec)
    {
        var size = Math.Min(w, h);
        var cx = w * 0.5;
        var cy = h * 0.5;
        var stroke = Math.Clamp(size * 0.17, 1.35, 2.2);
        var radius = Math.Max(1.5, (size - stroke) * 0.5);

        // Soft full circular track underneath so the badge always feels anchored.
        var trackBrush = new SolidColorBrush(Color.FromArgb(0x2E, accent.R, accent.G, accent.B));
        context.DrawEllipse(null, new Pen(trackBrush, stroke), new Point(cx, cy), radius, radius);

        // Smooth 1.25s unhurried rotation with gently breathing arc length (100°..230°).
        const double period = 1.25;
        var phase = (elapsedSec % period) / period;
        var startDeg = phase * 360.0 - 90.0;
        var sweepDeg = 125.0 + 75.0 * Math.Sin(phase * Math.PI * 2.0) * 0.5 + 37.5;

        var startRad = startDeg * Math.PI / 180.0;
        var endRad = (startDeg + sweepDeg) * Math.PI / 180.0;
        var startPt = new Point(cx + radius * Math.Cos(startRad), cy + radius * Math.Sin(startRad));
        var endPt = new Point(cx + radius * Math.Cos(endRad), cy + radius * Math.Sin(endRad));

        var figure = new PathFigure { StartPoint = startPt, IsClosed = false, IsFilled = false };
        figure.Segments!.Add(new ArcSegment
        {
            Point = endPt,
            Size = new Size(radius, radius),
            IsLargeArc = sweepDeg > 180.0,
            SweepDirection = SweepDirection.Clockwise,
        });
        var geometry = new PathGeometry();
        geometry.Figures!.Add(figure);

        var pen = new Pen(new SolidColorBrush(accent), stroke, lineCap: PenLineCap.Round);
        context.DrawGeometry(null, pen, geometry);
    }

    private static void RenderPulseDot(DrawingContext context, double w, double h, Color accent, double elapsedSec)
    {
        var size = Math.Min(w, h);
        var cx = w * 0.5;
        var cy = h * 0.5;

        // Smooth 2.0s breathing rhythm: outer halo expands & fades while inner core gently breathes.
        const double period = 2.0;
        var phase = (elapsedSec % period) / period;
        var wave = 0.5 - 0.5 * Math.Cos(phase * Math.PI * 2.0); // 0 -> 1 -> 0 smoothly

        var haloRadius = size * (0.28 + 0.21 * phase);
        var haloAlpha = (byte)Math.Round(Math.Clamp((1.0 - phase) * 0.42, 0.0, 0.42) * 255.0);
        if (haloAlpha > 4)
        {
            context.DrawEllipse(
                new SolidColorBrush(Color.FromArgb(haloAlpha, accent.R, accent.G, accent.B)),
                null,
                new Point(cx, cy),
                haloRadius,
                haloRadius);
        }

        var coreRadius = size * (0.25 + 0.045 * wave);
        var coreAlpha = (byte)Math.Round((0.76 + 0.24 * wave) * 255.0);
        context.DrawEllipse(
            new SolidColorBrush(Color.FromArgb(coreAlpha, accent.R, accent.G, accent.B)),
            null,
            new Point(cx, cy),
            coreRadius,
            coreRadius);
    }

    private static void RenderShimmerBar(DrawingContext context, double w, double h, Color accent, double elapsedSec)
    {
        var barHeight = Math.Clamp(h, 3.0, 4.5);
        var top = (h - barHeight) * 0.5;
        var radius = barHeight * 0.5;
        var trackRect = new Rect(0, top, w, barHeight);

        var trackAlpha = ArcTheme.Manager.IsDark ? (byte)0x2E : (byte)0x22;
        context.DrawRectangle(
            new SolidColorBrush(Color.FromArgb(trackAlpha, accent.R, accent.G, accent.B)),
            null,
            trackRect,
            radius,
            radius);

        // Smooth 1.65s sinusoidal back-and-forth capsule sweep inside the track.
        const double period = 1.65;
        var phase = (elapsedSec % period) / period;
        var t = 0.5 - 0.5 * Math.Cos(phase * Math.PI * 2.0);
        var thumbWidth = Math.Max(barHeight * 1.6, w * 0.48);
        var travel = Math.Max(0.0, w - thumbWidth);
        var x = travel * t;

        var thumbRect = new Rect(x, top, thumbWidth, barHeight);
        var thumbBrush = new SolidColorBrush(Color.FromArgb(0xCC, accent.R, accent.G, accent.B));
        context.DrawRectangle(thumbBrush, null, thumbRect, radius, radius);
    }

    private static void RenderWave(DrawingContext context, double w, double h, Color accent, double elapsedSec)
    {
        const int barCount = 3;
        const double period = 1.25;
        var barWidth = Math.Clamp(w / 5.2, 2.0, 2.8);
        var gap = barWidth * 0.85;
        var totalWidth = barCount * barWidth + (barCount - 1) * gap;
        var startX = (w - totalWidth) * 0.5;
        var minH = Math.Max(3.0, h * 0.34);
        var maxH = Math.Max(minH + 2.0, h * 0.92);

        for (var i = 0; i < barCount; i++)
        {
            var phase = ((elapsedSec / period) + i * 0.18) % 1.0;
            var wave = 0.5 - 0.5 * Math.Cos(phase * Math.PI * 2.0);
            var barH = minH + (maxH - minH) * wave;
            var alpha = (byte)Math.Round((0.52 + 0.48 * wave) * 255.0);
            var x = startX + i * (barWidth + gap);
            var y = (h - barH) * 0.5;
            var r = barWidth * 0.5;
            context.DrawRectangle(
                new SolidColorBrush(Color.FromArgb(alpha, accent.R, accent.G, accent.B)),
                null,
                new Rect(x, y, barWidth, barH),
                r,
                r);
        }
    }

    private Color ResolveAccentColor()
    {
        if (Foreground is ISolidColorBrush solid)
        {
            return solid.Color;
        }
        if (Application.Current is { } app
            && app.TryGetResource(ArcDesignTokens.Key(ArcDesignTokenKind.Accent), app.ActualThemeVariant, out var val))
        {
            if (val is Color c) return c;
            if (val is ISolidColorBrush b) return b.Color;
        }
        return ArcTheme.Manager.IsDark ? Color.FromRgb(0x0A, 0x84, 0xFF) : Color.FromRgb(0x00, 0x7A, 0xFF);
    }
}
