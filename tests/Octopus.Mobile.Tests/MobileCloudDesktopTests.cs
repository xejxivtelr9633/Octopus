using Octopus.Mobile.Bots;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Workspace;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class MobileCloudDesktopTests
{
    [Fact]
    public void CloudBotAndHost_ExposeRemoteDesktopEntry_AndOpenCloudDesktopPage()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone();

        var cloudHost = new RemoteHost("dev-cloud-1", "Octopus Cloud Pro", HostLink.Relay, isPaired: true)
        {
            IsCloud = true,
            DesktopEnabled = false,
            CloudMachineId = "cm_test_1",
            CloudState = "running",
        };
        var cloudBot = new RemoteBot(cloudHost, "bot-cloud-1", "Cloud Helper", "claude", "Cloud Bot", "#4F46E5");
        cloudHost.Bots.Add(cloudBot);

        // BotDetailPage shows Cloud Desktop card for Cloud Bot.
        phone.Shell.ShowBot(cloudBot, BotDetailTab.Home);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        Assert.IsType<BotDetailPage>(phone.Shell.TopPage);
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "bot-cloud-desktop-card"));

        // Navigating to CloudDesktopPage opens directly without a paid-plan gate and shows the traffic notice.
        phone.Shell.ShowCloudDesktop(cloudHost);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        Assert.IsType<CloudDesktopPage>(phone.Shell.TopPage);
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "mobile-cloud-desktop-traffic-notice"));

        // HostPage shows Cloud Desktop shortcut for Cloud Host.
        phone.Shell.ShowHost(cloudHost);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        Assert.IsType<HostPage>(phone.Shell.TopPage);
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "host-open-cloud-desktop"));
    }
}
