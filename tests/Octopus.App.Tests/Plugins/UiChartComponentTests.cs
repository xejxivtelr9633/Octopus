using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using Octopus.App.Plugins.Rendering;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests.Plugins;

/// <summary>Verifies Issue #104 multi-series BarChart (stacked/grouped + legend), LineChart, and Progress tone rendering in UiComponents.</summary>
public sealed class UiChartComponentTests
{
    private sealed class NoopSink : IUiEventSink
    {
        public void Fire(string handlerId, JsonArray args) { }
        public void ExecuteCommand(string commandId, JsonArray args) { }
        public Task<string?> PickPathAsync(bool folder, string? title) => Task.FromResult<string?>(null);
    }

    private static JsonObject Node(string json) => JsonNode.Parse(json)!.AsObject();

    [AvaloniaFact]
    public void BarChart_SingleSeries_UsesArcBarChart()
    {
        var renderer = new UiRenderer(new NoopSink());
        var control = renderer.Render(Node("""
            {
              "t": "BarChart",
              "p": {
                "categories": ["11-01", "11-02"],
                "series": [ { "name": "USD", "values": [1.5, 2.5] } ],
                "plotHeight": 160,
                "compact": true
              }
            }
            """), null);

        var host = Assert.IsType<BarChartHost>(control);
        Assert.True(host.SingleChart.IsVisible);
        Assert.False(host.MultiChart.IsVisible);
        Assert.Equal(160, host.SingleChart.PlotHeight);
    }

    [AvaloniaFact]
    public void BarChart_MultiSeries_RendersDistinctColoredStackedAndGroupedSegmentsWithInteractiveLegend()
    {
        var renderer = new UiRenderer(new NoopSink());
        const string stackedJson = """
            {
              "t": "BarChart",
              "p": {
                "categories": ["11-01", "11-02", "11-03"],
                "series": [
                  { "name": "claude", "values": [4.0, 2.0, 6.0] },
                  { "name": "codex", "values": [1.0, 3.0, 2.0] },
                  { "name": "agy", "values": [0.5, 1.5, 1.0] }
                ],
                "mode": "stacked",
                "plotHeight": 180,
                "unit": "USD",
                "compact": true,
                "showLegend": true
              }
            }
            """;

        var host = Assert.IsType<BarChartHost>(renderer.Render(Node(stackedJson), null));
        var window = new Window { Width = 640, Height = 360, Content = host };
        window.Show();
        try
        {
            Frames.Pump();

            Assert.False(host.SingleChart.IsVisible);
            Assert.True(host.MultiChart.IsVisible);
            Assert.Equal(MultiSeriesBarMode.Stacked, host.MultiChart.Mode);
            Assert.Equal(3, host.MultiChart.Series.Count);

            // Legend shows all 3 series with distinct colors.
            var legendSwatches = host.MultiChart.LegendPanel.Children
                .SelectMany(c => c.GetVisualDescendants().OfType<Border>())
                .Where(b => b.Width == 9 && b.Height == 9)
                .ToList();
            Assert.Equal(3, legendSwatches.Count);
            var swatchColors = legendSwatches
                .Select(b => Assert.IsAssignableFrom<ISolidColorBrush>(b.Background).Color)
                .Distinct()
                .ToList();
            Assert.Equal(3, swatchColors.Count);

            // Plot builds 9 stacked segments (3 days x 3 series), stacked vertically with distinct colors.
            var segments = host.MultiChart.Plot.RenderedSegments;
            Assert.Equal(9, segments.Count);
            Assert.Equal(3, segments.Select(s => s.Color).Distinct().Count());

            var day0Segments = segments.Where(s => s.CategoryIndex == 0).ToList();
            Assert.Equal(3, day0Segments.Count);
            // Stacked segments share X and stack upward (higher series index has smaller Top Y).
            Assert.Equal(day0Segments[0].Rect.X, day0Segments[1].Rect.X, 1);
            Assert.True(day0Segments[1].Rect.Top < day0Segments[0].Rect.Top);

            // Toggling series 1 via legend hides its segments while keeping others visible.
            host.MultiChart.ToggleSeries(1);
            Frames.Pump();
            Assert.Contains(1, host.MultiChart.HiddenSeries);
            Assert.Equal(6, host.MultiChart.Plot.RenderedSegments.Count);
            Assert.DoesNotContain(host.MultiChart.Plot.RenderedSegments, s => s.SeriesIndex == 1);

            // Switch to grouped mode: segments render side-by-side (different X positions).
            var groupedJson = stackedJson.Replace("\"mode\": \"stacked\"", "\"mode\": \"grouped\"");
            renderer.Render(Node(groupedJson), host);
            Frames.Pump();
            Assert.Equal(MultiSeriesBarMode.Grouped, host.MultiChart.Mode);
            var groupedDay0 = host.MultiChart.Plot.RenderedSegments.Where(s => s.CategoryIndex == 0).ToList();
            Assert.Equal(2, groupedDay0.Count); // series 1 still hidden until unhidden
            Assert.True(groupedDay0[1].Rect.X > groupedDay0[0].Rect.X);
        }
        finally
        {
            window.Close();
            Frames.Pump();
        }
    }

    [AvaloniaFact]
    public void LineChart_And_ProgressLevel_RenderMultiSeriesAndTone()
    {
        var renderer = new UiRenderer(new NoopSink());
        var host = Assert.IsType<LineChartHost>(renderer.Render(Node("""
            {
              "t": "LineChart",
              "p": {
                "categories": ["11-01", "11-02"],
                "series": [
                  { "name": "claude", "values": [2.0, 4.0] },
                  { "name": "codex", "values": [1.0, 3.0] }
                ],
                "plotHeight": 160,
                "compact": true
              }
            }
            """), null));

        Assert.True(host.ArcChart.IsVisible);
        Assert.False(host.LiveChart.IsVisible);
        var line = host.ArcChart;
        Assert.Equal(2, line.Series.Count);
        Assert.Equal("claude", line.Series[0].Name);
        Assert.Equal("codex", line.Series[1].Name);

        var progress = Assert.IsType<Progress>(renderer.Render(Node("""
            {
              "t": "Progress",
              "p": { "value": 0.85, "height": 6, "level": "warning" }
            }
            """), null));
        Assert.Equal(0.85, progress.Value, 3);
    }

    [AvaloniaFact]
    public void Charts_FormatUsdValuesAndTicks_AndSupportAreaAndTopCaps()
    {
        Assert.Equal("$0", BarChartComponent.FormatTick(0, "USD"));
        Assert.Equal("$1.5K", BarChartComponent.FormatTick(1500, "USD"));
        Assert.Equal("$1,234.56", BarChartComponent.FormatMetric(1234.56, "USD", compact: true, exactUsd: true));
        Assert.Equal("$2.5K", BarChartComponent.FormatMetric(2500, "USD", compact: true, exactUsd: false));
        Assert.Equal("909.37M", BarChartComponent.FormatMetric(909_370_000, "", compact: true, exactUsd: false));

        var renderer = new UiRenderer(new NoopSink());
        var lineHost = Assert.IsType<LineChartHost>(renderer.Render(Node("""
            {
              "t": "LineChart",
              "p": {
                "categories": ["11-01", "11-02"],
                "series": [
                  { "name": "Claude", "color": "#D97706", "values": [12.5, 45.0] },
                  { "name": "Devin", "color": "#8B5CF6", "values": [4.0, 9.5] }
                ],
                "unit": "USD",
                "area": true,
                "compact": true
              }
            }
            """), null));
        var line = lineHost.ArcChart;

        Assert.Equal("$100", line.TickFormatter!(100));
        Assert.Equal("", line.Unit);
        Assert.True(line.Series[0].HasArea);
        Assert.Equal(Color.Parse("#D97706"), line.Series[0].Color);
        Assert.Equal(Color.Parse("#8B5CF6"), line.Series[1].Color);

        var barHost = Assert.IsType<BarChartHost>(renderer.Render(Node("""
            {
              "t": "BarChart",
              "p": {
                "categories": ["11-01", "11-02"],
                "series": [
                  { "name": "Claude", "color": "#D97706", "values": [10.0, 20.0] },
                  { "name": "Devin", "color": "#8B5CF6", "values": [5.0, 15.0] }
                ],
                "mode": "stacked",
                "unit": "USD",
                "showAverage": true,
                "totalLabel": "Total"
              }
            }
            """), null));
        var window = new Window { Width = 640, Height = 360, Content = barHost };
        window.Show();
        try
        {
            Frames.Pump();
            var day0 = barHost.MultiChart.Plot.RenderedSegments.Where(s => s.CategoryIndex == 0).ToList();
            Assert.Equal(2, day0.Count);
            Assert.False(day0[0].IsTopCap);
            Assert.True(day0[1].IsTopCap);
        }
        finally
        {
            window.Close();
            Frames.Pump();
        }
    }

    [AvaloniaFact]
    public void TableComponent_AppliesExplicitColumnWidths_MinWidth_AndCellPadding()
    {
        var renderer = new UiRenderer(new NoopSink());
        var table = Assert.IsType<Table>(renderer.Render(Node("""
            {
              "t": "Table",
              "p": {
                "minWidth": 660,
                "cellPadding": 8,
                "columns": [
                  { "id": "model", "title": "Model", "width": "*" },
                  { "id": "agent", "title": "Agent", "width": 84 },
                  { "id": "cost", "title": "Cost", "type": "number", "sortable": true, "format": "usd", "width": 92 },
                  { "id": "share", "title": "Share", "align": "end", "width": "auto" }
                ],
                "rows": [
                  { "id": "devin|swe-2-1-medium", "cells": ["swe-2-1-medium", "devin", 12.34, "50%"] }
                ]
              }
            }
            """), null));

        Assert.Equal(4, table.Columns.Count);
        Assert.Equal(GridLength.Star, table.Columns[0].Width);
        Assert.Equal(new GridLength(84, GridUnitType.Pixel), table.Columns[1].Width);
        Assert.Equal(new GridLength(92, GridUnitType.Pixel), table.Columns[2].Width);
        Assert.Equal(GridLength.Auto, table.Columns[3].Width);
        Assert.Equal(660.0, table.Resources[TKCode.Arc.DesignTokens.TableTokens.Key(TKCode.Arc.DesignTokens.TableTokenKind.MinTableWidth)]);
        Assert.Equal(8.0, table.Resources[TKCode.Arc.DesignTokens.TableTokens.Key(TKCode.Arc.DesignTokens.TableTokenKind.CellInlinePadding)]);

        var stat = Assert.IsType<StackPanel>(renderer.Render(Node("""
            {
              "t": "Stat",
              "p": {
                "label": "Cost vs prior",
                "value": "-30.6%",
                "color": "success",
                "detail": "Prior $3,273.08 · -$1,002.16"
              }
            }
            """), null));
        var detailText = Assert.IsType<TextBlock>(stat.Children[2]);
        Assert.Equal(TextWrapping.Wrap, detailText.TextWrapping);
    }

    [AvaloniaFact]
    public void LiveTelemetryLineChart_And_Sparkline_RenderFixedBounds_Units_AndSeriesToggle()
    {
        Assert.Equal("42.5%", TelemetryChartHelpers.FormatMetric(42.5, "%", compact: true, exact: true));
        Assert.Equal("1.5 MB/s", TelemetryChartHelpers.FormatMetric(1.5 * 1024 * 1024, "bytes/s", compact: true, exact: true));
        Assert.Equal("2.5 GB", TelemetryChartHelpers.FormatMetric(2.5 * 1024 * 1024 * 1024, "bytes", compact: true, exact: true));

        var renderer = new UiRenderer(new NoopSink());
        var lineHost = Assert.IsType<LineChartHost>(renderer.Render(Node("""
            {
              "t": "LineChart",
              "p": {
                "mode": "live",
                "categories": ["12:00:00", "12:00:02", "12:00:04"],
                "series": [
                  { "key": "total", "name": "Total", "color": "#3B82F6", "values": [24.5, 51.2, 38.0], "area": true },
                  { "key": "sys", "name": "System", "color": "#F59E0B", "values": [6.0, 11.4, 8.2], "dashed": true }
                ],
                "yMin": 0,
                "yMax": 100,
                "unit": "%",
                "threshold": 90,
                "plotHeight": 170,
                "showLegend": true
              }
            }
            """), null));

        var window = new Window { Width = 640, Height = 360, Content = lineHost };
        window.Show();
        try
        {
            Frames.Pump();
            Assert.False(lineHost.ArcChart.IsVisible);
            Assert.True(lineHost.LiveChart.IsVisible);
            Assert.Equal(2, lineHost.LiveChart.Series.Count);
            Assert.Equal(0, lineHost.LiveChart.Plot.ComputedYMin);
            Assert.Equal(100, lineHost.LiveChart.Plot.ComputedYMax);

            // Legend toggles series 1 and survives a live data update without losing toggle state.
            lineHost.LiveChart.ToggleSeries(1);
            Assert.Contains(1, lineHost.LiveChart.HiddenSeries);
            renderer.Render(Node("""
                {
                  "t": "LineChart",
                  "p": {
                    "mode": "live",
                    "categories": ["12:00:02", "12:00:04", "12:00:06"],
                    "series": [
                      { "key": "total", "name": "Total", "color": "#3B82F6", "values": [51.2, 38.0, 44.1], "area": true },
                      { "key": "sys", "name": "System", "color": "#F59E0B", "values": [11.4, 8.2, 9.0], "dashed": true }
                    ],
                    "yMin": 0,
                    "yMax": 100,
                    "unit": "%",
                    "threshold": 90,
                    "plotHeight": 170,
                    "showLegend": true
                  }
                }
                """), lineHost);
            Frames.Pump();
            Assert.Contains(1, lineHost.LiveChart.HiddenSeries);
        }
        finally
        {
            window.Close();
            Frames.Pump();
        }

        // Sparkline renders with fixed max, secondary overlay, and custom height.
        var spark = Assert.IsType<TelemetrySparklinePlot>(renderer.Render(Node("""
            {
              "t": "Sparkline",
              "p": {
                "values": [10, 25, 40, 32],
                "secondaryValues": [4, 8, 12, 9],
                "min": 0,
                "max": 100,
                "threshold": 90,
                "level": "accent",
                "secondaryColor": "#10B981",
                "unit": "%",
                "height": 44
              }
            }
            """), null));
        Assert.Equal(4, spark.Values.Count);
        Assert.Equal(4, spark.SecondaryValues.Count);
        Assert.Equal(44, spark.DesiredPlotHeight);
    }

    [AvaloniaFact]
    public void Meter_Ring_BarColors_ListEmptyAndTableFormats_ApplyTelemetryProps()
    {
        var renderer = new UiRenderer(new NoopSink());

        var meter = Assert.IsType<Progress>(renderer.Render(Node("""
            { "t": "Meter", "p": { "value": 92, "max": 100, "level": "danger", "detail": "14.7 GB / 16 GB", "height": 6 } }
            """), null));
        Assert.Equal("14.7 GB / 16 GB", meter.Label);
        Assert.Equal(92, meter.Value);

        var ring = Assert.IsType<Gauge>(renderer.Render(Node("""
            { "t": "Ring", "p": { "value": 64, "label": "CPU", "detail": "64%", "level": "warning", "size": 68 } }
            """), null));
        Assert.Equal(68, ring.Width);
        Assert.Equal("64%", ring.Detail);
        Assert.Equal(GaugeTone.Warning, ring.Tone);

        var barHost = Assert.IsType<BarChartHost>(renderer.Render(Node("""
            {
              "t": "BarChart",
              "p": {
                "categories": ["C0", "C1", "C2"],
                "series": [
                  { "name": "Load", "values": [20, 75, 95], "colors": ["#10B981", "#F59E0B", "#EF4444"] }
                ],
                "yMax": 100,
                "unit": "%",
                "showLegend": false,
                "plotHeight": 120
              }
            }
            """), null));
        var win = new Window { Width = 420, Height = 220, Content = barHost };
        win.Show();
        try
        {
            Frames.Pump();
            Assert.True(barHost.MultiChart.IsVisible);
            var segs = barHost.MultiChart.Plot.RenderedSegments;
            Assert.Equal(3, segs.Count);
            Assert.Equal(Color.Parse("#10B981"), segs[0].Color);
            Assert.Equal(Color.Parse("#F59E0B"), segs[1].Color);
            Assert.Equal(Color.Parse("#EF4444"), segs[2].Color);
        }
        finally
        {
            win.Close();
            Frames.Pump();
        }

        var listHost = Assert.IsType<Grid>(renderer.Render(Node("""
            { "t": "List", "p": { "emptyText": "No matching processes", "items": [] } }
            """), null));
        var emptyLabel = Assert.IsType<TextBlock>(listHost.Children[1]);
        Assert.True(emptyLabel.IsVisible);
        Assert.Equal("No matching processes", emptyLabel.Text);

        var table = Assert.IsType<Table>(renderer.Render(Node("""
            {
              "t": "Table",
              "p": {
                "emptyText": "No processes",
                "onActivate": { "$h": "r/1:onActivate" },
                "columns": [
                  { "id": "cpu", "title": "CPU", "type": "number", "format": "percent" },
                  { "id": "rss", "title": "RSS", "type": "number", "format": "bytes" }
                ],
                "rows": [
                  { "id": 123, "cells": [37.5, 1073741824] }
                ]
              }
            }
            """), null));
        Assert.True(table.IsSelectable);
        Assert.True(table.SelectsOnRowClick);
        Assert.Equal("No processes", table.EmptyMessage);
        var row = Assert.Single(table.ItemsSource!.Cast<TableRow>());
        Assert.Equal("37.5%", table.Columns[0].ValueSelector!(row));
        Assert.Equal("1 GB", table.Columns[1].ValueSelector!(row));
    }
}
