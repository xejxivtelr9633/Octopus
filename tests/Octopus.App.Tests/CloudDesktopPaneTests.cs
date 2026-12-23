using AwAUI;
using AwAUI.UI;
using Octopus.App.Bots;
using Octopus.App.Bots.Remote;
using Octopus.App.Localization;
using Octopus.App.Sidebar;
using Octopus.Core.Bots;
using Octopus.RemoteDesktop.AwAUI;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CloudDesktopPaneTests
{
    // Valid 4x4 red RGB(220, 40, 60) baseline JPEG (standard DHT/DQT tables) for verifying real AwAUI.Imaging.JpegCodec decoding.
    private static readonly byte[] FourByFourRedJpeg = Convert.FromBase64String(
        "/9j/4AAQSkZJRgABAQAASABIAAD/4QBMRXhpZgAATU0AKgAAAAgAAYdpAAQAAAABAAAAGgAAAAAAA6ABAAMAAAABAAEAAKACAAQAAAABAAAABKADAAQAAAAB" +
        "AAAABAAAAAD/7QA4UGhvdG9zaG9wIDMuMAA4QklNBAQAAAAAAAA4QklNBCUAAAAAABDUHYzZjwCyBOmACZjs+EJ+/8AAEQgABAAEAwEiAAIRAQMRAf/EAB8A" +
        "AAEFAQEBAQEBAAAAAAAAAAABAgMEBQYHCAkKC//EALUQAAIBAwMCBAMFBQQEAAABfQECAwAEEQUSITFBBhNRYQcicRQygZGhCCNCscEVUtHwJDNicoIJChYX" +
        "GBkaJSYnKCkqNDU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6g4SFhoeIiYqSk5SVlpeYmZqio6Slpqeoqaqys7S1tre4ubrCw8TFxsfI" +
        "ycrS09TV1tfY2drh4uPk5ebn6Onq8fLz9PX29/j5+v/EAB8BAAMBAQEBAQEBAQEAAAAAAAABAgMEBQYHCAkKC//EALURAAIBAgQEAwQHBQQEAAECdwABAgMR" +
        "BAUhMQYSQVEHYXETIjKBCBRCkaGxwQkjM1LwFWJy0QoWJDThJfEXGBkaJicoKSo1Njc4OTpDREVGR0hJSlNUVVZXWFlaY2RlZmdoaWpzdHV2d3h5eoKDhIWG" +
        "h4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uLj5OXm5+jp6vLz9PX29/j5+v/bAEMAAgICAgICAwICAwQDAwMEBQQE" +
        "BAQFBwUFBQUFBwgHBwcHBwcICAgICAgICAoKCgoKCgsLCwsLDQ0NDQ0NDQ0NDf/bAEMBAgICAwMDBgMDBg0JBwkNDQ0NDQ0NDQ0NDQ0NDQ0NDQ0NDQ0NDQ0N" +
        "DQ0NDQ0NDQ0NDQ0NDQ0NDQ0NDQ0NDf/dAAQAAf/aAAwDAQACEQMRAD8A+f6KKK/Lz/WA/9k=");

    [Fact]
    public void RemoteDesktopSession_DecodeTightJpeg_DecodesRealJpegViaAwAuiImaging()
    {
        var rowsWritten = 0;
        byte r = 0, g = 0, b = 0, a = 0;
        var ok = RemoteDesktopSession.DecodeTightJpeg(FourByFourRedJpeg, expectedWidth: 4, expectedHeight: 4, (rowIdx, rgbaRow) =>
        {
            Assert.Equal(rowsWritten, rowIdx);
            Assert.Equal(16, rgbaRow.Length);
            if (rowIdx == 0)
            {
                r = rgbaRow[0];
                g = rgbaRow[1];
                b = rgbaRow[2];
                a = rgbaRow[3];
            }

            rowsWritten++;
        });

        Assert.True(ok);
        Assert.Equal(4, rowsWritten);
        // Verify exact RGBA8888 channel order (red pixel ~(220, 40, 60, 255), NOT swapped BGRA!)
        Assert.True(r > 200, $"Expected red > 200, got {r}");
        Assert.True(g < 65, $"Expected green < 65, got {g}");
        Assert.True(b < 85, $"Expected blue < 85, got {b}");
        Assert.Equal(255, a);
    }

    [Fact]
    public void SharedBotWorkspace_ShowsCloudDesktopRightPane_ForAllCloudBots_WithTrafficNotice()
    {
        var previousLang = AppLangResources.CurrentLanguage;
        try
        {
            AppLangResources.SetLanguage("zh-CN");
            using var session = AwTestApp.Fresh();

            var nonCloudBot = new BotDefinition
            {
                Id = "bot-mac",
                Name = "Mac Mini Bot",
                HostDeviceKey = "dev-mac-mini",
            };
            using (var nonCloudHandle = session.MountNode(
                new AwSharedBotWorkspaceView { Bot = nonCloudBot, CloudTargetOverride = CloudBotTarget.NotCloud },
                new Size(1200, 760)))
            {
                var root = FindBySlot(nonCloudHandle.Root.RootElement, "shared-bot-workspace");
                Assert.NotNull(root);
                Assert.Equal("false", root.GetAttribute("data-cloud"));
                Assert.Null(FindBySlot(nonCloudHandle.Root.RootElement, "cloud-desktop-pane"));
            }

            var cloudBot = new BotDefinition
            {
                Id = "bot-cloud",
                Name = "Cloud Assistant",
                HostDeviceKey = "cloud:cm_1234",
            };

            // Free tier cloud bot: no upgrade gate; renders connect view and traffic metering notice.
            var freeTarget = new CloudBotTarget(
                IsCloud: true,
                HostDeviceId: "dev-cloud-free",
                MachineId: "cm_free",
                TeamId: null,
                DesktopEnabled: false,
                IsHibernated: false,
                CloudState: "running");
            using (var freeHandle = session.MountNode(
                new AwSharedBotWorkspaceView { Bot = cloudBot, CloudTargetOverride = freeTarget },
                new Size(1280, 760)))
            {
                var pane = FindBySlot(freeHandle.Root.RootElement, "cloud-desktop-pane");
                Assert.NotNull(pane);
                Assert.Equal("true", pane.GetAttribute("data-entitled"));
                Assert.Null(FindBySlot(freeHandle.Root.RootElement, "cloud-desktop-upgrade-gate"));
                Assert.NotNull(FindBySlot(freeHandle.Root.RootElement, "cloud-desktop-disconnected"));
                Assert.NotNull(FindBySlot(freeHandle.Root.RootElement, "cloud-desktop-traffic-notice"));
                Assert.NotNull(FindBySlot(freeHandle.Root.RootElement, "cloud-desktop-splitter"));
            }

            // Hibernated cloud bot: renders wake/connect card with toggle button and traffic notice.
            var paidTarget = new CloudBotTarget(
                IsCloud: true,
                HostDeviceId: "dev-cloud-pro",
                MachineId: "cm_pro",
                TeamId: null,
                DesktopEnabled: true,
                IsHibernated: true,
                CloudState: "hibernated");
            using (var paidHandle = session.MountNode(
                new AwSharedBotWorkspaceView { Bot = cloudBot, CloudTargetOverride = paidTarget },
                new Size(1280, 760)))
            {
                var pane = FindBySlot(paidHandle.Root.RootElement, "cloud-desktop-pane");
                Assert.NotNull(pane);
                Assert.Equal("true", pane.GetAttribute("data-entitled"));
                Assert.NotNull(FindBySlot(paidHandle.Root.RootElement, "cloud-desktop-disconnected"));
                Assert.NotNull(FindBySlot(paidHandle.Root.RootElement, "cloud-desktop-traffic-notice"));
                Assert.NotNull(FindBySlot(paidHandle.Root.RootElement, "remote-bot-cloud-desktop-toggle"));
            }
        }
        finally
        {
            AppLangResources.SetLanguage(previousLang);
        }
    }

    [Fact]
    public void BotRightPanel_ShowsDesktopTab_WhenActiveDeviceIsOctopusCloud_AndHidesForLocal()
    {
        var previousLang = AppLangResources.CurrentLanguage;
        try
        {
            AppLangResources.SetLanguage("zh-CN");
            using var session = AwTestApp.Fresh();

            var bot = new BotDefinition
            {
                Id = "bot-1",
                Name = "Bot",
                HostDeviceKey = "local",
            };

            var localDevice = new AwDeviceEntry("local", "Mac mini", "本地", AwDeviceKind.Local, AwDeviceConnectionStatus.Online);
            using (var localHandle = session.MountNode(
                new AwBotRightPanelView { Bot = bot, ActiveDevice = localDevice },
                new Size(360, 760)))
            {
                var panel = FindBySlot(localHandle.Root.RootElement, "bot-right-panel");
                Assert.NotNull(panel);
                Assert.Equal("false", panel.GetAttribute("data-cloud"));
                Assert.Null(FindBySlot(localHandle.Root.RootElement, "bot-tab-desktop"));
            }

            var cloudDevice = new AwDeviceEntry("cloud:cm_pro", "Octopus Cloud", "运行中", AwDeviceKind.Cloud, AwDeviceConnectionStatus.Online, CloudState: "running");
            using (var cloudHandle = session.MountNode(
                new AwBotRightPanelView { Bot = bot, ActiveDevice = cloudDevice },
                new Size(460, 760)))
            {
                var panel = FindBySlot(cloudHandle.Root.RootElement, "bot-right-panel");
                Assert.NotNull(panel);
                Assert.Equal("true", panel.GetAttribute("data-cloud"));
                Assert.NotNull(FindBySlot(cloudHandle.Root.RootElement, "bot-tab-desktop"));
            }
        }
        finally
        {
            AppLangResources.SetLanguage(previousLang);
        }
    }

    private static Element? FindBySlot(Element root, string slot)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindBySlot(child, slot) is { } match)
            {
                return match;
            }
        }

        return null;
    }
}
