using System.Text.Json;
using System.Text.Json.Serialization;
using AwA.Arc;
using AwA.Arc.Mobile;
using AwA.Arc.Special;
using AwAUI.UI;
using Octopus.Mobile.Account;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Common;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Updates;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Shell;

/// <summary>Target kind selectable in Quick Dispatch.</summary>
public enum QuickDispatchTargetKind
{
    Bot,
    Project,
}

/// <summary>Selectable target (Project or Bot across paired hosts) in Quick Dispatch.</summary>
public sealed record QuickDispatchTarget(
    string Key,
    QuickDispatchTargetKind Kind,
    string Label,
    string HostId,
    string HostName,
    string TargetId,
    bool IsHostOnline,
    RemoteBot? Bot,
    RemoteProject? Project);

/// <summary>Persisted offline Quick Dispatch record stored in <c>quick-dispatch-outbox.json</c>.</summary>
public sealed class QuickDispatchOutboxRecord
{
    public string Id { get; set; } = string.Empty;
    public string TargetKey { get; set; } = string.Empty;
    public string TargetKind { get; set; } = "project";
    public string HostId { get; set; } = string.Empty;
    public string HostName { get; set; } = string.Empty;
    public string TargetId { get; set; } = string.Empty;
    public string TargetLabel { get; set; } = string.Empty;
    public string Prompt { get; set; } = string.Empty;
    public long CreatedAtMs { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(List<QuickDispatchOutboxRecord>))]
internal sealed partial class QuickDispatchOutboxJsonContext : JsonSerializerContext;

/// <summary>
/// Four-tab primary mobile workspace screen (<c>Activity</c>, <c>Bots</c>, <c>Devices</c>, <c>Me</c>)
/// built on <see cref="Page"/>, <see cref="Tabbar"/>, <see cref="PullToRefresh"/>, <see cref="Sheet"/>,
/// and <see cref="ActionSheet"/>, including Quick Dispatch with target selector, quick prompt chips,
/// and a persisted offline Outbox (<c>quick-dispatch-outbox.json</c>).
/// </summary>
public sealed class MainTabsPage : Component
{
    public const string TabActivityId = "activity";
    public const string TabBotsId = "bots";
    public const string TabHostsId = "hosts";
    public const string TabAccountId = "account";
    public const string OutboxFileName = "quick-dispatch-outbox.json";

    private static readonly string[] TabOrder = [TabActivityId, TabBotsId, TabHostsId, TabAccountId];

    // Created on the first visit of a tab; a tab with an activation stays mounted.
    private readonly MobileTabActivation?[] _tabActivations = new MobileTabActivation?[TabOrder.Length];
    private string _activeTabId = TabActivityId;
    private bool _searchOpen;
    private string _searchQuery = string.Empty;
    private bool _quickDispatchOpen;
    private string _quickDispatchPrompt = string.Empty;
    private string? _selectedTargetKey;
    private bool _dispatching;
    private string? _dispatchError;
    private string? _dispatchNotice;
    private bool _botsAddMenuOpen;
    private bool _newBotOpen;
    private string _newBotName = string.Empty;
    private string _newBotSoul = string.Empty;
    private bool _isRefreshing;
    private IDisposable? _overlayBackSubscription;
    private readonly List<QuickDispatchOutboxRecord> _outbox = [];
    private int _invalidateQueued;
    private GlassTab[]? _cachedGlassTabs;
    private int _cachedActivityBadge = -1;
    private int _cachedBotsBadge = -1;
    private int _cachedMeBadge = -1;
    private string? _cachedTabsLanguage;

    public IRemoteWorkspace? Workspace { get; set; }
    public IAccountSession? Account { get; set; }
    public MobileUpdater? Updater { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }
    public string? OutboxDirectory { get; set; }

    public string ActiveTabId => _activeTabId;
    public bool IsSearchOpen => _searchOpen;
    public bool IsQuickDispatchOpen => _quickDispatchOpen;
    public string QuickDispatchDraft => _quickDispatchPrompt;
    public string? SelectedQuickDispatchTargetKey => _selectedTargetKey;
    public IReadOnlyList<QuickDispatchOutboxRecord> OutboxItems => _outbox;

    public void SelectTab(string tabId)
    {
        if (string.IsNullOrWhiteSpace(tabId) || string.Equals(_activeTabId, tabId, StringComparison.Ordinal)) return;
        _activeTabId = tabId;
        if (IsMounted) Invalidate();
    }

    public void OpenQuickSearch()
    {
        _searchOpen = true;
        if (IsMounted) Invalidate();
    }

    public void OpenQuickDispatch(string? initialDraft = null)
    {
        if (!string.IsNullOrWhiteSpace(initialDraft))
        {
            _quickDispatchPrompt = initialDraft;
        }
        _dispatchError = null;
        _dispatchNotice = null;
        _quickDispatchOpen = true;
        if (IsMounted) Invalidate();
    }

    public void SelectQuickDispatchTarget(string targetKey)
    {
        _selectedTargetKey = targetKey;
        _dispatchError = null;
        if (IsMounted) Invalidate();
    }

    public void ApplyQuickPrompt(string promptText)
    {
        if (string.IsNullOrWhiteSpace(promptText)) return;
        _quickDispatchPrompt = promptText.Trim();
        _dispatchError = null;
        if (IsMounted) Invalidate();
    }

    public void ReloadOutbox()
    {
        _outbox.Clear();
        var path = ResolveOutboxPath();
        if (path is null || !File.Exists(path)) return;
        try
        {
            var json = File.ReadAllText(path);
            var records = JsonSerializer.Deserialize(json, QuickDispatchOutboxJsonContext.Default.ListQuickDispatchOutboxRecord);
            if (records is { Count: > 0 })
            {
                foreach (var rec in records)
                {
                    if (!string.IsNullOrWhiteSpace(rec.Prompt))
                    {
                        _outbox.Add(rec);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        if (IsMounted) Invalidate();
    }

    public IReadOnlyList<QuickDispatchTarget> BuildQuickDispatchTargets(IRemoteWorkspace workspace)
    {
        var targets = new List<QuickDispatchTarget>();
        var orderedHosts = workspace.Hosts
            .Where(static h => h.IsPaired)
            .OrderByDescending(static h => h.IsOnline)
            .ToList();

        foreach (var host in orderedHosts)
        {
            foreach (var bot in host.Bots)
            {
                targets.Add(new QuickDispatchTarget(
                    Key: $"bot:{host.Id}:{bot.Id}",
                    Kind: QuickDispatchTargetKind.Bot,
                    Label: bot.Name,
                    HostId: host.Id,
                    HostName: host.Name,
                    TargetId: bot.Id,
                    IsHostOnline: host.IsOnline,
                    Bot: bot,
                    Project: null));
            }
        }

        foreach (var host in orderedHosts)
        {
            foreach (var project in host.Projects)
            {
                targets.Add(new QuickDispatchTarget(
                    Key: $"proj:{host.Id}:{project.Id}",
                    Kind: QuickDispatchTargetKind.Project,
                    Label: project.Name,
                    HostId: host.Id,
                    HostName: host.Name,
                    TargetId: project.Id,
                    IsHostOnline: host.IsOnline,
                    Bot: null,
                    Project: project));
            }
        }

        return targets;
    }

    public async Task DispatchOrQueueAsync(CancellationToken cancellationToken = default)
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        await DispatchQuickPromptAsync(workspace, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> ResendOutboxItemAsync(string recordId, CancellationToken cancellationToken = default)
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var record = _outbox.FirstOrDefault(r => string.Equals(r.Id, recordId, StringComparison.Ordinal));
        if (record is null) return false;

        var host = workspace.Hosts.FirstOrDefault(h => string.Equals(h.Id, record.HostId, StringComparison.Ordinal));
        if (host is null || !host.IsOnline)
        {
            MobileUiDispatcher.Post(() =>
            {
                _dispatchError = MobileLangResources.Get(MobileLangResourceKind.QuickDispatchOutboxHostOfflineHint);
                if (IsMounted) Invalidate();
            });
            return false;
        }

        try
        {
            RemoteSession? opened = null;
            if (string.Equals(record.TargetKind, "bot", StringComparison.OrdinalIgnoreCase))
            {
                var bot = host.Bots.FirstOrDefault(b => string.Equals(b.Id, record.TargetId, StringComparison.Ordinal));
                if (bot is null) return false;
                opened = await DispatchToBotAsync(workspace, bot, record.Prompt, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var project = host.Projects.FirstOrDefault(p => string.Equals(p.Id, record.TargetId, StringComparison.Ordinal));
                if (project is null) return false;
                opened = await DispatchToProjectAsync(workspace, project, record.Prompt, cancellationToken).ConfigureAwait(false);
            }

            _outbox.RemoveAll(r => string.Equals(r.Id, record.Id, StringComparison.Ordinal));
            SaveOutbox();
            MobileUiDispatcher.Post(() =>
            {
                _dispatchError = null;
                if (IsMounted) Invalidate();
                if (opened is not null)
                {
                    Navigator?.ShowSession(opened);
                }
            });
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _dispatchError = ex.Message;
                if (IsMounted) Invalidate();
            });
            return false;
        }
    }

    public void DiscardOutboxItem(string recordId)
    {
        if (_outbox.RemoveAll(r => string.Equals(r.Id, recordId, StringComparison.Ordinal)) > 0)
        {
            SaveOutbox();
            if (IsMounted) Invalidate();
        }
    }

    protected override void OnMount()
    {
        ReloadOutbox();
        Workspace?.Changed += OnChanged;
        Account?.Changed += OnChanged;
        MobileHost.Notifications.Changed += OnChanged;
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
        MobileLangResources.LanguageChanged += OnLanguageChanged;

        _overlayBackSubscription = MobileBackNavigation.Register(MobileBackPriority.Overlay, HandleOverlayBack);
    }

    protected override void OnUnmount()
    {
        DetachBackNavigation();
        Workspace?.Changed -= OnChanged;
        Account?.Changed -= OnChanged;
        MobileHost.Notifications.Changed -= OnChanged;
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
        MobileLangResources.LanguageChanged -= OnLanguageChanged;
    }

    internal void DetachBackNavigation()
    {
        _overlayBackSubscription?.Dispose();
        _overlayBackSubscription = null;
    }

    private void OnChanged()
    {
        // Coalesce rapid workspace/account bursts into a single UI invalidation frame.
        if (Interlocked.Exchange(ref _invalidateQueued, 1) != 0) return;
        MobileUiDispatcher.Post(() =>
        {
            Volatile.Write(ref _invalidateQueued, 0);
            if (IsMounted) Invalidate();
        });
    }

    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) => OnChanged();
    private void OnLanguageChanged(object? sender, string language) => OnChanged();

    private async Task RefreshWorkspaceAsync(IRemoteWorkspace workspace)
    {
        if (_isRefreshing) return;
        _isRefreshing = true;
        if (IsMounted) Invalidate();
        try
        {
            await workspace.RefreshAsync().ConfigureAwait(false);
        }
        finally
        {
            MobileUiDispatcher.Post(() =>
            {
                _isRefreshing = false;
                if (IsMounted) Invalidate();
            });
        }
    }

    private bool HandleOverlayBack()
    {
        if (_searchOpen)
        {
            _searchOpen = false;
            if (IsMounted) Invalidate();
            return true;
        }
        if (_quickDispatchOpen)
        {
            _quickDispatchOpen = false;
            if (IsMounted) Invalidate();
            return true;
        }
        if (_botsAddMenuOpen)
        {
            _botsAddMenuOpen = false;
            if (IsMounted) Invalidate();
            return true;
        }
        if (_newBotOpen)
        {
            _newBotOpen = false;
            if (IsMounted) Invalidate();
            return true;
        }
        return false;
    }

    protected override Node Build()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var account = Account ?? MobileHost.Account;
        var updater = Updater ?? MobileHost.Updater;

        var waitingCount = 0;
        var botsCount = 0;
        var onlineHostsCount = 0;
        foreach (var host in workspace.Hosts)
        {
            if (host.IsPaired && host.IsOnline)
            {
                onlineHostsCount++;
            }

            botsCount += host.Bots.Count;
            foreach (var project in host.Projects)
            {
                foreach (var session in project.Sessions)
                {
                    if (session.Activity == SessionActivity.Waiting)
                    {
                        waitingCount++;
                    }
                }
            }
        }

        var activityBadge = workspace.PendingApprovals.Count + waitingCount;
        var meBadge = updater.State == MobileUpdateState.Available ? 1 : 0;

        var (title, subtitle) = _activeTabId switch
        {
            TabBotsId => (
                MobileLangResources.Get(MobileLangResourceKind.TabBots),
                botsCount > 0 ? MobileLangResources.Format(MobileLangResourceKind.BotsFilterAll, botsCount) : MobileLangResources.Get(MobileLangResourceKind.BotsEmptyTitle)),
            TabHostsId => (
                MobileLangResources.Get(MobileLangResourceKind.TabHosts),
                onlineHostsCount > 0
                    ? $"{onlineHostsCount} {MobileLangResources.Get(MobileLangResourceKind.HostsOnline)}"
                    : MobileLangResources.Get(MobileLangResourceKind.HostsOffline)),
            TabAccountId => (
                MobileLangResources.Get(MobileLangResourceKind.TabMe),
                account.IsSignedIn ? (account.Email ?? account.DisplayName) : MobileLangResources.Get(MobileLangResourceKind.MeStatusLocal)),
            _ => (
                MobileLangResources.Get(MobileLangResourceKind.TabActivity),
                activityBadge > 0
                    ? $"{activityBadge} · {MobileLangResources.Get(MobileLangResourceKind.ActivityWaitingHeader)}"
                    : MobileLangResources.Get(MobileLangResourceKind.ActivityAllClearTitle)),
        };

        var headerActions = new List<Node>();
        if (_activeTabId == TabActivityId)
        {
            headerActions.Add(BuildGlassHeaderButton(
                icon: ArcIcons.RefreshCw,
                ariaLabel: MobileLangResources.Get(MobileLangResourceKind.Refresh),
                disabled: _isRefreshing,
                accent: false,
                badgeCount: 0,
                testId: null,
                onClick: () => { _ = RefreshWorkspaceAsync(workspace); }));
            headerActions.Add(BuildGlassHeaderButton(
                icon: ArcIcons.Search,
                ariaLabel: MobileLangResources.Get(MobileLangResourceKind.GlobalSearchTitle),
                disabled: false,
                accent: false,
                badgeCount: 0,
                testId: null,
                onClick: OpenQuickSearch));
            headerActions.Add(BuildGlassHeaderButton(
                icon: ArcIcons.Bell,
                ariaLabel: MobileLangResources.Get(MobileLangResourceKind.SettingsSectionNotifications),
                disabled: false,
                accent: MobileHost.Notifications.UnreadCount > 0,
                badgeCount: MobileHost.Notifications.UnreadCount,
                testId: "main-tabs-notifications-btn",
                onClick: () => Navigator?.ShowNotifications()));
        }
        else if (_activeTabId == TabBotsId)
        {
            headerActions.Add(BuildGlassHeaderButton(
                icon: ArcIcons.Clock,
                ariaLabel: MobileLangResources.Get(MobileLangResourceKind.BotCalendarTitle),
                disabled: false,
                accent: false,
                badgeCount: 0,
                testId: null,
                onClick: () => Navigator?.ShowBotCalendar()));
            headerActions.Add(BuildGlassHeaderButton(
                icon: ArcIcons.Plus,
                ariaLabel: MobileLangResources.Get(MobileLangResourceKind.BotsAddMenuTitle),
                disabled: false,
                accent: true,
                badgeCount: 0,
                testId: null,
                onClick: () =>
                {
                    _botsAddMenuOpen = true;
                    if (IsMounted) Invalidate();
                }));
        }
        else if (_activeTabId == TabHostsId)
        {
            headerActions.Add(BuildGlassHeaderButton(
                icon: ArcIcons.Search,
                ariaLabel: MobileLangResources.Get(MobileLangResourceKind.GlobalSearchTitle),
                disabled: false,
                accent: false,
                badgeCount: 0,
                testId: null,
                onClick: OpenQuickSearch));
            headerActions.Add(BuildGlassHeaderButton(
                icon: ArcIcons.Plus,
                ariaLabel: MobileLangResources.Get(MobileLangResourceKind.AddHost),
                disabled: false,
                accent: true,
                badgeCount: 0,
                testId: null,
                onClick: () => Navigator?.ShowAddHost()));
        }
        else if (_activeTabId == TabAccountId)
        {
            headerActions.Add(new Span
            {
                Class = account.IsSignedIn ? "mob-pill mob-pill-success" : "mob-pill",
                Children = [new Text(MobileLangResources.Get(account.IsSignedIn ? MobileLangResourceKind.MeStatusOnline : MobileLangResourceKind.MeStatusLocal))],
            });
            headerActions.Add(BuildGlassHeaderButton(
                icon: ArcIcons.RefreshCw,
                ariaLabel: MobileLangResources.Get(MobileLangResourceKind.Refresh),
                disabled: _isRefreshing,
                accent: false,
                badgeCount: 0,
                testId: null,
                onClick: () => { _ = RefreshWorkspaceAsync(workspace); }));
        }

        var header = new Div
        {
            Class = "mob-header",
            Children =
            [
                new Div
                {
                    Class = "mob-header-titles",
                    Children =
                    [
                        new Text(title) { Class = "mob-header-title" },
                        new Text(subtitle) { Class = "mob-header-subtitle" },
                    ],
                },
                new Div { Class = "mob-header-actions", Children = [.. headerActions] },
            ],
        };

        var tabBodies = BuildTabBodies(workspace, account, updater);

        var tabbar = BuildFloatingTabbar(activityBadge, botsCount, meBadge);

        var hasModalOverlay = _searchOpen || _quickDispatchOpen || _botsAddMenuOpen || _newBotOpen;
        var overlayNodes = new List<Node> { tabbar };
        if (_activeTabId == TabActivityId && !hasModalOverlay)
        {
            overlayNodes.Add(BuildQuickDispatchFab());
        }
        if (_searchOpen)
        {
            overlayNodes.Add(BuildSearchSheet(workspace));
        }
        if (_quickDispatchOpen)
        {
            overlayNodes.Add(BuildQuickDispatchSheet(workspace));
        }
        if (_botsAddMenuOpen)
        {
            overlayNodes.Add(new ActionSheet
            {
                Class = "mob-overlay-interactive",
                Open = true,
                OpenChanged = open =>
                {
                    _botsAddMenuOpen = open;
                    if (IsMounted) Invalidate();
                },
                Title = MobileLangResources.Get(MobileLangResourceKind.BotsAddMenuTitle),
                CancelLabel = MobileLangResources.Get(MobileLangResourceKind.Cancel),
                Actions =
                [
                    new ActionSheetItem(MobileLangResources.Get(MobileLangResourceKind.BotsNewButton), ArcIcons.Plus, OnClick: () =>
                    {
                        _botsAddMenuOpen = false;
                        _newBotOpen = true;
                        if (IsMounted) Invalidate();
                    }),
                    new ActionSheetItem(MobileLangResources.Get(MobileLangResourceKind.BotCalendarTitle), ArcIcons.CalendarDays, OnClick: () =>
                    {
                        _botsAddMenuOpen = false;
                        Navigator?.ShowBotCalendar();
                    }),
                ],
            });
        }
        if (_newBotOpen)
        {
            overlayNodes.Add(BuildNewBotSheet(workspace));
        }

        return new Page
        {
            Title = title,
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = header,
            Overlay = new Div { Style = "position: relative; width: 100%; height: 100%;", Children = [.. overlayNodes] },
            Children =
            [
                new PullToRefresh
                {
                    IsRefreshing = _isRefreshing,
                    OnRefreshAsync = () => RefreshWorkspaceAsync(workspace),
                    Children = [.. tabBodies],
                },
            ],
        };
    }

    /// <summary>
    /// Every visited tab stays mounted and only the active one is displayed. <c>display: contents</c> keeps the wrapper out
    /// of layout, so the visible tab is laid out exactly as if it were the direct child.
    /// </summary>
    private List<Node> BuildTabBodies(IRemoteWorkspace workspace, IAccountSession account, MobileUpdater updater)
    {
        var activeIndex = Math.Max(0, Array.IndexOf(TabOrder, _activeTabId));
        _tabActivations[activeIndex] ??= new MobileTabActivation();

        var bodies = new List<Node>(TabOrder.Length);
        for (var i = 0; i < TabOrder.Length; i++)
        {
            if (_tabActivations[i] is not { } activation) continue;
            var active = i == activeIndex;
            activation.SetActive(active);
            bodies.Add(new Div
            {
                Key = TabOrder[i],
                Style = active ? "display: contents;" : "display: none;",
                Children = [BuildTabBody(TabOrder[i], activation, workspace, account, updater)],
            });
        }
        return bodies;
    }

    private Node BuildTabBody(string tabId, MobileTabActivation activation, IRemoteWorkspace workspace, IAccountSession account, MobileUpdater updater) => tabId switch
    {
        TabBotsId => new BotsTabView
        {
            Activation = activation,
            Workspace = workspace,
            Navigator = Navigator,
            OnOpenNewBot = () =>
            {
                _newBotOpen = true;
                if (IsMounted) Invalidate();
            },
        },
        TabHostsId => new DevicesTabView { Activation = activation, Workspace = workspace, Navigator = Navigator },
        TabAccountId => new AccountTabView
        {
            Activation = activation,
            Account = account,
            Workspace = workspace,
            Updater = updater,
            Navigator = Navigator,
            OnOpenQuickSearch = OpenQuickSearch,
        },
        _ => new ActivityTabView
        {
            Activation = activation,
            Workspace = workspace,
            Navigator = Navigator,
            OnOpenQuickDispatch = () => OpenQuickDispatch(),
        },
    };

    private static Node BuildGlassHeaderButton(
        AwAUI.Svg.SvgDocument icon,
        string ariaLabel,
        bool disabled,
        bool accent,
        int badgeCount,
        string? testId,
        Action onClick)
    {
        var btnChildren = new List<Node>
        {
            new Svg(icon) { Style = "width: 17px; height: 17px; pointer-events: none;" },
        };
        if (badgeCount > 0)
        {
            btnChildren.Add(new Span
            {
                Class = "mob-glass-badge",
                Children = [new Text(badgeCount > 99 ? "99+" : badgeCount.ToString())],
            });
        }

        var btn = new AwAUI.UI.Button
        {
            Class = accent ? "mob-glass-btn mob-glass-btn-accent" : "mob-glass-btn",
            Disabled = disabled,
            AriaLabel = ariaLabel,
            Children = [.. btnChildren],
            OnClick = _ => onClick(),
        };
        if (!string.IsNullOrEmpty(testId))
        {
            btn.Attributes["data-testid"] = testId;
        }
        return btn;
    }

    private void HandleGlassTabSelect(int _, GlassTab tab)
    {
        Haptics.Trigger(HapticKind.Selection);
        SelectTab(tab.Id);
    }

    private Node BuildFloatingTabbar(int activityBadge, int botsBadge, int meBadge)
    {
        var currentLanguage = MobileLangResources.CurrentLanguage;
        if (_cachedGlassTabs is null
            || _cachedActivityBadge != activityBadge
            || _cachedBotsBadge != botsBadge
            || _cachedMeBadge != meBadge
            || !string.Equals(_cachedTabsLanguage, currentLanguage, StringComparison.Ordinal))
        {
            _cachedGlassTabs =
            [
                new()
                {
                    Id = TabActivityId,
                    Label = MobileLangResources.Get(MobileLangResourceKind.TabActivity),
                    Icon = ArcIcons.Sparkles,
                    Badge = FormatTabBadge(activityBadge),
                },
                new()
                {
                    Id = TabBotsId,
                    Label = MobileLangResources.Get(MobileLangResourceKind.TabBots),
                    Icon = ArcIcons.MessageSquare,
                    Badge = FormatTabBadge(botsBadge),
                },
                new()
                {
                    Id = TabHostsId,
                    Label = MobileLangResources.Get(MobileLangResourceKind.TabHosts),
                    Icon = ArcIcons.Monitor,
                },
                new()
                {
                    Id = TabAccountId,
                    Label = MobileLangResources.Get(MobileLangResourceKind.TabMe),
                    Icon = ArcIcons.User,
                    Badge = FormatTabBadge(meBadge),
                },
            ];
            _cachedActivityBadge = activityBadge;
            _cachedBotsBadge = botsBadge;
            _cachedMeBadge = meBadge;
            _cachedTabsLanguage = currentLanguage;
        }

        var selectedIndex = _activeTabId switch
        {
            TabBotsId => 1,
            TabHostsId => 2,
            TabAccountId => 3,
            _ => 0,
        };

        // On software/emulated mobile renderers, use ReduceTransparency (crisp opaque floating pill +
        // active capsule) so scrolling keeps FramebufferShift active with zero text bleed-through and zero
        // per-frame blur overhead. On real hardware GPUs, keep frosted glass with a tuned 14px blur and
        // disabled pointer-hover sheen.
        var reducedGlass = MobileHost.PreferReducedGlassEffects;
        var glassBar = new GlassTabBar
        {
            Tabs = _cachedGlassTabs,
            SelectedIndex = selectedIndex,
            ShowLabels = true,
            ReduceTransparency = reducedGlass,
            NoBackdrop = reducedGlass,
            BlurRadius = reducedGlass ? 0 : 14,
            SheenIntensity = 0,
            Class = "mob-glass-tabbar",
            OnSelect = HandleGlassTabSelect,
        };

        var bottomPadding = (SafeArea?.Bottom ?? 0) + 10;
        var dockShell = new Div
        {
            Class = "mob-dock-shell",
            Style = $"padding-bottom: {bottomPadding:0}px;",
            Children = [glassBar],
        };
        dockShell.Attributes["data-active-id"] = _activeTabId;
        dockShell.Attributes["data-testid"] = "main-floating-tabbar";
        return dockShell;
    }

    private static string? FormatTabBadge(int count) =>
        count <= 0 ? null : count > 99 ? "99+" : count.ToString();

    private Node BuildQuickDispatchFab()
    {
        var bottomOffset = (SafeArea?.Bottom ?? 0) + 78;
        var fabBtn = new AwAUI.UI.Button
        {
            Class = "mob-fab-btn",
            AriaLabel = MobileLangResources.Get(MobileLangResourceKind.QuickDispatchSheetTitle),
            Children =
            [
                new Svg(ArcIcons.Mic) { Style = "width: 16px; height: 16px; pointer-events: none;" },
                new Text(MobileLangResources.Get(MobileLangResourceKind.QuickDispatchFabLabel)),
            ],
            OnClick = _ => OpenQuickDispatch(),
        };
        fabBtn.Attributes["data-testid"] = "quick-dispatch-fab";

        return new Div
        {
            Class = "mob-fab-wrap",
            Style = $"bottom: {bottomOffset:0}px;",
            Children = [fabBtn],
        };
    }

    private Node BuildNewBotSheet(IRemoteWorkspace workspace) =>
        new Sheet
        {
            Class = "mob-overlay-interactive",
            Open = true,
            OpenChanged = open =>
            {
                _newBotOpen = open;
                if (IsMounted) Invalidate();
            },
            Title = MobileLangResources.Get(MobileLangResourceKind.BotsNewButton),
            ShowGrabber = true,
            Detents = [0.7],
            Children =
            [
                new Div
                {
                    Class = "mob-body",
                    Children =
                    [
                        new TextField
                        {
                            Label = MobileLangResources.Get(MobileLangResourceKind.BotsNewBotNameLabel),
                            Placeholder = MobileLangResources.Get(MobileLangResourceKind.BotsNewBotNamePlaceholder),
                            Value = _newBotName,
                            ValueChanged = v =>
                            {
                                _newBotName = v;
                                if (IsMounted) Invalidate();
                            },
                        },
                        new MobileScrollableTextArea
                        {
                            Label = MobileLangResources.Get(MobileLangResourceKind.BotsNewBotSoulLabel),
                            Placeholder = MobileLangResources.Get(MobileLangResourceKind.BotsNewBotSoulPlaceholder),
                            Value = _newBotSoul,
                            ValueChanged = v =>
                            {
                                _newBotSoul = v;
                                if (IsMounted) Invalidate();
                            },
                            Rows = 3,
                            MaxRows = 8,
                        },
                        new MobileButton
                        {
                            Label = MobileLangResources.Get(MobileLangResourceKind.BotsNewBotCreate),
                            Variant = MobileButtonVariant.Filled,
                            FullWidth = true,
                            Class = "mob-btn-stretch",
                            OnClick = _ => CreateNewBot(workspace),
                        },
                    ],
                },
            ],
        };

    private void CreateNewBot(IRemoteWorkspace workspace)
    {
        var host = workspace.Hosts.FirstOrDefault(static h => h.IsPaired && h.IsOnline);
        if (host is null || string.IsNullOrWhiteSpace(_newBotName)) return;
        _ = workspace.CreateBotAsync(host, _newBotName.Trim(), "claude", _newBotSoul);
        _newBotName = string.Empty;
        _newBotSoul = string.Empty;
        _newBotOpen = false;
        if (IsMounted) Invalidate();
    }

    private Node BuildSearchSheet(IRemoteWorkspace workspace)
    {
        var results = new List<Node>();
        var q = _searchQuery.Trim();

        foreach (var host in workspace.Hosts)
        {
            if (q.Length == 0 || host.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                var captured = host;
                results.Add(new ListItem
                {
                    Title = captured.Name,
                    Description = MobileLangResources.Get(MobileLangResourceKind.GlobalSearchHostsHeader),
                    Icon = ArcIcons.Monitor,
                    ShowChevron = true,
                    OnClick = ev =>
                    {
                        _searchOpen = false;
                        Navigator?.ShowHost(captured);
                    },
                });
            }
            foreach (var session in host.Projects.SelectMany(static p => p.Sessions))
            {
                if (q.Length == 0 || session.Title.Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    var captured = session;
                    results.Add(new ListItem
                    {
                        Title = captured.Title,
                        Description = $"{host.Name} · {captured.Project.Name}",
                        Icon = ArcIcons.MessageSquare,
                        ShowChevron = true,
                        OnClick = ev =>
                        {
                            _searchOpen = false;
                            Navigator?.ShowSession(captured);
                        },
                    });
                }
            }
        }

        return new Sheet
        {
            Class = "mob-overlay-interactive",
            Open = true,
            OpenChanged = open =>
            {
                _searchOpen = open;
                if (IsMounted) Invalidate();
            },
            Title = MobileLangResources.Get(MobileLangResourceKind.GlobalSearchTitle),
            ShowGrabber = true,
            Detents = [0.85],
            Children =
            [
                new Div
                {
                    Class = "mob-body",
                    Style = "padding-left: 0; padding-right: 0;",
                    Children =
                    [
                        new Div
                        {
                            Class = "mob-row",
                            Style = "gap: 8px;",
                            Children =
                            [
                                new Div
                                {
                                    Style = "flex: 1 1 0; min-width: 0;",
                                    Children =
                                    [
                                        new Searchbar
                                        {
                                            Value = _searchQuery,
                                            ValueChanged = v =>
                                            {
                                                _searchQuery = v;
                                                if (IsMounted) Invalidate();
                                            },
                                            Placeholder = MobileLangResources.Get(MobileLangResourceKind.GlobalSearchPlaceholder),
                                            Clearable = true,
                                        },
                                    ],
                                },
                                BuildGlassHeaderButton(
                                    icon: ArcIcons.X,
                                    ariaLabel: MobileLangResources.Get(MobileLangResourceKind.Cancel),
                                    disabled: false,
                                    accent: false,
                                    badgeCount: 0,
                                    testId: "search-sheet-close-btn",
                                    onClick: () =>
                                    {
                                        _searchOpen = false;
                                        if (IsMounted) Invalidate();
                                    }),
                            ],
                        },
                        results.Count > 0
                            ? new ListGroup { Inset = true, Class = "mob-list-group", Children = [.. results] }
                            : new Text(MobileLangResources.Get(MobileLangResourceKind.GlobalSearchEmpty)) { Class = "mob-card-muted" },
                    ],
                },
            ],
        };
    }

    private Node BuildQuickDispatchSheet(IRemoteWorkspace workspace)
    {
        var targets = BuildQuickDispatchTargets(workspace);
        var selected = ResolveSelectedTarget(targets);
        var items = new List<Node>();

        // 1. Target selector (Projects + Bots across paired hosts)
        items.Add(new Div
        {
            Class = "mob-row",
            Style = "justify-content: space-between;",
            Children =
            [
                new Text(MobileLangResources.Get(MobileLangResourceKind.QuickDispatchTargetLabel)) { Class = "mob-section-title" },
                BuildGlassHeaderButton(
                    icon: ArcIcons.X,
                    ariaLabel: MobileLangResources.Get(MobileLangResourceKind.Cancel),
                    disabled: false,
                    accent: false,
                    badgeCount: 0,
                    testId: "quick-dispatch-close-btn",
                    onClick: () =>
                    {
                        _quickDispatchOpen = false;
                        if (IsMounted) Invalidate();
                    }),
            ],
        });
        if (targets.Count == 0)
        {
            items.Add(new Text(MobileLangResources.Get(MobileLangResourceKind.QuickDispatchNoTargets)) { Class = "mob-card-muted" });
        }
        else
        {
            var targetChips = new List<Node>();
            foreach (var target in targets)
            {
                var captured = target;
                var isSelected = selected is not null && string.Equals(captured.Key, selected.Key, StringComparison.Ordinal);
                var suffix = captured.IsHostOnline ? string.Empty : $" ({MobileLangResources.Get(MobileLangResourceKind.LinkOffline)})";
                var btn = new MobileButton
                {
                    Label = $"{captured.Label} · {captured.HostName}{suffix}",
                    Icon = captured.Kind == QuickDispatchTargetKind.Bot ? ArcIcons.MessageSquare : ArcIcons.Monitor,
                    Variant = isSelected ? MobileButtonVariant.Filled : MobileButtonVariant.Tinted,
                    OnClick = ev => SelectQuickDispatchTarget(captured.Key),
                };
                var btnWrap = new Div { Children = [btn] };
                btnWrap.Attributes["data-testid"] = $"quick-dispatch-target-{captured.Key}";
                targetChips.Add(btnWrap);
            }
            var targetWrap = new Div { Class = "mob-chip-wrap", Children = [.. targetChips] };
            targetWrap.Attributes["data-testid"] = "quick-dispatch-targets";
            items.Add(targetWrap);
        }

        // 2. Quick prompt chips
        string[] quickChips =
        [
            MobileLangResources.Get(MobileLangResourceKind.QuickDispatchChipCi),
            MobileLangResources.Get(MobileLangResourceKind.QuickDispatchChipSummary),
            MobileLangResources.Get(MobileLangResourceKind.QuickDispatchChipTests),
        ];
        var chipNodes = new List<Node>(quickChips.Length);
        for (var i = 0; i < quickChips.Length; i++)
        {
            var chipText = quickChips[i];
            var chip = new MobileButton
            {
                Label = chipText,
                Variant = MobileButtonVariant.Tinted,
                OnClick = ev => ApplyQuickPrompt(chipText),
            };
            var chipWrap = new Div { Children = [chip] };
            chipWrap.Attributes["data-testid"] = $"quick-dispatch-chip-{i}";
            chipNodes.Add(chipWrap);
        }
        items.Add(new Div { Class = "mob-chip-wrap", Children = [.. chipNodes] });

        // 3. Prompt editor
        items.Add(new MobileScrollableTextArea
        {
            Label = MobileLangResources.Get(MobileLangResourceKind.NewSessionPrompt),
            Placeholder = MobileLangResources.Get(MobileLangResourceKind.QuickDispatchPromptPlaceholder),
            Value = _quickDispatchPrompt,
            ValueChanged = v =>
            {
                _quickDispatchPrompt = v;
                _dispatchError = null;
                if (IsMounted) Invalidate();
            },
            Rows = 3,
            MaxRows = 8,
        });

        if (!string.IsNullOrWhiteSpace(_dispatchError))
        {
            items.Add(new Text(_dispatchError) { Class = "mob-pill mob-pill-danger" });
        }

        if (!string.IsNullOrWhiteSpace(_dispatchNotice))
        {
            items.Add(new Text(_dispatchNotice) { Class = "mob-pill mob-pill-success" });
        }

        var isOfflineTarget = selected is { IsHostOnline: false };
        var sendLabel = _dispatching
            ? MobileLangResources.Get(MobileLangResourceKind.QuickDispatchSendingAction)
            : isOfflineTarget
                ? MobileLangResources.Get(MobileLangResourceKind.QuickDispatchSaveOfflineAction)
                : MobileLangResources.Get(MobileLangResourceKind.QuickDispatchSendAction);

        items.Add(new MobileButton
        {
            Label = sendLabel,
            Variant = MobileButtonVariant.Filled,
            FullWidth = true,
            Disabled = _dispatching || selected is null || string.IsNullOrWhiteSpace(_quickDispatchPrompt),
            IsLoading = _dispatching,
            Class = "mob-btn-stretch",
            OnClick = ev => { _ = DispatchQuickPromptAsync(workspace); },
        });

        // 4. Persisted Offline Outbox section
        if (_outbox.Count > 0)
        {
            items.Add(new Text(MobileLangResources.Format(MobileLangResourceKind.QuickDispatchOutboxHeader, _outbox.Count)) { Class = "mob-section-title" });
            foreach (var rec in _outbox.ToArray())
            {
                var captured = rec;
                var hostOnline = workspace.Hosts.Any(h => string.Equals(h.Id, captured.HostId, StringComparison.Ordinal) && h.IsOnline);
                var card = new Div
                {
                    Class = "mob-card",
                    Children =
                    [
                        new Text($"{captured.TargetLabel} · {captured.HostName}") { Class = "mob-card-title" },
                        new Text(captured.Prompt) { Class = "mob-card-muted" },
                        ActivityTabView.BuildTwoColumnActionButtons(
                            leftId: $"outbox-resend-{captured.Id}",
                            leftLabel: MobileLangResources.Get(MobileLangResourceKind.QuickDispatchOutboxResendOne),
                            leftVariant: hostOnline ? MobileButtonVariant.Filled : MobileButtonVariant.Tinted,
                            leftDestructive: false,
                            leftClick: () => { _ = ResendOutboxItemAsync(captured.Id); },
                            rightId: $"outbox-discard-{captured.Id}",
                            rightLabel: MobileLangResources.Get(MobileLangResourceKind.QuickDispatchOutboxDiscard),
                            rightVariant: MobileButtonVariant.Tinted,
                            rightDestructive: true,
                            rightClick: () => DiscardOutboxItem(captured.Id)),
                    ],
                };
                card.Attributes["data-testid"] = $"quick-dispatch-outbox-{captured.Id}";
                items.Add(card);
            }
        }

        return new Sheet
        {
            Class = "mob-overlay-interactive",
            Open = true,
            OpenChanged = open =>
            {
                _quickDispatchOpen = open;
                if (IsMounted) Invalidate();
            },
            Title = MobileLangResources.Get(MobileLangResourceKind.QuickDispatchSheetTitle),
            ShowGrabber = true,
            Detents = [0.85],
            Children =
            [
                new Div
                {
                    Class = "mob-body",
                    Children = [.. items],
                },
            ],
        };
    }

    private QuickDispatchTarget? ResolveSelectedTarget(IReadOnlyList<QuickDispatchTarget> targets)
    {
        if (targets.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(_selectedTargetKey))
        {
            var match = targets.FirstOrDefault(t => string.Equals(t.Key, _selectedTargetKey, StringComparison.Ordinal));
            if (match is not null) return match;
        }
        _selectedTargetKey = targets[0].Key;
        return targets[0];
    }

    private async Task DispatchQuickPromptAsync(IRemoteWorkspace workspace, CancellationToken cancellationToken = default)
    {
        if (_dispatching || string.IsNullOrWhiteSpace(_quickDispatchPrompt)) return;

        var targets = BuildQuickDispatchTargets(workspace);
        var target = ResolveSelectedTarget(targets);
        if (target is null) return;

        var prompt = _quickDispatchPrompt.Trim();

        // Queue into persistent offline outbox when target host is offline.
        if (!target.IsHostOnline)
        {
            QueueToOutbox(target, prompt);
            return;
        }

        _dispatching = true;
        _dispatchError = null;
        _dispatchNotice = null;
        if (IsMounted) Invalidate();

        try
        {
            RemoteSession created;
            if (target.Kind == QuickDispatchTargetKind.Bot && target.Bot is { } bot)
            {
                created = await DispatchToBotAsync(workspace, bot, prompt, cancellationToken).ConfigureAwait(false);
            }
            else if (target.Project is { } project)
            {
                created = await DispatchToProjectAsync(workspace, project, prompt, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                return;
            }

            MobileUiDispatcher.Post(() =>
            {
                _quickDispatchPrompt = string.Empty;
                _quickDispatchOpen = false;
                _dispatching = false;
                if (IsMounted) Invalidate();
                Navigator?.ShowSession(created);
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            QueueToOutbox(target, prompt, ex.Message);
        }
    }

    private void QueueToOutbox(QuickDispatchTarget target, string prompt, string? reason = null)
    {
        var record = new QuickDispatchOutboxRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            TargetKey = target.Key,
            TargetKind = target.Kind == QuickDispatchTargetKind.Bot ? "bot" : "project",
            HostId = target.HostId,
            HostName = target.HostName,
            TargetId = target.TargetId,
            TargetLabel = target.Label,
            Prompt = prompt,
            CreatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        _outbox.Add(record);
        SaveOutbox();

        MobileUiDispatcher.Post(() =>
        {
            _dispatching = false;
            _quickDispatchPrompt = string.Empty;
            _dispatchError = reason;
            _dispatchNotice = MobileLangResources.Get(MobileLangResourceKind.QuickDispatchOutboxSavedToast);
            if (IsMounted) Invalidate();
        });
    }

    private static async Task<RemoteSession> DispatchToBotAsync(
        IRemoteWorkspace workspace,
        RemoteBot bot,
        string prompt,
        CancellationToken cancellationToken)
    {
        var existing = bot.Sessions.FirstOrDefault();
        var session = existing is not null
            ? await workspace.OpenBotChatAsync(bot, existing, cancellationToken).ConfigureAwait(false)
            : await workspace.CreateBotChatAsync(bot, title: null, bot.AgentId, cancellationToken).ConfigureAwait(false);
        await workspace.SendConversationMessageAsync(session, prompt, cancellationToken).ConfigureAwait(false);
        return session;
    }

    private static Task<RemoteSession> DispatchToProjectAsync(
        IRemoteWorkspace workspace,
        RemoteProject project,
        string prompt,
        CancellationToken cancellationToken)
    {
        var agentId = project.Host.Agents.FirstOrDefault()?.Id ?? "claude";
        return workspace.CreateSessionAsync(
            project,
            new NewSessionRequest(SessionKind.Agent, agentId, Prompt: prompt),
            cancellationToken);
    }

    private string? ResolveOutboxPath()
    {
        var dir = OutboxDirectory ?? MobilePreferences.Current.DataDirectory;
        return string.IsNullOrWhiteSpace(dir) ? null : Path.Combine(dir, OutboxFileName);
    }

    private void SaveOutbox()
    {
        var path = ResolveOutboxPath();
        if (path is null) return;
        string? temp = null;
        try
        {
            var dir = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(_outbox, QuickDispatchOutboxJsonContext.Default.ListQuickDispatchOutboxRecord);
            temp = Path.Combine(dir, $"{OutboxFileName}.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(temp, json);
            File.Move(temp, path, overwrite: true);
            temp = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        finally
        {
            if (temp is not null && File.Exists(temp))
            {
                try { File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
