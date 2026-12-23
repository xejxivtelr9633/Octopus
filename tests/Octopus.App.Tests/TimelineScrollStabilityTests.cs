using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.AgentGui;
using Xunit;

namespace Octopus.App.Tests;

public sealed class TimelineScrollStabilityTests
{
    private static string BuildLongMarkdown(int index)
    {
        var body = string.Join("\n\n", Enumerable.Range(1, 10).Select(n =>
            $"Paragraph {n}: Detailed explanation with **markdown** and `code`.\n\n```csharp\nvar x{n} = {n} * 42;\nConsole.WriteLine(x{n});\n```"));
        return $"### Response {index}\n\n{body}";
    }

    private static AwAgentGuiTabState CreateLongConversation(string workingDir, int messageCount)
    {
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            WorkingDirectory = workingDir,
        };

        state.BeginMessageBatch();
        try
        {
            for (var i = 0; i < messageCount; i++)
            {
                state.Messages.Add(new AwTimelineMessageItem
                {
                    Id = $"m-{i:D2}",
                    Kind = i % 2 == 0 ? AwTimelineItemKind.User : AwTimelineItemKind.Assistant,
                    AuthorName = i % 2 == 0 ? "You" : "Claude Code",
                    Text = i % 2 == 0 ? $"User question #{i}" : string.Empty,
                    MarkdownText = i % 2 == 0 ? string.Empty : BuildLongMarkdown(i),
                });
            }
        }
        finally
        {
            state.EndMessageBatch();
        }

        return state;
    }

    [Fact]
    public void Timeline_WheelScrollUp_AfterMeasuring_NeverJumpsBackwardsOrToTop()
    {
        using var session = AwTestApp.Fresh();
        var state = CreateLongConversation(session.Paths.Root, 20);
        var timeline = new AwAgentTimelineView
        {
            State = state,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
        };

        using var mounted = session.MountNode(timeline, new Size(880, 500));
        session.PumpFrames(16);

        // Step through the conversation once so all rows are measured and cached.
        timeline.ScrollToOffset(0);
        session.PumpFrames(6);
        for (var y = 0.0; y <= timeline.MaxScrollOffsetY + 500; y += 400)
        {
            timeline.ScrollToOffset(Math.Min(y, timeline.MaxScrollOffsetY));
            session.PumpFrames(6);
        }

        var fullMax = timeline.MaxScrollOffsetY;
        Assert.True(fullMax > 10_000.0, $"Expected large scrollable extent, got {fullMax}");

        // Start in the middle and scroll up smoothly with trackpad wheel events.
        var startY = Math.Round(fullMax * 0.65);
        timeline.ScrollToOffset(startY);
        session.PumpFrames(10);
        Assert.True(
            Math.Abs(timeline.ScrollOffsetY - startY) <= 5.0,
            $"Expected scroll offset to stay near {startY}, got {timeline.ScrollOffsetY}");

        var center = new Point(440f, 250f);
        var ts = 100.0;
        var began = RawPointerEvent.CreateWheel(
            center, 0f, 30f, WheelDeltaMode.Pixel, precise: true,
            ScrollPhase.Began, ScrollPhase.None, PointerButtons.None, KeyModifiers.None,
            TimeSpan.FromMilliseconds(ts));
        mounted.Window.SendPointer(in began);
        session.PumpFrames(1);

        var prevOffset = timeline.ScrollOffsetY;
        for (var step = 1; step <= 60; step++)
        {
            ts += 16.0;
            var wheel = RawPointerEvent.CreateWheel(
                center, 0f, 60f, WheelDeltaMode.Pixel, precise: true,
                ScrollPhase.Changed, ScrollPhase.None, PointerButtons.None, KeyModifiers.None,
                TimeSpan.FromMilliseconds(ts));
            mounted.Window.SendPointer(in wheel);
            session.PumpFrames(1);

            var currentOffset = timeline.ScrollOffsetY;
            var currentMax = timeline.MaxScrollOffsetY;
            var delta = currentOffset - prevOffset;

            Assert.True(
                Math.Abs(currentMax - fullMax) <= 2.0,
                $"Step {step}: MaxScrollOffsetY collapsed or drifted from {fullMax:0.#} to {currentMax:0.#}");
            Assert.True(
                delta <= 1.0 && delta >= -65.0,
                $"Step {step}: Expected smooth -60px step, got delta={delta:+0.#;-0.#} (off={currentOffset:0.#}, prev={prevOffset:0.#})");

            prevOffset = currentOffset;
        }

        ts += 16.0;
        var ended = RawPointerEvent.CreateWheel(
            center, 0f, 0f, WheelDeltaMode.Pixel, precise: true,
            ScrollPhase.Ended, ScrollPhase.None, PointerButtons.None, KeyModifiers.None,
            TimeSpan.FromMilliseconds(ts));
        mounted.Window.SendPointer(in ended);
        session.PumpFrames(6);

        Assert.True(
            timeline.ScrollOffsetY > 1000.0,
            $"Expected timeline to remain mid-conversation, not jump to top: OffsetY={timeline.ScrollOffsetY:0.#}");
    }

    [Fact]
    public void Timeline_FirstTimeWheelScrollUp_UnmeasuredRows_NeverDropsExtentOrTeleportsToTop()
    {
        using var session = AwTestApp.Fresh();
        var state = CreateLongConversation(session.Paths.Root, 30);
        var timeline = new AwAgentTimelineView
        {
            State = state,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
        };

        using var mounted = session.MountNode(timeline, new Size(880, 500));
        session.PumpFrames(16);

        var center = new Point(440f, 250f);
        var ts = 100.0;
        var began = RawPointerEvent.CreateWheel(
            center, 0f, 30f, WheelDeltaMode.Pixel, precise: true,
            ScrollPhase.Began, ScrollPhase.None, PointerButtons.None, KeyModifiers.None,
            TimeSpan.FromMilliseconds(ts));
        mounted.Window.SendPointer(in began);
        session.PumpFrames(1);

        var prevOffset = timeline.ScrollOffsetY;
        var prevMax = timeline.MaxScrollOffsetY;
        for (var step = 1; step <= 80; step++)
        {
            ts += 16.0;
            var wheel = RawPointerEvent.CreateWheel(
                center, 0f, 45f, WheelDeltaMode.Pixel, precise: true,
                ScrollPhase.Changed, ScrollPhase.None, PointerButtons.None, KeyModifiers.None,
                TimeSpan.FromMilliseconds(ts));
            mounted.Window.SendPointer(in wheel);
            session.PumpFrames(1);

            var currentOffset = timeline.ScrollOffsetY;
            var currentMax = timeline.MaxScrollOffsetY;
            var deltaOffset = currentOffset - prevOffset;
            var deltaMax = currentMax - prevMax;

            // Assistant rows must never shrink below their previous height on re-realization (no -1000px collapse).
            Assert.True(
                deltaMax >= -40.0,
                $"Step {step}: MaxScrollOffsetY dropped sharply by {deltaMax:+0.#;-0.#} (prev={prevMax:0.#}, curr={currentMax:0.#})");
            // Scrolling up by 45px must never trigger a giant negative jump toward the top.
            Assert.True(
                deltaOffset >= -120.0,
                $"Step {step}: ScrollOffsetY jumped sharply upward by {deltaOffset:+0.#;-0.#} (prev={prevOffset:0.#}, curr={currentOffset:0.#})");

            prevOffset = currentOffset;
            prevMax = currentMax;
        }
    }

    [Fact]
    public void Timeline_TogglingSearchBarAndErrorBanner_WhileScrolledUp_PreservesScrollPosition()
    {
        using var session = AwTestApp.Fresh();
        var state = CreateLongConversation(session.Paths.Root, 20);
        var tabView = new AwAgentGuiTabView
        {
            State = state,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
        };

        using var mounted = session.MountNode(tabView, new Size(960, 620));
        session.PumpFrames(16);

        var repeaterEl = FindFirstByClass(mounted.Root.RootElement, "aw-items-repeater");
        Assert.NotNull(repeaterEl);
        var sc = repeaterEl!.ScrollController;
        Assert.True(sc.MaxOffset.Y > 1000.0);

        // Scroll up into the middle of the conversation.
        var targetY = Math.Round(sc.MaxOffset.Y * 0.5);
        sc.JumpTo(0.0, targetY);
        session.PumpFrames(6);
        var beforeToggleY = sc.OffsetY;
        Assert.True(beforeToggleY > 400.0, $"Expected scrolled-up offset, got {beforeToggleY}");

        // Toggle search bar inside AwAgentTimelineView and error banner inside AwAgentGuiTabView.
        state.IsSearchBarOpen = true;
        state.ErrorBanner = "Transient stderr warning";
        session.PumpFrames(6);

        var repeaterAfter = FindFirstByClass(mounted.Root.RootElement, "aw-items-repeater");
        Assert.NotNull(repeaterAfter);
        Assert.Same(repeaterEl, repeaterAfter);
        Assert.True(
            Math.Abs(repeaterAfter!.ScrollController.OffsetY - beforeToggleY) <= 120.0,
            $"Expected scroll offset preserved across banner/search toggle: before={beforeToggleY:0.#}, after={repeaterAfter.ScrollController.OffsetY:0.#}");
    }

    private static Element? FindFirstByClass(Element el, string cls)
    {
        if (el.HasClass(cls))
        {
            return el;
        }

        foreach (var child in el.Children)
        {
            if (FindFirstByClass(child, cls) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
