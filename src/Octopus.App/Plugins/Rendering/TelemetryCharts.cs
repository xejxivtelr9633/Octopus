using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;
using static Octopus.App.Plugins.Rendering.UiProps;

namespace Octopus.App.Plugins.Rendering;

/// <summary>
/// Shared formatting and smooth monotone-cubic curve helpers for custom Skia telemetry charts
/// (<see cref="LiveLineChartView"/> and <see cref="TelemetrySparklinePlot"/>).
/// </summary>
internal static class TelemetryChartHelpers
{
    public static string FormatMetric(double value, string? unit, bool compact, bool exact = false)
    {
        if (!double.IsFinite(value)) return "—";
        if (BarChartComponent.IsUsd(unit))
        {
            return BarChartComponent.FormatMetric(value, "USD", compact, exactUsd: exact);
        }
        if (IsPercent(unit))
        {
            return exact ? $"{value:0.0}%" : $"{Math.Round(value):0}%";
        }
        if (IsByteRate(unit))
        {
            return FormatBytes(value) + "/s";
        }
        if (IsBytes(unit))
        {
            return FormatBytes(value);
        }
        var formatted = compact ? BarChartComponent.Compact(value) : value.ToString("0.##", CultureInfo.CurrentCulture);
        return string.IsNullOrWhiteSpace(unit) ? formatted : $"{formatted} {unit}";
    }

    public static string FormatTick(double value, string? unit)
    {
        if (!double.IsFinite(value)) return "";
        if (BarChartComponent.IsUsd(unit)) return BarChartComponent.FormatTick(value, "USD");
        if (IsPercent(unit)) return $"{Math.Round(value):0}%";
        if (IsByteRate(unit)) return value <= 0 ? "0" : FormatBytes(value, shortUnit: true) + "/s";
        if (IsBytes(unit)) return value <= 0 ? "0" : FormatBytes(value, shortUnit: true);
        return BarChartComponent.Compact(value);
    }

    public static bool IsPercent(string? unit) =>
        string.Equals(unit?.Trim(), "%", StringComparison.Ordinal)
        || string.Equals(unit?.Trim(), "percent", StringComparison.OrdinalIgnoreCase);

    public static bool IsByteRate(string? unit) =>
        string.Equals(unit?.Trim(), "bytes/s", StringComparison.OrdinalIgnoreCase)
        || string.Equals(unit?.Trim(), "B/s", StringComparison.OrdinalIgnoreCase);

    public static bool IsBytes(string? unit) =>
        string.Equals(unit?.Trim(), "bytes", StringComparison.OrdinalIgnoreCase)
        || string.Equals(unit?.Trim(), "B", StringComparison.OrdinalIgnoreCase);

    public static string FormatBytes(double bytes, bool shortUnit = false)
    {
        if (!double.IsFinite(bytes) || bytes <= 0) return shortUnit ? "0" : "0 B";
        if (bytes < 1024) return shortUnit ? $"{Math.Round(bytes):0}B" : $"{Math.Round(bytes):0} B";
        ReadOnlySpan<string> units = shortUnit ? ["K", "M", "G", "T", "P"] : ["KB", "MB", "GB", "TB", "PB"];
        var val = bytes / 1024.0;
        var idx = 0;
        while (val >= 1024.0 && idx < units.Length - 1)
        {
            val /= 1024.0;
            idx++;
        }
        var num = val >= 100 ? val.ToString("0", CultureInfo.InvariantCulture)
            : val >= 10 ? val.ToString("0.0", CultureInfo.InvariantCulture)
            : val.ToString("0.##", CultureInfo.InvariantCulture);
        return shortUnit ? $"{num}{units[idx]}" : $"{num} {units[idx]}";
    }

    public static Color ResolveTokenColor(Control control, ArcDesignTokenKind kind, Color fallback)
    {
        if (control.TryFindResource(ArcDesignTokens.Key(kind), control.ActualThemeVariant, out var value))
        {
            if (value is ISolidColorBrush b) return b.Color;
            if (value is Color c) return c;
        }
        return fallback;
    }

    public static Color ResolveSemanticOrHexColor(Control control, string? spec, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(spec)) return fallback;
        return spec.Trim().ToLowerInvariant() switch
        {
            "accent" => ResolveTokenColor(control, ArcDesignTokenKind.Accent, Color.Parse("#3B82F6")),
            "success" => ResolveTokenColor(control, ArcDesignTokenKind.Success, Color.Parse("#10B981")),
            "warning" => ResolveTokenColor(control, ArcDesignTokenKind.Warning, Color.Parse("#F59E0B")),
            "danger" => ResolveTokenColor(control, ArcDesignTokenKind.Danger, Color.Parse("#EF4444")),
            "muted" or "secondary" => ResolveTokenColor(control, ArcDesignTokenKind.TextMuted, Color.Parse("#6B7280")),
            "default" => ResolveTokenColor(control, ArcDesignTokenKind.Foreground, fallback),
            _ => Color.TryParse(spec, out var parsed) ? parsed : fallback,
        };
    }

    /// <summary>Computes human-friendly Y-axis ticks (binary IEC steps for byte rates, nice decimal steps otherwise).</summary>
    public static (double Min, double Max, double[] Ticks) ComputeYAxis(double dataMin, double dataMax, double? explicitMin, double? explicitMax, string? unit, int intervals = 4)
    {
        var min = explicitMin ?? 0;
        var rawMax = explicitMax ?? dataMax;
        if (explicitMax.HasValue)
        {
            var span = Math.Max(1e-6, explicitMax.Value - min);
            var ticks = new double[intervals + 1];
            for (var i = 0; i <= intervals; i++) ticks[i] = min + (span * i / intervals);
            return (min, explicitMax.Value, ticks);
        }

        if (IsByteRate(unit) || IsBytes(unit))
        {
            // Keep idle network graphs calm with a 4 KB/s floor instead of zooming into noise.
            var target = Math.Max(rawMax * 1.12, IsByteRate(unit) ? 4096.0 : 1024.0);
            var scale = 1.0;
            while (target / scale >= 1024.0 && scale < 1024.0 * 1024 * 1024 * 1024) scale *= 1024.0;
            var normalized = target / scale;
            var rawStep = normalized / Math.Max(1, intervals);
            var exp = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(1e-6, rawStep))));
            var frac = rawStep / exp;
            var niceFrac = frac <= 1 ? 1 : frac <= 2 ? 2 : frac <= 2.5 ? 2.5 : frac <= 5 ? 5 : 10;
            var step = niceFrac * exp * scale;
            var count = Math.Max(2, (int)Math.Ceiling(target / step));
            var ticks = new double[count + 1];
            for (var i = 0; i <= count; i++) ticks[i] = i * step;
            return (0, ticks[^1], ticks);
        }

        var top = Math.Max(rawMax * 1.1, min + 1.0);
        if (IsPercent(unit))
        {
            top = Math.Min(100, Math.Max(20, top));
        }
        var stepRaw = (top - min) / Math.Max(1, intervals);
        var exp10 = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(1e-9, stepRaw))));
        var frac10 = stepRaw / exp10;
        var nice10 = frac10 <= 1 ? 1 : frac10 <= 2 ? 2 : frac10 <= 2.5 ? 2.5 : frac10 <= 5 ? 5 : 10;
        var niceStep = nice10 * exp10;
        var nTicks = Math.Max(2, (int)Math.Ceiling((top - min) / niceStep));
        var result = new double[nTicks + 1];
        for (var i = 0; i <= nTicks; i++) result[i] = min + i * niceStep;
        return (min, result[^1], result);
    }

    /// <summary>
    /// Builds a smooth Fritsch-Carlson monotone cubic curve (or polyline when <paramref name="smooth"/> is false)
    /// guaranteed never to overshoot below the baseline or above the plot ceiling.
    /// </summary>
    public static (StreamGeometry Line, StreamGeometry? Area) BuildCurveGeometry(
        IReadOnlyList<Point> points,
        double baselineY,
        bool smooth,
        bool includeArea)
    {
        var line = new StreamGeometry();
        if (points.Count == 0) return (line, null);

        if (points.Count == 1)
        {
            using (var lctx = line.Open())
            {
                lctx.BeginFigure(points[0], isFilled: false);
                lctx.LineTo(new Point(points[0].X + 0.5, points[0].Y));
                lctx.EndFigure(isClosed: false);
            }
            return (line, null);
        }

        double[]? tangents = null;
        if (smooth && points.Count >= 3)
        {
            var n = points.Count;
            var dx = new double[n - 1];
            var slopes = new double[n - 1];
            for (var i = 0; i < n - 1; i++)
            {
                dx[i] = Math.Max(1e-6, points[i + 1].X - points[i].X);
                slopes[i] = (points[i + 1].Y - points[i].Y) / dx[i];
            }

            tangents = new double[n];
            tangents[0] = slopes[0];
            tangents[n - 1] = slopes[n - 2];
            for (var i = 1; i < n - 1; i++)
            {
                if (slopes[i - 1] * slopes[i] <= 0)
                {
                    tangents[i] = 0;
                }
                else
                {
                    var w1 = 2 * dx[i] + dx[i - 1];
                    var w2 = dx[i] + 2 * dx[i - 1];
                    tangents[i] = (w1 + w2) / (w1 / slopes[i - 1] + w2 / slopes[i]);
                }
            }

            // Fritsch-Carlson overshoot clamp
            for (var i = 0; i < n - 1; i++)
            {
                if (Math.Abs(slopes[i]) < 1e-9)
                {
                    tangents[i] = 0;
                    tangents[i + 1] = 0;
                }
                else
                {
                    var a = tangents[i] / slopes[i];
                    var b = tangents[i + 1] / slopes[i];
                    var h = Math.Sqrt(a * a + b * b);
                    if (h > 3.0)
                    {
                        var t = 3.0 / h;
                        tangents[i] = t * a * slopes[i];
                        tangents[i + 1] = t * b * slopes[i];
                    }
                }
            }
        }

        void TraceCurve(StreamGeometryContext ctx)
        {
            for (var i = 0; i < points.Count - 1; i++)
            {
                var p0 = points[i];
                var p1 = points[i + 1];
                if (tangents is not null)
                {
                    var h = (p1.X - p0.X) / 3.0;
                    var cp1 = new Point(p0.X + h, p0.Y + tangents[i] * h);
                    var cp2 = new Point(p1.X - h, p1.Y - tangents[i + 1] * h);
                    ctx.CubicBezierTo(cp1, cp2, p1);
                }
                else
                {
                    ctx.LineTo(p1);
                }
            }
        }

        using (var lctx = line.Open())
        {
            lctx.BeginFigure(points[0], isFilled: false);
            TraceCurve(lctx);
            lctx.EndFigure(isClosed: false);
        }

        StreamGeometry? area = null;
        if (includeArea)
        {
            area = new StreamGeometry();
            using var actx = area.Open();
            actx.BeginFigure(new Point(points[0].X, baselineY), isFilled: true);
            actx.LineTo(points[0]);
            TraceCurve(actx);
            actx.LineTo(new Point(points[^1].X, baselineY));
            actx.EndFigure(isClosed: true);
        }

        return (line, area);
    }
}

internal sealed record LiveLineSeriesEntry(
    string Key,
    string Name,
    IReadOnlyList<double> Values,
    Color Color,
    bool HasArea,
    bool IsDashed);

internal sealed class LineChartHost : Grid
{
    public LineChart ArcChart { get; }
    public LiveLineChartView LiveChart { get; }

    public LineChartHost(LineChart arcChart, LiveLineChartView liveChart)
    {
        ArcChart = arcChart;
        LiveChart = liveChart;
        Children.Add(arcChart);
        Children.Add(liveChart);
        liveChart.IsVisible = false;
    }
}

/// <summary>
/// Zero-flicker, high-DPI Skia live telemetry multi-series area/line chart with clickable legend pills,
/// smooth monotone-cubic gradient fills, threshold reference line, live endpoint glow dots, and interactive hover crosshair.
/// </summary>
internal sealed class LiveLineChartView : StackPanel
{
    private readonly TextBlock _headlineText = new() { FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _periodText = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Grid _headerGrid;
    private readonly WrapPanel _legendPanel = new() { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 4 };
    private readonly LiveLinePlot _plot = new();
    private readonly HashSet<int> _hiddenSeries = [];
    private readonly List<LiveLineSeriesEntry> _series = [];
    private readonly List<(TextBlock ValueText, Border Swatch, TKCode.Arc.Button Pill)> _legendControls = [];
    private List<string> _categories = [];
    private string _legendSignature = "";
    private string _unit = "";
    private bool _compact = true;
    private string _period = "";
    private string _label = "";

    public LiveLineChartView()
    {
        Spacing = 8;
        _headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8,
            Children = { _headlineText, _periodText },
        };
        Grid.SetColumn(_headlineText, 0);
        Grid.SetColumn(_periodText, 1);

        Children.Add(_headerGrid);
        Children.Add(_legendPanel);
        Children.Add(_plot);

        _plot.HoveredIndexChanged += OnHoveredIndexChanged;
    }

    public IReadOnlyList<LiveLineSeriesEntry> Series => _series;
    public IReadOnlyList<string> Categories => _categories;
    public IReadOnlySet<int> HiddenSeries => _hiddenSeries;
    public LiveLinePlot Plot => _plot;
    public WrapPanel LegendPanel => _legendPanel;

    public void BindTokens(NodeState state)
    {
        UiRenderer.BindToken(state, _headlineText, TextBlock.ForegroundProperty, ArcDesignTokenKind.Foreground);
        UiRenderer.BindToken(state, _headlineText, TextBlock.FontSizeProperty, ArcDesignTokenKind.TypeXS);
        UiRenderer.BindToken(state, _periodText, TextBlock.ForegroundProperty, ArcDesignTokenKind.TextMuted);
        UiRenderer.BindToken(state, _periodText, TextBlock.FontSizeProperty, ArcDesignTokenKind.TypeXS);
    }

    public void Apply(
        NodeState state,
        IReadOnlyList<string> categories,
        IReadOnlyList<JsonObject> seriesNodes,
        double plotHeight,
        bool defaultArea,
        bool smooth,
        bool showGrid,
        bool showLegend,
        bool showXAxis,
        bool showYAxis,
        bool compact,
        string unit,
        string label,
        string period,
        double? yMin,
        double? yMax,
        double? threshold,
        string? thresholdColorSpec,
        string? thresholdLabel)
    {
        _categories = [.. categories];
        _unit = unit;
        _compact = compact;
        _period = period;
        _label = label;

        _series.Clear();
        for (var i = 0; i < seriesNodes.Count; i++)
        {
            var s = seriesNodes[i];
            var name = Str(s, "name") ?? $"Series {i + 1}";
            var key = Str(s, "key") ?? name;
            var rawVals = Arr(s, "values") ?? [];
            var count = Math.Max(categories.Count, rawVals.Count);
            var vals = new double[count];
            for (var j = 0; j < rawVals.Count && j < count; j++)
            {
                vals[j] = rawVals[j] is JsonValue n && n.TryGetValue<double>(out var d) && double.IsFinite(d) ? d : 0d;
            }
            var fallbackColor = MultiSeriesBarChartView.PaletteColor(i);
            var color = TelemetryChartHelpers.ResolveSemanticOrHexColor(this, Str(s, "color"), fallbackColor);
            var hasArea = Bool(s, "area") ?? (defaultArea && seriesNodes.Count <= 3);
            var dashed = Bool(s, "dashed") ?? false;
            _series.Add(new LiveLineSeriesEntry(key, name, vals, color, hasArea, dashed));
        }

        _hiddenSeries.RemoveWhere(idx => idx < 0 || idx >= _series.Count);

        var sig = string.Join("|", _series.Select(s => $"{s.Key}:{s.Name}:{s.Color}"));
        _legendPanel.IsVisible = showLegend && _series.Count > 0;
        if (sig != _legendSignature)
        {
            _legendSignature = sig;
            RebuildLegend(state);
        }
        else
        {
            UpdateLegendValues(_plot.HoveredIndex);
        }

        var thresholdColor = threshold.HasValue
            ? TelemetryChartHelpers.ResolveSemanticOrHexColor(this, thresholdColorSpec ?? "danger", Color.Parse("#EF4444"))
            : (Color?)null;

        _plot.UpdateData(
            _categories,
            _series,
            _hiddenSeries,
            plotHeight,
            smooth,
            showGrid,
            showXAxis,
            showYAxis,
            compact,
            unit,
            yMin,
            yMax,
            threshold,
            thresholdColor,
            thresholdLabel);

        UpdateHeader(_plot.HoveredIndex);
        UpdateLegendValues(_plot.HoveredIndex);
    }

    public void ToggleSeries(int seriesIndex)
    {
        if (seriesIndex < 0 || seriesIndex >= _series.Count) return;
        if (!_hiddenSeries.Remove(seriesIndex) && _hiddenSeries.Count < _series.Count - 1)
        {
            _hiddenSeries.Add(seriesIndex);
        }
        UpdateLegendVisuals();
        _plot.UpdateHiddenSeries(_hiddenSeries);
        UpdateHeader(_plot.HoveredIndex);
    }

    private void RebuildLegend(NodeState state)
    {
        _legendPanel.Children.Clear();
        _legendControls.Clear();

        for (var i = 0; i < _series.Count; i++)
        {
            var idx = i;
            var entry = _series[i];
            var swatch = new Border
            {
                Width = 9,
                Height = 9,
                CornerRadius = new CornerRadius(3),
                Background = new SolidColorBrush(entry.Color),
                VerticalAlignment = VerticalAlignment.Center,
            };
            var nameText = new TextBlock
            {
                Text = entry.Name,
                FontWeight = FontWeight.Medium,
                VerticalAlignment = VerticalAlignment.Center,
            };
            UiRenderer.BindToken(state, nameText, TextBlock.FontSizeProperty, ArcDesignTokenKind.TypeXS);
            UiRenderer.BindToken(state, nameText, TextBlock.ForegroundProperty, ArcDesignTokenKind.TextSecondary);

            var valueText = new TextBlock
            {
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            };
            UiRenderer.BindToken(state, valueText, TextBlock.FontSizeProperty, ArcDesignTokenKind.TypeXS);
            UiRenderer.BindToken(state, valueText, TextBlock.ForegroundProperty, ArcDesignTokenKind.Foreground);
            UiRenderer.BindToken(state, valueText, TextBlock.FontFamilyProperty, ArcDesignTokenKind.MonoFontFamily);

            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Children = { swatch, nameText, valueText },
            };
            var pill = new TKCode.Arc.Button
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                Padding = new Thickness(6, 2),
                Content = row,
                Tag = idx,
            };
            pill.Click += (_, _) => ToggleSeries(idx);
            _legendPanel.Children.Add(pill);
            _legendControls.Add((valueText, swatch, pill));
        }

        UpdateLegendVisuals();
        UpdateLegendValues(_plot.HoveredIndex);
    }

    private void UpdateLegendVisuals()
    {
        for (var i = 0; i < _legendControls.Count; i++)
        {
            _legendControls[i].Pill.Opacity = _hiddenSeries.Contains(i) ? 0.35 : 1.0;
        }
    }

    private void UpdateLegendValues(int hoveredIndex)
    {
        for (var i = 0; i < _series.Count && i < _legendControls.Count; i++)
        {
            var vals = _series[i].Values;
            if (vals.Count == 0)
            {
                _legendControls[i].ValueText.Text = "—";
                continue;
            }
            var idx = hoveredIndex >= 0 && hoveredIndex < vals.Count ? hoveredIndex : vals.Count - 1;
            _legendControls[i].ValueText.Text = TelemetryChartHelpers.FormatMetric(vals[idx], _unit, _compact, exact: true);
        }
    }

    private void OnHoveredIndexChanged(int index)
    {
        UpdateHeader(index);
        UpdateLegendValues(index);
    }

    private void UpdateHeader(int hoveredIndex)
    {
        var hasHeader = !string.IsNullOrWhiteSpace(_label) || !string.IsNullOrWhiteSpace(_period) || hoveredIndex >= 0;
        _headerGrid.IsVisible = hasHeader;
        if (!hasHeader) return;

        if (hoveredIndex >= 0 && hoveredIndex < _categories.Count)
        {
            _headlineText.Text = string.IsNullOrWhiteSpace(_label)
                ? _categories[hoveredIndex]
                : $"{_label} · {_categories[hoveredIndex]}";
            _periodText.Text = _period;
            return;
        }

        _headlineText.Text = _label;
        _periodText.Text = _period;
    }
}

internal sealed class LiveLinePlot : Control
{
    private const double GutterWidth = 56;
    private const double AxisHeight = 20;
    private const double TopPadding = 10;
    private const double LeftPadding = 4;

    private IReadOnlyList<string> _categories = [];
    private IReadOnlyList<LiveLineSeriesEntry> _series = [];
    private HashSet<int> _hiddenSeries = [];
    private double _plotHeight = 180;
    private bool _smooth = true;
    private bool _showGrid = true;
    private bool _showXAxis = true;
    private bool _showYAxis = true;
    private bool _compact = true;
    private string _unit = "";
    private double? _yMin;
    private double? _yMax;
    private double? _threshold;
    private Color? _thresholdColor;
    private string? _thresholdLabel;
    private int _hoveredIndex = -1;

    public LiveLinePlot()
    {
        ClipToBounds = true;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public int HoveredIndex => _hoveredIndex;
    public double ComputedYMin { get; private set; }
    public double ComputedYMax { get; private set; }
    public event Action<int>? HoveredIndexChanged;

    public void UpdateData(
        IReadOnlyList<string> categories,
        IReadOnlyList<LiveLineSeriesEntry> series,
        IReadOnlySet<int> hiddenSeries,
        double plotHeight,
        bool smooth,
        bool showGrid,
        bool showXAxis,
        bool showYAxis,
        bool compact,
        string unit,
        double? yMin,
        double? yMax,
        double? threshold,
        Color? thresholdColor,
        string? thresholdLabel)
    {
        var heightChanged = Math.Abs(_plotHeight - plotHeight) > 0.5 || _showXAxis != showXAxis;
        _categories = categories;
        _series = series;
        _hiddenSeries = new HashSet<int>(hiddenSeries);
        _plotHeight = plotHeight;
        _smooth = smooth;
        _showGrid = showGrid;
        _showXAxis = showXAxis;
        _showYAxis = showYAxis;
        _compact = compact;
        _unit = unit;
        _yMin = yMin;
        _yMax = yMax;
        _threshold = threshold;
        _thresholdColor = thresholdColor;
        _thresholdLabel = thresholdLabel;

        var pointCount = PointCount();
        if (_hoveredIndex >= pointCount)
        {
            _hoveredIndex = pointCount > 0 ? pointCount - 1 : -1;
            HoveredIndexChanged?.Invoke(_hoveredIndex);
        }

        ComputeScale();
        if (heightChanged) InvalidateMeasure();
        InvalidateVisual();
    }

    public void UpdateHiddenSeries(IReadOnlySet<int> hiddenSeries)
    {
        _hiddenSeries = new HashSet<int>(hiddenSeries);
        ComputeScale();
        InvalidateVisual();
    }

    private int PointCount()
    {
        var count = _categories.Count;
        foreach (var s in _series) count = Math.Max(count, s.Values.Count);
        return count;
    }

    private (double Min, double Max, double[] Ticks) ComputeScale()
    {
        var min = double.MaxValue;
        var max = 0.0;
        var found = false;
        for (var s = 0; s < _series.Count; s++)
        {
            if (_hiddenSeries.Contains(s)) continue;
            foreach (var v in _series[s].Values)
            {
                if (!double.IsFinite(v)) continue;
                found = true;
                if (v < min) min = v;
                if (v > max) max = v;
            }
        }
        if (!found) min = 0;
        var (yMin, yMax, ticks) = TelemetryChartHelpers.ComputeYAxis(min, max, _yMin, _yMax, _unit, intervals: 4);
        ComputedYMin = yMin;
        ComputedYMax = yMax;
        return (yMin, yMax, ticks);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var w = double.IsInfinity(availableSize.Width) ? 480 : availableSize.Width;
        var axisH = _showXAxis ? AxisHeight : 6;
        return new Size(w, _plotHeight + axisH + TopPadding);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var count = PointCount();
        var rightGutter = _showYAxis ? GutterWidth : 8;
        var axisH = _showXAxis ? AxisHeight : 6;
        var plotW = Math.Max(1, Bounds.Width - rightGutter - LeftPadding);
        var pos = e.GetPosition(this);
        if (count == 0 || pos.X < LeftPadding - 6 || pos.X > LeftPadding + plotW + 6 || pos.Y < 0 || pos.Y > Bounds.Height - axisH + 6)
        {
            SetHovered(-1);
            return;
        }
        var ratio = Math.Clamp((pos.X - LeftPadding) / plotW, 0, 1);
        var idx = count == 1 ? 0 : (int)Math.Round(ratio * (count - 1));
        SetHovered(Math.Clamp(idx, 0, count - 1));
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        SetHovered(-1);
    }

    private void SetHovered(int index)
    {
        if (_hoveredIndex == index) return;
        _hoveredIndex = index;
        HoveredIndexChanged?.Invoke(index);
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var count = PointCount();
        if (count == 0 || _series.Count == 0) return;

        var size = Bounds.Size;
        var rightGutter = _showYAxis ? GutterWidth : 8;
        var axisH = _showXAxis ? AxisHeight : 6;
        var plotW = Math.Max(16, size.Width - rightGutter - LeftPadding);
        var plotH = Math.Max(16, size.Height - axisH - TopPadding);
        var baselineY = TopPadding + plotH;

        var fgColor = TelemetryChartHelpers.ResolveTokenColor(this, ArcDesignTokenKind.Foreground, Color.Parse("#1F2937"));
        var mutedColor = TelemetryChartHelpers.ResolveTokenColor(this, ArcDesignTokenKind.TextMuted, Color.Parse("#6B7280"));
        var borderColor = TelemetryChartHelpers.ResolveTokenColor(this, ArcDesignTokenKind.Border, Color.Parse("#D1D5DB"));
        var borderSubtleColor = TelemetryChartHelpers.ResolveTokenColor(this, ArcDesignTokenKind.BorderSubtle, Color.FromArgb(48, 128, 128, 128));
        var surfaceRaisedColor = TelemetryChartHelpers.ResolveTokenColor(this, ArcDesignTokenKind.SurfaceRaised, Color.Parse("#FFFFFF"));

        var gridPen = new Pen(new SolidColorBrush(Color.FromArgb(85, borderSubtleColor.R, borderSubtleColor.G, borderSubtleColor.B)), 1, new DashStyle([2, 3], 0));
        var baselinePen = new Pen(new SolidColorBrush(Color.FromArgb(145, borderColor.R, borderColor.G, borderColor.B)), 1);
        var axisBrush = new SolidColorBrush(mutedColor);
        var fgBrush = new SolidColorBrush(fgColor);
        var typeface = Typeface.Default;
        var boldTypeface = new Typeface(typeface.FontFamily, FontStyle.Normal, FontWeight.SemiBold);

        var (yMin, yMax, ticks) = ComputeScale();
        var span = Math.Max(1e-9, yMax - yMin);

        double XFor(int i) => count == 1 ? LeftPadding + plotW : LeftPadding + (plotW * i / (count - 1));
        double YFor(double v) => baselineY - Math.Clamp((v - yMin) / span, 0, 1) * plotH;

        // Horizontal gridlines & Y-axis labels
        foreach (var tick in ticks)
        {
            var y = YFor(tick);
            var isBase = Math.Abs(tick - yMin) < 1e-9;
            if (_showGrid || isBase)
            {
                context.DrawLine(isBase ? baselinePen : gridPen, new Point(LeftPadding, y), new Point(LeftPadding + plotW, y));
            }
            if (_showYAxis)
            {
                var tickFt = new FormattedText(
                    TelemetryChartHelpers.FormatTick(tick, _unit),
                    CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    typeface,
                    10,
                    axisBrush);
                context.DrawText(tickFt, new Point(LeftPadding + plotW + 8, Math.Clamp(y - tickFt.Height / 2, 0, Math.Max(0, baselineY - tickFt.Height / 2))));
            }
        }

        // Optional alert threshold dashed line
        if (_threshold is { } th && th > yMin && th <= yMax)
        {
            var thY = YFor(th);
            var thCol = _thresholdColor ?? Color.Parse("#EF4444");
            var thPen = new Pen(new SolidColorBrush(Color.FromArgb(145, thCol.R, thCol.G, thCol.B)), 1.15, new DashStyle([4, 3], 0));
            context.DrawLine(thPen, new Point(LeftPadding, thY), new Point(LeftPadding + plotW, thY));

            if (_showYAxis)
            {
                var labelText = string.IsNullOrWhiteSpace(_thresholdLabel)
                    ? TelemetryChartHelpers.FormatTick(th, _unit)
                    : _thresholdLabel;
                var pillFt = new FormattedText(labelText, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, boldTypeface, 9.5, new SolidColorBrush(thCol));
                var pillW = Math.Min(GutterWidth - 6, pillFt.Width + 8);
                var pillH = pillFt.Height + 3;
                var pillRect = new Rect(LeftPadding + plotW + 4, Math.Clamp(thY - pillH / 2, 0, Math.Max(0, baselineY - pillH)), pillW, pillH);
                context.DrawRectangle(
                    new SolidColorBrush(Color.FromArgb(24, thCol.R, thCol.G, thCol.B)),
                    new Pen(new SolidColorBrush(Color.FromArgb(90, thCol.R, thCol.G, thCol.B)), 1),
                    pillRect, 4, 4);
                context.DrawText(pillFt, new Point(pillRect.X + (pillRect.Width - pillFt.Width) / 2, pillRect.Y + 1.5));
            }
        }

        // Draw series (back-to-front so primary series 0 strokes crisply on top)
        var seriesPoints = new Point[_series.Count][];
        for (var s = _series.Count - 1; s >= 0; s--)
        {
            if (_hiddenSeries.Contains(s)) continue;
            var entry = _series[s];
            var vals = entry.Values;
            if (vals.Count == 0) continue;

            var pts = new Point[vals.Count];
            for (var i = 0; i < vals.Count; i++)
            {
                pts[i] = new Point(XFor(i), YFor(vals[i]));
            }
            seriesPoints[s] = pts;

            var (lineGeo, areaGeo) = TelemetryChartHelpers.BuildCurveGeometry(pts, baselineY, _smooth, entry.HasArea);
            if (areaGeo is not null)
            {
                var gradient = new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                    GradientStops =
                    [
                        new GradientStop(Color.FromArgb(72, entry.Color.R, entry.Color.G, entry.Color.B), 0),
                        new GradientStop(Color.FromArgb(16, entry.Color.R, entry.Color.G, entry.Color.B), 0.72),
                        new GradientStop(Color.FromArgb(3, entry.Color.R, entry.Color.G, entry.Color.B), 1),
                    ],
                };
                context.DrawGeometry(gradient, null, areaGeo);
            }

            var strokePen = entry.IsDashed
                ? new Pen(new SolidColorBrush(entry.Color), 1.65, new DashStyle([4, 3], 0), PenLineCap.Round, PenLineJoin.Round)
                : new Pen(new SolidColorBrush(entry.Color), 2.0, null, PenLineCap.Round, PenLineJoin.Round);
            context.DrawGeometry(null, strokePen, lineGeo);

            // Live endpoint halo + dot when not hovering another point
            var lastPt = pts[^1];
            context.DrawEllipse(new SolidColorBrush(Color.FromArgb(42, entry.Color.R, entry.Color.G, entry.Color.B)), null, lastPt, 5.5, 5.5);
            context.DrawEllipse(new SolidColorBrush(entry.Color), new Pen(new SolidColorBrush(surfaceRaisedColor), 1.25), lastPt, 3.0, 3.0);
        }

        // X-axis decimated labels
        if (_showXAxis && _categories.Count > 0)
        {
            var maxLabels = Math.Max(2, (int)(plotW / 62));
            var step = Math.Max(1, (int)Math.Ceiling((double)_categories.Count / maxLabels));
            for (var i = 0; i < _categories.Count; i++)
            {
                var isHovered = i == _hoveredIndex;
                if (!isHovered && i != 0 && i != _categories.Count - 1 && i % step != 0) continue;
                var label = _categories[i];
                if (string.IsNullOrEmpty(label)) continue;
                var ft = new FormattedText(label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, isHovered ? boldTypeface : typeface, 10, isHovered ? fgBrush : axisBrush);
                var cx = Math.Clamp(XFor(i) - ft.Width / 2.0, LeftPadding, Math.Max(LeftPadding, LeftPadding + plotW - ft.Width));
                context.DrawText(ft, new Point(cx, baselineY + 4));
            }
        }

        // Hover vertical crosshair + active points + floating tooltip card
        if (_hoveredIndex >= 0 && _hoveredIndex < count)
        {
            var hx = XFor(_hoveredIndex);
            var crossPen = new Pen(new SolidColorBrush(Color.FromArgb(120, fgColor.R, fgColor.G, fgColor.B)), 1, new DashStyle([3, 3], 0));
            context.DrawLine(crossPen, new Point(hx, TopPadding), new Point(hx, baselineY));

            for (var s = 0; s < _series.Count; s++)
            {
                if (_hiddenSeries.Contains(s)) continue;
                var pts = seriesPoints[s];
                if (pts is null || _hoveredIndex >= pts.Length) continue;
                var pt = pts[_hoveredIndex];
                var col = _series[s].Color;
                context.DrawEllipse(new SolidColorBrush(Color.FromArgb(55, col.R, col.G, col.B)), null, pt, 7, 7);
                context.DrawEllipse(new SolidColorBrush(col), new Pen(new SolidColorBrush(surfaceRaisedColor), 1.5), pt, 3.8, 3.8);
            }

            DrawHoverCard(context, _hoveredIndex, hx, plotW, plotH, typeface, boldTypeface, fgColor, mutedColor, borderColor, surfaceRaisedColor);
        }
    }

    private void DrawHoverCard(
        DrawingContext context,
        int index,
        double hx,
        double plotW,
        double plotH,
        Typeface regular,
        Typeface bold,
        Color fgColor,
        Color mutedColor,
        Color borderColor,
        Color surfaceColor)
    {
        var fgBrush = new SolidColorBrush(fgColor);
        var mutedBrush = new SolidColorBrush(mutedColor);
        var headerStr = index < _categories.Count && !string.IsNullOrWhiteSpace(_categories[index])
            ? _categories[index]
            : $"#{index + 1}";
        var headerFt = new FormattedText(headerStr, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, bold, 10.5, fgBrush);

        var rows = new List<(Color Color, FormattedText Name, FormattedText Val)>(_series.Count);
        double maxNameW = 0;
        double maxValW = 0;
        for (var s = 0; s < _series.Count; s++)
        {
            if (_hiddenSeries.Contains(s) || index >= _series[s].Values.Count) continue;
            var entry = _series[s];
            var nameFt = new FormattedText(entry.Name, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, regular, 10.5, mutedBrush);
            var valFt = new FormattedText(
                TelemetryChartHelpers.FormatMetric(entry.Values[index], _unit, _compact, exact: true),
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                bold,
                10.5,
                fgBrush);
            if (nameFt.Width > maxNameW) maxNameW = nameFt.Width;
            if (valFt.Width > maxValW) maxValW = valFt.Width;
            rows.Add((entry.Color, nameFt, valFt));
        }

        const double padX = 9;
        const double padY = 7;
        const double dotSize = 7;
        const double dotGap = 6;
        const double colGap = 14;
        const double rowGap = 3.5;

        var contentW = Math.Max(headerFt.Width, dotSize + dotGap + maxNameW + colGap + maxValW);
        var cardW = Math.Min(Math.Max(124, contentW + padX * 2), Math.Max(140, plotW - 12));
        var rowsH = rows.Count > 0 ? 7 + rows.Sum(r => Math.Max(r.Name.Height, r.Val.Height)) + Math.Max(0, rows.Count - 1) * rowGap : 0;
        var cardH = padY * 2 + headerFt.Height + rowsH;

        var placeRight = hx + 12 + cardW <= LeftPadding + plotW;
        var cardX = placeRight ? hx + 12 : hx - 12 - cardW;
        cardX = Math.Clamp(cardX, LeftPadding + 2, Math.Max(LeftPadding + 2, LeftPadding + plotW - cardW - 2));
        var cardY = Math.Clamp(TopPadding + 4, 4, Math.Max(4, TopPadding + plotH - cardH - 4));
        var cardRect = new Rect(cardX, cardY, cardW, cardH);

        context.DrawRectangle(new SolidColorBrush(Color.FromArgb(26, 0, 0, 0)), null, new Rect(cardRect.X, cardRect.Y + 2, cardRect.Width, cardRect.Height), 8, 8);
        context.DrawRectangle(
            new SolidColorBrush(Color.FromArgb(245, surfaceColor.R, surfaceColor.G, surfaceColor.B)),
            new Pen(new SolidColorBrush(Color.FromArgb(160, borderColor.R, borderColor.G, borderColor.B)), 1),
            cardRect, 8, 8);

        var y = cardRect.Y + padY;
        context.DrawText(headerFt, new Point(cardRect.X + padX, y));
        y += headerFt.Height;

        if (rows.Count > 0)
        {
            y += 3.5;
            context.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(85, borderColor.R, borderColor.G, borderColor.B)), 1), new Point(cardRect.X + padX, y), new Point(cardRect.Right - padX, y));
            y += 3.5;
            foreach (var (color, nameFt, valFt) in rows)
            {
                var rowH = Math.Max(nameFt.Height, valFt.Height);
                context.DrawRectangle(new SolidColorBrush(color), null, new Rect(cardRect.X + padX, y + (rowH - dotSize) / 2.0, dotSize, dotSize), 2, 2);
                context.DrawText(nameFt, new Point(cardRect.X + padX + dotSize + dotGap, y));
                context.DrawText(valFt, new Point(cardRect.Right - padX - valFt.Width, y));
                y += rowH + rowGap;
            }
        }
    }
}

/// <summary>
/// High-density custom Skia sparkline for compact cards (right sidebar, popover, fleet overview).
/// Supports fixed Y domain, smooth monotone gradient area, optional secondary overlay series,
/// threshold dashed line, live endpoint glow dot, and interactive pointer scrub readout.
/// </summary>
internal sealed class TelemetrySparklinePlot : Control
{
    private List<double> _values = [];
    private List<double> _secondaryValues = [];
    private List<string> _labels = [];
    private string? _colorSpec;
    private string? _secondaryColorSpec;
    private double? _min;
    private double? _max;
    private double? _threshold;
    private string _unit = "";
    private bool _showArea = true;
    private bool _smooth = true;
    private bool _interactive = true;
    private double _desiredHeight = 38;
    private int _hoveredIndex = -1;

    public TelemetrySparklinePlot()
    {
        ClipToBounds = true;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public IReadOnlyList<double> Values => _values;
    public IReadOnlyList<double> SecondaryValues => _secondaryValues;
    public double DesiredPlotHeight => _desiredHeight;
    public int HoveredIndex => _hoveredIndex;

    public void Apply(
        List<double> values,
        List<double> secondaryValues,
        List<string> labels,
        string? colorSpec,
        string? secondaryColorSpec,
        double? min,
        double? max,
        double? threshold,
        string unit,
        bool showArea,
        bool smooth,
        bool interactive,
        double height)
    {
        var heightChanged = Math.Abs(_desiredHeight - height) > 0.5;
        _values = values;
        _secondaryValues = secondaryValues;
        _labels = labels;
        _colorSpec = colorSpec;
        _secondaryColorSpec = secondaryColorSpec;
        _min = min;
        _max = max;
        _threshold = threshold;
        _unit = unit;
        _showArea = showArea;
        _smooth = smooth;
        _interactive = interactive;
        _desiredHeight = height;

        if (_hoveredIndex >= _values.Count) _hoveredIndex = _values.Count - 1;
        if (heightChanged) InvalidateMeasure();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var w = double.IsInfinity(availableSize.Width) ? 200 : availableSize.Width;
        return new Size(w, _desiredHeight);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_interactive || _values.Count == 0 || Bounds.Width <= 4)
        {
            SetHovered(-1);
            return;
        }
        var pos = e.GetPosition(this);
        var ratio = Math.Clamp((pos.X - 3) / Math.Max(1, Bounds.Width - 6), 0, 1);
        var idx = _values.Count == 1 ? 0 : (int)Math.Round(ratio * (_values.Count - 1));
        SetHovered(Math.Clamp(idx, 0, _values.Count - 1));
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        SetHovered(-1);
    }

    private void SetHovered(int idx)
    {
        if (_hoveredIndex == idx) return;
        _hoveredIndex = idx;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (_values.Count == 0) return;

        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w < 8 || h < 8) return;

        const double padX = 3;
        const double padTop = 4;
        const double padBottom = 3;
        var plotW = Math.Max(4, w - padX * 2);
        var plotH = Math.Max(4, h - padTop - padBottom);
        var baselineY = padTop + plotH;

        var primaryColor = TelemetryChartHelpers.ResolveSemanticOrHexColor(
            this,
            _colorSpec,
            TelemetryChartHelpers.ResolveTokenColor(this, ArcDesignTokenKind.Accent, Color.Parse("#3B82F6")));
        var secondaryColor = TelemetryChartHelpers.ResolveSemanticOrHexColor(
            this,
            _secondaryColorSpec,
            Color.Parse("#8B5CF6"));
        var borderSubtle = TelemetryChartHelpers.ResolveTokenColor(this, ArcDesignTokenKind.BorderSubtle, Color.FromArgb(55, 128, 128, 128));
        var surfaceRaised = TelemetryChartHelpers.ResolveTokenColor(this, ArcDesignTokenKind.SurfaceRaised, Color.Parse("#FFFFFF"));
        var fgColor = TelemetryChartHelpers.ResolveTokenColor(this, ArcDesignTokenKind.Foreground, Color.Parse("#1F2937"));
        var dangerColor = TelemetryChartHelpers.ResolveTokenColor(this, ArcDesignTokenKind.Danger, Color.Parse("#EF4444"));

        var dataMin = _min ?? 0.0;
        var dataMax = 0.0;
        foreach (var v in _values) if (double.IsFinite(v) && v > dataMax) dataMax = v;
        foreach (var v in _secondaryValues) if (double.IsFinite(v) && v > dataMax) dataMax = v;
        if (_max.HasValue) dataMax = _max.Value;
        else dataMax = Math.Max(dataMax * 1.15, TelemetryChartHelpers.IsByteRate(_unit) ? 4096.0 : 1.0);

        var span = Math.Max(1e-9, dataMax - dataMin);
        double XFor(int i, int count) => count <= 1 ? padX + plotW : padX + plotW * i / (count - 1);
        double YFor(double v) => baselineY - Math.Clamp((v - dataMin) / span, 0, 1) * plotH;

        // Subtle baseline & midpoint guide
        var midY = padTop + plotH * 0.5;
        context.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(48, borderSubtle.R, borderSubtle.G, borderSubtle.B)), 1, new DashStyle([2, 3], 0)), new Point(padX, midY), new Point(padX + plotW, midY));
        context.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(95, borderSubtle.R, borderSubtle.G, borderSubtle.B)), 1), new Point(padX, baselineY), new Point(padX + plotW, baselineY));

        // Optional alert threshold dashed line
        if (_threshold is { } th && th > dataMin && th <= dataMax)
        {
            var thY = YFor(th);
            context.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(120, dangerColor.R, dangerColor.G, dangerColor.B)), 1, new DashStyle([3, 3], 0)), new Point(padX, thY), new Point(padX + plotW, thY));
        }

        // Secondary overlay series (e.g. TX on network sparkline or System on CPU sparkline)
        if (_secondaryValues.Count >= 2)
        {
            var secPts = new Point[_secondaryValues.Count];
            for (var i = 0; i < _secondaryValues.Count; i++)
            {
                secPts[i] = new Point(XFor(i, _secondaryValues.Count), YFor(_secondaryValues[i]));
            }
            var (secLine, secArea) = TelemetryChartHelpers.BuildCurveGeometry(secPts, baselineY, _smooth, _showArea);
            if (secArea is not null)
            {
                var secGrad = new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                    GradientStops =
                    [
                        new GradientStop(Color.FromArgb(42, secondaryColor.R, secondaryColor.G, secondaryColor.B), 0),
                        new GradientStop(Color.FromArgb(3, secondaryColor.R, secondaryColor.G, secondaryColor.B), 1),
                    ],
                };
                context.DrawGeometry(secGrad, null, secArea);
            }
            context.DrawGeometry(null, new Pen(new SolidColorBrush(secondaryColor), 1.4, null, PenLineCap.Round, PenLineJoin.Round), secLine);
        }

        // Primary series
        var pts = new Point[_values.Count];
        for (var i = 0; i < _values.Count; i++)
        {
            pts[i] = new Point(XFor(i, _values.Count), YFor(_values[i]));
        }
        var (lineGeo, areaGeo) = TelemetryChartHelpers.BuildCurveGeometry(pts, baselineY, _smooth, _showArea);
        if (areaGeo is not null)
        {
            var grad = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                [
                    new GradientStop(Color.FromArgb(78, primaryColor.R, primaryColor.G, primaryColor.B), 0),
                    new GradientStop(Color.FromArgb(18, primaryColor.R, primaryColor.G, primaryColor.B), 0.72),
                    new GradientStop(Color.FromArgb(3, primaryColor.R, primaryColor.G, primaryColor.B), 1),
                ],
            };
            context.DrawGeometry(grad, null, areaGeo);
        }
        context.DrawGeometry(null, new Pen(new SolidColorBrush(primaryColor), 1.85, null, PenLineCap.Round, PenLineJoin.Round), lineGeo);

        // Live endpoint dot
        var last = pts[^1];
        context.DrawEllipse(new SolidColorBrush(Color.FromArgb(46, primaryColor.R, primaryColor.G, primaryColor.B)), null, last, 4.5, 4.5);
        context.DrawEllipse(new SolidColorBrush(primaryColor), new Pen(new SolidColorBrush(surfaceRaised), 1.0), last, 2.4, 2.4);

        // Interactive hover scrub crosshair + compact inline pill
        if (_interactive && _hoveredIndex >= 0 && _hoveredIndex < pts.Length)
        {
            var pt = pts[_hoveredIndex];
            context.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(110, fgColor.R, fgColor.G, fgColor.B)), 1, new DashStyle([2, 2], 0)), new Point(pt.X, padTop), new Point(pt.X, baselineY));
            context.DrawEllipse(new SolidColorBrush(primaryColor), new Pen(new SolidColorBrush(surfaceRaised), 1.3), pt, 3.3, 3.3);

            var valText = TelemetryChartHelpers.FormatMetric(_values[_hoveredIndex], _unit, compact: true, exact: true);
            if (_hoveredIndex < _secondaryValues.Count)
            {
                valText += " / " + TelemetryChartHelpers.FormatMetric(_secondaryValues[_hoveredIndex], _unit, compact: true, exact: true);
            }
            if (_hoveredIndex < _labels.Count && !string.IsNullOrWhiteSpace(_labels[_hoveredIndex]))
            {
                valText = $"{_labels[_hoveredIndex]} · {valText}";
            }

            var ft = new FormattedText(valText, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(Typeface.Default.FontFamily, FontStyle.Normal, FontWeight.SemiBold), 9.5, new SolidColorBrush(fgColor));
            var pillW = ft.Width + 10;
            var pillH = ft.Height + 4;
            var pillX = pt.X > w * 0.55 ? padX + 2 : Math.Max(padX + 2, w - padX - pillW - 2);
            var pillRect = new Rect(pillX, 2, pillW, pillH);
            context.DrawRectangle(
                new SolidColorBrush(Color.FromArgb(232, surfaceRaised.R, surfaceRaised.G, surfaceRaised.B)),
                new Pen(new SolidColorBrush(Color.FromArgb(120, borderSubtle.R, borderSubtle.G, borderSubtle.B)), 1),
                pillRect, 4, 4);
            context.DrawText(ft, new Point(pillRect.X + 5, pillRect.Y + 2));
        }
    }
}
