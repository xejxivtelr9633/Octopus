using System.Globalization;
using AwAUI.UI;
using Octopus.Mobile.Account;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Teams;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Relay;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class TeamsI18nAndWalletPerformanceTests
{
    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public async Task TeamsViews_RenderLocalizedStringsWithoutHardcodedEnglishInChineseAsync(string language)
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        MobileLangResources.SetLanguage(language);

        // Signed-in TeamsPage
        var teamsPage = new TeamsPage
        {
            Workspace = session.Workspace,
            Account = session.Account,
            SafeArea = session.Bridge.SafeArea,
        };
        using (var mounted = session.MountNode(teamsPage))
        {
            await teamsPage.RefreshAsync(ct);
            session.PumpFrames(3);
            mounted.Host.RunFrame();

            var texts = CollectTexts(mounted.Root.RootElement);
            AssertNoRawFormatPlaceholders(texts);

            Assert.Contains(MobileLangResources.Get(MobileLangResourceKind.TeamsTitle), texts);
            Assert.Contains(MobileLangResources.Get(MobileLangResourceKind.TeamsSpacesHeader), texts);
            Assert.Contains(MobileLangResources.Get(MobileLangResourceKind.TeamsPersonalSpaceTitle), texts);
            Assert.Contains(MobileLangResources.Get(MobileLangResourceKind.TeamsPersonalSpaceHint), texts);
            Assert.Contains(MobileLangResources.Get(MobileLangResourceKind.TeamsSpaceActiveBadge), texts);
            Assert.Contains(MobileLangResources.Get(MobileLangResourceKind.TeamsSessionsHeader), texts);
            Assert.Contains(MobileLangResources.Get(MobileLangResourceKind.TeamsMachineOpenAction), texts);
            Assert.Contains(MobileLangResources.Get(MobileLangResourceKind.TeamsMachineInspectAction), texts);

            if (string.Equals(language, "zh-CN", StringComparison.Ordinal))
            {
                Assert.DoesNotContain("Team Spaces", texts);
                Assert.DoesNotContain("Personal Space", texts);
                Assert.DoesNotContain("Shared Sessions", texts);
                Assert.DoesNotContain("Open Machine", texts);
                Assert.DoesNotContain("Inspect Machine", texts);
                Assert.Contains(texts, t => t.Contains("名成员", StringComparison.Ordinal) && t.Contains("台设备", StringComparison.Ordinal));
                Assert.Contains(texts, t => t.Contains("云端", StringComparison.Ordinal) && t.Contains("权限：", StringComparison.Ordinal));
                Assert.Contains(texts, t => t.Contains("自托管", StringComparison.Ordinal));
                Assert.Contains(texts, t => t.Contains("项待审批", StringComparison.Ordinal));
            }
        }

        // AccountTabView Teams row
        var accountTab = new AccountTabView
        {
            Account = session.Account,
            Workspace = session.Workspace,
        };
        using (var mountedAccount = session.MountNode(accountTab))
        {
            session.PumpFrames(3);
            mountedAccount.Host.RunFrame();

            var row = MobileAwTestSession.FindByTestId(mountedAccount.Root.RootElement, "account-teams-row");
            Assert.NotNull(row);
            var rowTexts = CollectTexts(row!);
            AssertNoRawFormatPlaceholders(rowTexts);
            Assert.Contains(MobileLangResources.Get(MobileLangResourceKind.TeamsTitle), rowTexts);
            if (string.Equals(language, "zh-CN", StringComparison.Ordinal))
            {
                Assert.DoesNotContain("Teams", rowTexts);
                Assert.DoesNotContain("Team spaces & shared machines", rowTexts);
            }
        }

        // DevicesTabView Teams entry
        var devicesTab = new DevicesTabView
        {
            Workspace = session.Workspace,
        };
        using (var mountedDevices = session.MountNode(devicesTab))
        {
            session.PumpFrames(3);
            mountedDevices.Host.RunFrame();

            var entry = MobileAwTestSession.FindByTestId(mountedDevices.Root.RootElement, "devices-teams-entry");
            Assert.NotNull(entry);
            var entryTexts = CollectTexts(entry!);
            AssertNoRawFormatPlaceholders(entryTexts);
            Assert.Contains(MobileLangResources.Get(MobileLangResourceKind.TeamsTitle), entryTexts);
            if (string.Equals(language, "zh-CN", StringComparison.Ordinal))
            {
                Assert.DoesNotContain("Teams", entryTexts);
                Assert.Contains(entryTexts, t => t.Contains("台设备", StringComparison.Ordinal));
            }
        }
    }

    [Fact]
    public void TeamsPage_SignedOut_RendersLocalizedZhCnPrompt()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: false);
        MobileLangResources.SetLanguage("zh-CN");

        var teamsPage = new TeamsPage
        {
            Workspace = session.Workspace,
            Account = session.Account,
            SafeArea = session.Bridge.SafeArea,
        };
        using var mounted = session.MountNode(teamsPage);
        session.PumpFrames(3);
        mounted.Host.RunFrame();

        var texts = CollectTexts(mounted.Root.RootElement);
        Assert.Contains(MobileLangResources.Get(MobileLangResourceKind.TeamsSignedOutTitle), texts);
        Assert.Contains(MobileLangResources.Get(MobileLangResourceKind.TeamsSignedOutHint), texts);
        Assert.DoesNotContain("Sign in to access Team spaces", texts);
    }

    [Fact]
    public async Task WalletPage_FansOutEndpointsInParallelRendersProgressivelyAndHydratesCacheAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        MobileLangResources.SetLanguage("zh-CN");

        var prevTopUp = MobileHost.SupportsExternalTopUp;
        MobileHost.SupportsExternalTopUp = true;

        try
        {
            var slowAccount = new BarrierWalletAccountSession();
            var walletPage = new WalletPage
            {
                Account = slowAccount,
                SafeArea = session.Bridge.SafeArea,
            };

            using (var mounted = session.MountNode(walletPage))
            {
                session.PumpFrames(2);
                mounted.Host.RunFrame();

                // All three endpoints must be started concurrently BEFORE any of them resolves.
                await Task.WhenAll(
                    slowAccount.StatusStarted.Task,
                    slowAccount.TeamsStarted.Task,
                    slowAccount.OptionsStarted.Task).WaitAsync(TimeSpan.FromSeconds(5), ct);

                // While loading initial status, show Loading badge instead of falsely showing Unbound.
                var loadingTexts = CollectTexts(mounted.Root.RootElement);
                Assert.Contains(MobileLangResources.Get(MobileLangResourceKind.WalletStatusLoading), loadingTexts);
                Assert.DoesNotContain(MobileLangResources.Get(MobileLangResourceKind.WalletStatusUnbound), loadingTexts);

                // Resolve status first while teams & recharge options are still pending -> progressive render.
                slowAccount.CompleteStatus();
                await WaitUntilAsync(() =>
                {
                    session.PumpFrames(2);
                    mounted.Host.RunFrame();
                    return walletPage.Status?.Wallet is not null;
                }, ct);

                Assert.NotNull(MobileAwTestSession.FindByTestId(mounted.Root.RootElement, "wallet-breakdown"));
                Assert.Null(walletPage.Teams);
                Assert.Null(walletPage.RechargeOptions);

                // Complete teams & options -> full page renders and loading completes.
                slowAccount.CompleteTeams();
                slowAccount.CompleteOptions();
                await WaitUntilAsync(() =>
                {
                    session.PumpFrames(2);
                    mounted.Host.RunFrame();
                    return !walletPage.IsLoading && walletPage.Teams is not null && walletPage.RechargeOptions is not null;
                }, ct);

                Assert.NotNull(MobileAwTestSession.FindByTestId(mounted.Root.RootElement, "wallet-team-switcher"));
                Assert.NotNull(MobileAwTestSession.FindByTestId(mounted.Root.RootElement, "wallet-recharge-card"));
            }

            // Re-opening WalletPage hydrates cached status, teams, and recharge options immediately (0ms).
            slowAccount.ResetBarriers();
            var secondPage = new WalletPage
            {
                Account = slowAccount,
                SafeArea = session.Bridge.SafeArea,
            };
            using (var mountedSecond = session.MountNode(secondPage))
            {
                session.PumpFrames(2);
                mountedSecond.Host.RunFrame();

                Assert.NotNull(secondPage.Status?.Wallet);
                Assert.NotNull(secondPage.Teams);
                Assert.NotNull(secondPage.RechargeOptions);
                Assert.NotNull(MobileAwTestSession.FindByTestId(mountedSecond.Root.RootElement, "wallet-breakdown"));
                Assert.NotNull(MobileAwTestSession.FindByTestId(mountedSecond.Root.RootElement, "wallet-team-switcher"));
                Assert.NotNull(MobileAwTestSession.FindByTestId(mountedSecond.Root.RootElement, "wallet-recharge-card"));

                slowAccount.CompleteAll();
                await WaitUntilAsync(() =>
                {
                    session.PumpFrames(2);
                    mountedSecond.Host.RunFrame();
                    return !secondPage.IsLoading;
                }, ct);
            }
        }
        finally
        {
            MobileHost.SupportsExternalTopUp = prevTopUp;
        }
    }

    [Fact]
    public async Task AccountTabView_PrefetchesWalletStatusWhenCacheIsEmptyAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = MobileAwTestApp.Fresh(signedIn: true);

        var account = new BarrierWalletAccountSession();
        var accountTab = new AccountTabView
        {
            Account = account,
            Workspace = session.Workspace,
        };

        using var mounted = session.MountNode(accountTab);
        session.PumpFrames(2);
        mounted.Host.RunFrame();

        await account.StatusStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        account.CompleteStatus();

        await WaitUntilAsync(() =>
        {
            session.PumpFrames(2);
            mounted.Host.RunFrame();
            return account.CachedCoWorkStatus is not null;
        }, ct);

        Assert.Equal("$42.50", account.WalletBalanceText);
    }

    [Fact]
    public async Task WalletPage_RefreshCancellationResetsLoadingStateAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = MobileAwTestApp.Fresh(signedIn: true);

        var account = new BarrierWalletAccountSession();
        var walletPage = new WalletPage
        {
            Account = account,
            SafeArea = session.Bridge.SafeArea,
        };

        using var cancelCts = new CancellationTokenSource();
        var refreshTask = walletPage.RefreshAsync(cancelCts.Token);
        await account.StatusStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        cancelCts.Cancel();
        await refreshTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        await WaitUntilAsync(() =>
        {
            session.PumpFrames(2);
            return !walletPage.IsLoading;
        }, ct);

        Assert.False(walletPage.IsLoading);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (!predicate())
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException("Condition was not satisfied within timeout.");
            }

            await Task.Delay(15, ct);
        }
    }

    private static List<string> CollectTexts(Element? root)
    {
        var result = new List<string>();
        foreach (var element in MobileAwTestSession.EnumerateElements(root))
        {
            if (!string.IsNullOrWhiteSpace(element.TextContent))
            {
                result.Add(element.TextContent.Trim());
            }
        }

        return result;
    }

    private static void AssertNoRawFormatPlaceholders(IEnumerable<string> texts)
    {
        foreach (var text in texts)
        {
            Assert.DoesNotContain("{0}", text, StringComparison.Ordinal);
            Assert.DoesNotContain("{1}", text, StringComparison.Ordinal);
            Assert.DoesNotContain("{2}", text, StringComparison.Ordinal);
        }
    }

    private sealed class BarrierWalletAccountSession : IAccountSession
    {
        private TaskCompletionSource<CoWorkIntegrationStatus?> _statusTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource<CoWorkTeamsInfo?> _teamsTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource<CoWorkRechargeOptionsResult> _optionsTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource StatusStarted { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource TeamsStarted { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource OptionsStarted { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool IsSignedIn => true;
        public bool IsLocalOnly => false;
        public string DisplayName => "Octopus Developer";
        public string? Email => "dev@octoterm.si";
        public string? Server => "https://octoterm.si";
        public string WalletBalanceText { get; private set; } = "--";
        public CoWorkIntegrationStatus? CachedCoWorkStatus { get; private set; }
        public CoWorkTeamsInfo? CachedCoWorkTeams { get; private set; }
        public CoWorkRechargeOptionsInfo? CachedCoWorkRechargeOptions { get; private set; }

        public event Action? Changed;

        public Task SignInAsync(string? server = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void UseLocalOnly() { }
        public Task SignOutAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<CoWorkIntegrationStatus?> GetCoWorkStatusAsync(CancellationToken cancellationToken = default)
        {
            StatusStarted.TrySetResult();
            return _statusTcs.Task.WaitAsync(cancellationToken);
        }

        public Task<CoWorkTeamsInfo?> GetCoWorkTeamsAsync(CancellationToken cancellationToken = default)
        {
            TeamsStarted.TrySetResult();
            return _teamsTcs.Task.WaitAsync(cancellationToken);
        }

        public Task<CoWorkRechargeOptionsResult> GetCoWorkRechargeOptionsAsync(CancellationToken cancellationToken = default)
        {
            OptionsStarted.TrySetResult();
            return _optionsTcs.Task.WaitAsync(cancellationToken);
        }

        public void CompleteStatus()
        {
            var status = new CoWorkIntegrationStatus(
                Enabled: true,
                Bound: true,
                Status: "active",
                CoWorkUserId: "cw-1",
                CoWorkEmail: "dev@octoterm.si",
                CoWorkDisplayName: "Octopus Developer",
                SelectedTeamId: "team-personal",
                SelectedTeamName: "Personal",
                TeamRole: "Owner",
                Wallet: new CoWorkWalletInfo("USD", 42.50m, 30.00m, 12.50m, 0m, 18.00m),
                GatewayBaseUrl: "https://nextco.work",
                BindUrl: "https://octoterm.si/integrations/cowork",
                BoundAt: DateTimeOffset.UtcNow.AddDays(-7),
                Error: null);
            CachedCoWorkStatus = status;
            WalletBalanceText = $"${status.Wallet!.AvailableBalance.ToString("0.00", CultureInfo.InvariantCulture)}";
            _statusTcs.TrySetResult(status);
            Changed?.Invoke();
        }

        public void CompleteTeams()
        {
            var teams = new CoWorkTeamsInfo(
                [
                    new CoWorkTeamInfo("team-personal", "Personal", "Personal", "Owner", 1, true),
                    new CoWorkTeamInfo("team-eng", "Octopus Core", "Team", "Admin", 6, false),
                ],
                "team-personal");
            CachedCoWorkTeams = teams;
            _teamsTcs.TrySetResult(teams);
        }

        public void CompleteOptions()
        {
            var options = new CoWorkRechargeOptionsInfo(
                "USD",
                [10m, 20m, 50m],
                RechargeEnabled: true,
                CanRecharge: true,
                BlockedReason: null,
                PayCurrencies: [new CoWorkPayCurrencyInfo("CNY", 7.20m)]);
            CachedCoWorkRechargeOptions = options;
            _optionsTcs.TrySetResult(new CoWorkRechargeOptionsResult(true, options, null));
        }

        public void CompleteAll()
        {
            CompleteStatus();
            CompleteTeams();
            CompleteOptions();
        }

        public void ResetBarriers()
        {
            StatusStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TeamsStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            OptionsStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _statusTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _teamsTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _optionsTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
