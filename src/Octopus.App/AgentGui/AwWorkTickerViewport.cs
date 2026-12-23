using AwA.Arc;
using AwA.Arc.Motion;
using AwAUI;
using AwAUI.Css;
using AwAUI.Graphics;
using AwAUI.Graphics.Text;
using AwAUI.Text;
using AwAUI.UI;
using Octopus.App.Common;

namespace Octopus.App.AgentGui;

/// <summary>
/// Clipped, spring-animated 5-line live ticker (1:1 AwAUI port of the Avalonia <c>WorkTickerViewport</c>).
/// New steps push rows upward with a monotonic <c>ArcSpring.Settle</c> scroll coordinate (preserving momentum across
/// bursts), exiting rows fade out at the top edge, entering rows fade in from below, the viewport height springs with
/// the visible row count, and resting rows follow the distance opacities [0.28, 0.40, 0.56, 0.76, 1.00].
/// Mounted only while its work cluster is active and collapsed, so idle turns keep zero ticker visuals.
/// </summary>
public sealed class AwWorkTickerViewport : Component
{
    /// <summary>Row height in DIPs (Avalonia: 12px text + 1px vertical margin, measured as 19px).</summary>
    public const double RowHeight = 19.0;

    /// <summary>Spacing between rows (Avalonia <c>Spacing="1"</c>).</summary>
    public const double Spacing = 1.0;

    private const double Epsilon = 0.001;
    private const double GrowthSlideFraction = 0.35;

    private readonly AwWorkTickerModel _model = new();
    private MotionValue? _scroll;
    private MotionValue? _visibleRows;
    private double _targetScroll;
    private double _targetVisibleRows;
    private int _exitActiveCount;
    private int _scrollGeneration;
    private int _heightGeneration;

    public AwWorkClusterSegment? Cluster { get; set; }

    /// <summary>Visible row count currently shown by the model (exposed for tests).</summary>
    public int VisibleCount => _model.VisibleCount;

    // The cluster instance is reused while its steps mutate in place, so every parent rebuild must re-sync.
    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var next = (AwWorkTickerViewport)other;
        Cluster = next.Cluster;
        if (IsMounted)
        {
            SyncFromCluster(animate: true);
        }
    }

    protected override void OnMount()
    {
        _scroll = new MotionValue(0.0) { OnUpdate = OnMotionUpdated };
        _visibleRows = new MotionValue(0.0) { OnUpdate = OnMotionUpdated };
        SyncFromCluster(animate: false);
    }

    protected override void OnUnmount()
    {
        _scrollGeneration++;
        _heightGeneration++;
        DisposeMotion(ref _scroll);
        DisposeMotion(ref _visibleRows);
        _exitActiveCount = 0;
        _model.ClearExiting();
    }

    protected override Node Build()
    {
        if (!IsMounted)
        {
            // First build happens before OnMount: lay out the resting window directly.
            _model.Sync(Cluster?.Steps ?? []);
            _targetVisibleRows = _model.VisibleCount;
        }

        var remaining = Math.Max(0.0, _targetScroll - (_scroll?.Peek() ?? _targetScroll));
        var visibleRows = Math.Clamp(_visibleRows?.Peek() ?? _targetVisibleRows, 0.0, AwWorkTickerModel.MaxLines);
        var activeCount = Math.Clamp(_model.VisibleCount, 0, AwWorkTickerModel.MaxLines);
        const double stepY = RowHeight + Spacing;
        var growthBlend = Math.Clamp(1.0 - remaining, 0.0, 1.0);
        var height = visibleRows > Epsilon ? (visibleRows * RowHeight) + (Math.Max(0.0, visibleRows - 1.0) * Spacing) : 0.0;

        var children = new NodeList();
        for (var i = 0; i < AwWorkTickerModel.MaxLines; i++)
        {
            if (i >= _exitActiveCount || remaining <= Epsilon || !_model.TryGetExit(i, out var exit))
            {
                continue;
            }

            var visualRow = -(i + 1) + remaining;
            if (visualRow <= -1.0 + Epsilon)
            {
                continue;
            }

            var opacity = AwWorkTickerShift.ComputeRowOpacity(visualRow, visibleRows);
            var top = -(i + 1) * stepY;
            children.Add(BuildRow($"exit-{i}", exit, top, remaining * stepY, opacity, isExit: true));
        }

        for (var i = 0; i < activeCount; i++)
        {
            var line = _model.GetLine(i);
            var visualRow = i + remaining;
            var revealOffset = i > 0
                ? (1.0 - Math.Clamp(visibleRows - i, 0.0, 1.0)) * GrowthSlideFraction * growthBlend
                : 0.0;
            var opacity = AwWorkTickerShift.ComputeRowOpacity(visualRow, visibleRows);
            children.Add(BuildRow($"line-{i}", line, i * stepY, (remaining + revealOffset) * stepY, opacity, isExit: false));
        }

        return new Div
        {
            Class = "aw-work-ticker",
            Style = FormattableString.Invariant($"height:{height:0.##}px;"),
            Attributes =
            {
                ["data-slot"] = "timeline-work-ticker",
                ["data-visible-rows"] = activeCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            },
            Children = children,
        };
    }

    private static Div BuildRow(string key, AwTickerLine line, double top, double translateY, double opacity, bool isExit)
    {
        Node mark = line.IsRunning
            ? new AwArcSpinner { Size = 10f }
            : new Icon { Document = line.IsFailed ? ArcIcons.X : ArcIcons.Check, Size = "10.5px" };

        var row = new Div
        {
            Key = key,
            Class = line.IsFailed ? "aw-work-ticker-row failed" : "aw-work-ticker-row",
            Style = FormattableString.Invariant(
                $"top:{top:0.##}px;transform:translateY({translateY:0.##}px);opacity:{Math.Clamp(opacity, 0.0, 1.0):0.###};"),
            Attributes =
            {
                ["data-slot"] = isExit ? "timeline-work-ticker-exit" : "timeline-work-ticker-row",
            },
            Children =
            {
                new Span
                {
                    Class = line.IsFailed ? "aw-work-ticker-mark failed" : "aw-work-ticker-mark",
                    Children = { mark },
                },
                new Span
                {
                    Class = line.IsFailed ? "aw-work-ticker-verb failed" : "aw-work-ticker-verb",
                    Children = { new Text(line.Verb) },
                },
                new AwTickerTargetText
                {
                    Text = line.Target,
                    StepKey = line.Key,
                    IsThought = line.IsThought,
                    IsFailed = line.IsFailed,
                    AnimateUpdates = !isExit && line.IsActiveThought,
                },
            },
        };

        if (!string.IsNullOrEmpty(line.StatText))
        {
            row.Children.Add(new Span
            {
                Class = "aw-work-ticker-stat",
                Children = { new Text(line.StatText) },
            });
        }

        return row;
    }

    private void SyncFromCluster(bool animate)
    {
        var previousCount = _model.VisibleCount;
        var shift = _model.Sync(Cluster?.Steps ?? []);
        var count = _model.VisibleCount;
        var clock = Root?.Clock;
        if (!animate || clock is null || _scroll is null || _visibleRows is null || ArcThemeManager.MotionLevel != ArcMotionLevel.Full)
        {
            SnapTo(count);
            return;
        }

        if (shift > 0)
        {
            _targetScroll += shift;
            _exitActiveCount = Math.Min(AwWorkTickerModel.MaxLines, _exitActiveCount + shift);

            // Prevent lag from exceeding the exiting ghost slots during extreme bursts.
            var minScroll = _targetScroll - AwWorkTickerModel.MaxLines;
            if (_scroll.Peek() < minScroll)
            {
                _scroll.Jump(minScroll);
            }

            var generation = ++_scrollGeneration;
            _scroll.AnimateTo(clock, _targetScroll, ArcSpring.Settle, initialVelocity: null, onSettled: () =>
            {
                if (!IsMounted || generation != _scrollGeneration)
                {
                    return;
                }

                _exitActiveCount = 0;
                _model.ClearExiting();
                Invalidate();
            });
        }

        if (Math.Abs(count - _targetVisibleRows) > Epsilon || previousCount != count)
        {
            _targetVisibleRows = count;
            var generation = ++_heightGeneration;
            _visibleRows.AnimateTo(clock, _targetVisibleRows, ArcSpring.Settle, initialVelocity: null, onSettled: () =>
            {
                if (IsMounted && generation == _heightGeneration)
                {
                    Invalidate();
                }
            });
        }
    }

    private void SnapTo(int visibleCount)
    {
        _scrollGeneration++;
        _heightGeneration++;
        _targetScroll = 0.0;
        _targetVisibleRows = visibleCount;
        _exitActiveCount = 0;
        _model.ClearExiting();
        _scroll?.Jump(0.0);
        _visibleRows?.Jump(visibleCount);
    }

    private void OnMotionUpdated(double value)
    {
        if (IsMounted)
        {
            Invalidate();
        }
    }

    private static void DisposeMotion(ref MotionValue? value)
    {
        if (value is null)
        {
            return;
        }

        value.OnUpdate = null;
        value.Dispose();
        value = null;
    }
}

/// <summary>
/// Single-line ticker target text (1:1 AwAUI port of the Avalonia <c>TickerTargetText</c>) painted on a drawing
/// surface with a character ellipsis. While it shows an actively streaming thought it animates updates:
/// a streaming continuation reveals the appended tail with a 150ms left-to-right clip, a line/topic switch rolls the
/// old line up 5.5px while the new one rises in (210ms <c>ArcEasings.Enter</c>; 120ms crossfade under reduced motion),
/// and a soft highlight band sweeps across the text (2.0s sweep + 0.7s pause, ~30 fps).
/// </summary>
public sealed class AwTickerTargetText : Component
{
    private const float RollDistancePx = 5.5f;
    private const double ShimmerSweepSeconds = 2.0;
    private const double ShimmerPauseSeconds = 0.7;
    private const double ShimmerBandEm = 2.4;
    private const double SwapFullSeconds = 0.21;
    private const double SwapReducedSeconds = 0.12;
    private const double RevealSeconds = 0.15;

    private static readonly string[] FallbackFonts = ["Inter", "sans-serif"];

    private readonly Ref<Element> _surfaceRef = new();
    private Func<DrawingSurfaceMeasureContext, Size>? _measureDelegate;
    private Action<DrawingSurfacePaintContext>? _paintDelegate;
    private Action? _tickDelegate;
    private IDisposable? _subscription;
    private TimeSpan _lastTick;
    private bool _hasLastTick;

    private string _currentText = string.Empty;
    private string? _exitingText;
    private object? _displayedStepKey;
    private bool _initialized;
    private int _layoutVersion;
    private int _paintVersion;

    private ParagraphStyle? _paragraphStyle;
    private TextEngine? _styleEngine;
    private object? _styleFontGroup;
    private TextLayout? _currentLayout;
    private string? _currentLayoutText;
    private float _currentLayoutWidth = float.NaN;
    private TextLayout? _exitingLayout;
    private string? _exitingLayoutText;
    private float _lastTextWidth;
    private float _fontSize = 12f;

    private double _swapProgress = 1.0;
    private double _swapDuration;
    private bool _swapVertical;
    private double _revealProgress = 1.0;
    private float _revealFromX;
    private float _revealToX = float.NaN;

    private double _shimmerSweep;
    private double _shimmerPause = 0.15;
    private double _shimmerPaintAccum;

    public string Text { get; set; } = string.Empty;

    public object? StepKey { get; set; }

    /// <summary>True for an actively streaming thought row: enables roll/reveal transitions and the shimmer band.</summary>
    public bool AnimateUpdates { get; set; }

    public bool IsThought { get; set; }

    public bool IsFailed { get; set; }

    internal string CurrentDisplayText => _currentText;

    internal bool IsTransitioning => _swapProgress < 1.0 || _revealProgress < 1.0;

    protected override bool PropsEqual(Component other) =>
        other is AwTickerTargetText o
        && string.Equals(Text, o.Text, StringComparison.Ordinal)
        && ReferenceEquals(StepKey, o.StepKey)
        && AnimateUpdates == o.AnimateUpdates
        && IsThought == o.IsThought
        && IsFailed == o.IsFailed;

    protected override void AdoptProps(Component other)
    {
        var next = (AwTickerTargetText)other;
        var classChanged = IsThought != next.IsThought || IsFailed != next.IsFailed;
        Text = next.Text;
        StepKey = next.StepKey;
        AnimateUpdates = next.AnimateUpdates;
        IsThought = next.IsThought;
        IsFailed = next.IsFailed;
        if (classChanged)
        {
            InvalidateStyle();
        }

        if (!AnimateUpdates)
        {
            CancelTransitions();
        }

        HandleTextChanged(Text ?? string.Empty);
        SyncLoop();
    }

    protected override void OnMount()
    {
        SyncLoop();
    }

    protected override void OnUnmount()
    {
        StopLoop();
        CancelTransitions();
        _currentLayout = null;
        _exitingLayout = null;
    }

    protected override Node Build()
    {
        if (!_initialized)
        {
            _initialized = true;
            _currentText = Text ?? string.Empty;
            _displayedStepKey = StepKey;
        }

        _measureDelegate ??= Measure;
        _paintDelegate ??= Paint;
        var surface = new DrawingSurface(_paintDelegate)
        {
            Ref = _surfaceRef,
            Measure = _measureDelegate,
            LayoutVersion = _layoutVersion,
            PaintVersion = _paintVersion,
            ClipToBounds = true,
            Class = IsFailed
                ? (IsThought ? "aw-work-ticker-target thought failed" : "aw-work-ticker-target failed")
                : (IsThought ? "aw-work-ticker-target thought" : "aw-work-ticker-target"),
        };
        surface.Attributes["data-slot"] = "timeline-work-ticker-target";
        surface.Attributes["aria-label"] = _currentText;
        return surface;
    }

    internal static bool IsPrefixContinuation(string previous, string next)
    {
        var prevBase = TrimTrailingEllipsis(previous);
        if (prevBase.Length < 2)
        {
            return false;
        }

        if (next.StartsWith(prevBase, StringComparison.Ordinal))
        {
            return true;
        }

        // Near-identical prefix growth (e.g. trailing punctuation adjusted while streaming) also counts.
        var minPrefix = Math.Min(prevBase.Length, 14);
        var common = 0;
        var limit = Math.Min(prevBase.Length, next.Length);
        while (common < limit && prevBase[common] == next[common])
        {
            common++;
        }

        return common >= minPrefix && next.Length >= prevBase.Length;
    }

    /// <summary>Arc <c>ArcEasings.Enter</c>: cubic-bezier(0.16, 1, 0.3, 1).</summary>
    internal static double EaseEnter(double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        const double x1 = 0.16, y1 = 1.0, x2 = 0.3, y2 = 1.0;
        var u = t;
        for (var i = 0; i < 8; i++)
        {
            var x = Bezier(u, x1, x2) - t;
            var dx = BezierDerivative(u, x1, x2);
            if (Math.Abs(x) < 1e-6 || Math.Abs(dx) < 1e-6)
            {
                break;
            }

            u = Math.Clamp(u - (x / dx), 0.0, 1.0);
        }

        return Bezier(u, y1, y2);

        static double Bezier(double s, double p1, double p2)
        {
            var inv = 1.0 - s;
            return (3.0 * inv * inv * s * p1) + (3.0 * inv * s * s * p2) + (s * s * s);
        }

        static double BezierDerivative(double s, double p1, double p2)
        {
            var inv = 1.0 - s;
            return (3.0 * inv * inv * p1) + (6.0 * inv * s * (p2 - p1)) + (3.0 * s * s * (1.0 - p2));
        }
    }

    private void HandleTextChanged(string next)
    {
        var previous = _currentText;
        var sameStep = _displayedStepKey is not null && ReferenceEquals(_displayedStepKey, StepKey);
        _displayedStepKey = StepKey;
        if (string.Equals(previous, next, StringComparison.Ordinal))
        {
            return;
        }

        var level = ArcThemeManager.MotionLevel;
        var canAnimate = IsMounted
            && AnimateUpdates
            && sameStep
            && level != ArcMotionLevel.Off
            && !string.IsNullOrEmpty(previous)
            && !string.IsNullOrEmpty(next);

        _layoutVersion++;
        _paintVersion++;
        if (!canAnimate)
        {
            CancelTransitions();
            _currentText = next;
            return;
        }

        if (IsPrefixContinuation(previous, next))
        {
            // Streaming continuation: keep the prefix steady and reveal the appended tail with a clip.
            _currentText = next;
            _exitingText = null;
            _swapProgress = 1.0;
            if (level == ArcMotionLevel.Full)
            {
                _revealFromX = _lastTextWidth;
                _revealToX = float.NaN;
                _revealProgress = 0.0;
            }
            else
            {
                _revealProgress = 1.0;
            }

            return;
        }

        // Topic / line switch: roll the previous line up while the new one rises and fades in.
        _revealProgress = 1.0;
        _exitingText = previous;
        _currentText = next;
        _swapVertical = level == ArcMotionLevel.Full;
        _swapDuration = _swapVertical ? SwapFullSeconds : SwapReducedSeconds;
        _swapProgress = 0.0;
    }

    private void CancelTransitions()
    {
        _swapProgress = 1.0;
        _revealProgress = 1.0;
        _exitingText = null;
    }

    private bool ShimmerActive => AnimateUpdates && ArcThemeManager.MotionLevel == ArcMotionLevel.Full && _currentText.Length > 0;

    private void SyncLoop()
    {
        if (!IsMounted)
        {
            return;
        }

        if (!IsTransitioning && !ShimmerActive)
        {
            StopLoop();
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

    private void StopLoop()
    {
        _subscription?.Dispose();
        _subscription = null;
        _hasLastTick = false;
        _shimmerSweep = 0.0;
        _shimmerPause = 0.15;
    }

    private void OnTick()
    {
        if (!IsMounted)
        {
            StopLoop();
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

        var repaint = false;
        if (_swapProgress < 1.0)
        {
            _swapProgress = Math.Min(1.0, _swapProgress + (dt / Math.Max(0.01, _swapDuration)));
            if (_swapProgress >= 1.0)
            {
                _exitingText = null;
            }

            repaint = true;
        }

        if (_revealProgress < 1.0)
        {
            _revealProgress = Math.Min(1.0, _revealProgress + (dt / RevealSeconds));
            repaint = true;
        }

        if (ShimmerActive && StepShimmer(dt))
        {
            repaint = true;
        }

        if (repaint)
        {
            (_surfaceRef.Current as DrawingSurfaceElement)?.InvalidatePaint();
        }

        if (!IsTransitioning && !ShimmerActive)
        {
            StopLoop();
        }
    }

    private bool StepShimmer(double dt)
    {
        if (_shimmerPause > 0.0)
        {
            _shimmerPause -= dt;
            if (_shimmerPause > 0.0)
            {
                return false;
            }

            dt = -_shimmerPause;
            _shimmerPause = 0.0;
            if (_shimmerSweep >= 1.0)
            {
                _shimmerSweep = 0.0;
            }

            _shimmerPaintAccum = 1.0;
        }

        _shimmerSweep = Math.Min(1.0, _shimmerSweep + (dt / ShimmerSweepSeconds));
        if (_shimmerSweep >= 1.0)
        {
            _shimmerPause = ShimmerPauseSeconds;
            _shimmerPaintAccum = 0.0;
            return true;
        }

        // Cap shimmer repaints to ~30fps so the subtle glow never burns full-rate repaints.
        _shimmerPaintAccum += dt;
        if (_shimmerPaintAccum >= 1.0 / 30.0)
        {
            _shimmerPaintAccum = 0.0;
            return true;
        }

        return false;
    }

    private void InvalidateStyle()
    {
        _paragraphStyle = null;
        _currentLayout = null;
        _exitingLayout = null;
        _layoutVersion++;
        _paintVersion++;
    }

    private void EnsureStyle(TextEngine engine, ComputedStyle? style)
    {
        var fontGroup = style?.FontGroup;
        if (_paragraphStyle is not null && ReferenceEquals(_styleEngine, engine) && ReferenceEquals(_styleFontGroup, fontGroup))
        {
            return;
        }

        _styleEngine = engine;
        _styleFontGroup = fontGroup;
        _fontSize = style is not null && float.IsFinite(style.FontSize) && style.FontSize > 0.5f
            ? style.FontSize
            : (IsThought ? 12f : 11.5f);
        var weight = style is not null && float.IsFinite(style.FontWeight) && style.FontWeight > 0f
            ? (int)Math.Round(Math.Clamp(style.FontWeight, 1f, 1000f))
            : 400;
        IReadOnlyList<string> families = FallbackFonts;
        if (style is not null && style.FontFamily.Families.Count > 0)
        {
            var names = new string[style.FontFamily.Families.Count];
            for (var i = 0; i < names.Length; i++)
            {
                names[i] = style.FontFamily.Families[i].Name;
            }

            families = names;
        }

        _paragraphStyle = new ParagraphStyle
        {
            TextStyle = new TextStyle
            {
                FontFamilies = families,
                FontSize = _fontSize,
                FontWeight = new FontWeight(weight),
                Color = Color.Black,
            },
            MaxLines = 1,
            Ellipsis = ParagraphStyle.HorizontalEllipsis,
        };
        _currentLayout = null;
        _exitingLayout = null;
    }

    private TextLayout EnsureCurrentLayout(TextEngine engine, float maxWidth)
    {
        if (_currentLayout is null
            || !string.Equals(_currentLayoutText, _currentText, StringComparison.Ordinal)
            || Math.Abs(_currentLayoutWidth - maxWidth) > 0.5f)
        {
            _currentLayout = engine.CreateLayout(_currentText.Length == 0 ? " " : _currentText, _paragraphStyle!, maxWidth);
            _currentLayoutText = _currentText;
            _currentLayoutWidth = maxWidth;
        }

        return _currentLayout;
    }

    private TextLayout? EnsureExitingLayout(TextEngine engine, float maxWidth)
    {
        if (_exitingText is null)
        {
            _exitingLayout = null;
            return null;
        }

        if (_exitingLayout is null || !string.Equals(_exitingLayoutText, _exitingText, StringComparison.Ordinal))
        {
            _exitingLayout = engine.CreateLayout(_exitingText, _paragraphStyle!, maxWidth);
            _exitingLayoutText = _exitingText;
        }

        return _exitingLayout;
    }

    private Size Measure(DrawingSurfaceMeasureContext ctx)
    {
        EnsureStyle(ctx.TextEngine, ctx.Style);
        var available = ctx.AvailableWidth;
        var maxWidth = float.IsFinite(available) && available > 0f ? available : float.PositiveInfinity;
        var layout = EnsureCurrentLayout(ctx.TextEngine, maxWidth);
        var height = MathF.Max(layout.Height, _fontSize * 1.25f);
        var width = float.IsFinite(maxWidth) ? MathF.Min(layout.Width, maxWidth) : layout.Width;
        return new Size(MathF.Max(0f, MathF.Ceiling(width)), MathF.Ceiling(height));
    }

    private void Paint(DrawingSurfacePaintContext ctx)
    {
        var box = ctx.ContentBox;
        if (box.Width <= 0f || box.Height <= 0f)
        {
            return;
        }

        EnsureStyle(ctx.TextEngine, ctx.Style);
        var dc = ctx.DrawingContext;
        var tokens = ArcThemeManager.PeekTokens();
        var color = ctx.Style.ResolveColor(ctx.Style.Color);
        if (color.A <= 0f)
        {
            color = IsFailed ? tokens.Danger : (IsThought ? tokens.TextMuted : tokens.TextSecondary);
        }

        var layout = EnsureCurrentLayout(ctx.TextEngine, box.Width);
        var y = box.Y + MathF.Max(0f, (box.Height - layout.Height) * 0.5f);
        var textWidth = MathF.Min(box.Width, layout.Width);
        _lastTextWidth = textWidth;

        if (_swapProgress < 1.0 && EnsureExitingLayout(ctx.TextEngine, box.Width) is { } exiting)
        {
            var p = EaseEnter(_swapProgress);
            var exitOpacity = 1.0 - p;
            if (exitOpacity > 0.01)
            {
                var exitY = y - (_swapVertical ? RollDistancePx * (float)p : 0f);
                dc.PushLayer(new LayerOptions((float)exitOpacity));
                exiting.Paint(dc, new Point(box.X, exitY), new Paint(color));
                dc.PopLayer();
            }

            var enterY = y + (_swapVertical ? RollDistancePx * (float)(1.0 - p) : 0f);
            dc.PushLayer(new LayerOptions((float)p));
            DrawCurrentLine(dc, layout, box, enterY, color, textWidth);
            dc.PopLayer();
            return;
        }

        if (_revealProgress < 1.0)
        {
            if (float.IsNaN(_revealToX))
            {
                _revealToX = textWidth;
            }

            if (_revealToX > _revealFromX + 2f)
            {
                var p = (float)EaseEnter(_revealProgress);
                var clipWidth = Math.Clamp(_revealFromX + ((_revealToX - _revealFromX) * p), 0f, textWidth);
                if (clipWidth < textWidth - 0.5f)
                {
                    dc.Save();
                    dc.ClipRect(new Rect(box.X, box.Y, clipWidth, box.Height));
                    DrawCurrentLine(dc, layout, box, y, color, textWidth);
                    dc.Restore();
                    return;
                }
            }
        }

        DrawCurrentLine(dc, layout, box, y, color, textWidth);
    }

    private void DrawCurrentLine(DrawingContext dc, TextLayout layout, Rect box, float y, Color color, float textWidth)
    {
        var origin = new Point(box.X, y);
        layout.Paint(dc, origin, new Paint(color));
        if (!ShimmerActive || _shimmerPause > 0.0 || textWidth <= 4f)
        {
            return;
        }

        var bandHalf = Math.Max(18.0, _fontSize * ShimmerBandEm);
        var center = (_shimmerSweep * (textWidth + (2.0 * bandHalf))) - bandHalf;
        var highlight = ResolveHighlight(color);
        Span<GradientStop> stops =
        [
            new GradientStop(0f, highlight.WithAlpha(0f)),
            new GradientStop(0.5f, highlight.WithAlpha(215f / 255f)),
            new GradientStop(1f, highlight.WithAlpha(0f)),
        ];
        var brush = new LinearGradientBrush(
            new Point(box.X + (float)(center - bandHalf), y),
            new Point(box.X + (float)(center + bandHalf), y),
            stops);
        dc.Save();
        dc.ClipRect(new Rect(box.X, box.Y, textWidth, box.Height));
        layout.Paint(dc, origin, new Paint(brush));
        dc.Restore();
    }

    private static Color ResolveHighlight(Color color)
    {
        // Brighten gently in dark mode (or deepen in light mode) so the band reads cleanly on any theme.
        var luminance = (0.299f * color.R) + (0.587f * color.G) + (0.114f * color.B);
        var target = luminance >= 0.5f ? 1f : 20f / 255f;
        return new Color(
            color.R + ((target - color.R) * 0.58f),
            color.G + ((target - color.G) * 0.58f),
            color.B + ((target - color.B) * 0.58f),
            color.A);
    }

    private static string TrimTrailingEllipsis(string s) => s.EndsWith('…') ? s[..^1] : s;
}
