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
        var line = Assert.IsType<LineChart>(renderer.Render(Node("""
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
        var line = Assert.IsType<LineChart>(renderer.Render(Node("""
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
}
