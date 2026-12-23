using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.Svg;
using AwAUI.UI;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Updates;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Account;

/// <summary>
/// Tab 3 (Me / Account): circular-avatar profile card, CoWork Wallet card, Octopus Cloud Machine card,
/// 2x2 Desktop Feature Modules grid (Usage, Tunnels, Desktop Settings, Quick Search),
/// Account &amp; Workspace group, Preferences &amp; About group, paired mobile devices, and bottom Sign Out.
/// </summary>
public sealed class AccountTabView : MobileTabView
{
    public IAccountSession? Account { get; set; }
    public MobileUpdater? Updater { get; set; }
    public Action? OnOpenQuickSearch { get; set; }

    protected override void OnMount()
    {
        base.OnMount();
        Account?.Changed += OnSourceChanged;
        MobileHost.Notifications.Changed += OnSourceChanged;
        PrefetchWalletStatus();
    }

    protected override void OnTabActivated()
    {
        base.OnTabActivated();
        PrefetchWalletStatus();
    }

    private void PrefetchWalletStatus()
    {
        var account = Account ?? MobileHost.Account;
        if (account.IsSignedIn && account.CachedCoWorkStatus is null)
        {
            _ = PrefetchWalletStatusAsync(account);
        }
    }

    private static async Task PrefetchWalletStatusAsync(IAccountSession account)
    {
        try
        {
            await account.GetCoWorkStatusAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or HttpRequestException or OperationCanceledException)
        {
        }
    }

    protected override void OnUnmount()
    {
        base.OnUnmount();
        Account?.Changed -= OnSourceChanged;
        MobileHost.Notifications.Changed -= OnSourceChanged;
    }

    protected override Node Build()
    {
        var account = Account ?? MobileHost.Account;
        var workspace = Workspace ?? MobileHost.Workspace;
        var updater = Updater ?? MobileHost.Updater;
        var children = new List<Node>();

        // 1. Identity / Local-mode card
        children.Add(BuildProfileCard(account));

        // 2. CoWork Wallet card (matches Avalonia MeWalletCard)
        children.Add(BuildWalletCard(account));

        // 3. Octopus Cloud Machine card (when signed in and cloud enabled/present)
        if (account.IsSignedIn && (workspace.IsCloudEnabled || workspace.CloudMachine is not null))
        {
            children.Add(DevicesTabView.BuildCloudMachineCard(workspace, Navigator, testId: "account-cloud-card"));
        }

        // 4. 2x2 Desktop Feature Modules Grid (Usage, Tunnels, Desktop Settings, Quick Search)
        children.Add(BuildQuickModulesGrid());

        // 5. Account & Workspace ListGroup
        var unreadNotifs = MobileHost.Notifications.UnreadCount;
        var notifBadge = unreadNotifs > 0
            ? new Span { Class = "mob-pill mob-pill-accent", Children = [new Text(unreadNotifs.ToString())] }
            : null;
        var activeTeamName = workspace.Teams.FirstOrDefault(t => string.Equals(t.Id, workspace.ActiveTeamId, StringComparison.Ordinal))?.Name;

        var accountRows = new List<Node>();
        if (account.IsSignedIn)
        {
            var teamsWrap = new Div
            {
                Style = "width:100%;",
                Children =
                [
                    new ListItem
                    {
                        Title = MobileLangResources.Get(MobileLangResourceKind.TeamsTitle),
                        Description = activeTeamName ?? (workspace.Teams.Count > 0
                            ? MobileLangResources.Format(MobileLangResourceKind.TeamsCountFormat, workspace.Teams.Count)
                            : MobileLangResources.Get(MobileLangResourceKind.TeamsEntrySubtitle)),
                        Icon = ArcIcons.Users,
                        ShowChevron = true,
                        OnClick = _ => Navigator?.ShowTeams(),
                    },
                ],
            };
            teamsWrap.Attributes["data-testid"] = "account-teams-row";
            accountRows.Add(teamsWrap);
        }

        var notificationsWrap = new Div
        {
            Style = "width:100%;",
            Children =
            [
                new ListItem
                {
                    Title = MobileLangResources.Get(MobileLangResourceKind.SettingsSectionNotifications),
                    Description = unreadNotifs > 0
                        ? $"{unreadNotifs} · {MobileLangResources.Get(MobileLangResourceKind.BotControlInboxHeader)}"
                        : MobileLangResources.Get(MobileLangResourceKind.SettingsBackgroundNotificationsHint),
                    Icon = ArcIcons.Bell,
                    Trailing = notifBadge,
                    ShowChevron = true,
                    OnClick = _ => Navigator?.ShowNotifications(),
                },
            ],
        };
        notificationsWrap.Attributes["data-testid"] = "account-notifications-row";
        accountRows.Add(notificationsWrap);

        accountRows.Add(new ListItem
        {
            Title = MobileLangResources.Get(MobileLangResourceKind.MeSwitchCustom),
            Description = WelcomePage.FormatServerHost(account.Server) ?? MobileLangResources.Get(MobileLangResourceKind.MeSwitchCustomHint),
            Icon = ArcIcons.Server,
            ShowChevron = true,
            OnClick = _ => Navigator?.ShowCustomServer(),
        });

        children.Add(new ListGroup
        {
            Header = MobileLangResources.Get(MobileLangResourceKind.MeSectionAccount),
            Inset = true,
            Class = "mob-list-group",
            Children = [.. accountRows],
        });

        // 6. Preferences, Diagnostics & Updates ListGroup
        var updateBadge = updater.State == MobileUpdateState.Available
            ? new Span { Class = "mob-pill mob-pill-accent", Children = [new Text(updater.AvailableVersion ?? "NEW")] }
            : null;

        var settingsWrap = new Div
        {
            Style = "width:100%;",
            Children =
            [
                new ListItem
                {
                    Title = MobileLangResources.Get(MobileLangResourceKind.SettingsTitle),
                    Description = MobileLangResources.Get(MobileLangResourceKind.SettingsEntrySubtitle),
                    Icon = ArcIcons.Settings,
                    ShowChevron = true,
                    OnClick = _ => Navigator?.ShowSettings(),
                },
            ],
        };
        settingsWrap.Attributes["data-testid"] = "account-settings-row";

        var aboutRows = new List<Node>
        {
            settingsWrap,
            new ListItem
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.MeVoiceInput),
                Description = MobileHost.Voice.Engine.ToString(),
                Icon = ArcIcons.Mic,
                ShowChevron = true,
                OnClick = _ => Navigator?.ShowVoiceSettings(),
            },
            new ListItem
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.DiagnosticsTitle),
                Description = MobileLangResources.Get(MobileLangResourceKind.DiagnosticsEntrySubtitle),
                Icon = ArcIcons.FileCode,
                ShowChevron = true,
                OnClick = _ => Navigator?.ShowDiagnostics(),
            },
            new ListItem
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.UpdateRowTitle),
                Description = $"v{updater.InstalledVersion}",
                Icon = ArcIcons.Download,
                Trailing = updateBadge,
                ShowChevron = true,
                OnClick = _ => Navigator?.ShowUpdates(),
            },
        };

        children.Add(new ListGroup
        {
            Header = MobileLangResources.Get(MobileLangResourceKind.MeSectionAbout),
            Inset = true,
            Class = "mob-list-group",
            Children = [.. aboutRows],
        });

        // 7. Other mobile devices on this account
        if (workspace.OtherDevices.Count > 0)
        {
            var deviceRows = new List<Node>();
            foreach (var device in workspace.OtherDevices)
            {
                deviceRows.Add(new ListCell
                {
                    Title = device.Name,
                    Subtitle = device.Platform ?? "Mobile",
                    Value = device.IsCurrent
                        ? MobileLangResources.Get(MobileLangResourceKind.ThisPhone)
                        : (device.IsOnline
                            ? MobileLangResources.Get(MobileLangResourceKind.MeStatusOnline)
                            : MobileLangResources.Get(MobileLangResourceKind.LinkOffline)),
                    Icon = ArcIcons.Smartphone,
                });
            }
            children.Add(new ListGroup
            {
                Header = MobileLangResources.Get(MobileLangResourceKind.SettingsSectionDevices),
                Inset = true,
                Class = "mob-list-group",
                Children = [.. deviceRows],
            });
        }

        // 8. Quiet bottom Sign Out action (when signed in, matching Avalonia reference)
        if (account.IsSignedIn)
        {
            children.Add(new MobileButton
            {
                Label = MobileLangResources.Get(MobileLangResourceKind.SignOut),
                Variant = MobileButtonVariant.Tinted,
                Destructive = true,
                FullWidth = true,
                Class = "mob-btn-stretch",
                OnClick = ev => { _ = account.SignOutAsync(); },
            });
        }

        var root = new Div { Class = "mob-body mob-body-tabbed", Children = [.. children] };
        root.Attributes["data-testid"] = "account-tab-view";
        return root;
    }

    private Node BuildProfileCard(IAccountSession account)
    {
        var initial = !string.IsNullOrWhiteSpace(account.DisplayName)
            ? char.ToUpperInvariant(account.DisplayName.Trim()[0]).ToString()
            : "O";
        var serverHost = WelcomePage.FormatServerHost(account.Server) ?? "octoterm.si";

        if (account.IsSignedIn)
        {
            return new Div
            {
                Class = "mob-card",
                Children =
                [
                    new Div
                    {
                        Class = "mob-row",
                        Children =
                        [
                            new Div { Class = "mob-avatar-circle", Children = [new Text(initial)] },
                            new Div
                            {
                                Class = "mob-col",
                                Children =
                                [
                                    new Text(account.DisplayName) { Class = "mob-card-title" },
                                    new Text(account.Email ?? serverHost) { Class = "mob-card-muted" },
                                ],
                            },
                            new Span
                            {
                                Class = "mob-pill mob-pill-success",
                                Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.MeStatusOnline))],
                            },
                        ],
                    },
                ],
            };
        }

        return new Div
        {
            Class = "mob-card",
            Children =
            [
                new Div
                {
                    Class = "mob-row",
                    Children =
                    [
                        new Div { Class = "mob-avatar-circle", Children = [new Text(initial)] },
                        new Div
                        {
                            Class = "mob-col",
                            Children =
                            [
                                new Text(MobileLangResources.Get(MobileLangResourceKind.MeSignInCardTitle)) { Class = "mob-card-title" },
                                new Text(MobileLangResources.Get(MobileLangResourceKind.MeSignInCardHint)) { Class = "mob-card-muted" },
                            ],
                        },
                    ],
                },
                new MobileButton
                {
                    Label = MobileLangResources.Get(MobileLangResourceKind.SignInTitle),
                    Variant = MobileButtonVariant.Filled,
                    FullWidth = true,
                    Class = "mob-btn-stretch",
                    OnClick = _ => Navigator?.ShowSignIn(),
                },
            ],
        };
    }

    private Node BuildWalletCard(IAccountSession account)
    {
        var walletCard = new Div
        {
            Class = "mob-card",
            Children =
            [
                new Div
                {
                    Class = "mob-row",
                    Children =
                    [
                        new Div
                        {
                            Class = "mob-wallet-icon",
                            Children = [new Svg(ArcIcons.CreditCard) { Style = "width: 18px; height: 18px; pointer-events: none;" }],
                        },
                        new AwAUI.UI.Button
                        {
                            Class = "mob-wallet-tap-area",
                            OnClick = _ => Navigator?.ShowWallet(),
                            Children =
                            [
                                new Div
                                {
                                    Class = "mob-row",
                                    Style = "gap: 8px;",
                                    Children =
                                    [
                                        new Text(MobileLangResources.Get(MobileLangResourceKind.WalletTitle)) { Class = "mob-card-title" },
                                        new Text(account.WalletBalanceText) { Class = "mob-wallet-balance" },
                                    ],
                                },
                                new Text(MobileLangResources.Get(MobileLangResourceKind.WalletSubtitle)) { Class = "mob-card-muted" },
                            ],
                        },
                        new MobileButton
                        {
                            Label = MobileLangResources.Get(MobileLangResourceKind.WalletTopUpAction),
                            Variant = MobileButtonVariant.Filled,
                            OnClick = _ => Navigator?.ShowWallet(),
                        },
                    ],
                },
            ],
        };
        walletCard.Attributes["data-testid"] = "account-wallet-card";
        return walletCard;
    }

    private Node BuildQuickModulesGrid() =>
        new Div
        {
            Style = "display: flex; flex-direction: column; gap: 10px; width: 100%;",
            Children =
            [
                new Div
                {
                    Class = "mob-me-grid-row",
                    Children =
                    [
                        BuildModuleTile(
                            testId: "me-module-usage",
                            icon: ArcIcons.ChartBar,
                            title: MobileLangResources.Get(MobileLangResourceKind.MeModuleUsage),
                            hint: MobileLangResources.Get(MobileLangResourceKind.MeModuleUsageHint),
                            onClick: () => Navigator?.ShowUsage()),
                        BuildModuleTile(
                            testId: "me-module-tunnels",
                            icon: ArcIcons.Link,
                            title: MobileLangResources.Get(MobileLangResourceKind.MeModuleTunnels),
                            hint: MobileLangResources.Get(MobileLangResourceKind.MeModuleTunnelsHint),
                            onClick: () => Navigator?.ShowTunnels()),
                    ],
                },
                new Div
                {
                    Class = "mob-me-grid-row",
                    Children =
                    [
                        BuildModuleTile(
                            testId: "me-module-desktop-settings",
                            icon: ArcIcons.SlidersHorizontal,
                            title: MobileLangResources.Get(MobileLangResourceKind.MeModuleDesktopSettings),
                            hint: MobileLangResources.Get(MobileLangResourceKind.MeModuleDesktopSettingsHint),
                            onClick: () => Navigator?.ShowDesktopSettings()),
                        BuildModuleTile(
                            testId: "me-module-quick-search",
                            icon: ArcIcons.Search,
                            title: MobileLangResources.Get(MobileLangResourceKind.MeModuleQuickSearch),
                            hint: MobileLangResources.Get(MobileLangResourceKind.MeModuleQuickSearchHint),
                            onClick: () => OnOpenQuickSearch?.Invoke()),
                    ],
                },
            ],
        };

    private static Node BuildModuleTile(string testId, SvgDocument icon, string title, string hint, Action onClick)
    {
        var tile = new AwAUI.UI.Button
        {
            Class = "mob-me-tile",
            OnClick = _ => onClick(),
            Children =
            [
                new Div
                {
                    Class = "mob-me-tile-icon",
                    Children = [new Svg(icon) { Style = "width: 17px; height: 17px; pointer-events: none;" }],
                },
                new Div
                {
                    Class = "mob-col",
                    Style = "gap: 2px; width: 100%;",
                    Children =
                    [
                        new Text(title) { Class = "mob-me-tile-title" },
                        new Text(hint) { Class = "mob-me-tile-hint" },
                    ],
                },
            ],
        };
        tile.Attributes["data-testid"] = testId;
        return tile;
    }
}
