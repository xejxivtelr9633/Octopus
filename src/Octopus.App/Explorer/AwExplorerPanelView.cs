using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using AwA.Arc;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using Octopus.App.AgentGui;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.RunConfigs;
using Octopus.Git;
using ArcButton = AwA.Arc.Button;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Explorer;

/// <summary>
/// Right-side switchable Explorer panel with 1:1 Avalonia parity: borderless top tab bar
/// (Files, Git with live change count badge, Sessions, Collab, Schedules, conditional Tunnels,
/// and width-budgeted plugin tabs + overflow menu), worktree/remote-only workspace banner,
/// integrated Name/Content search inside Files, multi-Git repository view (#362), and smooth
/// tab-switch transitions.
/// </summary>
public sealed class AwExplorerPanelView : Component
{
    private AwExplorerPanelState? _subscribedState;
    private readonly List<AwGitRepositoryGroup> _subscribedRepos = [];
    private readonly List<AwTunnelRow> _subscribedTunnels = [];
    private readonly Ref<Element> _stageMotionRef = new();
    private AwProjectSwitchMotion.ContentEntranceTransition? _stageTransition;
    private string _lastProjectPath = string.Empty;
    private string _lastActiveTabKey = string.Empty;
    private string _lastLanguage = string.Empty;
    private int _lastTabIndex = -1;
    private bool _pendingStageMotionCheck;
    private int _filesVersion;
    private int _gitVersion;
    private int _sessionsVersion;
    private int _collabVersion;
    private int _schedulesVersion;
    private int _searchVersion;
    private int _tunnelsVersion;

    public AwExplorerPanelState State { get; set; } = new();

    /// <summary>Optional vertical project-switch direction (<c>+1</c> down rail, <c>-1</c> up rail, <c>0</c> default).</summary>
    public int SwitchDirection { get; set; }

    /// <summary>Optional clock override for deterministic headless animation tests.</summary>
    public UIClock? ClockOverride { get; set; }

    /// <summary>Optional motion level override for deterministic tests.</summary>
    public Func<ArcMotionLevel>? MotionLevelOverride { get; set; }

    /// <summary>True while the content stage is running a tab-switch or project-switch entrance transition.</summary>
    public bool IsStageAnimating => _stageTransition?.IsAnimating == true;

    public Func<string, Node?>? RenderPluginPanel { get; set; }

    public Action<AwFileTreeNode>? OnOpenFile { get; set; }

    public Action<AwFileTreeNode>? OnPreviewHtml { get; set; }

    public Action<AwFileTreeNode>? OnCopyFilePath { get; set; }

    public Action<AwFileTreeNode>? OnCopyRelativePath { get; set; }

    public Action<AwFileTreeNode>? OnRevealFile { get; set; }

    public Action<AwFileDragPayload>? OnDragFileToSession { get; set; }

    public Func<string, AwExplorerFileDecoration?>? ResolveFileDecoration { get; set; }

    public Func<IReadOnlyList<string>, string, Task>? OnUploadDroppedFiles { get; set; }

    public Func<AwFileTreeNode, Task>? OnExpandDirectory { get; set; }

    public Action<string>? OnCreateFileRequested { get; set; }

    public Action<string>? OnCreateFolderRequested { get; set; }

    public Action<AwFileTreeNode>? OnRenameNodeRequested { get; set; }

    public Action<AwFileTreeNode>? OnDeleteNodeRequested { get; set; }

    public Action<AwFileTreeNode>? OnOpenExternalRequested { get; set; }

    public Action<AwFileTreeNode>? OnShowGitDiffRequested { get; set; }

    public Action? OnRefreshFiles { get; set; }

    public Action? OnUploadFiles { get; set; }

    public Action? OnLocateActiveFile { get; set; }

    public Action? OnRevealProject { get; set; }

    public Action? OnFetchBackWorkspace { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnOpenGitDiff { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnOpenGitSourceFile { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnStageGitChange { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnUnstageGitChange { get; set; }

    public Action<AwGitRepositoryGroup>? OnStageAllGitChanges { get; set; }

    public Action<AwGitRepositoryGroup>? OnUnstageAllGitChanges { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnDiscardGitChange { get; set; }

    public Action<AwGitRepositoryGroup, bool>? OnDiscardGitGroup { get; set; }

    public Action<AwGitRepositoryGroup, string>? OnCommitGitRepository { get; set; }

    public Action<AwGitRepositoryGroup, bool>? OnToggleGitAmend { get; set; }

    public Action<AwGitRepositoryGroup>? OnFetchGitRepository { get; set; }

    public Action<AwGitRepositoryGroup>? OnPullGitRepository { get; set; }

    public Action<AwGitRepositoryGroup>? OnPushGitRepository { get; set; }

    public Action<AwGitRepositoryGroup>? OnRefreshGitRepository { get; set; }

    public Action<AwGitRepositoryGroup>? OnSwitchGitBranch { get; set; }

    public Action<AwGitRepositoryGroup>? OnCreateGitBranch { get; set; }

    public Action<AwGitRepositoryGroup>? OnDeleteGitBranch { get; set; }

    public Action<AwGitRepositoryGroup>? OnMergeGitBranch { get; set; }

    public Action<AwGitRepositoryGroup>? OnRebaseGitOnto { get; set; }

    public Action<AwGitRepositoryGroup>? OnStashGitRepository { get; set; }

    public Action<AwGitRepositoryGroup>? OnStashPopGitRepository { get; set; }

    public Action<AwGitRepositoryGroup>? OnCreateGitPullRequest { get; set; }

    public Action<AwGitRepositoryGroup, AwGitPullRequestSummary>? OnOpenGitPullRequest { get; set; }

    public Action<AwGitRepositoryGroup>? OnToggleGitBranchGraph { get; set; }

    public Action<AwGitRepositoryGroup>? OnContinueGitOperation { get; set; }

    public Action<AwGitRepositoryGroup>? OnAbortGitOperation { get; set; }

    public Action<AwGitRepositoryGroup>? OnSkipGitOperation { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnResolveGitConflictUseOurs { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnResolveGitConflictUseTheirs { get; set; }

    public Action<AwGitRepositoryGroup, GitChange>? OnOpenGitThreeWayMerge { get; set; }

    public Action<AwGitRepositoryGroup, AwGitCommitEntry>? OnToggleCommitFiles { get; set; }

    public Action<AwGitRepositoryGroup, AwGitCommitEntry, AwGitChangeEntry>? OnOpenCommitFileDiff { get; set; }

    public Action<AwGitRepositoryGroup>? OnLoadMoreCommits { get; set; }

    public Action<AwSearchResultMatch>? OnOpenSearchMatch { get; set; }

    public Action<string>? OnSearchSubmitted { get; set; }

    public Action<string>? OnContentReplaceAll { get; set; }

    public Action<string>? OnReplaceAllRequested { get; set; }

    public Action<string>? OnReplaceInFileRequested { get; set; }

    public Action? OnUndoReplaceRequested { get; set; }

    public Action<AwTunnelRow>? OnToggleTunnel { get; set; }

    public Action<string>? OnOpenTunnelPreview { get; set; }

    public Action<AwTunnelRow>? OnOpenTunnelInBrowser { get; set; }

    public Action<AwTunnelRow>? OnCopyTunnelAddress { get; set; }

    public Action? OnAddTunnel { get; set; }

    public Action<AwTunnelRow>? OnEditTunnel { get; set; }

    public Action<AwTunnelRow>? OnDeleteTunnel { get; set; }

    public Action? OnStartAllTunnels { get; set; }

    public Action? OnStopAllTunnels { get; set; }

    public Action? OnRefreshSessions { get; set; }

    public Action<AwSessionItemRow>? OnContinueSession { get; set; }

    public Action<AwSessionItemRow>? OnMigrateSession { get; set; }

    public Action<AwSessionItemRow, SessionExportFormat>? OnExportSession { get; set; }

    public Action? OnOpenCollabFanOut { get; set; }

    public Action? OnOpenCollabConvergence { get; set; }

    public Action? OnRefreshCollab { get; set; }

    public Action<AwCollabApprovalRow, bool>? OnCollabApprovalDecision { get; set; }

    public Action<AwCollabTaskRow>? OnFocusCollabTask { get; set; }

    public Action<AwCollabTaskRow>? OnCancelCollabTask { get; set; }

    public Action? OnRefreshSchedules { get; set; }

    public Action<AwScheduleRow>? OnRunScheduleNow { get; set; }

    public Action<AwScheduleRow>? OnDeleteSchedule { get; set; }

    public Action<AwScheduleRow>? OnToggleScheduleEnabled { get; set; }

    public Func<bool>? OnSaveSchedule { get; set; }

    public Action<AwScheduleRunRow>? OnOpenScheduleRunSession { get; set; }

    public Node? TopBarTrailing { get; set; }

    /// <summary>Optional chrome/plugin-surface fingerprint supplied by hosts (e.g. Shell) so unrelated parent renders skip rebuilding Explorer.</summary>
    public int? TopBarChromeKey { get; set; }

    public Action? OnTopBarDragStart { get; set; }

    public Action? OnTopBarDoubleClick { get; set; }

    protected override void OnMount()
    {
        AwExplorerStyles.EnsureRegistered();
        _stageTransition = new AwProjectSwitchMotion.ContentEntranceTransition(
            () => _stageMotionRef.Current,
            () => Root,
            () => ClockOverride,
            () => AwProjectSwitchMotion.ResolveEffectiveMotionLevel(Root, MotionLevelOverride, ClockOverride));
        _lastProjectPath = State.ProjectPath;
        _lastActiveTabKey = ResolveActiveTabKey(State);
        _lastLanguage = AppLangResources.CurrentLanguage;
        _lastTabIndex = ResolveTabIndex(State, _lastActiveTabKey);
        SubscribeState(State);
    }

    protected override void OnUnmount()
    {
        _pendingStageMotionCheck = false;
        UnsubscribeState();
        _stageTransition?.Dispose();
        _stageTransition = null;
    }

    protected override Node Build()
    {
        AwExplorerStyles.EnsureRegistered();
        SubscribeState(State);

        var currentLang = AppLangResources.CurrentLanguage;
        if (!string.Equals(_lastLanguage, currentLang, StringComparison.OrdinalIgnoreCase))
        {
            _lastLanguage = currentLang;
            BumpAllTabVersions();
        }

        var activeTabKey = ResolveActiveTabKey(State);

        var root = new Div
        {
            Class = "octopus-explorer-root",
            Attributes =
            {
                ["data-slot"] = "explorer-panel-view",
                ["data-active-tab"] = activeTabKey,
            },
            Children = { BuildTabBar(activeTabKey) },
        };

        if (State.ShouldShowWorkspaceBanner)
        {
            root.Children.Add(BuildWorkspaceBanner());
        }

        root.Children.Add(new Div
        {
            Class = "octopus-explorer-stage",
            Attributes = { ["data-slot"] = "explorer-content-stage" },
            Children =
            {
                new Div
                {
                    Key = "explorer-stage-motion",
                    Ref = _stageMotionRef,
                    Class = "octopus-explorer-stage-motion",
                    Children =
                    {
                        new Div
                        {
                            Key = $"pane-{activeTabKey}",
                            Class = "octopus-explorer-stage-pane",
                            Children = { BuildActiveContent() },
                        },
                    },
                },
            },
        });

        return root;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwExplorerPanelView o
        && ReferenceEquals(State, o.State)
        && SwitchDirection == o.SwitchDirection
        && ReferenceEquals(ClockOverride, o.ClockOverride)
        && ReferenceEquals(MotionLevelOverride, o.MotionLevelOverride)
        && (TopBarChromeKey.HasValue && o.TopBarChromeKey.HasValue
            ? TopBarChromeKey.Value == o.TopBarChromeKey.Value
            : ReferenceEquals(TopBarTrailing, o.TopBarTrailing));

    protected override void AdoptProps(Component other)
    {
        var o = (AwExplorerPanelView)other;
        State = o.State;
        SwitchDirection = o.SwitchDirection;
        ClockOverride = o.ClockOverride;
        MotionLevelOverride = o.MotionLevelOverride;
        RenderPluginPanel = o.RenderPluginPanel;
        OnOpenFile = o.OnOpenFile;
        OnPreviewHtml = o.OnPreviewHtml;
        OnCopyFilePath = o.OnCopyFilePath;
        OnCopyRelativePath = o.OnCopyRelativePath;
        OnRevealFile = o.OnRevealFile;
        OnDragFileToSession = o.OnDragFileToSession;
        ResolveFileDecoration = o.ResolveFileDecoration;
        OnUploadDroppedFiles = o.OnUploadDroppedFiles;
        OnExpandDirectory = o.OnExpandDirectory;
        OnCreateFileRequested = o.OnCreateFileRequested;
        OnCreateFolderRequested = o.OnCreateFolderRequested;
        OnRenameNodeRequested = o.OnRenameNodeRequested;
        OnDeleteNodeRequested = o.OnDeleteNodeRequested;
        OnOpenExternalRequested = o.OnOpenExternalRequested;
        OnShowGitDiffRequested = o.OnShowGitDiffRequested;
        OnRefreshFiles = o.OnRefreshFiles;
        OnUploadFiles = o.OnUploadFiles;
        OnLocateActiveFile = o.OnLocateActiveFile;
        OnRevealProject = o.OnRevealProject;
        OnFetchBackWorkspace = o.OnFetchBackWorkspace;
        OnOpenGitDiff = o.OnOpenGitDiff;
        OnOpenGitSourceFile = o.OnOpenGitSourceFile;
        OnStageGitChange = o.OnStageGitChange;
        OnUnstageGitChange = o.OnUnstageGitChange;
        OnStageAllGitChanges = o.OnStageAllGitChanges;
        OnUnstageAllGitChanges = o.OnUnstageAllGitChanges;
        OnDiscardGitChange = o.OnDiscardGitChange;
        OnDiscardGitGroup = o.OnDiscardGitGroup;
        OnCommitGitRepository = o.OnCommitGitRepository;
        OnToggleGitAmend = o.OnToggleGitAmend;
        OnFetchGitRepository = o.OnFetchGitRepository;
        OnPullGitRepository = o.OnPullGitRepository;
        OnPushGitRepository = o.OnPushGitRepository;
        OnRefreshGitRepository = o.OnRefreshGitRepository;
        OnSwitchGitBranch = o.OnSwitchGitBranch;
        OnCreateGitBranch = o.OnCreateGitBranch;
        OnDeleteGitBranch = o.OnDeleteGitBranch;
        OnMergeGitBranch = o.OnMergeGitBranch;
        OnRebaseGitOnto = o.OnRebaseGitOnto;
        OnStashGitRepository = o.OnStashGitRepository;
        OnStashPopGitRepository = o.OnStashPopGitRepository;
        OnCreateGitPullRequest = o.OnCreateGitPullRequest;
        OnOpenGitPullRequest = o.OnOpenGitPullRequest;
        OnToggleGitBranchGraph = o.OnToggleGitBranchGraph;
        OnContinueGitOperation = o.OnContinueGitOperation;
        OnAbortGitOperation = o.OnAbortGitOperation;
        OnSkipGitOperation = o.OnSkipGitOperation;
        OnResolveGitConflictUseOurs = o.OnResolveGitConflictUseOurs;
        OnResolveGitConflictUseTheirs = o.OnResolveGitConflictUseTheirs;
        OnOpenGitThreeWayMerge = o.OnOpenGitThreeWayMerge;
        OnToggleCommitFiles = o.OnToggleCommitFiles;
        OnOpenCommitFileDiff = o.OnOpenCommitFileDiff;
        OnLoadMoreCommits = o.OnLoadMoreCommits;
        OnOpenSearchMatch = o.OnOpenSearchMatch;
        OnSearchSubmitted = o.OnSearchSubmitted;
        OnContentReplaceAll = o.OnContentReplaceAll;
        OnReplaceAllRequested = o.OnReplaceAllRequested;
        OnReplaceInFileRequested = o.OnReplaceInFileRequested;
        OnUndoReplaceRequested = o.OnUndoReplaceRequested;
        OnToggleTunnel = o.OnToggleTunnel;
        OnOpenTunnelPreview = o.OnOpenTunnelPreview;
        OnOpenTunnelInBrowser = o.OnOpenTunnelInBrowser;
        OnCopyTunnelAddress = o.OnCopyTunnelAddress;
        OnAddTunnel = o.OnAddTunnel;
        OnEditTunnel = o.OnEditTunnel;
        OnDeleteTunnel = o.OnDeleteTunnel;
        OnStartAllTunnels = o.OnStartAllTunnels;
        OnStopAllTunnels = o.OnStopAllTunnels;
        OnRefreshSessions = o.OnRefreshSessions;
        OnContinueSession = o.OnContinueSession;
        OnMigrateSession = o.OnMigrateSession;
        OnExportSession = o.OnExportSession;
        OnOpenCollabFanOut = o.OnOpenCollabFanOut;
        OnOpenCollabConvergence = o.OnOpenCollabConvergence;
        OnRefreshCollab = o.OnRefreshCollab;
        OnCollabApprovalDecision = o.OnCollabApprovalDecision;
        OnFocusCollabTask = o.OnFocusCollabTask;
        OnCancelCollabTask = o.OnCancelCollabTask;
        OnRefreshSchedules = o.OnRefreshSchedules;
        OnRunScheduleNow = o.OnRunScheduleNow;
        OnDeleteSchedule = o.OnDeleteSchedule;
        OnToggleScheduleEnabled = o.OnToggleScheduleEnabled;
        OnSaveSchedule = o.OnSaveSchedule;
        OnOpenScheduleRunSession = o.OnOpenScheduleRunSession;
        TopBarTrailing = o.TopBarTrailing;
        TopBarChromeKey = o.TopBarChromeKey;
        OnTopBarDragStart = o.OnTopBarDragStart;
        OnTopBarDoubleClick = o.OnTopBarDoubleClick;
        SubscribeState(State);
        CheckAndTriggerStageMotion();
    }

    private Node BuildTabBar(string activeTabKey)
    {
        var (inlinePlugins, overflowPlugins) = State.SplitPluginPanels();
        var tabItems = BuildTabItems(inlinePlugins);

        var stripGroup = new Div
        {
            Style = "display: flex; flex-direction: row; align-items: center; gap: 4px; min-width: 0; overflow: hidden;",
            Attributes = { ["data-window-region"] = "client" },
            OnPointerDown = e => e.StopPropagation(),
            Children = new NodeList
            {
                new AwExplorerTabStrip
                {
                    Items = tabItems,
                    ActiveKey = activeTabKey,
                    ClockOverride = ClockOverride,
                    MotionLevelOverride = MotionLevelOverride,
                },
            },
        };

        var leftOuterChildren = new NodeList { stripGroup };

        if (overflowPlugins.Count > 0)
        {
            var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            var overflowItems = new List<ArcMenuItem>();
            foreach (var plugin in overflowPlugins)
            {
                var panelId = plugin.Id;
                overflowItems.Add(new ArcMenuItem(
                    Id: $"select-{panelId}",
                    Label: plugin.Title,
                    Icon: ResolvePluginIcon(plugin.IconName),
                    OnClick: () => State.SelectPluginPanel(panelId)));
                overflowItems.Add(new ArcMenuItem(
                    Id: $"pin-first-{panelId}",
                    Label: isZh
                        ? $"置顶「{plugin.Title}」"
                        : $"Pin \"{plugin.Title}\" first",
                    Icon: ArcIcons.Pin,
                    OnClick: () => State.MovePluginPanel(panelId, 0)));
            }

            var overflowTip = AppLangResources.Get(AppLangResourceKind.ExplorerPluginOverflowTooltip);
            leftOuterChildren.Add(new Div
            {
                Style = "flex-shrink: 0;",
                Attributes =
                {
                    ["data-slot"] = "plugin-overflow-button",
                    ["data-overflow-count"] = overflowPlugins.Count.ToString(CultureInfo.InvariantCulture),
                    ["data-window-region"] = "client",
                    ["title"] = overflowTip,
                },
                OnPointerDown = e => e.StopPropagation(),
                Children =
                {
                    new DropdownMenu
                    {
                        Trigger = new Div
                        {
                            Class = "octopus-explorer-icon-btn",
                            Attributes =
                            {
                                ["aria-label"] = overflowTip,
                                ["title"] = overflowTip,
                            },
                            Children = new NodeList { new Icon { Document = ArcIcons.Ellipsis, Size = "14px" } },
                        },
                        Items = overflowItems,
                    },
                },
            });
        }

        var tabBarChildren = new NodeList
        {
            new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; gap: 4px; min-width: 0;",
                Attributes = { ["data-window-region"] = "client" },
                OnPointerDown = e => e.StopPropagation(),
                Children = leftOuterChildren,
            },
            new Div
            {
                Style = "flex: 1; height: 100%; min-width: 8px;",
                Attributes = { ["data-window-region"] = "caption" },
            },
        };

        if (TopBarTrailing is not null)
        {
            tabBarChildren.Add(new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; gap: 3px; flex-shrink: 0;",
                Attributes = { ["data-window-region"] = "client" },
                OnPointerDown = e => e.StopPropagation(),
                Children = { TopBarTrailing },
            });
        }

        return new Div
        {
            Class = "octopus-explorer-tabbar",
            Attributes =
            {
                ["data-slot"] = "explorer-tab-bar",
                ["data-window-region"] = "caption",
                ["data-inline-plugin-count"] = inlinePlugins.Count.ToString(CultureInfo.InvariantCulture),
                ["data-overflow-plugin-count"] = overflowPlugins.Count.ToString(CultureInfo.InvariantCulture),
            },
            OnPointerDown = e =>
            {
                if (e.Button == PointerButtons.Left)
                {
                    OnTopBarDragStart?.Invoke();
                }
            },
            OnDoubleTap = _ => OnTopBarDoubleClick?.Invoke(),
            Children = tabBarChildren,
        };
    }

    private List<AwExplorerTabItem> BuildTabItems(IReadOnlyList<AwPluginPanelTabDescriptor> inlinePlugins)
    {
        var items = new List<AwExplorerTabItem>(6 + inlinePlugins.Count)
        {
            new(
                Key: "files",
                Label: AppLangResources.Get(AppLangResourceKind.ExplorerTabFiles),
                Tooltip: AppLangResources.Get(AppLangResourceKind.ExplorerTabFiles),
                Icon: ArcIcons.FolderOpen,
                Slot: "explorer-tab-files",
                OnClick: () => State.SelectBuiltInTab(AwExplorerTabKind.Files)),
        };

        if (State.HasGitRepositories)
        {
            var gitCount = State.TotalGitChangeCount;
            items.Add(new AwExplorerTabItem(
                Key: "git",
                Label: AppLangResources.Get(AppLangResourceKind.ExplorerTabChanges),
                Tooltip: AppLangResources.Get(AppLangResourceKind.ExplorerTabGit),
                Icon: ArcIcons.GitBranch,
                Slot: "explorer-tab-git",
                BadgeCount: gitCount > 0 ? gitCount : null,
                OnClick: () => State.SelectBuiltInTab(AwExplorerTabKind.Git)));
        }

        items.Add(new AwExplorerTabItem(
            Key: "sessions",
            Label: AppLangResources.Get(AppLangResourceKind.ExplorerTabSessions),
            Tooltip: AppLangResources.Get(AppLangResourceKind.ExplorerTabSessions),
            Icon: AwExplorerIcons.History,
            Slot: "explorer-tab-sessions",
            OnClick: () => State.SelectBuiltInTab(AwExplorerTabKind.Sessions)));

        items.Add(new AwExplorerTabItem(
            Key: "collab",
            Label: AppLangResources.Get(AppLangResourceKind.ExplorerTabCollab),
            Tooltip: AppLangResources.Get(AppLangResourceKind.ExplorerTabCollabTip),
            Icon: ArcIcons.Activity,
            Slot: "explorer-tab-collab",
            OnClick: () => State.SelectBuiltInTab(AwExplorerTabKind.Collab)));

        items.Add(new AwExplorerTabItem(
            Key: "schedules",
            Label: AppLangResources.Get(AppLangResourceKind.ExplorerTabSchedules),
            Tooltip: AppLangResources.Get(AppLangResourceKind.ExplorerTabSchedulesTip),
            Icon: AwExplorerIcons.CalendarClock,
            Slot: "explorer-tab-schedules",
            OnClick: () => State.SelectBuiltInTab(AwExplorerTabKind.Schedules)));

        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        items.Add(new AwExplorerTabItem(
            Key: "runconfigs",
            Label: isZh ? "运行" : "Run",
            Tooltip: isZh ? "运行配置" : "Run Configurations",
            Icon: ArcIcons.Play,
            Slot: "explorer-tab-runconfigs",
            OnClick: () => State.SelectBuiltInTab(AwExplorerTabKind.RunConfigs)));

        if (State.Subagent.HasTarget)
        {
            items.Add(new AwExplorerTabItem(
                Key: "subagent",
                Label: AppLangResources.Get(AppLangResourceKind.ExplorerTabSubagent),
                Tooltip: State.Subagent.TabTooltip,
                Icon: AwExplorerIcons.GitFork,
                Slot: "explorer-tab-subagent",
                BadgeCount: State.Subagent.Siblings.Count > 1 ? State.Subagent.Siblings.Count : 0,
                OnClick: () => State.SelectBuiltInTab(AwExplorerTabKind.Subagent)));
        }

        if (State.ShowTunnelsTab || State.Tunnels.Count > 0)
        {
            items.Add(new AwExplorerTabItem(
                Key: "tunnels",
                Label: AppLangResources.Get(AppLangResourceKind.ExplorerTabTunnels),
                Tooltip: AppLangResources.Get(AppLangResourceKind.ExplorerTabTunnels),
                Icon: ArcIcons.Server,
                Slot: "explorer-tab-tunnels",
                OnClick: () => State.SelectBuiltInTab(AwExplorerTabKind.Tunnels)));
        }

        var totalOrderedPlugins = State.GetOrderedPluginPanels().Count;
        var isZhOrder = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        for (var i = 0; i < inlinePlugins.Count; i++)
        {
            var plugin = inlinePlugins[i];
            var panelId = plugin.Id;
            var currentIndex = i;
            var menuItems = new List<ArcMenuItem>();
            if (currentIndex > 0)
            {
                menuItems.Add(new ArcMenuItem(
                    Id: $"pin-first-{panelId}",
                    Label: isZhOrder ? "置顶此插件标签" : "Pin plugin tab first",
                    Icon: ArcIcons.Pin,
                    OnClick: () => State.MovePluginPanel(panelId, 0)));
                menuItems.Add(new ArcMenuItem(
                    Id: $"move-left-{panelId}",
                    Label: isZhOrder ? "向左移动" : "Move left",
                    Icon: ArcIcons.ChevronLeft,
                    OnClick: () => State.MovePluginPanel(panelId, currentIndex - 1)));
            }

            if (currentIndex + 1 < totalOrderedPlugins)
            {
                menuItems.Add(new ArcMenuItem(
                    Id: $"move-right-{panelId}",
                    Label: isZhOrder ? "向右移动" : "Move right",
                    Icon: ArcIcons.ChevronRight,
                    OnClick: () => State.MovePluginPanel(panelId, currentIndex + 1)));
            }

            items.Add(new AwExplorerTabItem(
                Key: $"plugin:{panelId}",
                Label: plugin.Title,
                Tooltip: plugin.Title,
                Icon: ResolvePluginIcon(plugin.IconName),
                Slot: "explorer-plugin-tab",
                PluginPanelId: panelId,
                OnClick: () => State.SelectPluginPanel(panelId),
                ContextMenuItems: menuItems.Count > 0 ? menuItems : null));
        }

        return items;
    }

    private static string ResolveActiveTabKey(AwExplorerPanelState state) =>
        state.ActiveTab == AwExplorerTabKind.Plugin
            ? $"plugin:{state.ActivePluginPanelId}"
            : state.ActiveTab.ToString().ToLowerInvariant();

    private static int ResolveTabIndex(AwExplorerPanelState state, string activeTabKey)
    {
        var idx = 0;
        if (string.Equals(activeTabKey, "files", StringComparison.Ordinal))
        {
            return idx;
        }

        idx++;
        if (state.HasGitRepositories)
        {
            if (string.Equals(activeTabKey, "git", StringComparison.Ordinal))
            {
                return idx;
            }

            idx++;
        }

        if (string.Equals(activeTabKey, "sessions", StringComparison.Ordinal))
        {
            return idx;
        }

        idx++;
        if (string.Equals(activeTabKey, "collab", StringComparison.Ordinal))
        {
            return idx;
        }

        idx++;
        if (string.Equals(activeTabKey, "schedules", StringComparison.Ordinal))
        {
            return idx;
        }

        idx++;
        if (string.Equals(activeTabKey, "runconfigs", StringComparison.Ordinal))
        {
            return idx;
        }

        idx++;
        if (state.Subagent.HasTarget)
        {
            if (string.Equals(activeTabKey, "subagent", StringComparison.Ordinal))
            {
                return idx;
            }

            idx++;
        }

        if (state.ShowTunnelsTab || state.Tunnels.Count > 0)
        {
            if (string.Equals(activeTabKey, "tunnels", StringComparison.Ordinal))
            {
                return idx;
            }

            idx++;
        }

        var (inlinePlugins, _) = state.SplitPluginPanels();
        for (var i = 0; i < inlinePlugins.Count; i++)
        {
            if (string.Equals(activeTabKey, $"plugin:{inlinePlugins[i].Id}", StringComparison.Ordinal))
            {
                return idx + i;
            }
        }

        return -1;
    }

    private void CheckAndTriggerStageMotion()
    {
        if (!IsMounted || _stageTransition is null)
        {
            return;
        }

        var nextPath = State.ProjectPath;
        var nextTabKey = ResolveActiveTabKey(State);
        var nextTabIndex = ResolveTabIndex(State, nextTabKey);

        var projectSwitched = !string.IsNullOrEmpty(_lastProjectPath)
            && !string.IsNullOrEmpty(nextPath)
            && !string.Equals(_lastProjectPath, nextPath, StringComparison.Ordinal);

        if (projectSwitched)
        {
            _lastProjectPath = nextPath;
            _lastActiveTabKey = nextTabKey;
            _lastTabIndex = nextTabIndex;
            _stageTransition.Play(SwitchDirection, AwProjectSwitchMotion.SidePanelEnterOffset, horizontal: false);
            return;
        }

        if (string.IsNullOrEmpty(nextPath) && !string.IsNullOrEmpty(_lastProjectPath))
        {
            _lastProjectPath = nextPath;
            _lastActiveTabKey = nextTabKey;
            _lastTabIndex = nextTabIndex;
            _stageTransition.CancelAndReset();
            return;
        }

        _lastProjectPath = nextPath;

        if (!string.Equals(_lastActiveTabKey, nextTabKey, StringComparison.Ordinal))
        {
            var prevIndex = _lastTabIndex;
            _lastActiveTabKey = nextTabKey;
            _lastTabIndex = nextTabIndex;

            var direction = prevIndex >= 0 && nextTabIndex >= 0 && nextTabIndex != prevIndex
                ? (nextTabIndex > prevIndex ? 1 : -1)
                : 1;
            _stageTransition.Play(direction, AwProjectSwitchMotion.TabStageEnterOffset, horizontal: true);
        }
        else
        {
            _lastTabIndex = nextTabIndex;
        }
    }

    private Node BuildWorkspaceBanner()
    {
        var bannerClass = State.IsCloudWorkspace
            ? "octopus-ws-banner cloud"
            : State.IsRemoteWorkspace
                ? "octopus-ws-banner peer"
                : "octopus-ws-banner";

        var bannerChildren = new NodeList();
        var showFetchBack = OnFetchBackWorkspace is not null && (State.IsWorktreeWorkspace || State.IsRemoteWorkspace);
        var fetchBackRendered = false;

        if (State.IsRemoteWorkspace && !string.IsNullOrWhiteSpace(State.RemoteHostLabel))
        {
            var hostRowChildren = new NodeList
            {
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 5px; flex: 1; min-width: 0;",
                    Children =
                    {
                        new Icon
                        {
                            Document = State.IsCloudWorkspace ? ArcIcons.Cloud : ArcIcons.Server,
                            Size = "12px",
                        },
                        new Span
                        {
                            Style = "font-size: var(--arc-type-xs, 11px); font-weight: 700; color: var(--arc-accent-strong); white-space: nowrap; overflow: hidden; text-overflow: ellipsis;",
                            Children = { new Text(State.RemoteHostLabel!) },
                        },
                    },
                },
            };

            if (showFetchBack)
            {
                hostRowChildren.Add(BuildFetchBackButton());
                fetchBackRendered = true;
            }

            bannerChildren.Add(new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; gap: 6px;",
                Children = hostRowChildren,
            });
        }

        if (!string.IsNullOrWhiteSpace(State.WorkspaceBranchBanner))
        {
            var branchRowChildren = new NodeList
            {
                new Div
                {
                    Style = "display: flex; flex-direction: row; align-items: center; gap: 5px; flex: 1; min-width: 0;",
                    Children =
                    {
                        new Icon { Document = ArcIcons.GitBranch, Size = "12px" },
                        new Span
                        {
                            Style = "font-size: var(--arc-type-xs, 11px); font-weight: 600; color: var(--arc-foreground); white-space: nowrap; overflow: hidden; text-overflow: ellipsis;",
                            Children = { new Text(State.WorkspaceBranchBanner!) },
                        },
                    },
                },
            };

            if (showFetchBack && !fetchBackRendered)
            {
                branchRowChildren.Add(BuildFetchBackButton());
                fetchBackRendered = true;
            }

            bannerChildren.Add(new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; justify-content: space-between; gap: 6px;",
                Children = branchRowChildren,
            });
        }
        else if (showFetchBack && !fetchBackRendered)
        {
            bannerChildren.Add(new Div
            {
                Style = "display: flex; flex-direction: row; align-items: center; justify-content: flex-end;",
                Children = { BuildFetchBackButton() },
            });
        }

        if (State.IsRemoteWorkspace && !string.IsNullOrWhiteSpace(State.ProjectPath))
        {
            bannerChildren.Add(new Span
            {
                Style = "font-family: var(--arc-font-mono); font-size: 10px; color: var(--arc-text-muted); white-space: nowrap; overflow: hidden; text-overflow: ellipsis;",
                Children = { new Text(State.ProjectPath) },
            });
        }

        return new Div
        {
            Class = bannerClass,
            Attributes =
            {
                ["data-slot"] = "explorer-workspace-banner",
                ["title"] = State.ProjectPath,
            },
            Children = bannerChildren,
        };
    }

    private Node BuildFetchBackButton()
    {
        var label = AppLangResources.Get(AppLangResourceKind.ExplorerFetchBackShort);
        return new ArcButton
        {
            Variant = ButtonVariant.Secondary,
            Size = ControlSize.Small,
            OnClick = _ => OnFetchBackWorkspace?.Invoke(),
            Rest = new AttributeDictionary
            {
                ["data-action"] = "explorer-fetch-back",
                ["title"] = label,
            },
            Children = new NodeList
            {
                new Icon { Document = ArcIcons.Download, Size = "11px" },
                new Span { Style = "margin-left: 3px; font-size: 10.5px;", Children = { new Text(label) } },
            },
        };
    }

    private Node BuildActiveContent()
    {
        var effectiveReplaceAll = OnReplaceAllRequested ?? OnContentReplaceAll;

        return State.ActiveTab switch
        {
            AwExplorerTabKind.Files => new AwFileTreeView
            {
                RenderVersion = _filesVersion,
                RootNodes = State.RootFiles,
                NameSearchResults = State.CanSearchLocalFiles && OnSearchSubmitted is not null ? State.NameSearchResults : null,
                ProjectName = State.ResolvedProjectName,
                ProjectPath = State.ProjectPath,
                IsGitRepository = State.HasGitRepositories,
                IsLoading = State.IsLoadingFiles,
                IsSearching = State.IsSearching,
                ShowGitStatus = State.ShowGitStatus,
                ShowHiddenFiles = State.ShowHiddenFiles,
                CanLocateActiveFile = !string.IsNullOrWhiteSpace(State.SelectedFilePath) || OnLocateActiveFile is not null,
                SearchMode = State.SearchMode,
                FilterText = State.FileFilterText,
                ContentQuery = State.SearchQuery,
                ContentIncludeGlob = State.SearchIncludeGlob,
                ContentExcludeGlob = State.SearchExcludeGlob,
                ContentReplaceText = State.SearchReplaceText,
                ContentCaseSensitive = State.SearchCaseSensitive,
                ContentWholeWord = State.SearchWholeWord,
                ContentUseRegex = State.SearchUseRegex,
                ShowContentFilters = State.ShowSearchFilters,
                ShowContentReplace = State.ShowSearchReplace,
                ContentResults = State.SearchResults,
                ContentSearchError = State.SearchError,
                IsContentSearchTruncated = State.IsSearchTruncated,
                CanUndoLastReplace = State.CanUndoLastReplace,
                LastReplaceSummary = State.LastReplaceSummary,
                SelectedPath = State.SelectedFilePath,
                OnSearchModeChanged = mode => State.SearchMode = mode,
                OnToggleGitStatus = show => State.ShowGitStatus = show,
                OnToggleHiddenFiles = show => State.ShowHiddenFiles = show,
                OnUploadFiles = OnUploadFiles,
                OnLocateActiveFile = OnLocateActiveFile,
                OnRevealProject = OnRevealProject,
                OnFilterChanged = query =>
                {
                    State.FileFilterText = query;
                    if (State.CanSearchLocalFiles) OnSearchSubmitted?.Invoke(query);
                },
                OnContentQueryChanged = v => State.SearchQuery = v,
                OnContentIncludeGlobChanged = v => State.SearchIncludeGlob = v,
                OnContentExcludeGlobChanged = v => State.SearchExcludeGlob = v,
                OnContentReplaceTextChanged = v => State.SearchReplaceText = v,
                OnContentShowFiltersChanged = v => State.ShowSearchFilters = v,
                OnContentShowReplaceChanged = v => State.ShowSearchReplace = v,
                OnContentCaseSensitiveChanged = v => State.SearchCaseSensitive = v,
                OnContentWholeWordChanged = v => State.SearchWholeWord = v,
                OnContentUseRegexChanged = v => State.SearchUseRegex = v,
                OnContentSearchSubmitted = OnSearchSubmitted,
                OnContentReplaceAllRequested = effectiveReplaceAll,
                OnContentReplaceInFileRequested = OnReplaceInFileRequested,
                OnContentUndoReplaceRequested = OnUndoReplaceRequested,
                OnContentMatchClicked = OnOpenSearchMatch,
                OnExpandDirectory = OnExpandDirectory,
                OnCreateFileRequested = OnCreateFileRequested,
                OnCreateFolderRequested = OnCreateFolderRequested,
                OnRenameNodeRequested = OnRenameNodeRequested,
                OnDeleteNodeRequested = OnDeleteNodeRequested,
                OnOpenExternalRequested = OnOpenExternalRequested,
                OnShowGitDiffRequested = OnShowGitDiffRequested,
                OnNodeSelected = n => State.SelectedFilePath = n.FullPath,
                OnOpenFile = OnOpenFile,
                OnPreviewHtml = OnPreviewHtml,
                OnCopyPath = OnCopyFilePath,
                OnCopyRelativePath = OnCopyRelativePath,
                OnRevealInFileManager = OnRevealFile,
                OnDragToSession = OnDragFileToSession,
                ResolveFileDecoration = ResolveFileDecoration,
                OnUploadDroppedFiles = OnUploadDroppedFiles,
                OnRefresh = OnRefreshFiles,
                OnCollapseAll = () =>
                {
                    State.CollapseAllFolders();
                    _filesVersion++;
                    Invalidate();
                },
            },
            AwExplorerTabKind.Git => new AwGitRepositoriesView
            {
                RenderVersion = _gitVersion,
                Repositories = State.GitRepositories,
                IsLoading = State.IsLoadingGit,
                OnOpenDiff = OnOpenGitDiff,
                OnOpenSourceFile = OnOpenGitSourceFile,
                OnStageChange = OnStageGitChange,
                OnUnstageChange = OnUnstageGitChange,
                OnStageAll = OnStageAllGitChanges,
                OnUnstageAll = OnUnstageAllGitChanges,
                OnDiscardChange = OnDiscardGitChange,
                OnDiscardGroup = OnDiscardGitGroup,
                OnCommitRequested = OnCommitGitRepository,
                OnToggleAmend = OnToggleGitAmend,
                OnFetchRepository = OnFetchGitRepository,
                OnPullRepository = OnPullGitRepository,
                OnPushRepository = OnPushGitRepository,
                OnRefreshRepository = OnRefreshGitRepository,
                OnSwitchBranch = OnSwitchGitBranch,
                OnCreateBranch = OnCreateGitBranch,
                OnDeleteBranch = OnDeleteGitBranch,
                OnMergeBranch = OnMergeGitBranch,
                OnRebaseOnto = OnRebaseGitOnto,
                OnStash = OnStashGitRepository,
                OnStashPop = OnStashPopGitRepository,
                OnCreatePullRequest = OnCreateGitPullRequest,
                OnOpenPullRequest = OnOpenGitPullRequest,
                OnToggleBranchGraph = OnToggleGitBranchGraph,
                OnContinueOperation = OnContinueGitOperation,
                OnAbortOperation = OnAbortGitOperation,
                OnSkipOperation = OnSkipGitOperation,
                OnResolveConflictUseOurs = OnResolveGitConflictUseOurs,
                OnResolveConflictUseTheirs = OnResolveGitConflictUseTheirs,
                OnOpenThreeWayMerge = OnOpenGitThreeWayMerge,
                OnToggleCommitFiles = OnToggleCommitFiles,
                OnOpenCommitFileDiff = OnOpenCommitFileDiff,
                OnLoadMoreCommits = OnLoadMoreCommits,
            },
            AwExplorerTabKind.Sessions => new AwSessionsPanelView
            {
                RenderVersion = _sessionsVersion,
                State = State.Sessions,
                WorkspaceFilter = State.SessionWorkspaceFilter,
                AvailableWorkspaces = State.AvailableSessionWorkspaces,
                OnWorkspaceFilterChanged = ws => State.SessionWorkspaceFilter = ws,
                OnRefresh = OnRefreshSessions,
                OnContinueSession = OnContinueSession,
                OnMigrateSession = OnMigrateSession,
                OnExportSession = OnExportSession,
            },
            AwExplorerTabKind.Collab => new AwCollabPanelView
            {
                RenderVersion = _collabVersion,
                State = State.Collab,
                OnOpenFanOut = OnOpenCollabFanOut,
                OnOpenConvergence = OnOpenCollabConvergence,
                OnRefresh = OnRefreshCollab,
                OnApprovalDecision = OnCollabApprovalDecision,
                OnFocusTask = OnFocusCollabTask,
                OnCancelTask = OnCancelCollabTask,
            },
            AwExplorerTabKind.Schedules => new AwSchedulesPanelView
            {
                RenderVersion = _schedulesVersion,
                State = State.Schedules,
                OnRefresh = OnRefreshSchedules,
                OnRunNow = OnRunScheduleNow,
                OnDelete = OnDeleteSchedule,
                OnToggleEnabled = OnToggleScheduleEnabled,
                OnSaveSchedule = OnSaveSchedule,
                OnOpenRunSession = OnOpenScheduleRunSession,
            },
            AwExplorerTabKind.Search => new AwSearchPanelView
            {
                RenderVersion = _searchVersion,
                Query = State.SearchQuery,
                IncludeGlob = State.SearchIncludeGlob,
                ExcludeGlob = State.SearchExcludeGlob,
                ReplaceText = State.SearchReplaceText,
                ShowFilters = State.ShowSearchFilters,
                ShowReplace = State.ShowSearchReplace,
                CaseSensitive = State.SearchCaseSensitive,
                WholeWord = State.SearchWholeWord,
                UseRegex = State.SearchUseRegex,
                IsSearching = State.IsSearching,
                SearchError = State.SearchError,
                IsSearchTruncated = State.IsSearchTruncated,
                CanUndoLastReplace = State.CanUndoLastReplace,
                LastReplaceSummary = State.LastReplaceSummary,
                Results = State.SearchResults,
                OnQueryChanged = v => State.SearchQuery = v,
                OnIncludeGlobChanged = v => State.SearchIncludeGlob = v,
                OnExcludeGlobChanged = v => State.SearchExcludeGlob = v,
                OnReplaceTextChanged = v => State.SearchReplaceText = v,
                OnShowFiltersChanged = v => State.ShowSearchFilters = v,
                OnShowReplaceChanged = v => State.ShowSearchReplace = v,
                OnCaseSensitiveChanged = v => State.SearchCaseSensitive = v,
                OnWholeWordChanged = v => State.SearchWholeWord = v,
                OnUseRegexChanged = v => State.SearchUseRegex = v,
                OnSearchSubmitted = OnSearchSubmitted,
                OnReplaceAllRequested = effectiveReplaceAll,
                OnReplaceInFileRequested = OnReplaceInFileRequested,
                OnUndoReplaceRequested = OnUndoReplaceRequested,
                OnMatchClicked = OnOpenSearchMatch,
            },
            AwExplorerTabKind.Tunnels => new AwTunnelsPanelView
            {
                RenderVersion = _tunnelsVersion,
                Tunnels = State.Tunnels,
                OnToggleTunnel = OnToggleTunnel,
                Host = State.SshHost,
                OnOpenPreviewUrl = OnOpenTunnelPreview,
                OnOpenInBrowser = OnOpenTunnelInBrowser,
                OnCopyAddress = OnCopyTunnelAddress,
                OnAddTunnel = OnAddTunnel,
                OnEditTunnel = OnEditTunnel,
                OnDeleteTunnel = OnDeleteTunnel,
                OnStartAllTunnels = OnStartAllTunnels,
                OnStopAllTunnels = OnStopAllTunnels,
            },
            AwExplorerTabKind.RunConfigs => new AwRunConfigsView
            {
                State = State.RunConfigs,
            },
            AwExplorerTabKind.Subagent => new AwSubagentPanelView
            {
                State = State.Subagent,
            },
            AwExplorerTabKind.Plugin => BuildPluginPanelContent(),
            _ => new EmptyState { Icon = ArcIcons.Folder, Description = "Select a tab." },
        };
    }

    private Node BuildPluginPanelContent()
    {
        if (!string.IsNullOrWhiteSpace(State.ActivePluginPanelId)
            && RenderPluginPanel?.Invoke(State.ActivePluginPanelId!) is { } panelNode)
        {
            return new Div
            {
                Attributes =
                {
                    ["data-slot"] = "explorer-plugin-panel-slot",
                    ["data-plugin-panel-id"] = State.ActivePluginPanelId!,
                },
                Style = "display: flex; flex: 1; min-height: 0; width: 100%;",
                Children = { panelNode },
            };
        }

        return new EmptyState
        {
            Icon = AwExplorerIcons.Blocks,
            Title = "Plugin Panel",
            Description = State.ActivePluginPanelId ?? "No plugin panel selected.",
        };
    }

    private static SvgDocument ResolvePluginIcon(string? iconName) => iconName?.Trim().ToLowerInvariant() switch
    {
        "activity" => ArcIcons.Activity,
        "bar-chart" or "chartbar" => ArcIcons.ChartBar,
        "line-chart" or "chartline" => ArcIcons.ChartLine,
        "blocks" => AwExplorerIcons.Blocks,
        "bug" => ArcIcons.Bug,
        "cpu" => ArcIcons.Cpu,
        "database" => ArcIcons.Database,
        "globe" => ArcIcons.Globe,
        "layers" => ArcIcons.Layers,
        "sparkles" => ArcIcons.Sparkles,
        "terminal" => ArcIcons.Terminal,
        "wrench" => ArcIcons.Wrench,
        _ => AwExplorerIcons.Blocks,
    };

    private void BumpAllTabVersions()
    {
        _filesVersion++;
        _gitVersion++;
        _sessionsVersion++;
        _collabVersion++;
        _schedulesVersion++;
        _searchVersion++;
        _tunnelsVersion++;
    }

    private void HandleExplorerStatePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        var isMotionProperty = e.PropertyName is nameof(AwExplorerPanelState.ProjectPath)
            or nameof(AwExplorerPanelState.ActiveTab)
            or nameof(AwExplorerPanelState.ActivePluginPanelId);

        if (_subscribedState?.IsBatchUpdating == true)
        {
            if (isMotionProperty)
            {
                _pendingStageMotionCheck = true;
            }

            return;
        }

        if (isMotionProperty)
        {
            CheckAndTriggerStageMotion();
        }

        switch (e.PropertyName)
        {
            case null or "" or nameof(AwExplorerPanelState.ProjectPath):
                BumpAllTabVersions();
                break;
            case nameof(AwExplorerPanelState.IsLoadingGit):
                _gitVersion++;
                break;
            case nameof(AwExplorerPanelState.SessionWorkspaceFilter):
                _sessionsVersion++;
                break;
            case nameof(AwExplorerPanelState.ShowTunnelsTab):
                _tunnelsVersion++;
                break;
            case nameof(AwExplorerPanelState.ActiveTab)
                or nameof(AwExplorerPanelState.ActivePluginPanelId)
                or nameof(AwExplorerPanelState.AvailableTabBarWidth)
                or nameof(AwExplorerPanelState.SavedPluginOrder)
                or nameof(AwExplorerPanelState.WorkspaceBranchBanner)
                or nameof(AwExplorerPanelState.IsWorktreeWorkspace)
                or nameof(AwExplorerPanelState.IsRemoteWorkspace)
                or nameof(AwExplorerPanelState.IsCloudWorkspace)
                or nameof(AwExplorerPanelState.RemoteHostLabel):
                break;
            case nameof(AwExplorerPanelState.SearchQuery)
                or nameof(AwExplorerPanelState.SearchIncludeGlob)
                or nameof(AwExplorerPanelState.SearchExcludeGlob)
                or nameof(AwExplorerPanelState.SearchReplaceText)
                or nameof(AwExplorerPanelState.ShowSearchFilters)
                or nameof(AwExplorerPanelState.ShowSearchReplace)
                or nameof(AwExplorerPanelState.SearchCaseSensitive)
                or nameof(AwExplorerPanelState.SearchWholeWord)
                or nameof(AwExplorerPanelState.SearchUseRegex)
                or nameof(AwExplorerPanelState.IsSearching)
                or nameof(AwExplorerPanelState.SearchError)
                or nameof(AwExplorerPanelState.IsSearchTruncated)
                or nameof(AwExplorerPanelState.CanUndoLastReplace)
                or nameof(AwExplorerPanelState.LastReplaceSummary):
                _filesVersion++;
                _searchVersion++;
                break;
            case nameof(AwExplorerPanelState.ProjectName)
                or nameof(AwExplorerPanelState.SearchMode)
                or nameof(AwExplorerPanelState.ShowGitStatus)
                or nameof(AwExplorerPanelState.ShowHiddenFiles)
                or nameof(AwExplorerPanelState.FileFilterText)
                or nameof(AwExplorerPanelState.SelectedFilePath)
                or nameof(AwExplorerPanelState.IsLoadingFiles)
                or nameof(AwExplorerPanelState.RootFiles)
                or nameof(AwExplorerPanelState.NameSearchResults):
                _filesVersion++;
                break;
            default:
                BumpAllTabVersions();
                break;
        }

        Invalidate();
    }

    private void HandleFilesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_subscribedState?.IsBatchUpdating == true)
        {
            return;
        }

        _filesVersion++;
        Invalidate();
    }

    private void HandleSearchResultsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_subscribedState?.IsBatchUpdating == true)
        {
            return;
        }

        _filesVersion++;
        _searchVersion++;
        Invalidate();
    }

    private void HandleGitRepositoriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_subscribedState?.IsBatchUpdating == true)
        {
            return;
        }

        SyncGitRepositorySubscriptions();
        _gitVersion++;
        _filesVersion++;
        Invalidate();
    }

    private void HandleGitRepoPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_subscribedState?.IsBatchUpdating == true)
        {
            return;
        }

        _gitVersion++;
        _filesVersion++;
        Invalidate();
    }

    private void HandleGitRepoCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_subscribedState?.IsBatchUpdating == true)
        {
            return;
        }

        _gitVersion++;
        _filesVersion++;
        Invalidate();
    }

    private void HandleTunnelsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_subscribedState?.IsBatchUpdating == true)
        {
            return;
        }

        SyncTunnelSubscriptions();
        _tunnelsVersion++;
        Invalidate();
    }

    private void HandleTunnelRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_subscribedState?.IsBatchUpdating == true)
        {
            return;
        }

        _tunnelsVersion++;
        Invalidate();
    }

    private void HandlePluginPanelsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_subscribedState?.IsBatchUpdating == true)
        {
            return;
        }

        Invalidate();
    }

    private void HandleSessionsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_subscribedState?.IsBatchUpdating == true)
        {
            return;
        }

        _sessionsVersion++;
        Invalidate();
    }

    private void HandleSessionsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_subscribedState?.IsBatchUpdating == true)
        {
            return;
        }

        _sessionsVersion++;
        Invalidate();
    }

    private void HandleCollabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_subscribedState?.IsBatchUpdating == true)
        {
            return;
        }

        _collabVersion++;
        Invalidate();
    }

    private void HandleCollabCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_subscribedState?.IsBatchUpdating == true)
        {
            return;
        }

        _collabVersion++;
        Invalidate();
    }

    private void HandleSchedulesPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_subscribedState?.IsBatchUpdating == true)
        {
            return;
        }

        _schedulesVersion++;
        Invalidate();
    }

    private void HandleSchedulesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_subscribedState?.IsBatchUpdating == true)
        {
            return;
        }

        _schedulesVersion++;
        Invalidate();
    }

    private void HandleBatchCommitted(object? sender, EventArgs e)
    {
        SyncGitRepositorySubscriptions();
        SyncTunnelSubscriptions();
        if (_pendingStageMotionCheck)
        {
            _pendingStageMotionCheck = false;
            CheckAndTriggerStageMotion();
        }

        BumpAllTabVersions();
        Invalidate();
    }

    private void SyncGitRepositorySubscriptions()
    {
        foreach (var repo in _subscribedRepos)
        {
            repo.PropertyChanged -= HandleGitRepoPropertyChanged;
            repo.StagedChanges.CollectionChanged -= HandleGitRepoCollectionChanged;
            repo.UnstagedChanges.CollectionChanged -= HandleGitRepoCollectionChanged;
            repo.CommitEntries.CollectionChanged -= HandleGitRepoCollectionChanged;
            repo.BranchGraphCommits.CollectionChanged -= HandleGitRepoCollectionChanged;
        }

        _subscribedRepos.Clear();
        if (_subscribedState is null)
        {
            return;
        }

        foreach (var repo in _subscribedState.GitRepositories)
        {
            repo.PropertyChanged += HandleGitRepoPropertyChanged;
            repo.StagedChanges.CollectionChanged += HandleGitRepoCollectionChanged;
            repo.UnstagedChanges.CollectionChanged += HandleGitRepoCollectionChanged;
            repo.CommitEntries.CollectionChanged += HandleGitRepoCollectionChanged;
            repo.BranchGraphCommits.CollectionChanged += HandleGitRepoCollectionChanged;
            _subscribedRepos.Add(repo);
        }
    }

    private void SyncTunnelSubscriptions()
    {
        foreach (var tunnel in _subscribedTunnels)
        {
            tunnel.PropertyChanged -= HandleTunnelRowPropertyChanged;
        }

        _subscribedTunnels.Clear();
        if (_subscribedState is null)
        {
            return;
        }

        foreach (var tunnel in _subscribedState.Tunnels)
        {
            tunnel.PropertyChanged += HandleTunnelRowPropertyChanged;
            _subscribedTunnels.Add(tunnel);
        }
    }

    private void SubscribeState(AwExplorerPanelState target)
    {
        if (ReferenceEquals(_subscribedState, target))
        {
            return;
        }

        UnsubscribeState();
        _subscribedState = target;
        _subscribedState.PropertyChanged += HandleExplorerStatePropertyChanged;
        _subscribedState.BatchCommitted += HandleBatchCommitted;
        _subscribedState.RootFiles.CollectionChanged += HandleFilesCollectionChanged;
        _subscribedState.GitRepositories.CollectionChanged += HandleGitRepositoriesChanged;
        _subscribedState.SearchResults.CollectionChanged += HandleSearchResultsChanged;
        _subscribedState.Tunnels.CollectionChanged += HandleTunnelsChanged;
        _subscribedState.PluginPanels.CollectionChanged += HandlePluginPanelsChanged;
        _subscribedState.Sessions.PropertyChanged += HandleSessionsPropertyChanged;
        _subscribedState.Sessions.Agents.CollectionChanged += HandleSessionsCollectionChanged;
        _subscribedState.Sessions.QuietAgents.CollectionChanged += HandleSessionsCollectionChanged;
        _subscribedState.AvailableSessionWorkspaces.CollectionChanged += HandleSessionsCollectionChanged;
        _subscribedState.Collab.PropertyChanged += HandleCollabPropertyChanged;
        _subscribedState.Collab.PendingApprovals.CollectionChanged += HandleCollabCollectionChanged;
        _subscribedState.Collab.Batches.CollectionChanged += HandleCollabCollectionChanged;
        _subscribedState.Collab.StandaloneTasks.CollectionChanged += HandleCollabCollectionChanged;
        _subscribedState.Collab.LedgerEntries.CollectionChanged += HandleCollabCollectionChanged;
        _subscribedState.Schedules.PropertyChanged += HandleSchedulesPropertyChanged;
        _subscribedState.Schedules.Schedules.CollectionChanged += HandleSchedulesCollectionChanged;
        SyncGitRepositorySubscriptions();
        SyncTunnelSubscriptions();
        BumpAllTabVersions();
    }

    private void UnsubscribeState()
    {
        if (_subscribedState is null)
        {
            return;
        }

        _subscribedState.PropertyChanged -= HandleExplorerStatePropertyChanged;
        _subscribedState.BatchCommitted -= HandleBatchCommitted;
        _subscribedState.RootFiles.CollectionChanged -= HandleFilesCollectionChanged;
        _subscribedState.GitRepositories.CollectionChanged -= HandleGitRepositoriesChanged;
        _subscribedState.SearchResults.CollectionChanged -= HandleSearchResultsChanged;
        _subscribedState.Tunnels.CollectionChanged -= HandleTunnelsChanged;
        _subscribedState.PluginPanels.CollectionChanged -= HandlePluginPanelsChanged;
        _subscribedState.Sessions.PropertyChanged -= HandleSessionsPropertyChanged;
        _subscribedState.Sessions.Agents.CollectionChanged -= HandleSessionsCollectionChanged;
        _subscribedState.Sessions.QuietAgents.CollectionChanged -= HandleSessionsCollectionChanged;
        _subscribedState.AvailableSessionWorkspaces.CollectionChanged -= HandleSessionsCollectionChanged;
        _subscribedState.Collab.PropertyChanged -= HandleCollabPropertyChanged;
        _subscribedState.Collab.PendingApprovals.CollectionChanged -= HandleCollabCollectionChanged;
        _subscribedState.Collab.Batches.CollectionChanged -= HandleCollabCollectionChanged;
        _subscribedState.Collab.StandaloneTasks.CollectionChanged -= HandleCollabCollectionChanged;
        _subscribedState.Collab.LedgerEntries.CollectionChanged -= HandleCollabCollectionChanged;
        _subscribedState.Schedules.PropertyChanged -= HandleSchedulesPropertyChanged;
        _subscribedState.Schedules.Schedules.CollectionChanged -= HandleSchedulesCollectionChanged;
        _subscribedState = null;
        SyncGitRepositorySubscriptions();
        SyncTunnelSubscriptions();
    }
}
