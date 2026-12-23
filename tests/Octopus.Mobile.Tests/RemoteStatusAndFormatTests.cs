using System.Net;
using AwAUI.UI;
using Octopus.Mobile.Account;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Common;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Remote;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Updates;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Relay;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class RemoteStatusAndFormatTests
{
    [Fact]
    public void DevicesTabView_DisplaysConnectingLanRelayAndOfflineStatuses()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        MobileLangResources.SetLanguage("en-US");

        session.Workspace.Hosts.Clear();
        session.Workspace.Hosts.Add(new RemoteHost("h-lan", "Studio LAN", HostLink.Lan, isPaired: true));
        session.Workspace.Hosts.Add(new RemoteHost("h-relay", "Office Relay", HostLink.Relay, isPaired: true));
        session.Workspace.Hosts.Add(new RemoteHost("h-connecting", "Laptop Reconnecting", HostLink.Offline, isPaired: true)
        {
            IsConnecting = true,
        });
        session.Workspace.Hosts.Add(new RemoteHost("h-offline", "Desktop Offline", HostLink.Offline, isPaired: true));

        var view = new DevicesTabView
        {
            Workspace = session.Workspace,
        };
        using var mounted = session.MountNode(view);
        session.PumpFrames(3);
        mounted.Host.RunFrame();

        var texts = CollectTexts(mounted.Root.RootElement);
        Assert.Contains(MobileLangResources.Get(MobileLangResourceKind.LinkLan), texts);
        Assert.Contains(MobileLangResources.Get(MobileLangResourceKind.LinkRelay), texts);
        Assert.Contains(MobileLangResources.Get(MobileLangResourceKind.LinkConnecting), texts);
        Assert.Contains(MobileLangResources.Get(MobileLangResourceKind.LinkOffline), texts);

        var connectingText = MobileLangResources.Get(MobileLangResourceKind.LinkConnecting);
        var connectingPill = MobileAwTestSession.EnumerateElements(mounted.Root.RootElement)
            .FirstOrDefault(e =>
                (e.ClassName ?? string.Empty).Contains("mob-pill-warning", StringComparison.Ordinal)
                && CollectTexts(e).Contains(connectingText));
        Assert.NotNull(connectingPill);
    }

    [Theory]
    [InlineData(HostLink.Lan, false, MobileLangResourceKind.LinkLan)]
    [InlineData(HostLink.Relay, false, MobileLangResourceKind.LinkRelay)]
    [InlineData(HostLink.Offline, false, MobileLangResourceKind.LinkOffline)]
    [InlineData(HostLink.Offline, true, MobileLangResourceKind.LinkConnecting)]
    [InlineData(HostLink.Relay, true, MobileLangResourceKind.LinkConnecting)]
    public void HostPage_NavbarSubtitle_DisplaysExpectedLinkStatus(
        HostLink link,
        bool isConnecting,
        MobileLangResourceKind expectedKind)
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        MobileLangResources.SetLanguage("en-US");

        var host = new RemoteHost("h-test", "Target Host", link, isPaired: true)
        {
            IsConnecting = isConnecting,
        };
        var page = new HostPage
        {
            Host = host,
            Workspace = session.Workspace,
            SafeArea = session.Bridge.SafeArea,
        };
        using var mounted = session.MountNode(page);
        session.PumpFrames(3);
        mounted.Host.RunFrame();

        var expected = MobileLangResources.Get(expectedKind);
        var texts = CollectTexts(mounted.Root.RootElement);
        Assert.Contains(expected, texts);
        if (isConnecting)
        {
            Assert.DoesNotContain(MobileLangResources.Get(MobileLangResourceKind.LinkOffline), texts);
        }
    }

    [Fact]
    public void UpdatesPage_FormatsVersionAndProgressWithoutRawPlaceholders()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        MobileLangResources.SetLanguage("en-US");

        var updater = new MobileUpdater(platform: null, MobilePreferences.Current)
        {
            AvailableVersion = "2.1.0",
            DownloadProgress = 0.42,
        };

        foreach (var state in new[]
        {
            MobileUpdateState.Idle,
            MobileUpdateState.UpToDate,
            MobileUpdateState.Available,
            MobileUpdateState.Downloading,
            MobileUpdateState.Ready,
        })
        {
            updater.State = state;
            var page = new UpdatesPage
            {
                Updater = updater,
                SafeArea = session.Bridge.SafeArea,
            };
            using var mounted = session.MountNode(page);
            session.PumpFrames(2);
            mounted.Host.RunFrame();

            var texts = CollectTexts(mounted.Root.RootElement);
            AssertNoRawFormatPlaceholders(texts);
            Assert.Contains(texts, t => t.Contains(updater.InstalledVersion, StringComparison.Ordinal));
            if (state is MobileUpdateState.Available or MobileUpdateState.Ready)
            {
                Assert.Contains(texts, t => t.Contains("2.1.0", StringComparison.Ordinal));
            }
            if (state == MobileUpdateState.Downloading)
            {
                Assert.Contains(texts, t => t.Contains("42%", StringComparison.Ordinal));
            }
        }
    }

    [Fact]
    public async Task CustomServerPage_AndWalletPage_FormatErrorMessagesWithoutRawPlaceholdersAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        MobileLangResources.SetLanguage("en-US");

        // CustomServerPage blank server validation error
        var customServerPage = new CustomServerPage
        {
            Account = session.Account,
            SafeArea = session.Bridge.SafeArea,
        };
        customServerPage.ServerUrl = "   ";
        await customServerPage.SubmitAsync(ct);

        Assert.False(string.IsNullOrWhiteSpace(customServerPage.ErrorMessage));
        Assert.DoesNotContain("{0}", customServerPage.ErrorMessage!, StringComparison.Ordinal);

        // WalletPage fallback error when backend returns null error/detail
        var failingAccount = new FailingWalletAccountSession();
        var walletPage = new WalletPage
        {
            Account = failingAccount,
            SafeArea = session.Bridge.SafeArea,
        };
        using var mountedWallet = session.MountNode(walletPage);
        session.PumpFrames(2);
        mountedWallet.Host.RunFrame();

        await walletPage.SelectTeamAsync("team-missing", ct);
        session.PumpFrames(2);
        mountedWallet.Host.RunFrame();

        Assert.False(string.IsNullOrWhiteSpace(walletPage.ErrorText));
        Assert.DoesNotContain("{0}", walletPage.ErrorText!, StringComparison.Ordinal);
        AssertNoRawFormatPlaceholders(CollectTexts(mountedWallet.Root.RootElement));
    }

    [Fact]
    public async Task WelcomeBotsAndUsagePages_RenderWithoutRawPlaceholdersAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = MobileAwTestApp.Fresh(signedIn: false);
        MobileLangResources.SetLanguage("en-US");

        // WelcomePage SignInWithOfficial formatting
        var welcome = new WelcomePage
        {
            Account = session.Account,
            SafeArea = session.Bridge.SafeArea,
        };
        using (var mountedWelcome = session.MountNode(welcome))
        {
            session.PumpFrames(2);
            mountedWelcome.Host.RunFrame();
            var welcomeTexts = CollectTexts(mountedWelcome.Root.RootElement);
            AssertNoRawFormatPlaceholders(welcomeTexts);
            Assert.Contains(welcomeTexts, t => t.Contains("octoterm.si", StringComparison.Ordinal));
        }

        // BotsTabView BotsFilterAll formatting
        var botsTab = new BotsTabView
        {
            Workspace = session.Workspace,
        };
        using (var mountedBots = session.MountNode(botsTab))
        {
            session.PumpFrames(2);
            mountedBots.Host.RunFrame();
            var botsTexts = CollectTexts(mountedBots.Root.RootElement);
            AssertNoRawFormatPlaceholders(botsTexts);
            var expectedCount = session.Workspace.Hosts.Sum(static h => h.Bots.Count + h.BotGroups.Count);
            Assert.Contains(MobileLangResources.Format(MobileLangResourceKind.BotsFilterAll, expectedCount), botsTexts);
        }

        // BotCalendarPage BotsStatusNeeds formatting
        var bot = session.Workspace.Hosts[0].Bots[0];
        var today = DateTimeOffset.Now;
        bot.Items.Add(new RemoteBotWorkItem(bot, "item-needs-test", 99, "Approve deployment", status: "needsYou")
        {
            StartAt = today.AddMinutes(-5),
            DueAt = today.AddHours(4),
        });

        var calendar = new BotCalendarPage
        {
            ScopeBot = bot,
            Workspace = session.Workspace,
            SafeArea = session.Bridge.SafeArea,
        };
        using (var mountedCal = session.MountNode(calendar))
        {
            session.PumpFrames(2);
            mountedCal.Host.RunFrame();
            var calTexts = CollectTexts(mountedCal.Root.RootElement);
            AssertNoRawFormatPlaceholders(calTexts);
            Assert.Contains(MobileLangResources.Format(MobileLangResourceKind.BotsStatusNeeds, 1), calTexts);
        }

        // BotDetailPage BotControlDocEditorSaved formatting
        var detail = new BotDetailPage
        {
            Bot = bot,
            Workspace = session.Workspace,
            SafeArea = session.Bridge.SafeArea,
        };
        using (var mountedDetail = session.MountNode(detail))
        {
            session.PumpFrames(2);
            mountedDetail.Host.RunFrame();
            await detail.LoadDocumentAsync("SOUL.md", ct);
            detail.DocumentDraft = "# Updated";
            await detail.SaveDocumentAsync(ct);
            session.PumpFrames(2);
            mountedDetail.Host.RunFrame();

            Assert.Equal(MobileLangResources.Format(MobileLangResourceKind.BotControlDocEditorSaved, "SOUL.md"), detail.DocumentStatus);
            AssertNoRawFormatPlaceholders(CollectTexts(mountedDetail.Root.RootElement));
        }

        // UsagePage UsageSessionCost, UsageContextUsed, and UsageCreditsLabel formatting
        var usagePage = new UsagePage
        {
            Host = session.Workspace.Hosts[0],
            Workspace = session.Workspace,
            SafeArea = session.Bridge.SafeArea,
        };
        using (var mountedUsage = session.MountNode(usagePage))
        {
            await usagePage.RefreshAsync(forceRefresh: false, ct);
            session.PumpFrames(2);
            mountedUsage.Host.RunFrame();

            var usageTexts = CollectTexts(mountedUsage.Root.RootElement);
            AssertNoRawFormatPlaceholders(usageTexts);
            Assert.Contains(usageTexts, t => t.Contains("$24.80", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task MobileHost_PropagatesSupportsLanRoamingAndWifiUpdatesToRemoteBridgeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = MobileAwTestApp.Fresh(signedIn: false);

        var tempDir = Path.Combine(Path.GetTempPath(), "octopus-mobile-lan-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            MobileHost.SupportsLanRoaming = true;
            await MobileHost.UpdateWifiNetworkAsync(IPAddress.Parse("192.168.1.42"), 24, networkHandle: 1001)
                .WaitAsync(ct);

            using var bridge = new MobileRemoteClientBridge(
                new InMemoryMobileRemoteStore(tempDir),
                deviceName: "Test Phone",
                officialServer: "https://octoterm.si",
                startBackgroundRefresh: false);

            bridge.BindToMobileHost();

            Assert.Same(bridge, MobileHost.RemoteBridge);
            Assert.True(bridge.SupportsLanRoaming);

            await MobileHost.UpdateWifiNetworkAsync(null, 0).WaitAsync(ct);
        }
        finally
        {
            MobileHost.ResetForTests();
            Assert.False(MobileHost.SupportsLanRoaming);
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static List<string> CollectTexts(Element? root)
    {
        var results = new List<string>();
        foreach (var el in MobileAwTestSession.EnumerateElements(root))
        {
            if (!string.IsNullOrWhiteSpace(el.TextContent))
            {
                results.Add(el.TextContent.Trim());
            }
        }
        return results;
    }

    private static void AssertNoRawFormatPlaceholders(IEnumerable<string> texts)
    {
        foreach (var text in texts)
        {
            Assert.DoesNotContain("{0", text, StringComparison.Ordinal);
            Assert.DoesNotContain("{1", text, StringComparison.Ordinal);
        }
    }

    private sealed class FailingWalletAccountSession : IAccountSession
    {
        public bool IsSignedIn => true;
        public bool IsLocalOnly => false;
        public string DisplayName => "Test";
        public string? Email => "test@octoterm.si";
        public string? Server => "https://octoterm.si";
        public string WalletBalanceText => "$0.00";

        public event Action? Changed
        {
            add { }
            remove { }
        }

        public Task SignInAsync(string? server = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void UseLocalOnly() { }
        public Task SignOutAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<(bool Succeeded, string? SelectedTeamId, string? SelectedTeamName, string? Error)> SelectCoWorkTeamAsync(
            string teamId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<(bool, string?, string?, string?)>((false, null, null, null));

        public Task<CoWorkRechargeCheckoutResult> CreateCoWorkRechargeCheckoutAsync(
            decimal amount,
            string? currency = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new CoWorkRechargeCheckoutResult(false, null, null));

        public Task<CoWorkRechargeOrderResult> GetCoWorkRechargeOrderAsync(
            string orderNo,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new CoWorkRechargeOrderResult(false, null, null));
    }
}
