using AwA.Arc;
using AwAUI;
using AwAUI.UI;
using Octopus.App.Common;
using Xunit;

namespace Octopus.App.Tests;

public sealed class ArcPopupSurfaceTests
{
    [Fact]
    public void AwArcPopupSurface_RunsArcMenuInAndPresenceGateArcMenuOut_WithManualClock()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();
        var host = new PopupHarness
        {
            ClockOverride = clock,
            MotionLevelOverride = static () => ArcMotionLevel.Full,
            Side = "top",
            Origin = "bottom right",
        };

        using var mounted = session.MountNode(host, new Size(400, 300));
        mounted.Root.Clock = clock;
        mounted.Root.RunFrame();

        Assert.Null(FindBySlot(mounted.Root.RootElement, "test-arc-popup"));

        // Open -> mounts with Arc menu-in/menu-out classes and starts CSS arc-menu-in animation.
        host.SetOpen(true, "First payload");
        mounted.Root.RunFrame();

        var popup = FindBySlot(mounted.Root.RootElement, "test-arc-popup");
        Assert.NotNull(popup);
        Assert.Equal("open", popup!.GetAttribute("data-state"));
        Assert.Equal("top", popup.GetAttribute("data-side"));
        Assert.Contains("animate-arc-menu-in", popup.ClassName ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("animate-arc-menu-out", popup.ClassName ?? string.Empty, StringComparison.Ordinal);
        Assert.Contains("First payload", CollectText(popup), StringComparison.Ordinal);

        var pipeline = Assert.IsType<RenderPipeline>(mounted.Root.Pipeline);
        Assert.Contains("arc-menu-in", popup.ComputedStyle!.AnimationName, StringComparer.Ordinal);
        var openAnim = pipeline.GetAnimationState(popup);
        Assert.NotNull(openAnim);
        Assert.NotEmpty(openAnim!.PendingFiniteMotion);

        // Advance partway through arc-menu-in, then close -> switches to data-state=closed, starts arc-menu-out,
        // and keeps cached payload mounted while the 130ms exit plays.
        clock.Advance(TimeSpan.FromMilliseconds(120));
        mounted.Root.RunFrame();

        host.SetOpen(false, null);
        mounted.Root.RunFrame();

        var closingPopup = FindBySlot(mounted.Root.RootElement, "test-arc-popup");
        Assert.NotNull(closingPopup);
        Assert.Equal("closed", closingPopup!.GetAttribute("data-state"));
        Assert.Equal("true", closingPopup.GetAttribute("aria-hidden"));
        Assert.Contains("First payload", CollectText(closingPopup), StringComparison.Ordinal);
        Assert.Contains("arc-menu-out", closingPopup.ComputedStyle!.AnimationName, StringComparer.Ordinal);

        var closeAnim = pipeline.GetAnimationState(closingPopup);
        Assert.NotNull(closeAnim);
        Assert.NotEmpty(closeAnim!.PendingFiniteMotion);

        // Mid-exit (60ms < 130ms): still mounted.
        clock.Advance(TimeSpan.FromMilliseconds(60));
        mounted.Root.RunFrame();
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "test-arc-popup"));

        // Past 130ms exit duration: PresenceGate finishes unmount cleanly.
        clock.Advance(TimeSpan.FromMilliseconds(120));
        mounted.Root.RunFrame();
        mounted.Root.RunFrame();
        Assert.Null(FindBySlot(mounted.Root.RootElement, "test-arc-popup"));
    }

    [Fact]
    public void AwArcPopupSurface_ReopeningMidExit_StaysMountedInOpenState()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();
        var host = new PopupHarness
        {
            ClockOverride = clock,
            MotionLevelOverride = static () => ArcMotionLevel.Full,
        };

        using var mounted = session.MountNode(host, new Size(400, 300));
        mounted.Root.Clock = clock;
        mounted.Root.RunFrame();

        host.SetOpen(true, "Menu A");
        mounted.Root.RunFrame();

        host.SetOpen(false, null);
        mounted.Root.RunFrame();

        clock.Advance(TimeSpan.FromMilliseconds(50));
        mounted.Root.RunFrame();
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "test-arc-popup"));

        host.SetOpen(true, "Menu B");
        mounted.Root.RunFrame();

        clock.Advance(TimeSpan.FromMilliseconds(200));
        mounted.Root.RunFrame();

        var reopened = FindBySlot(mounted.Root.RootElement, "test-arc-popup");
        Assert.NotNull(reopened);
        Assert.Equal("open", reopened!.GetAttribute("data-state"));
        Assert.Contains("Menu B", CollectText(reopened), StringComparison.Ordinal);
    }

    [Fact]
    public void AwArcPopupSurface_SnapsImmediately_WhenMotionIsOff()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();
        var host = new PopupHarness
        {
            ClockOverride = clock,
            MotionLevelOverride = static () => ArcMotionLevel.Off,
        };

        using var mounted = session.MountNode(host, new Size(400, 300));
        mounted.Root.Clock = clock;
        mounted.Root.RunFrame();

        host.SetOpen(true, "Instant");
        mounted.Root.RunFrame();
        var popup = FindBySlot(mounted.Root.RootElement, "test-arc-popup");
        Assert.NotNull(popup);
        Assert.DoesNotContain("animate-arc-menu-in", popup!.ClassName ?? string.Empty, StringComparison.Ordinal);

        host.SetOpen(false, null);
        mounted.Root.RunFrame();
        Assert.Null(FindBySlot(mounted.Root.RootElement, "test-arc-popup"));
    }

    private sealed class PopupHarness : Component
    {
        private bool _open;
        private string? _payload;

        public UIClock? ClockOverride { get; set; }
        public Func<ArcMotionLevel>? MotionLevelOverride { get; set; }
        public string Side { get; set; } = "bottom";
        public string? Origin { get; set; }

        public void SetOpen(bool open, string? payload)
        {
            _open = open;
            _payload = payload;
            Invalidate();
        }

        protected override Node Build()
        {
            var children = new NodeList();
            if (_open && _payload is not null)
            {
                children.Add(new Text(_payload));
            }

            return new Div
            {
                Style = "position: relative; width: 400px; height: 300px;",
                Children =
                [
                    new AwArcPopupSurface
                    {
                        Key = "harness-popup",
                        Present = _open,
                        Side = Side,
                        Origin = Origin,
                        Slot = "test-arc-popup",
                        Style = "position: absolute; top: 40px; left: 20px; width: 180px; height: 60px;",
                        ClockOverride = ClockOverride,
                        MotionLevelOverride = MotionLevelOverride,
                        Children = children,
                    },
                ],
            };
        }
    }

    private static Element? FindBySlot(Element root, string slot)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            return root;
        }

        for (var i = 0; i < root.ElementChildren.Count; i++)
        {
            var found = FindBySlot(root.ElementChildren[i], slot);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static string CollectText(Element element)
    {
        var sb = new System.Text.StringBuilder();
        AppendText(element, sb);
        return sb.ToString();
    }

    private static void AppendText(Element element, System.Text.StringBuilder sb)
    {
        if (!string.IsNullOrEmpty(element.TextContent))
        {
            sb.Append(element.TextContent);
        }

        for (var i = 0; i < element.Children.Count; i++)
        {
            AppendText(element.Children[i], sb);
        }
    }
}
