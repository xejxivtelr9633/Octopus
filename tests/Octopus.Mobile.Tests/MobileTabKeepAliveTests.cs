using AwAUI.UI;
using Octopus.Mobile.Shell;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>Switching the bottom tabs must not tear down and rebuild a tab the user has already visited.</summary>
public sealed class MobileTabKeepAliveTests
{
    [Fact]
    public void SwitchingBack_ReusesTheMountedTabInsteadOfRebuildingIt()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone();
        var mainTabs = Assert.IsType<MainTabsPage>(phone.Shell.MainTabs);

        var activity = Find(phone, "activity-tab-view");
        Assert.NotNull(activity);
        var visibleBounds = activity.GetBoundingClientRect();
        Assert.True(visibleBounds.Width > 0 && visibleBounds.Height > 0);

        // Tabs the user has not opened yet are not built.
        Assert.Null(Find(phone, "bots-tab-view"));
        Assert.Null(Find(phone, "devices-tab-view"));
        Assert.Null(Find(phone, "account-tab-view"));

        Select(session, phone, mainTabs, MainTabsPage.TabBotsId);
        Assert.Same(activity, Find(phone, "activity-tab-view"));
        Assert.Equal(0, activity.GetBoundingClientRect().Height);

        Select(session, phone, mainTabs, MainTabsPage.TabActivityId);
        Assert.Same(activity, Find(phone, "activity-tab-view"));
        Assert.Equal(visibleBounds, activity.GetBoundingClientRect());
        Assert.Equal(0, Find(phone, "bots-tab-view")!.GetBoundingClientRect().Height);
    }

    [Fact]
    public void HiddenTab_IgnoresWorkspaceEvents_AndRefreshesOnceWhenShownAgain()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        var activation = new MobileTabActivation();
        activation.SetActive(true);
        var tab = new CountingTab { Workspace = session.Workspace, Activation = activation };
        using var mounted = session.MountNode(tab);
        Assert.Equal(1, tab.Builds);

        // A burst of events while visible is one rebuild.
        for (var i = 0; i < 5; i++) tab.RaiseSourceChanged();
        session.PumpFrames(3);
        Assert.Equal(2, tab.Builds);

        activation.SetActive(false);
        for (var i = 0; i < 5; i++) tab.RaiseSourceChanged();
        session.PumpFrames(3);
        Assert.Equal(2, tab.Builds);

        activation.SetActive(true);
        session.PumpFrames(3);
        Assert.Equal(3, tab.Builds);
    }

    private static Element? Find(MobileSingleViewHandle phone, string testId) =>
        MobileAwTestSession.FindByTestId(phone.Root.RootElement, testId);

    private static void Select(MobileAwTestSession session, MobileSingleViewHandle phone, MainTabsPage mainTabs, string tabId)
    {
        mainTabs.SelectTab(tabId);
        session.PumpFrames(3);
        phone.Host.RunFrame();
    }

    private sealed class CountingTab : MobileTabView
    {
        public int Builds { get; private set; }

        public void RaiseSourceChanged() => OnSourceChanged();

        protected override Node Build()
        {
            Builds++;
            return new Div();
        }
    }
}
