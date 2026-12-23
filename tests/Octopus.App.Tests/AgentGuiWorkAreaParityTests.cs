using AwAUI;
using AwAUI.UI;
using Octopus.App.AgentGui;
using Octopus.App.Localization;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Locks the AgentGui work area to the Avalonia reference: tools and prose interleave in arrival order, each work
/// cluster has its own header and live ticker, and the live status bar rotates the whimsical working phrases.
/// </summary>
public sealed class AgentGuiWorkAreaParityTests
{
    [Fact]
    public void Streaming_turn_starts_with_preparing_cluster_and_drops_it_for_pure_text_reply()
    {
        var item = new AwTimelineMessageItem { Id = "a", Kind = AwTimelineItemKind.Assistant, IsStreaming = true };
        item.EnableSegments(startPreparing: true);

        var preparing = Assert.IsType<AwWorkClusterSegment>(Assert.Single(item.Segments));
        Assert.True(preparing.ShowLiveTicker);
        var model = new AwWorkTickerModel();
        model.Sync(preparing.Steps);
        Assert.Equal(1, model.VisibleCount);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbThinkActive), model.GetLine(0).Verb);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.AgentGuiWorkPreparing), model.GetLine(0).Target);

        var (segment, isNew) = item.BeginMarkdown("Hello");
        Assert.True(isNew);
        Assert.Same(segment, Assert.Single(item.Segments));
    }

    [Fact]
    public void Prose_collapses_the_live_ticker_unless_a_tool_is_still_running()
    {
        var item = new AwTimelineMessageItem { Id = "a", Kind = AwTimelineItemKind.Assistant, IsStreaming = true };
        item.EnableSegments(startPreparing: true);
        var running = new AwToolCallStep { Id = "t1", Kind = "execute", Status = "running", Title = "sleep 5" };
        item.ToolCalls.Add(running);
        item.AddToolStep(running);
        var cluster = Assert.IsType<AwWorkClusterSegment>(Assert.Single(item.Segments));
        Assert.True(cluster.ShowLiveTicker);

        item.BeginMarkdown("Working on it");
        Assert.True(cluster.IsActive);

        running.Status = "done";
        item.NotifyToolStepUpdated();
        item.BeginMarkdown(" now.");
        Assert.False(cluster.IsActive);
        Assert.Equal(AppLangResources.Format(AppLangResourceKind.AgentGuiWorkCompletedSingleStep), cluster.Summary.Title);
    }

    [Fact]
    public void Live_status_rotates_whimsical_phrases_every_four_seconds_and_ticks_elapsed()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.Zero));
        var item = new AwTimelineMessageItem
        {
            Id = "a",
            Kind = AwTimelineItemKind.Assistant,
            IsStreaming = true,
            TimeProvider = clock,
            TurnStartedAtUtc = clock.GetUtcNow(),
        };
        item.EnableSegments(startPreparing: true);

        var phrases = AwWorkingPhrases.All;
        var initial = item.EffectiveLiveStatusText;
        Assert.Contains(initial, phrases);
        Assert.NotEqual(AppLangResources.Get(AppLangResourceKind.AgentGuiStatusThinking), initial);

        for (var i = 1; i <= 3; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            item.TickElapsed();
            Assert.Equal(initial, item.EffectiveLiveStatusText);
        }

        clock.Advance(TimeSpan.FromSeconds(1));
        item.TickElapsed();
        Assert.NotEqual(initial, item.EffectiveLiveStatusText);
        Assert.Contains(item.EffectiveLiveStatusText, phrases);
        Assert.Equal("4s", item.LiveElapsedText);
        Assert.Equal("4s", item.ActiveWorkCluster?.DurationText);

        clock.Advance(TimeSpan.FromSeconds(254));
        item.TickElapsed();
        Assert.Equal("4m 18s", item.LiveElapsedText);
    }

    [Fact]
    public void Multi_cluster_turn_tracks_each_work_cluster_duration_independently()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 22, 9, 0, 0, TimeSpan.Zero));
        var item = new AwTimelineMessageItem
        {
            Id = "a-multi",
            Kind = AwTimelineItemKind.Assistant,
            IsStreaming = true,
            TimeProvider = clock,
            TurnStartedAtUtc = clock.GetUtcNow(),
        };
        item.EnableSegments(startPreparing: true);

        // Cluster 1 runs for 19m 10s.
        var t1 = new AwToolCallStep { Id = "t1", Kind = "execute", Status = "done", Title = "step 1" };
        item.ToolCalls.Add(t1);
        item.AddToolStep(t1);
        clock.Advance(TimeSpan.FromMinutes(19) + TimeSpan.FromSeconds(10));
        item.TickElapsed();

        var first = Assert.IsType<AwWorkClusterSegment>(item.Segments[0]);
        Assert.Equal("19m 10s", first.DurationText);
        Assert.Equal("19m 10s", item.LiveElapsedText);

        // Interim prose seals cluster 1; subsequent ticks only advance turn total while prose streams.
        item.BeginMarkdown("Checking local records before continuing.");
        Assert.False(first.IsActive);
        Assert.Equal("19m 10s", first.DurationText);

        clock.Advance(TimeSpan.FromSeconds(2));
        item.TickElapsed();
        Assert.Equal("19m 10s", first.DurationText);
        Assert.Equal("19m 12s", item.LiveElapsedText);

        // Cluster 2 opens after interim prose and starts its own timer from 0.
        var t2 = new AwToolCallStep { Id = "t2", Kind = "execute", Status = "running", Title = "step 2" };
        item.ToolCalls.Add(t2);
        item.AddToolStep(t2);
        var second = Assert.IsType<AwWorkClusterSegment>(item.Segments[2]);
        Assert.True(second.IsActive);
        Assert.Equal(string.Empty, second.DurationText);

        // After 7m 25s in cluster 2, cluster 1 stays 19m 10s, cluster 2 shows 7m 25s, and footer shows 26m 37s.
        clock.Advance(TimeSpan.FromMinutes(7) + TimeSpan.FromSeconds(25));
        item.TickElapsed();
        Assert.Equal("19m 10s", first.DurationText);
        Assert.Equal("7m 25s", second.DurationText);
        Assert.Equal("26m 37s", item.LiveElapsedText);

        // Completing the turn must keep each cluster's own duration rather than overwriting cluster 2 with turn total.
        t2.Status = "done";
        item.CompleteSegments("26m 37s");
        item.IsStreaming = false;
        Assert.Equal("19m 10s", first.DurationText);
        Assert.Equal("7m 25s", second.DurationText);
    }

    [Fact]
    public void Timeline_message_row_renders_independent_cluster_durations_and_total_live_elapsed()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 22, 9, 0, 0, TimeSpan.Zero));
        var item = new AwTimelineMessageItem
        {
            Id = "a-row",
            Kind = AwTimelineItemKind.Assistant,
            AuthorName = "Codex CLI",
            IsStreaming = true,
            TimeProvider = clock,
            TurnStartedAtUtc = clock.GetUtcNow(),
        };
        item.EnableSegments(startPreparing: true);

        var t1 = new AwToolCallStep { Id = "t1", Kind = "execute", Status = "done", Title = "phase 1" };
        item.ToolCalls.Add(t1);
        item.AddToolStep(t1);
        clock.Advance(TimeSpan.FromMinutes(19) + TimeSpan.FromSeconds(10));
        item.TickElapsed();

        item.BeginMarkdown("Interim summary before phase 2.");

        var t2 = new AwToolCallStep { Id = "t2", Kind = "execute", Status = "running", Title = "phase 2" };
        item.ToolCalls.Add(t2);
        item.AddToolStep(t2);
        clock.Advance(TimeSpan.FromMinutes(7) + TimeSpan.FromSeconds(25));
        item.TickElapsed();

        using var mounted = session.MountNode(new AwAgentTimelineMessageRow { Item = item }, new Size(760, 480));
        session.PumpFrames(2);

        var root = mounted.Root.RootElement;
        var durations = FindAllByAttr(root, "data-slot", "timeline-work-duration")
            .Select(ExtractText)
            .ToArray();
        Assert.Equal(["19m 10s", "7m 25s"], durations);
        Assert.Equal("26m 35s", ExtractText(FindByAttr(root, "data-slot", "timeline-live-elapsed")));

        // After completion, live footer disappears and both sealed headers keep their independent durations.
        t2.Status = "done";
        item.BeginMarkdown("Final answer.");
        item.CompleteSegments("26m 35s");
        item.IsStreaming = false;
        session.PumpFrames(2);

        var finalDurations = FindAllByAttr(root, "data-slot", "timeline-work-duration")
            .Select(ExtractText)
            .ToArray();
        Assert.Equal(["19m 10s", "7m 25s"], finalDurations);
        Assert.Null(FindByAttr(root, "data-slot", "timeline-live-elapsed"));
    }

    [Fact]
    public void Work_cluster_timing_handles_prose_first_running_tool_and_history_replay()
    {
        // Prose-first turn: initial prose time belongs to turn total, not to the later work cluster.
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 22, 9, 0, 0, TimeSpan.Zero));
        var item = new AwTimelineMessageItem
        {
            Id = "a-prose-first",
            Kind = AwTimelineItemKind.Assistant,
            IsStreaming = true,
            TimeProvider = clock,
            TurnStartedAtUtc = clock.GetUtcNow(),
        };
        item.EnableSegments(startPreparing: true);
        item.BeginMarkdown("Let me inspect the files first.");
        clock.Advance(TimeSpan.FromSeconds(5));
        item.TickElapsed();
        Assert.Equal("5s", item.LiveElapsedText);

        var tool = new AwToolCallStep { Id = "t1", Kind = "read", Status = "running", Title = "README.md" };
        item.ToolCalls.Add(tool);
        item.AddToolStep(tool);
        clock.Advance(TimeSpan.FromSeconds(8));
        item.TickElapsed();

        var cluster = Assert.IsType<AwWorkClusterSegment>(item.Segments[1]);
        Assert.Equal("8s", cluster.DurationText);
        Assert.Equal("13s", item.LiveElapsedText);

        // Sub-second offset: cluster crosses a second boundary even when turn elapsed stays on the same second.
        clock.Advance(TimeSpan.FromMilliseconds(600));
        var tool2 = new AwToolCallStep { Id = "t2", Kind = "read", Status = "done", Title = "App.cs" };
        tool.Status = "done";
        item.BeginMarkdown("Next step.");
        item.ToolCalls.Add(tool2);
        item.AddToolStep(tool2);
        var secondCluster = Assert.IsType<AwWorkClusterSegment>(item.Segments[3]);
        var versionBefore = item.SegmentsVersion;
        clock.Advance(TimeSpan.FromMilliseconds(1100));
        item.TickElapsed();
        Assert.Equal("1s", secondCluster.DurationText);
        Assert.Equal("14s", item.LiveElapsedText);

        // History replay (IsStreaming == false) never fabricates cluster timestamps or durations.
        var replayed = new AwTimelineMessageItem
        {
            Id = "a-history",
            Kind = AwTimelineItemKind.Assistant,
            IsStreaming = false,
            TimeProvider = clock,
        };
        replayed.EnableSegments(startPreparing: false);
        var histTool = new AwToolCallStep { Id = "ht1", Kind = "read", Status = "done", Title = "Old.cs" };
        replayed.ToolCalls.Add(histTool);
        replayed.AddToolStep(histTool);
        replayed.CompleteSegments(null);
        var histCluster = Assert.IsType<AwWorkClusterSegment>(Assert.Single(replayed.Segments));
        Assert.Null(histCluster.StartedAtUtc);
        Assert.Equal(string.Empty, histCluster.DurationText);
        Assert.True(item.SegmentsVersion >= versionBefore);
    }

    [Fact]
    public void Work_format_matches_avalonia_duration_strings()
    {
        Assert.Equal(string.Empty, AwWorkFormat.FormatLiveElapsed(TimeSpan.FromMilliseconds(400)));
        Assert.Equal("59s", AwWorkFormat.FormatLiveElapsed(TimeSpan.FromSeconds(59)));
        Assert.Equal("1m 05s", AwWorkFormat.FormatLiveElapsed(TimeSpan.FromSeconds(65)));
        Assert.Equal("5.5s", AwWorkFormat.FormatShortDuration(5.5));
        Assert.Equal("18m 32s", AwWorkFormat.FormatShortDuration((18 * 60) + 32));
    }

    [Fact]
    public void Ticker_model_reports_upward_shift_and_snapshots_exiting_rows()
    {
        var steps = new List<AwWorkStep>();
        var model = new AwWorkTickerModel();
        for (var i = 0; i < 5; i++)
        {
            steps.Add(AwWorkStep.CreateTool(new AwToolCallStep { Id = $"t{i}", Kind = "read", Status = "done", Title = $"File {i}" }));
        }

        Assert.Equal(0, model.Sync(steps));
        steps.Add(AwWorkStep.CreateTool(new AwToolCallStep { Id = "t5", Kind = "read", Status = "running", Title = "File 5" }));
        Assert.Equal(1, model.Sync(steps));
        Assert.True(model.TryGetExit(0, out var exit));
        Assert.Equal("File 0", exit.Target);
        Assert.Equal("File 5", model.GetLine(4).Target);

        model.ClearExiting();
        Assert.False(model.TryGetExit(0, out _));
    }

    [Fact]
    public void Ticker_viewport_renders_spinner_for_running_step_and_spring_rows()
    {
        using var session = AwTestApp.Fresh();
        var cluster = new AwWorkClusterSegment { Id = "c", IsActive = true };
        cluster.AddStep(AwWorkStep.CreateThought("th", "Inspecting disposal sequence", isActive: true));
        cluster.AddStep(AwWorkStep.CreateTool(new AwToolCallStep { Id = "t1", Kind = "read", Status = "done", Title = "File a.cs" }));

        using var mounted = session.MountNode(new AwWorkTickerViewport { Cluster = cluster }, new Size(600, 120));
        session.PumpFrames(2);
        var root = mounted.Root.RootElement;
        var rows = FindAllByAttr(root, "data-slot", "timeline-work-ticker-row");
        Assert.Equal(2, rows.Count);
        Assert.NotNull(FindByAttr(rows[0], "data-slot", "arc-spinner"));
        Assert.Null(FindByAttr(rows[1], "data-slot", "arc-spinner"));
    }

    internal static void CollectSlots(Element element, List<string> order)
    {
        var slot = element.GetAttribute("data-slot");
        if (slot is "timeline-work-group" or "timeline-markdown-body")
        {
            order.Add(slot);
            return;
        }

        foreach (var child in element.Children)
        {
            CollectSlots(child, order);
        }
    }

    private static Element? FindByAttr(Element root, string name, string value) =>
        FindAllByAttr(root, name, value).FirstOrDefault();

    private static string ExtractText(Element? element) =>
        element?.TextContent ?? string.Empty;

    internal static List<Element> FindAllByAttr(Element root, string name, string value)
    {
        var result = new List<Element>();
        Walk(root, result, name, value);
        return result;
    }

    private static void Walk(Element element, List<Element> result, string name, string value)
    {
        if (string.Equals(element.GetAttribute(name), value, StringComparison.Ordinal))
        {
            result.Add(element);
        }

        foreach (var child in element.Children)
        {
            Walk(child, result, name, value);
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        private long _timestamp;

        public override DateTimeOffset GetUtcNow() => _now;

        public override long GetTimestamp() => _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public void Advance(TimeSpan delta)
        {
            _now += delta;
            _timestamp += delta.Ticks;
        }
    }
}
