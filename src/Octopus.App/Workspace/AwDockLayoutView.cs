using System.Globalization;
using AwA.Arc;
using AwA.Arc.Dock;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Shell;
using Octopus.Core.Common;

namespace Octopus.App.Workspace;

/// <summary>
/// 1:1 Avalonia-parity multi-group dock layout view backed by <see cref="DockWorkspace"/> / <see cref="DockSplit"/> /
/// <see cref="DockGroup"/> / <see cref="DockPane"/>.
/// The top tab strip reaches the window's top edge directly (<c>var(--octopus-top-row-height, 34px)</c>) with flat
/// inactive tabs, subtly raised rounded active tabs with inline close (<c>×</c>), an inline <c>+</c> launcher button
/// right after the last tab, draggable caption space, per-group <c>...</c> split/close menu, live tab drag-and-drop
/// reorder/cross-group dock/edge split overlays, and optional <see cref="TopLeading"/> / <see cref="TopTrailing"/>
/// chrome slots for collapsed-sidebar lead capsule and toolbar controls.
/// </summary>
public sealed class AwDockLayoutView : Component
{
    /// <summary>Pointer travel distance in pixels before a tab press enters active drag mode.</summary>
    public const double DragThreshold = 6.0;

    /// <summary>Maximum number of recently active panes kept mounted (hidden via <c>display: none</c>) per dock group for instant tab switching without LRU thrashing across 7-8 active agents.</summary>
    public const int MaxWarmMountedPanesPerGroup = 8;

    /// <summary>Horizontal breathing room (px) kept around a newly revealed tab so it clears the edge fade masks.</summary>
    public const double TabRevealEdgePadding = 24.0;

    private const float TabFadeMaskWidthPx = 22f;

    private static readonly ScrollAnimation TabRevealAnimation = new()
    {
        Duration = TimeSpan.FromMilliseconds(160),
        Easing = ScrollEasing.EaseOut,
    };

    private readonly Ref<Element> _layoutRootRef = new();
    private readonly Ref<Element> _tabListSearchRef = new();
    private readonly Dictionary<string, Ref<Element>> _groupStripRefs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Ref<Element>> _groupBodyRefs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Ref<Element>> _tabRefs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GroupTabStripState> _groupStripStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _warmPaneOrderByGroup = new(StringComparer.Ordinal);
    private readonly HashSet<string> _liveGroupsScratch = new(StringComparer.Ordinal);
    private readonly HashSet<string> _livePanesScratch = new(StringComparer.Ordinal);
    private readonly HashSet<string> _groupPaneIdsScratch = new(StringComparer.Ordinal);
    private readonly HashSet<string> _warmSetScratch = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _panesByGroupScratch = new(StringComparer.Ordinal);

    private UIRoot? _subscribedRoot;
    private string? _openMenuGroupId;
    private string? _openTabListGroupId;
    private string _tabListFilter = string.Empty;
    private int _tabListHighlightIndex;
    private bool _focusTabListSearchOnNextLayout;
    private DockSplit? _draggingSplit;
    private int _draggingIndex;
    private double _dragLastCoord;
    private long _lastCaptionDownMs;
    private int _renderVersion;
    private int _suppressWorkspaceBumpDepth;
    private bool _workspaceBumpPending;
    private string? _lastActiveChangedPaneId;

    // Tab drag-and-drop state
    private DockPane? _pendingDragPane;
    private DockGroup? _pendingDragGroup;
    private long _dragPointerId;
    private double _dragStartX;
    private double _dragStartY;
    private double _dragPointerX;
    private double _dragPointerY;
    private bool _isDraggingTab;
    private bool _suppressNextTabClick;
    private string? _dropStripGroupId;
    private int _dropStripInsertIndex;
    private double _dropStripLineX;
    private string? _dropBodyGroupId;
    private DockDropZone? _dropBodyZone;

    public DockWorkspace? Workspace { get; set; }

    public Node? TopLeading { get; set; }

    public Node? TopTrailing { get; set; }

    /// <summary>Optional chrome-state fingerprint supplied by hosts (e.g. Shell) so unrelated parent renders skip rebuilding the dock.</summary>
    public int? TopBarChromeKey { get; set; }

    /// <summary>Optional dock-mutation version supplied by <see cref="AwWorkspaceView"/> so pane-content swaps (e.g. detach/reattach) rebuild cleanly.</summary>
    public int DockVersion { get; set; }

    /// <summary>Optional pane ID requested to scroll into view (e.g. re-clicking an already-active sidebar session).</summary>
    public string? RevealPaneId { get; set; }

    /// <summary>Monotonically incremented counter accompanying <see cref="RevealPaneId"/>.</summary>
    public int RevealVersion { get; set; }

    public Node? EmptyContent { get; set; }

    public Action<DockPane>? OnActivatePane { get; set; }

    public Action<DockPane>? OnHydratePane { get; set; }

    public Action<DockPane>? OnClosePane { get; set; }

    public Action<DockPane>? OnDetachTabRequested { get; set; }

    public Action<DockGroup, double>? OnAddTabRequested { get; set; }

    public Action<DockGroup>? OnSplitRight { get; set; }

    public Action<DockGroup>? OnSplitDown { get; set; }

    public Action<DockPane>? OnSplitPaneLeft { get; set; }

    public Action<DockPane>? OnSplitPaneRight { get; set; }

    public Action<DockPane>? OnSplitPaneUp { get; set; }

    public Action<DockPane>? OnSplitPaneDown { get; set; }

    public Action<DockPane, string>? OnRenamePane { get; set; }

    public Action<DockPane>? OnOpenPaneExternal { get; set; }

    public Action<DockPane>? OnRevealPaneFile { get; set; }

    public Action<DockPane>? OnCopyPanePath { get; set; }

    public Func<DockPane, bool>? IsPaneFileTab { get; set; }

    public Func<DockPane, bool>? IsPaneDetached { get; set; }

    private string? _renamingPaneId;
    private string _renameDraft = "";

    public Action<DockPane>? OnCloseOtherTabs { get; set; }

    public Action<DockGroup>? OnCloseOtherPanes { get; set; }

    public Action<DockGroup>? OnCloseAllPanes { get; set; }

    public Func<DockPane, bool>? IsPaneActiveIndicator { get; set; }

    public Action? OnDragStart { get; set; }

    public Action? OnTitleDoubleClick { get; set; }

    public bool IsDraggingTab => _isDraggingTab;

    public DockPane? DraggingPane => _isDraggingTab ? _pendingDragPane : null;

    public DockDropZone? ActiveDropZone => _dropBodyZone;

    /// <summary>
    /// Computes the horizontal scroll offset required to keep a tab fully visible inside its strip viewport
    /// with <paramref name="edgePadding"/> px of clearance from the left/right fade masks.
    /// Returns <paramref name="currentOffsetX"/> unchanged when the tab is already within the safe visible region.
    /// </summary>
    public static double ComputeScrollOffsetToRevealTab(
        double currentOffsetX,
        double maxOffsetX,
        double viewportLeft,
        double viewportRight,
        double tabLeft,
        double tabRight,
        double edgePadding = TabRevealEdgePadding)
    {
        var viewportWidth = viewportRight - viewportLeft;
        var tabWidth = tabRight - tabLeft;
        if (maxOffsetX <= 0.5 || viewportWidth <= 0.0 || tabWidth <= 0.0)
        {
            return 0.0;
        }

        var contentTabLeft = currentOffsetX + (tabLeft - viewportLeft);
        var contentTabRight = currentOffsetX + (tabRight - viewportLeft);
        if (tabWidth >= viewportWidth)
        {
            return Math.Clamp(contentTabLeft, 0.0, maxOffsetX);
        }

        var pad = Math.Min(Math.Max(0.0, edgePadding), (viewportWidth - tabWidth) * 0.5);
        var safeLeft = currentOffsetX + pad;
        var safeRight = currentOffsetX + viewportWidth - pad;

        var target = currentOffsetX;
        if (contentTabLeft < safeLeft)
        {
            target = contentTabLeft - pad;
        }
        else if (contentTabRight > safeRight)
        {
            target = contentTabRight - viewportWidth + pad;
        }

        return Math.Clamp(target, 0.0, maxOffsetX);
    }

    /// <summary>Returns the current horizontal scroll offset (px) for the specified dock group's tab strip.</summary>
    public double GetGroupTabScrollOffsetX(string groupId) =>
        _groupStripStates.TryGetValue(groupId, out var state) ? state.ScrollController.OffsetX : 0.0;

    /// <summary>Returns <see langword="true"/> when the specified dock group's tab strip currently overflows its viewport.</summary>
    public bool IsGroupTabStripOverflowing(string groupId) =>
        _groupStripStates.TryGetValue(groupId, out var state) && state.HasOverflow;

    /// <summary>
    /// Computes the drop zone for a pointer position local to a <see cref="DockGroup"/> body rectangle.
    /// Returns <see langword="null"/> when dragging a group's sole pane onto itself or outside bounds.
    /// </summary>
    public static DockDropZone? ComputeBodyDropZone(
        double localX,
        double localY,
        double width,
        double height,
        bool isSelfSinglePane)
    {
        if (isSelfSinglePane || width <= 0.0 || height <= 0.0)
        {
            return null;
        }

        var rx = localX / width;
        var ry = localY / height;
        if (rx < 0.0 || rx > 1.0 || ry < 0.0 || ry > 1.0)
        {
            return null;
        }

        if (rx < 0.25)
        {
            return DockDropZone.Left;
        }

        if (rx > 0.75)
        {
            return DockDropZone.Right;
        }

        if (ry < 0.25)
        {
            return DockDropZone.Top;
        }

        if (ry > 0.75)
        {
            return DockDropZone.Bottom;
        }

        return DockDropZone.Center;
    }

    /// <summary>
    /// Reorders <paramref name="pane"/> inside <paramref name="targetGroup"/> or docks it into another group,
    /// adjusting forward same-group insertion indices so dropping after a tab lands directly after it.
    /// </summary>
    public bool TryReorderOrDockTab(DockPane pane, DockGroup targetGroup, int? insertIndex = null)
    {
        ArgumentNullException.ThrowIfNull(pane);
        ArgumentNullException.ThrowIfNull(targetGroup);

        var workspace = Workspace;
        if (workspace is null || !pane.CanMove)
        {
            return false;
        }

        var sameGroup = ReferenceEquals(pane.Group, targetGroup);
        var effectiveIndex = insertIndex;
        if (sameGroup)
        {
            var fromIndex = targetGroup.IndexOf(pane);
            if (fromIndex < 0)
            {
                return false;
            }

            if (insertIndex.HasValue)
            {
                var adjusted = insertIndex.Value > fromIndex ? insertIndex.Value - 1 : insertIndex.Value;
                adjusted = Math.Clamp(adjusted, 0, Math.Max(0, targetGroup.Panes.Count - 1));
                if (adjusted == fromIndex)
                {
                    ActivatePane(pane);
                    return false;
                }

                effectiveIndex = adjusted;
            }
            else if (targetGroup.Panes.Count <= 1 || fromIndex == targetGroup.Panes.Count - 1)
            {
                ActivatePane(pane);
                return false;
            }
        }
        else if (insertIndex.HasValue)
        {
            effectiveIndex = Math.Clamp(insertIndex.Value, 0, targetGroup.Panes.Count);
        }

        _suppressWorkspaceBumpDepth++;
        try
        {
            var docked = workspace.DockPane(pane, targetGroup, DockDropZone.Center, effectiveIndex);
            if (!docked)
            {
                return false;
            }

            ActivatePane(pane);
            return true;
        }
        finally
        {
            _suppressWorkspaceBumpDepth--;
            if (_suppressWorkspaceBumpDepth == 0 && _workspaceBumpPending)
            {
                _workspaceBumpPending = false;
                Bump();
            }
        }
    }

    /// <summary>
    /// Splits <paramref name="targetGroup"/> along <paramref name="zone"/> (<see cref="DockDropZone.Left"/>,
    /// <see cref="DockDropZone.Right"/>, <see cref="DockDropZone.Top"/>, or <see cref="DockDropZone.Bottom"/>)
    /// and moves <paramref name="pane"/> into the newly created sibling group.
    /// </summary>
    public bool TrySplitDockTab(DockPane pane, DockGroup targetGroup, DockDropZone zone)
    {
        ArgumentNullException.ThrowIfNull(pane);
        ArgumentNullException.ThrowIfNull(targetGroup);

        var workspace = Workspace;
        if (workspace is null || !pane.CanMove)
        {
            return false;
        }

        if (zone is not (DockDropZone.Left or DockDropZone.Right or DockDropZone.Top or DockDropZone.Bottom))
        {
            return false;
        }

        if (ReferenceEquals(pane.Group, targetGroup) && targetGroup.Panes.Count <= 1)
        {
            return false;
        }

        var createsAdditionalGroup = pane.Group is null || pane.Group.Panes.Count > 1;
        if (createsAdditionalGroup && !SplitScreenPolicy.CanCreateSplitGroup(workspace.AllGroups().Count()))
        {
            return false;
        }

        _suppressWorkspaceBumpDepth++;
        try
        {
            var split = workspace.SplitGroup(targetGroup, pane, zone, 0.5);
            if (!split)
            {
                return false;
            }

            ActivatePane(pane);
            return true;
        }
        finally
        {
            _suppressWorkspaceBumpDepth--;
            if (_suppressWorkspaceBumpDepth == 0 && _workspaceBumpPending)
            {
                _workspaceBumpPending = false;
                Bump();
            }
        }
    }

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
        SubscribeRootLayout();
        if (Workspace is not null)
        {
            Workspace.Changed += OnWorkspaceChanged;
            Workspace.ActivePaneChanged += OnActivePaneChanged;
            QueueInitialGroupReveals();
        }
    }

    protected override void OnUnmount()
    {
        UnsubscribeRootLayout();
        if (Workspace is not null)
        {
            Workspace.Changed -= OnWorkspaceChanged;
            Workspace.ActivePaneChanged -= OnActivePaneChanged;
        }

        ResetTabDragState(clearSuppressClick: true);
        _draggingSplit = null;
        _suppressWorkspaceBumpDepth = 0;
        _workspaceBumpPending = false;
        _lastActiveChangedPaneId = null;
        _openMenuGroupId = null;
        _openTabListGroupId = null;
        _tabListFilter = string.Empty;
        _tabListHighlightIndex = 0;
        _focusTabListSearchOnNextLayout = false;
        ClearGroupStripStates();
        _groupStripRefs.Clear();
        _groupBodyRefs.Clear();
        _tabRefs.Clear();
        _warmPaneOrderByGroup.Clear();
        _liveGroupsScratch.Clear();
        _livePanesScratch.Clear();
        _groupPaneIdsScratch.Clear();
        _warmSetScratch.Clear();
        _panesByGroupScratch.Clear();
    }

    protected override Node Build()
    {
        _ = _renderVersion;
        SubscribeRootLayout();
        var rootNode = UnwrapRoot(Workspace?.Root);
        if (rootNode is null)
        {
            return EmptyContent ?? new Div { Class = "octopus-dock-empty" };
        }

        PruneStaleRefs();

        var container = new Div
        {
            Ref = _layoutRootRef,
            Class = _isDraggingTab ? "octopus-dock-layout dragging-tab" : "octopus-dock-layout",
            TabIndex = -1,
            Attributes = { ["data-slot"] = "octopus-dock-layout" },
            OnPointerMove = HandleContainerPointerMove,
            OnPointerUp = HandleContainerPointerUp,
            OnPointerCancel = HandleContainerPointerCancel,
            OnKeyDown = HandleContainerKeyDown,
            Children = [RenderDockNode(rootNode, isTopLeft: true, isTopRight: true)],
        };

        if (!string.IsNullOrEmpty(_openMenuGroupId) || !string.IsNullOrEmpty(_openTabListGroupId))
        {
            container.Children.Add(new Div
            {
                Style = "position: absolute; inset: 0; z-index: 38; background-color: transparent;",
                OnPointerDown = _ =>
                {
                    CloseAllPopovers();
                    Bump();
                },
            });
        }

        if (_isDraggingTab && _pendingDragPane is { } draggedPane)
        {
            var rootRect = _layoutRootRef.Current?.GetBoundingRect() ?? default;
            var ghostLeft = Math.Max(4.0, _dragPointerX - rootRect.X + 10.0);
            var ghostTop = Math.Max(4.0, _dragPointerY - rootRect.Y - 12.0);
            var title = string.IsNullOrWhiteSpace(draggedPane.Title) ? draggedPane.Id : draggedPane.Title;

            var ghostChildren = new NodeList();
            if (draggedPane.Icon is { } ghostIcon)
            {
                ghostChildren.Add(new Icon { Document = ghostIcon, Size = "13px" });
            }

            ghostChildren.Add(new Text(title) { Class = "octopus-dock-tab-title" });

            container.Children.Add(new Div
            {
                Key = "dock-drag-ghost",
                Class = "octopus-dock-drag-ghost",
                Style = string.Create(
                    CultureInfo.InvariantCulture,
                    $"position: absolute; left: {ghostLeft:0.##}px; top: {ghostTop:0.##}px; z-index: 60; pointer-events: none;"),
                Attributes =
                {
                    ["data-slot"] = "dock-drag-ghost",
                    ["data-pane-id"] = draggedPane.Id,
                },
                Children = ghostChildren,
            });
        }

        return container;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwDockLayoutView o
        && ReferenceEquals(Workspace, o.Workspace)
        && DockVersion == o.DockVersion
        && RevealVersion == o.RevealVersion
        && (OnOpenPaneExternal is not null) == (o.OnOpenPaneExternal is not null)
        && (OnRevealPaneFile is not null) == (o.OnRevealPaneFile is not null)
        && (OnCopyPanePath is not null) == (o.OnCopyPanePath is not null)
        && (TopBarChromeKey.HasValue && o.TopBarChromeKey.HasValue
            ? TopBarChromeKey.Value == o.TopBarChromeKey.Value
            : ReferenceEquals(TopLeading, o.TopLeading) && ReferenceEquals(TopTrailing, o.TopTrailing));

    protected override void AdoptProps(Component other)
    {
        var o = (AwDockLayoutView)other;
        var workspaceChanged = !ReferenceEquals(Workspace, o.Workspace);
        if (workspaceChanged)
        {
            if (IsMounted && Workspace is not null)
            {
                Workspace.Changed -= OnWorkspaceChanged;
                Workspace.ActivePaneChanged -= OnActivePaneChanged;
            }

            ResetTabDragState(clearSuppressClick: true);
            _draggingSplit = null;
            _lastActiveChangedPaneId = null;
            CloseAllPopovers();
            ClearGroupStripStates();
            _groupStripRefs.Clear();
            _groupBodyRefs.Clear();
            _tabRefs.Clear();
            _warmPaneOrderByGroup.Clear();

            Workspace = o.Workspace;

            if (IsMounted && Workspace is not null)
            {
                Workspace.Changed += OnWorkspaceChanged;
                Workspace.ActivePaneChanged += OnActivePaneChanged;
                QueueInitialGroupReveals();
            }
        }

        var revealRequested = !workspaceChanged
            && RevealVersion != o.RevealVersion
            && !string.IsNullOrWhiteSpace(o.RevealPaneId);

        TopLeading = o.TopLeading;
        TopTrailing = o.TopTrailing;
        TopBarChromeKey = o.TopBarChromeKey;
        DockVersion = o.DockVersion;
        RevealPaneId = o.RevealPaneId;
        RevealVersion = o.RevealVersion;
        EmptyContent = o.EmptyContent;
        OnActivatePane = o.OnActivatePane;
        OnHydratePane = o.OnHydratePane;
        OnClosePane = o.OnClosePane;
        OnDetachTabRequested = o.OnDetachTabRequested;
        OnAddTabRequested = o.OnAddTabRequested;
        OnSplitRight = o.OnSplitRight;
        OnSplitDown = o.OnSplitDown;
        OnSplitPaneLeft = o.OnSplitPaneLeft;
        OnSplitPaneRight = o.OnSplitPaneRight;
        OnSplitPaneUp = o.OnSplitPaneUp;
        OnSplitPaneDown = o.OnSplitPaneDown;
        OnRenamePane = o.OnRenamePane;
        OnOpenPaneExternal = o.OnOpenPaneExternal;
        OnRevealPaneFile = o.OnRevealPaneFile;
        OnCopyPanePath = o.OnCopyPanePath;
        IsPaneFileTab = o.IsPaneFileTab;
        IsPaneDetached = o.IsPaneDetached;
        OnCloseOtherTabs = o.OnCloseOtherTabs;
        OnCloseOtherPanes = o.OnCloseOtherPanes;
        OnCloseAllPanes = o.OnCloseAllPanes;
        IsPaneActiveIndicator = o.IsPaneActiveIndicator;
        OnDragStart = o.OnDragStart;
        OnTitleDoubleClick = o.OnTitleDoubleClick;

        if (revealRequested && IsMounted && Workspace is not null)
        {
            RequestRevealPaneById(o.RevealPaneId!, instant: false);
        }
    }

    private void OnWorkspaceChanged(object? sender, DockLayoutChangedEventArgs e)
    {
        if (e.Kind == DockLayoutChangeKind.Activate
            && _lastActiveChangedPaneId is not null
            && string.Equals(Workspace?.ActivePane?.Id, _lastActiveChangedPaneId, StringComparison.Ordinal))
        {
            _lastActiveChangedPaneId = null;
            return;
        }

        _lastActiveChangedPaneId = null;
        if (_suppressWorkspaceBumpDepth > 0)
        {
            _workspaceBumpPending = true;
            return;
        }

        Bump();
    }

    private void OnActivePaneChanged(object? sender, DockPaneEventArgs e)
    {
        _lastActiveChangedPaneId = e.Pane?.Id;
        if (e.Pane?.Group is { } group)
        {
            RequestRevealPane(group.Id, e.Pane.Id, instant: false);
        }

        if (_suppressWorkspaceBumpDepth > 0)
        {
            _workspaceBumpPending = true;
            return;
        }

        Bump();
    }

    private void Bump()
    {
        _renderVersion++;
        Invalidate();
    }

    private static DockNode? UnwrapRoot(DockNode? node) =>
        node is DockDocumentArea area ? area.Root : node;

    private Node RenderDockNode(DockNode node, bool isTopLeft, bool isTopRight)
    {
        if (node is DockDocumentArea area && area.Root is not null)
        {
            return RenderDockNode(area.Root, isTopLeft, isTopRight);
        }

        if (node is DockSplit split)
        {
            return RenderSplit(split, isTopLeft, isTopRight);
        }

        if (node is DockGroup group)
        {
            return RenderGroup(group, isTopLeft, isTopRight);
        }

        return EmptyContent ?? new Div { Class = "octopus-dock-empty" };
    }

    private Node RenderSplit(DockSplit split, bool isTopLeft, bool isTopRight)
    {
        var isHorizontal = split.Orientation == DockOrientation.Horizontal;
        var children = new NodeList();
        var count = split.Children.Count;

        for (var i = 0; i < count; i++)
        {
            var child = split.Children[i];
            var weight = i < split.Weights.Count && split.Weights[i] > 0.01 ? split.Weights[i] : 1.0;
            var childTopLeft = isTopLeft && i == 0;
            var childTopRight = isTopRight && (isHorizontal ? i == count - 1 : i == 0);

            var slot = new Div
            {
                Key = $"split-child-{child.Id}",
                Style = string.Create(
                    CultureInfo.InvariantCulture,
                    $"display: flex; flex-direction: column; flex: {weight:0.####} 1 0px; min-width: 0; min-height: 0; overflow: hidden;"),
                Children = [RenderDockNode(child, childTopLeft, childTopRight)],
            };
            children.Add(slot);

            if (i < count - 1)
            {
                var capturedSplit = split;
                var capturedIndex = i;
                var isDragging = ReferenceEquals(_draggingSplit, capturedSplit) && _draggingIndex == capturedIndex;
                var splitterClass = isHorizontal
                    ? (isDragging ? "octopus-dock-splitter-v dragging" : "octopus-dock-splitter-v")
                    : (isDragging ? "octopus-dock-splitter-h dragging" : "octopus-dock-splitter-h");

                children.Add(new Div
                {
                    Key = $"split-div-{split.Id}-{i}",
                    Class = splitterClass,
                    Attributes = { ["data-slot"] = "octopus-dock-splitter" },
                    OnPointerDown = e =>
                    {
                        if (e.Button != PointerButtons.Left)
                        {
                            return;
                        }

                        e.StopPropagation();
                        _draggingSplit = capturedSplit;
                        _draggingIndex = capturedIndex;
                        _dragLastCoord = isHorizontal ? e.Position.X : e.Position.Y;
                        Bump();
                    },
                });
            }
        }

        return new Div
        {
            Key = $"split-{split.Id}",
            Class = isHorizontal ? "octopus-dock-split-row" : "octopus-dock-split-col",
            Attributes = { ["data-slot"] = "octopus-dock-split" },
            Children = children,
        };
    }

    private Node RenderGroup(DockGroup group, bool isTopLeft, bool isTopRight)
    {
        var activePane = group.ActivePane ?? group.Panes.FirstOrDefault();
        var isMenuOpen = string.Equals(_openMenuGroupId, group.Id, StringComparison.Ordinal);
        var isTabListOpen = string.Equals(_openTabListGroupId, group.Id, StringComparison.Ordinal);
        var capturedGroup = group;
        var stripState = GetOrCreateGroupStripState(group.Id);

        if (activePane is not null
            && !string.Equals(stripState.LastActivePaneId, activePane.Id, StringComparison.Ordinal))
        {
            var isInitial = stripState.LastActivePaneId is null;
            stripState.LastActivePaneId = activePane.Id;
            stripState.PendingRevealPaneId = activePane.Id;
            stripState.PendingRevealInstant = isInitial;
            stripState.PendingRevealRetries = 3;
        }
        else if (activePane is null)
        {
            stripState.LastActivePaneId = null;
            stripState.PendingRevealPaneId = null;
        }

        var stripChildren = new NodeList();

        if (isTopLeft && TopLeading is not null)
        {
            stripChildren.Add(new Div
            {
                Key = "dock-strip-leading",
                Style = "display: inline-flex; flex-direction: row; align-items: center; flex-shrink: 0;",
                Children = [TopLeading],
            });
        }

        // Tabs row
        var tabsRow = new NodeList();
        foreach (var pane in group.Panes)
        {
            var capturedPane = pane;
            var isSelected = activePane is not null && ReferenceEquals(activePane, pane);
            var isDraggedTab = _isDraggingTab && ReferenceEquals(_pendingDragPane, pane);
            var tabClass = isSelected ? "octopus-dock-tab active" : "octopus-dock-tab";
            if (isDraggedTab)
            {
                tabClass += " dragging";
            }

            var tabContent = new NodeList();
            AppendPaneLeadingGlyph(tabContent, pane);

            var displayTitle = string.IsNullOrWhiteSpace(pane.Title) ? pane.Id : pane.Title;
            var isRenaming = string.Equals(_renamingPaneId, pane.Id, StringComparison.Ordinal);
            if (isRenaming)
            {
                var renameInput = new AwAUI.UI.Input
                {
                    Key = $"tab-rename-{pane.Id}",
                    Value = _renameDraft,
                    Style = "height: 20px; width: 120px; min-width: 60px; padding: 0 4px; font-size: 12px; border-radius: 3px; border: 1px solid var(--arc-accent, #3b82f6); background: var(--arc-surface, transparent); color: var(--arc-foreground);",
                    Attributes =
                    {
                        ["data-slot"] = "dock-tab-rename-input",
                        ["data-pane-id"] = pane.Id,
                        ["data-window-region"] = "client",
                    },
                    OnInput = e => _renameDraft = e.Value,
                    OnPointerDown = e => e.StopPropagation(),
                    OnClick = e => e.StopPropagation(),
                    OnKeyDown = e =>
                    {
                        if (string.Equals(e.Key, "Enter", StringComparison.Ordinal))
                        {
                            e.PreventDefault();
                            CommitTabRename(capturedPane);
                        }
                        else if (string.Equals(e.Key, "Escape", StringComparison.Ordinal))
                        {
                            e.PreventDefault();
                            CancelTabRename();
                        }
                    },
                    OnBlur = _ => CommitTabRename(capturedPane),
                };
                tabContent.Add(renameInput);
            }
            else
            {
                tabContent.Add(new Text(displayTitle)
                {
                    Class = "octopus-dock-tab-title",
                });
            }

            if (pane.IsDirty)
            {
                tabContent.Add(new Div
                {
                    Class = "octopus-dock-tab-dirty",
                    Style = "width:6px;height:6px;border-radius:50%;flex-shrink:0;background-color:var(--arc-accent,var(--arc-foreground));",
                    Attributes = { ["data-slot"] = "dock-tab-dirty" },
                });
            }

            if (pane.CanClose)
            {
                var closeBtn = new Div
                {
                    Class = isSelected ? "octopus-dock-tab-close visible" : "octopus-dock-tab-close",
                    Attributes =
                    {
                        ["data-action"] = "dock-close-tab",
                        ["data-window-region"] = "client",
                        ["aria-label"] = AppLangResources.Get(AppLangResourceKind.CloseItem),
                    },
                    OnPointerDown = e => e.StopPropagation(),
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        ClosePane(capturedPane);
                    },
                    Children = [new Icon { Document = ArcIcons.X, Size = "11px" }],
                };
                tabContent.Add(closeBtn);
            }

            var tabNode = new Div
            {
                Key = $"tab-{pane.Id}",
                Ref = GetOrCreateRef(_tabRefs, pane.Id),
                Class = tabClass,
                Attributes =
                {
                    ["data-slot"] = "dock-tab",
                    ["data-pane-id"] = pane.Id,
                    ["data-active"] = isSelected ? "true" : "false",
                    ["data-window-region"] = "client",
                    ["title"] = displayTitle,
                },
                OnPointerDown = e =>
                {
                    var isContextTrigger = e.Button == PointerButtons.Right
                        || (e.Button == PointerButtons.Left && e.Modifiers.HasFlag(KeyModifiers.Control));
                    if (isContextTrigger)
                    {
                        return;
                    }

                    e.StopPropagation();
                    if (e.Button == PointerButtons.Middle && capturedPane.CanClose)
                    {
                        ClosePane(capturedPane);
                        return;
                    }

                    if (e.Button == PointerButtons.Left || e.Buttons.HasFlag(PointerButtons.Left))
                    {
                        _suppressNextTabClick = false;
                        if (capturedPane.CanMove)
                        {
                            BeginTabPress(capturedPane, capturedGroup, e);
                        }
                    }
                },
                OnClick = e =>
                {
                    e.StopPropagation();
                    if (_suppressNextTabClick)
                    {
                        _suppressNextTabClick = false;
                        return;
                    }

                    ActivatePane(capturedPane);
                },
                OnDoubleClick = e =>
                {
                    if (OnRenamePane is null)
                    {
                        return;
                    }

                    e.StopPropagation();
                    BeginTabRename(capturedPane);
                },
                Children = tabContent,
            };

            tabsRow.Add(new ContextMenu
            {
                Key = $"tab-ctx-{pane.Id}",
                Items = BuildTabContextMenuItems(capturedPane, capturedGroup),
                Children = [tabNode],
            });
        }

        var leftFadeOpacity = stripState.LastLeftFadeOpacity >= 0f ? stripState.LastLeftFadeOpacity : 0f;
        var rightFadeOpacity = stripState.LastRightFadeOpacity >= 0f ? stripState.LastRightFadeOpacity : 0f;
        stripChildren.Add(new Div
        {
            Key = "dock-strip-tabs-viewport",
            Class = "octopus-dock-tabs-viewport",
            Attributes =
            {
                ["data-slot"] = "dock-tabs-viewport",
                ["data-overflow"] = stripState.HasOverflow ? "true" : "false",
                ["data-can-scroll-left"] = stripState.CanScrollLeft ? "true" : "false",
                ["data-can-scroll-right"] = stripState.CanScrollRight ? "true" : "false",
                ["data-window-region"] = "client",
            },
            Children =
            [
                new Div
                {
                    Key = "dock-strip-tabs",
                    Ref = stripState.ViewportRef,
                    ScrollController = stripState.ScrollController,
                    Class = "octopus-dock-tabs-row",
                    Attributes =
                    {
                        ["data-slot"] = "dock-tabs-row",
                        ["data-window-region"] = "client",
                    },
                    OnWheel = e => HandleTabsWheel(stripState, e),
                    Children = tabsRow,
                },
                new Div
                {
                    Key = "dock-strip-fade-left",
                    Ref = stripState.LeftFadeRef,
                    Class = "octopus-dock-tabs-fade left",
                    Style = FormattableString.Invariant($"opacity: {leftFadeOpacity:0.###};"),
                    Attributes =
                    {
                        ["aria-hidden"] = "true",
                        ["data-slot"] = "dock-tabs-fade-left",
                    },
                },
                new Div
                {
                    Key = "dock-strip-fade-right",
                    Ref = stripState.RightFadeRef,
                    Class = "octopus-dock-tabs-fade right",
                    Style = FormattableString.Invariant($"opacity: {rightFadeOpacity:0.###};"),
                    Attributes =
                    {
                        ["aria-hidden"] = "true",
                        ["data-slot"] = "dock-tabs-fade-right",
                    },
                },
            ],
        });

        // Inline "+" button right after the last tab
        var addButton = new Div
        {
            Key = "dock-strip-add",
            Class = "octopus-dock-add-btn",
            Attributes =
            {
                ["data-slot"] = "strip-add-button",
                ["data-action"] = "topbar-new-tab",
                ["data-window-region"] = "client",
                ["aria-label"] = AppLangResources.Get(AppLangResourceKind.NewTab),
            },
            OnPointerDown = e => e.StopPropagation(),
            OnClick = e =>
            {
                e.StopPropagation();
                CloseAllPopovers();
                OnAddTabRequested?.Invoke(capturedGroup, e.Position.X);
            },
            Children = [new Icon { Document = ArcIcons.Plus, Size = "14px" }],
        };
        stripChildren.Add(addButton);

        // Flexible empty window-drag caption region
        var dragSpacer = new Div
        {
            Key = "dock-strip-spacer",
            Class = "octopus-dock-drag-spacer",
            Attributes =
            {
                ["data-slot"] = "octopus-titlebar-drag",
                ["data-window-region"] = "caption",
            },
            OnPointerDown = e =>
            {
                if (e.Button != PointerButtons.Left)
                {
                    return;
                }

                var now = Environment.TickCount64;
                if (now - _lastCaptionDownMs <= 350)
                {
                    _lastCaptionDownMs = 0;
                    OnTitleDoubleClick?.Invoke();
                    return;
                }

                _lastCaptionDownMs = now;
                OnDragStart?.Invoke();
            },
        };
        stripChildren.Add(dragSpacer);

        // Right-side actions: overflow controls (only when tabs overflow) + per-group "..." menu + TopTrailing
        var rightActions = new NodeList();
        if (stripState.HasOverflow || isTabListOpen)
        {
            var scrollLeftLabel = AppLangResources.Get(AppLangResourceKind.TabStripScrollLeft);
            var scrollRightLabel = AppLangResources.Get(AppLangResourceKind.TabStripScrollRight);
            var allTabsLabel = AppLangResources.Get(AppLangResourceKind.TabStripAllTabs);

            rightActions.Add(new Div
            {
                Key = "dock-scroll-left",
                Class = stripState.CanScrollLeft ? "octopus-dock-scroll-btn" : "octopus-dock-scroll-btn disabled",
                Attributes =
                {
                    ["data-action"] = "dock-scroll-tabs-left",
                    ["data-disabled"] = stripState.CanScrollLeft ? "false" : "true",
                    ["data-window-region"] = "client",
                    ["title"] = scrollLeftLabel,
                    ["aria-label"] = scrollLeftLabel,
                },
                OnPointerDown = e => e.StopPropagation(),
                OnClick = e =>
                {
                    e.StopPropagation();
                    if (stripState.CanScrollLeft)
                    {
                        ScrollGroupTabsBy(stripState, -1);
                    }
                },
                Children = [new Icon { Document = ArcIcons.ChevronLeft, Size = "13px" }],
            });

            rightActions.Add(new Div
            {
                Key = "dock-scroll-right",
                Class = stripState.CanScrollRight ? "octopus-dock-scroll-btn" : "octopus-dock-scroll-btn disabled",
                Attributes =
                {
                    ["data-action"] = "dock-scroll-tabs-right",
                    ["data-disabled"] = stripState.CanScrollRight ? "false" : "true",
                    ["data-window-region"] = "client",
                    ["title"] = scrollRightLabel,
                    ["aria-label"] = scrollRightLabel,
                },
                OnPointerDown = e => e.StopPropagation(),
                OnClick = e =>
                {
                    e.StopPropagation();
                    if (stripState.CanScrollRight)
                    {
                        ScrollGroupTabsBy(stripState, 1);
                    }
                },
                Children = [new Icon { Document = ArcIcons.ChevronRight, Size = "13px" }],
            });

            rightActions.Add(new Div
            {
                Key = "dock-tabs-picker",
                Ref = stripState.PickerTriggerRef,
                Class = isTabListOpen ? "octopus-dock-tabs-picker-btn active" : "octopus-dock-tabs-picker-btn",
                Attributes =
                {
                    ["data-action"] = "dock-group-tabs-picker",
                    ["data-tab-count"] = group.Panes.Count.ToString(CultureInfo.InvariantCulture),
                    ["data-window-region"] = "client",
                    ["title"] = allTabsLabel,
                    ["aria-label"] = allTabsLabel,
                },
                OnPointerDown = e => e.StopPropagation(),
                OnClick = e =>
                {
                    e.StopPropagation();
                    ToggleGroupTabList(capturedGroup.Id);
                },
                Children =
                [
                    new Text(group.Panes.Count.ToString(CultureInfo.InvariantCulture)),
                    new Icon { Document = ArcIcons.ChevronDown, Size = "12px" },
                ],
            });
        }

        rightActions.Add(new Div
        {
            Key = "dock-group-menu-btn",
            Ref = stripState.MenuTriggerRef,
            Class = isMenuOpen ? "octopus-dock-action-btn active" : "octopus-dock-action-btn",
            Attributes =
            {
                ["data-action"] = "dock-group-menu",
                ["data-window-region"] = "client",
                ["aria-label"] = AppLangResources.Get(AppLangResourceKind.SplitRight),
            },
            OnPointerDown = e => e.StopPropagation(),
            OnClick = e =>
            {
                e.StopPropagation();
                _openTabListGroupId = null;
                _tabListFilter = string.Empty;
                _openMenuGroupId = isMenuOpen ? null : capturedGroup.Id;
                Bump();
            },
            Children = [new Icon { Document = ArcIcons.Ellipsis, Size = "14px" }],
        });

        if (isTopRight && TopTrailing is not null)
        {
            rightActions.Add(TopTrailing);
        }

        stripChildren.Add(new Div
        {
            Key = "dock-strip-actions",
            Class = "octopus-dock-strip-actions",
            Attributes = { ["data-window-region"] = "client" },
            OnPointerDown = e => e.StopPropagation(),
            Children = rightActions,
        });

        if (_isDraggingTab && string.Equals(_dropStripGroupId, group.Id, StringComparison.Ordinal))
        {
            stripChildren.Add(new Div
            {
                Key = $"tab-drop-line-{group.Id}",
                Class = "octopus-dock-tab-drop-line",
                Style = string.Create(CultureInfo.InvariantCulture, $"left: {_dropStripLineX:0.##}px;"),
                Attributes = { ["data-slot"] = "dock-tab-drop-line" },
            });
        }

        var strip = new Div
        {
            Ref = GetOrCreateRef(_groupStripRefs, group.Id),
            Class = "octopus-dock-strip",
            Attributes =
            {
                ["data-slot"] = isTopLeft ? "octopus-topbar" : "octopus-dock-strip",
                ["data-group-id"] = group.Id,
            },
            Children = stripChildren,
        };

        var contentChildren = new NodeList();
        if (activePane is not null)
        {
            OnHydratePane?.Invoke(activePane);
            var warmIds = UpdateWarmPanesForGroup(group, activePane);
            for (var i = 0; i < group.Panes.Count; i++)
            {
                var candidate = group.Panes[i];
                if (!warmIds.Contains(candidate.Id))
                {
                    continue;
                }

                var resolved = candidate.ResolveContent();
                if (resolved is null)
                {
                    continue;
                }

                var isActivePane = ReferenceEquals(candidate, activePane);
                contentChildren.Add(new Div
                {
                    Key = $"pane-host-{candidate.Id}",
                    Style = isActivePane
                        ? "display: flex; flex-direction: column; flex: 1; min-width: 0; min-height: 0; width: 100%; height: 100%;"
                        : "display: none;",
                    Attributes =
                    {
                        ["data-slot"] = "octopus-dock-pane-host",
                        ["data-pane-id"] = candidate.Id,
                        ["data-active"] = isActivePane ? "true" : "false",
                    },
                    Children = [resolved],
                });
            }
        }
        else if (EmptyContent is not null)
        {
            _warmPaneOrderByGroup.Remove(group.Id);
            contentChildren.Add(EmptyContent);
        }

        if (_isDraggingTab
            && string.Equals(_dropBodyGroupId, group.Id, StringComparison.Ordinal)
            && _dropBodyZone is { } dropZone)
        {
            var zoneSlug = dropZone switch
            {
                DockDropZone.Left => "left",
                DockDropZone.Right => "right",
                DockDropZone.Top => "top",
                DockDropZone.Bottom => "bottom",
                _ => "center",
            };

            contentChildren.Add(new Div
            {
                Key = $"drop-preview-{group.Id}",
                Class = $"octopus-dock-drop-preview {zoneSlug}",
                Attributes =
                {
                    ["data-slot"] = "dock-drop-preview",
                    ["data-drop-zone"] = zoneSlug,
                },
            });
        }

        var body = new Div
        {
            Ref = GetOrCreateRef(_groupBodyRefs, group.Id),
            Class = "octopus-dock-body",
            Attributes =
            {
                ["data-slot"] = "octopus-dock-body",
                ["data-group-id"] = group.Id,
            },
            Children = contentChildren,
        };

        var groupChildren = new NodeList
        {
            strip,
            body,
            BuildGroupTabsPopover(capturedGroup, stripState, isTopRight, isTabListOpen),
            BuildGroupOverflowMenu(capturedGroup, stripState, isTopRight, isMenuOpen),
        };

        return new Div
        {
            Key = $"group-{group.Id}",
            Class = "octopus-dock-group",
            Attributes =
            {
                ["data-slot"] = "octopus-dock-group",
                ["data-group-id"] = group.Id,
            },
            Children = groupChildren,
        };
    }

    private void AppendPaneLeadingGlyph(NodeList container, DockPane pane)
    {
        var activityIndicator = ResolveActivityIndicator(pane);
        if (activityIndicator is { Slug: "running" })
        {
            container.Add(new Div
            {
                Class = "octopus-dock-tab-activity",
                Style = "display: inline-flex; align-items: center; justify-content: center; width: 13px; height: 13px; flex-shrink: 0;",
                Attributes =
                {
                    ["data-slot"] = "dock-tab-activity",
                    ["data-activity"] = "running",
                },
                Children = [Octopus.App.Sidebar.AwSidebarStyles.BuildCalmRing(12)],
            });
            return;
        }

        if (activityIndicator is { Slug: "done" } doneActivity)
        {
            container.Add(new Div
            {
                Class = "octopus-dock-tab-activity",
                Style = $"display: inline-flex; align-items: center; justify-content: center; width: 13px; height: 13px; flex-shrink: 0; color: {doneActivity.Color};",
                Attributes =
                {
                    ["data-slot"] = "dock-tab-activity",
                    ["data-activity"] = "done",
                },
                Children = [new Icon { Document = ArcIcons.Check, Size = "13px" }],
            });
            return;
        }

        if (pane.Icon is { } paneIcon)
        {
            container.Add(new Div
            {
                Class = "octopus-dock-tab-icon",
                Style = "display: inline-flex; align-items: center; justify-content: center; flex-shrink: 0; opacity: 0.85;",
                Attributes = { ["data-slot"] = "dock-tab-icon" },
                Children = [new Icon { Document = paneIcon, Size = "13px" }],
            });
        }

        if (activityIndicator is { } activity)
        {
            container.Add(new Div
            {
                Class = "octopus-dock-tab-activity",
                Style = $"width: 6px; height: 6px; border-radius: 50%; flex-shrink: 0; background-color: {activity.Color};",
                Attributes =
                {
                    ["data-slot"] = "dock-tab-activity",
                    ["data-activity"] = activity.Slug,
                },
            });
        }
    }

    private bool CanCreateAdditionalSplitGroup() =>
        Workspace is not null && SplitScreenPolicy.CanCreateSplitGroup(Workspace.AllGroups().Count());

    private string ResolvePopoverRightOffset(DockGroup group, Ref<Element> triggerRef, double popoverWidth, bool isTopRight)
    {
        if (_groupStripRefs.TryGetValue(group.Id, out var stripRef)
            && stripRef.Current is { } stripEl
            && triggerRef.Current is { } triggerEl)
        {
            var stripRect = stripEl.GetBoundingRect();
            var triggerRect = triggerEl.GetBoundingRect();
            if (stripRect.Width > 0.0 && triggerRect.Width > 0.0)
            {
                var maxRight = Math.Max(6.0, stripRect.Width - popoverWidth - 6.0);
                var rightPx = Math.Clamp(stripRect.Right - triggerRect.Right, 6.0, maxRight);
                return FormattableString.Invariant($"{rightPx:0.##}px");
            }
        }

        return isTopRight ? "42px" : "8px";
    }

    private Node BuildGroupTabsPopover(DockGroup group, GroupTabStripState stripState, bool isTopRight, bool isOpen)
    {
        if (!isOpen)
        {
            return new AwArcPopupSurface
            {
                Key = $"dock-tabs-popover-{group.Id}",
                Present = false,
                Class = "octopus-floating-menu octopus-dock-tabs-popover",
                Side = "bottom",
                Origin = "top right",
                Slot = "dock-group-tabs-popover",
                StopPointerDown = true,
            };
        }

        const double popoverWidth = 276.0;
        var rightOffset = ResolvePopoverRightOffset(group, stripState.PickerTriggerRef, popoverWidth, isTopRight);
        var activePane = group.ActivePane;
        var query = _tabListFilter.Trim();

        var filtered = new List<DockPane>(group.Panes.Count);
        for (var i = 0; i < group.Panes.Count; i++)
        {
            var candidate = group.Panes[i];
            if (string.IsNullOrEmpty(query))
            {
                filtered.Add(candidate);
                continue;
            }

            var title = string.IsNullOrWhiteSpace(candidate.Title) ? candidate.Id : candidate.Title;
            if (title.Contains(query, StringComparison.OrdinalIgnoreCase)
                || candidate.Id.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                filtered.Add(candidate);
            }
        }

        if (filtered.Count == 0)
        {
            _tabListHighlightIndex = 0;
        }
        else if (_tabListHighlightIndex < 0 || _tabListHighlightIndex >= filtered.Count)
        {
            _tabListHighlightIndex = 0;
        }

        var searchChildren = new NodeList
        {
            new Icon { Document = ArcIcons.Search, Size = "12px", Class = "octopus-dock-tabs-search-icon" },
            new AwAUI.UI.Input
            {
                Key = $"dock-tabs-search-{group.Id}",
                Ref = _tabListSearchRef,
                Value = _tabListFilter,
                Placeholder = AppLangResources.Get(AppLangResourceKind.TabStripFilterPlaceholder),
                Class = "octopus-dock-tabs-search-input",
                Attributes =
                {
                    ["data-slot"] = "dock-tabs-search",
                    ["data-window-region"] = "client",
                },
                OnPointerDown = e => e.StopPropagation(),
                OnClick = e => e.StopPropagation(),
                OnInput = e =>
                {
                    _tabListFilter = e.Value;
                    _tabListHighlightIndex = 0;
                    Bump();
                },
                OnKeyDown = e =>
                {
                    if (e.PhysicalKey == PhysicalKey.Escape || string.Equals(e.Key, "Escape", StringComparison.Ordinal))
                    {
                        e.PreventDefault();
                        e.StopPropagation();
                        CloseAllPopovers();
                        Bump();
                    }
                    else if (e.PhysicalKey == PhysicalKey.ArrowDown || string.Equals(e.Key, "ArrowDown", StringComparison.Ordinal))
                    {
                        if (filtered.Count > 0)
                        {
                            e.PreventDefault();
                            e.StopPropagation();
                            _tabListHighlightIndex = (_tabListHighlightIndex + 1) % filtered.Count;
                            Bump();
                        }
                    }
                    else if (e.PhysicalKey == PhysicalKey.ArrowUp || string.Equals(e.Key, "ArrowUp", StringComparison.Ordinal))
                    {
                        if (filtered.Count > 0)
                        {
                            e.PreventDefault();
                            e.StopPropagation();
                            _tabListHighlightIndex = (_tabListHighlightIndex - 1 + filtered.Count) % filtered.Count;
                            Bump();
                        }
                    }
                    else if (e.PhysicalKey == PhysicalKey.Enter || string.Equals(e.Key, "Enter", StringComparison.Ordinal))
                    {
                        if (filtered.Count > 0)
                        {
                            e.PreventDefault();
                            e.StopPropagation();
                            var selected = filtered[Math.Clamp(_tabListHighlightIndex, 0, filtered.Count - 1)];
                            SelectPaneFromTabList(group, selected);
                        }
                    }
                },
            },
        };

        if (!string.IsNullOrEmpty(_tabListFilter))
        {
            searchChildren.Add(new Div
            {
                Class = "octopus-dock-tabs-search-clear",
                Attributes =
                {
                    ["data-action"] = "dock-tabs-search-clear",
                    ["data-window-region"] = "client",
                },
                OnPointerDown = e => e.StopPropagation(),
                OnClick = e =>
                {
                    e.StopPropagation();
                    _tabListFilter = string.Empty;
                    _tabListHighlightIndex = 0;
                    _focusTabListSearchOnNextLayout = true;
                    Bump();
                },
                Children = [new Icon { Document = ArcIcons.X, Size = "11px" }],
            });
        }

        var listRows = new NodeList();
        if (filtered.Count == 0)
        {
            listRows.Add(new Div
            {
                Class = "octopus-dock-tabs-popover-empty",
                Attributes = { ["data-slot"] = "dock-tabs-popover-empty" },
                Children = [new Text(AppLangResources.Get(AppLangResourceKind.TabStripNoMatchingTabs))],
            });
        }
        else
        {
            for (var i = 0; i < filtered.Count; i++)
            {
                var candidate = filtered[i];
                var isSelected = activePane is not null && ReferenceEquals(candidate, activePane);
                var isHighlighted = i == _tabListHighlightIndex;
                var displayTitle = string.IsNullOrWhiteSpace(candidate.Title) ? candidate.Id : candidate.Title;

                var rowClass = "octopus-dock-tabs-popover-item";
                if (isSelected)
                {
                    rowClass += " active";
                }

                if (isHighlighted)
                {
                    rowClass += " highlighted";
                }

                var rowChildren = new NodeList();
                AppendPaneLeadingGlyph(rowChildren, candidate);
                rowChildren.Add(new Text(displayTitle)
                {
                    Class = "octopus-dock-tabs-popover-title",
                });

                if (candidate.IsDirty)
                {
                    rowChildren.Add(new Div
                    {
                        Class = "octopus-dock-tab-dirty",
                        Style = "width:6px;height:6px;border-radius:50%;flex-shrink:0;background-color:var(--arc-accent,var(--arc-foreground));",
                    });
                }

                if (isSelected)
                {
                    rowChildren.Add(new Div
                    {
                        Class = "octopus-dock-tabs-popover-check",
                        Children = [new Icon { Document = ArcIcons.Check, Size = "12px" }],
                    });
                }

                if (candidate.CanClose)
                {
                    rowChildren.Add(new Div
                    {
                        Class = "octopus-dock-tabs-popover-close",
                        Attributes =
                        {
                            ["data-action"] = "dock-tabs-popover-close",
                            ["data-pane-id"] = candidate.Id,
                            ["data-window-region"] = "client",
                            ["aria-label"] = AppLangResources.Get(AppLangResourceKind.CloseItem),
                        },
                        OnPointerDown = e => e.StopPropagation(),
                        OnClick = e =>
                        {
                            e.StopPropagation();
                            ClosePane(candidate);
                        },
                        Children = [new Icon { Document = ArcIcons.X, Size = "11px" }],
                    });
                }

                listRows.Add(new Div
                {
                    Key = $"tab-list-row-{candidate.Id}",
                    Class = rowClass,
                    Attributes =
                    {
                        ["data-slot"] = "dock-tabs-popover-item",
                        ["data-pane-id"] = candidate.Id,
                        ["data-active"] = isSelected ? "true" : "false",
                        ["data-window-region"] = "client",
                        ["title"] = displayTitle,
                    },
                    OnPointerDown = e => e.StopPropagation(),
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        SelectPaneFromTabList(group, candidate);
                    },
                    Children = rowChildren,
                });
            }
        }

        return new AwArcPopupSurface
        {
            Key = $"dock-tabs-popover-{group.Id}",
            Present = true,
            Class = "octopus-floating-menu octopus-dock-tabs-popover",
            Side = "bottom",
            Origin = "top right",
            Style = FormattableString.Invariant(
                $"position: absolute; top: calc(var(--octopus-top-row-height, 34px) + 2px); right: {rightOffset}; width: {popoverWidth:0}px; z-index: 42;"),
            Slot = "dock-group-tabs-popover",
            StopPointerDown = true,
            Attributes = new AttributeDictionary
            {
                ["data-group-id"] = group.Id,
                ["data-window-region"] = "client",
            },
            Children =
            [
                new Div
                {
                    Class = "octopus-dock-tabs-search-row",
                    Children = searchChildren,
                },
                new Div { Class = "octopus-menu-divider" },
                new ScrollArea
                {
                    MaxHeight = "320px",
                    ShowFadeMask = true,
                    Children =
                    [
                        new Div
                        {
                            Class = "octopus-dock-tabs-popover-list",
                            Children = listRows,
                        },
                    ],
                },
            ],
        };
    }

    private Node BuildGroupOverflowMenu(DockGroup group, GroupTabStripState stripState, bool isTopRight, bool isOpen)
    {
        if (!isOpen)
        {
            return new AwArcPopupSurface
            {
                Key = $"dock-overflow-menu-{group.Id}",
                Present = false,
                Class = "octopus-floating-menu",
                Side = "bottom",
                Origin = "top right",
                Slot = "dock-group-overflow-menu",
                StopPointerDown = true,
            };
        }

        var rightOffset = ResolvePopoverRightOffset(group, stripState.MenuTriggerRef, 176.0, isTopRight);
        var hasMultiple = group.Panes.Count > 1;
        var hasAny = group.Panes.Count > 0;
        var canSplitMore = hasAny && CanCreateAdditionalSplitGroup();

        var items = new NodeList
        {
            BuildMenuItem(ArcIcons.Columns2, AppLangResources.Get(AppLangResourceKind.SplitRight), enabled: canSplitMore, () =>
            {
                _openMenuGroupId = null;
                OnSplitRight?.Invoke(group);
                Bump();
            }),
            BuildMenuItem(ArcIcons.Rows2, AppLangResources.Get(AppLangResourceKind.TabMenuNewGroupBelow), enabled: canSplitMore, () =>
            {
                _openMenuGroupId = null;
                OnSplitDown?.Invoke(group);
                Bump();
            }),
            new Div { Class = "octopus-menu-divider" },
            BuildMenuItem(ArcIcons.X, AppLangResources.Get(AppLangResourceKind.TabMenuCloseOthers), enabled: hasMultiple, () =>
            {
                _openMenuGroupId = null;
                OnCloseOtherPanes?.Invoke(group);
                Bump();
            }),
            BuildMenuItem(ArcIcons.X, AppLangResources.Get(AppLangResourceKind.TabMenuCloseAll), enabled: hasAny, () =>
            {
                _openMenuGroupId = null;
                OnCloseAllPanes?.Invoke(group);
                Bump();
            }),
        };

        return new AwArcPopupSurface
        {
            Key = $"dock-overflow-menu-{group.Id}",
            Present = true,
            Class = "octopus-floating-menu",
            Side = "bottom",
            Origin = "top right",
            Style = $"position: absolute; top: calc(var(--octopus-top-row-height, 34px) + 2px); right: {rightOffset}; width: 176px; z-index: 42;",
            Slot = "dock-group-overflow-menu",
            StopPointerDown = true,
            Children = items,
        };
    }

    private static Node BuildMenuItem(AwAUI.Svg.SvgDocument icon, string label, bool enabled, Action onClick)
    {
        return new Div
        {
            Class = enabled ? "octopus-floating-menu-item" : "octopus-floating-menu-item disabled",
            OnClick = e =>
            {
                e.StopPropagation();
                if (enabled)
                {
                    onClick();
                }
            },
            Children =
            [
                new Icon { Document = icon, Size = "13px" },
                new Text(label) { Style = "flex: 1; white-space: nowrap; overflow: hidden;" },
            ],
        };
    }

    private IReadOnlyList<ArcMenuItem> BuildTabContextMenuItems(DockPane pane, DockGroup group)
    {
        var hasOtherClosable = group.Panes.Any(p => p.CanClose && !ReferenceEquals(p, pane));
        var hasAnyClosable = group.Panes.Any(static p => p.CanClose);
        var canCreateSplitGroup = CanCreateAdditionalSplitGroup();
        var canSplitLeft = canCreateSplitGroup
            && (OnSplitPaneLeft is not null
                || (pane.CanMove && group.Panes.Count > 1));
        var canSplitRight = canCreateSplitGroup
            && (OnSplitPaneRight is not null
                || OnSplitRight is not null
                || (pane.CanMove && group.Panes.Count > 1));
        var canSplitUp = canCreateSplitGroup
            && (OnSplitPaneUp is not null
                || (pane.CanMove && group.Panes.Count > 1));
        var canSplitDown = canCreateSplitGroup
            && (OnSplitPaneDown is not null
                || OnSplitDown is not null
                || (pane.CanMove && group.Panes.Count > 1));
        var isFileTab = IsPaneFileTab?.Invoke(pane) == true;
        var isDetached = IsPaneDetached?.Invoke(pane) == true;

        var items = new List<ArcMenuItem>();
        if (OnRenamePane is not null)
        {
            items.Add(new ArcMenuItem(
                Id: "rename-tab",
                Label: AppLangResources.Get(AppLangResourceKind.Rename),
                Icon: ArcIcons.Pencil,
                OnClick: () => BeginTabRename(pane)));
            items.Add(ArcMenuItem.Separator("tab-ctx-sep-rename"));
        }

        if (isFileTab && (OnOpenPaneExternal is not null || OnRevealPaneFile is not null || OnCopyPanePath is not null))
        {
            if (OnOpenPaneExternal is not null)
            {
                items.Add(new ArcMenuItem(
                    Id: "open-external",
                    Label: AppLangResources.Get(AppLangResourceKind.ExplorerOpenExternal),
                    Icon: ArcIcons.ExternalLink,
                    OnClick: () => OnOpenPaneExternal(pane)));
            }

            if (OnRevealPaneFile is not null)
            {
                items.Add(new ArcMenuItem(
                    Id: "reveal-file",
                    Label: AppLangResources.Get(AppLangResourceKind.RevealInFileManager),
                    Icon: ArcIcons.FolderOpen,
                    OnClick: () => OnRevealPaneFile(pane)));
            }

            if (OnCopyPanePath is not null)
            {
                items.Add(new ArcMenuItem(
                    Id: "copy-path",
                    Label: AppLangResources.Get(AppLangResourceKind.ExplorerCopyPath),
                    Icon: ArcIcons.Copy,
                    OnClick: () => OnCopyPanePath(pane)));
            }

            items.Add(ArcMenuItem.Separator("tab-ctx-sep-file"));
        }

        items.Add(new ArcMenuItem(
            Id: "split-left",
            Label: AppLangResources.Get(AppLangResourceKind.TabMenuNewGroupLeft),
            Icon: ArcIcons.Columns2,
            IsEnabled: canSplitLeft,
            OnClick: () => SplitPaneLeft(pane, group)));
        items.Add(new ArcMenuItem(
            Id: "split-right",
            Label: AppLangResources.Get(AppLangResourceKind.SplitRight),
            Icon: ArcIcons.Columns2,
            IsEnabled: canSplitRight,
            OnClick: () => SplitPaneRight(pane, group)));
        items.Add(new ArcMenuItem(
            Id: "split-up",
            Label: AppLangResources.Get(AppLangResourceKind.TabMenuNewGroupAbove),
            Icon: ArcIcons.Rows2,
            IsEnabled: canSplitUp,
            OnClick: () => SplitPaneUp(pane, group)));
        items.Add(new ArcMenuItem(
            Id: "split-down",
            Label: AppLangResources.Get(AppLangResourceKind.TabMenuNewGroupBelow),
            Icon: ArcIcons.Rows2,
            IsEnabled: canSplitDown,
            OnClick: () => SplitPaneDown(pane, group)));
        items.Add(new ArcMenuItem(
            Id: "open-in-new-window",
            Label: AppLangResources.Get(isDetached ? AppLangResourceKind.FocusDetachedWindow : AppLangResourceKind.OpenInNewWindow),
            Icon: ArcIcons.ExternalLink,
            IsEnabled: OnDetachTabRequested is not null,
            OnClick: () => OnDetachTabRequested?.Invoke(pane)));
        items.Add(ArcMenuItem.Separator("tab-ctx-sep-close"));
        items.Add(new ArcMenuItem(
            Id: "close-tab",
            Label: AppLangResources.Get(AppLangResourceKind.CloseItem),
            Icon: ArcIcons.X,
            IsEnabled: pane.CanClose,
            OnClick: () => ClosePane(pane)));
        items.Add(new ArcMenuItem(
            Id: "close-other-tabs",
            Label: AppLangResources.Get(AppLangResourceKind.TabMenuCloseOthers),
            Icon: ArcIcons.X,
            IsEnabled: hasOtherClosable,
            OnClick: () => CloseOtherPanesInGroup(pane, group)));
        items.Add(new ArcMenuItem(
            Id: "close-all-tabs",
            Label: AppLangResources.Get(AppLangResourceKind.TabMenuCloseAll),
            Icon: ArcIcons.X,
            IsEnabled: hasAnyClosable,
            OnClick: () => CloseAllPanesInGroup(group)));
        return items;
    }

    private (string Slug, string Color)? ResolveActivityIndicator(DockPane pane)
    {
        if (pane.Metadata.TryGetValue("activity", out var activity) && !string.IsNullOrWhiteSpace(activity))
        {
            if (activity.Equals("waiting", StringComparison.OrdinalIgnoreCase)
                || activity.Equals("attention", StringComparison.OrdinalIgnoreCase))
            {
                return ("attention", "var(--arc-warning, #f59e0b)");
            }

            if (activity.Equals("working", StringComparison.OrdinalIgnoreCase)
                || activity.Equals("running", StringComparison.OrdinalIgnoreCase)
                || activity.Equals("busy", StringComparison.OrdinalIgnoreCase)
                || activity.Equals("active", StringComparison.OrdinalIgnoreCase)
                || activity.Equals("true", StringComparison.OrdinalIgnoreCase))
            {
                return ("running", "var(--arc-accent, #3b82f6)");
            }

            if (activity.Equals("done", StringComparison.OrdinalIgnoreCase))
            {
                return ("done", "var(--arc-success, #22c55e)");
            }

            if (activity.Equals("error", StringComparison.OrdinalIgnoreCase))
            {
                return ("error", "var(--arc-danger, #ef4444)");
            }
        }

        if (IsPaneActiveIndicator?.Invoke(pane) == true)
        {
            return ("running", "var(--arc-accent, #3b82f6)");
        }

        return null;
    }

    private void SplitPaneRight(DockPane pane, DockGroup group)
    {
        _openMenuGroupId = null;
        if (OnSplitPaneRight is not null)
        {
            OnSplitPaneRight(pane);
        }
        else if (OnSplitRight is not null)
        {
            ActivatePane(pane);
            OnSplitRight(group);
        }
        else
        {
            TrySplitDockTab(pane, group, DockDropZone.Right);
        }

        Bump();
    }

    public void BeginTabRename(DockPane pane)
    {
        _openMenuGroupId = null;
        _renamingPaneId = pane.Id;
        _renameDraft = pane.Title;
        Bump();
    }

    private void CommitTabRename(DockPane pane)
    {
        if (!string.Equals(_renamingPaneId, pane.Id, StringComparison.Ordinal))
        {
            return;
        }

        var next = _renameDraft.Trim();
        _renamingPaneId = null;
        _renameDraft = "";
        if (!string.IsNullOrEmpty(next) && !string.Equals(next, pane.Title, StringComparison.Ordinal))
        {
            pane.Title = next;
            OnRenamePane?.Invoke(pane, next);
        }

        Bump();
    }

    private void CancelTabRename()
    {
        if (_renamingPaneId is null)
        {
            return;
        }

        _renamingPaneId = null;
        _renameDraft = "";
        Bump();
    }

    private void SplitPaneLeft(DockPane pane, DockGroup group)
    {
        _openMenuGroupId = null;
        if (OnSplitPaneLeft is not null)
        {
            OnSplitPaneLeft(pane);
        }
        else
        {
            TrySplitDockTab(pane, group, DockDropZone.Left);
        }

        Bump();
    }

    private void SplitPaneUp(DockPane pane, DockGroup group)
    {
        _openMenuGroupId = null;
        if (OnSplitPaneUp is not null)
        {
            OnSplitPaneUp(pane);
        }
        else
        {
            TrySplitDockTab(pane, group, DockDropZone.Top);
        }

        Bump();
    }

    private void SplitPaneDown(DockPane pane, DockGroup group)
    {
        _openMenuGroupId = null;
        if (OnSplitPaneDown is not null)
        {
            OnSplitPaneDown(pane);
        }
        else if (OnSplitDown is not null)
        {
            ActivatePane(pane);
            OnSplitDown(group);
        }
        else
        {
            TrySplitDockTab(pane, group, DockDropZone.Bottom);
        }

        Bump();
    }

    private void CloseOtherPanesInGroup(DockPane keepPane, DockGroup group)
    {
        _openMenuGroupId = null;
        if (OnCloseOtherTabs is not null)
        {
            OnCloseOtherTabs(keepPane);
        }
        else
        {
            var toClose = group.Panes.Where(p => p.CanClose && !ReferenceEquals(p, keepPane)).ToArray();
            foreach (var candidate in toClose)
            {
                ClosePane(candidate);
            }
        }

        Bump();
    }

    private void CloseAllPanesInGroup(DockGroup group)
    {
        _openMenuGroupId = null;
        if (OnCloseAllPanes is not null)
        {
            OnCloseAllPanes(group);
        }
        else
        {
            var toClose = group.Panes.Where(static p => p.CanClose).ToArray();
            foreach (var candidate in toClose)
            {
                ClosePane(candidate);
            }
        }

        Bump();
    }

    private void ActivatePane(DockPane pane)
    {
        _suppressWorkspaceBumpDepth++;
        try
        {
            OnHydratePane?.Invoke(pane);
            if (OnActivatePane is not null)
            {
                OnActivatePane(pane);
            }
            else
            {
                Workspace?.ActivatePane(pane);
            }

            if (pane.Group is { } group)
            {
                RequestRevealPane(group.Id, pane.Id, instant: false);
            }

            _workspaceBumpPending = true;
        }
        finally
        {
            _suppressWorkspaceBumpDepth--;
            if (_suppressWorkspaceBumpDepth == 0 && _workspaceBumpPending)
            {
                _workspaceBumpPending = false;
                Bump();
            }
        }
    }

    private void ClosePane(DockPane pane)
    {
        _suppressWorkspaceBumpDepth++;
        try
        {
            if (OnClosePane is not null)
            {
                OnClosePane(pane);
            }
            else
            {
                Workspace?.ClosePane(pane);
            }

            _workspaceBumpPending = true;
        }
        finally
        {
            _suppressWorkspaceBumpDepth--;
            if (_suppressWorkspaceBumpDepth == 0 && _workspaceBumpPending)
            {
                _workspaceBumpPending = false;
                Bump();
            }
        }
    }

    private static Ref<Element> GetOrCreateRef(Dictionary<string, Ref<Element>> map, string key)
    {
        if (!map.TryGetValue(key, out var r))
        {
            r = new Ref<Element>();
            map[key] = r;
        }

        return r;
    }

    private HashSet<string> UpdateWarmPanesForGroup(DockGroup group, DockPane activePane)
    {
        if (!_warmPaneOrderByGroup.TryGetValue(group.Id, out var order))
        {
            order = new List<string>(MaxWarmMountedPanesPerGroup + 1);
            _warmPaneOrderByGroup[group.Id] = order;
        }

        _groupPaneIdsScratch.Clear();
        for (var i = 0; i < group.Panes.Count; i++)
        {
            _groupPaneIdsScratch.Add(group.Panes[i].Id);
        }

        for (var i = order.Count - 1; i >= 0; i--)
        {
            if (!_groupPaneIdsScratch.Contains(order[i]))
            {
                order.RemoveAt(i);
            }
        }

        order.Remove(activePane.Id);
        order.Add(activePane.Id);

        while (order.Count > MaxWarmMountedPanesPerGroup)
        {
            order.RemoveAt(0);
        }

        _warmSetScratch.Clear();
        for (var i = 0; i < order.Count; i++)
        {
            _warmSetScratch.Add(order[i]);
        }

        return _warmSetScratch;
    }

    private void PruneStaleRefs()
    {
        if (Workspace is null)
        {
            ClearGroupStripStates();
            _groupStripRefs.Clear();
            _groupBodyRefs.Clear();
            _tabRefs.Clear();
            _warmPaneOrderByGroup.Clear();
            return;
        }

        _liveGroupsScratch.Clear();
        _livePanesScratch.Clear();
        foreach (var set in _panesByGroupScratch.Values)
        {
            set.Clear();
        }

        foreach (var group in Workspace.AllGroups())
        {
            _liveGroupsScratch.Add(group.Id);
            if (!_panesByGroupScratch.TryGetValue(group.Id, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                _panesByGroupScratch[group.Id] = set;
            }

            for (var i = 0; i < group.Panes.Count; i++)
            {
                var paneId = group.Panes[i].Id;
                _livePanesScratch.Add(paneId);
                set.Add(paneId);
            }
        }

        RemoveStaleKeys(_groupStripRefs, _liveGroupsScratch);
        RemoveStaleKeys(_groupBodyRefs, _liveGroupsScratch);
        RemoveStaleKeys(_tabRefs, _livePanesScratch);
        PruneStaleGroupStripStates(_liveGroupsScratch);

        if (!string.IsNullOrEmpty(_openMenuGroupId) && !_liveGroupsScratch.Contains(_openMenuGroupId))
        {
            _openMenuGroupId = null;
        }

        if (!string.IsNullOrEmpty(_openTabListGroupId) && !_liveGroupsScratch.Contains(_openTabListGroupId))
        {
            _openTabListGroupId = null;
            _tabListFilter = string.Empty;
        }

        List<string>? staleWarmGroups = null;
        foreach (var (groupId, order) in _warmPaneOrderByGroup)
        {
            if (!_liveGroupsScratch.Contains(groupId) || !_panesByGroupScratch.TryGetValue(groupId, out var memberSet))
            {
                staleWarmGroups ??= [];
                staleWarmGroups.Add(groupId);
            }
            else
            {
                for (var i = order.Count - 1; i >= 0; i--)
                {
                    if (!memberSet.Contains(order[i]))
                    {
                        order.RemoveAt(i);
                    }
                }
            }
        }

        if (staleWarmGroups is not null)
        {
            foreach (var groupId in staleWarmGroups)
            {
                _warmPaneOrderByGroup.Remove(groupId);
                _panesByGroupScratch.Remove(groupId);
            }
        }
    }

    private static void RemoveStaleKeys(Dictionary<string, Ref<Element>> map, HashSet<string> liveKeys)
    {
        List<string>? stale = null;
        foreach (var key in map.Keys)
        {
            if (!liveKeys.Contains(key))
            {
                stale ??= [];
                stale.Add(key);
            }
        }

        if (stale is null)
        {
            return;
        }

        for (var i = 0; i < stale.Count; i++)
        {
            map.Remove(stale[i]);
        }
    }

    private void BeginTabPress(DockPane pane, DockGroup group, PointerEvent e)
    {
        _pendingDragPane = pane;
        _pendingDragGroup = group;
        _dragPointerId = e.PointerId;
        _dragStartX = e.Position.X;
        _dragStartY = e.Position.Y;
        _dragPointerX = e.Position.X;
        _dragPointerY = e.Position.Y;
        _isDraggingTab = false;
        ClearDropTargets();
    }

    private void HandleContainerPointerMove(PointerEvent e)
    {
        if (_draggingSplit is not null)
        {
            var isHorizontal = _draggingSplit.Orientation == DockOrientation.Horizontal;
            var current = isHorizontal ? e.Position.X : e.Position.Y;
            var delta = current - _dragLastCoord;
            if (Math.Abs(delta) < 0.5)
            {
                return;
            }

            _dragLastCoord = current;
            var totalSize = isHorizontal
                ? Math.Max(320.0, Root?.ViewportSize.Width ?? 900.0)
                : Math.Max(240.0, Root?.ViewportSize.Height ?? 640.0);
            _draggingSplit.ResizeDivider(_draggingIndex, delta, totalSize);
            Bump();
            return;
        }

        if (_pendingDragPane is null)
        {
            return;
        }

        if (!_isDraggingTab)
        {
            if (e.PointerType == PointerType.Mouse && !e.Buttons.HasFlag(PointerButtons.Left))
            {
                ResetTabDragState(clearSuppressClick: false);
                return;
            }

            var dx = e.Position.X - _dragStartX;
            var dy = e.Position.Y - _dragStartY;
            if (Math.Sqrt((dx * dx) + (dy * dy)) <= DragThreshold)
            {
                return;
            }

            _isDraggingTab = true;
            _suppressNextTabClick = true;
            _openMenuGroupId = null;
            _layoutRootRef.Current?.SetPointerCapture(e.PointerId);
            _layoutRootRef.Current?.Focus();
        }

        _dragPointerX = e.Position.X;
        _dragPointerY = e.Position.Y;
        UpdateTabDropTarget(e.Position.X, e.Position.Y);
        Bump();
        e.StopPropagation();
    }

    private void HandleContainerPointerUp(PointerEvent e)
    {
        if (_draggingSplit is not null)
        {
            _draggingSplit = null;
            Bump();
            return;
        }

        if (_pendingDragPane is null)
        {
            return;
        }

        if (!_isDraggingTab)
        {
            ResetTabDragState(clearSuppressClick: false);
            return;
        }

        _layoutRootRef.Current?.ReleasePointerCapture(e.PointerId);
        UpdateTabDropTarget(e.Position.X, e.Position.Y);

        var draggedPane = _pendingDragPane;
        var stripGroupId = _dropStripGroupId;
        var stripInsertIndex = _dropStripInsertIndex;
        var bodyGroupId = _dropBodyGroupId;
        var bodyZone = _dropBodyZone;

        ResetTabDragState(clearSuppressClick: false);

        if (stripGroupId is not null && Workspace?.FindGroup(stripGroupId) is { } targetStripGroup)
        {
            TryReorderOrDockTab(draggedPane, targetStripGroup, stripInsertIndex);
        }
        else if (bodyGroupId is not null
            && bodyZone is { } zone
            && Workspace?.FindGroup(bodyGroupId) is { } targetBodyGroup)
        {
            if (zone == DockDropZone.Center)
            {
                if (!ReferenceEquals(draggedPane.Group, targetBodyGroup))
                {
                    TryReorderOrDockTab(draggedPane, targetBodyGroup, null);
                }
            }
            else
            {
                TrySplitDockTab(draggedPane, targetBodyGroup, zone);
            }
        }

        Bump();
        e.StopPropagation();
    }

    private void HandleContainerPointerCancel(PointerEvent e)
    {
        var changed = false;
        if (_draggingSplit is not null)
        {
            _draggingSplit = null;
            changed = true;
        }

        if (_pendingDragPane is not null || _isDraggingTab)
        {
            _layoutRootRef.Current?.ReleasePointerCapture(e.PointerId);
            ResetTabDragState(clearSuppressClick: true);
            changed = true;
        }

        if (changed)
        {
            Bump();
        }
    }

    private void HandleContainerKeyDown(KeyEvent e)
    {
        if (e.PhysicalKey == PhysicalKey.Escape || string.Equals(e.Key, "Escape", StringComparison.Ordinal))
        {
            if (_isDraggingTab)
            {
                _layoutRootRef.Current?.ReleasePointerCapture(_dragPointerId);
                ResetTabDragState(clearSuppressClick: true);
                Bump();
                e.StopPropagation();
                return;
            }

            if (!string.IsNullOrEmpty(_openMenuGroupId) || !string.IsNullOrEmpty(_openTabListGroupId))
            {
                CloseAllPopovers();
                Bump();
                e.StopPropagation();
            }
        }
    }

    private void UpdateTabDropTarget(double pointerX, double pointerY)
    {
        ClearDropTargets();
        if (Workspace is null || _pendingDragPane is null)
        {
            return;
        }

        var groups = Workspace.AllGroups().ToList();

        // 1. Tab strip hit-test (takes precedence for same-group and cross-group tab reorder)
        for (var g = 0; g < groups.Count; g++)
        {
            var group = groups[g];
            if (!_groupStripRefs.TryGetValue(group.Id, out var stripRef)
                || stripRef.Current is not { } stripEl)
            {
                continue;
            }

            var stripRect = stripEl.GetBoundingRect();
            if (stripRect.Width <= 0.0 || stripRect.Height <= 0.0 || !ContainsPoint(stripRect, pointerX, pointerY))
            {
                continue;
            }

            var insertIndex = group.Panes.Count;
            var viewportRect = _groupStripStates.TryGetValue(group.Id, out var stripState)
                && stripState.ViewportRef.Current is { } viewportEl
                ? viewportEl.GetBoundingRect()
                : stripRect;
            var hasViewportBounds = viewportRect.Width > 0.0;
            var lineViewportX = (hasViewportBounds ? viewportRect.X : stripRect.X) + 4.0;
            double? lastTabRight = null;
            var foundSlot = false;

            for (var i = 0; i < group.Panes.Count; i++)
            {
                var pane = group.Panes[i];
                if (!_tabRefs.TryGetValue(pane.Id, out var tabRef) || tabRef.Current is not { } tabEl)
                {
                    continue;
                }

                var tabRect = tabEl.GetBoundingRect();
                if (tabRect.Width <= 0.0)
                {
                    continue;
                }

                if (hasViewportBounds && (tabRect.Right < viewportRect.X || tabRect.X > viewportRect.Right))
                {
                    continue;
                }

                var midX = tabRect.X + (tabRect.Width * 0.5);
                if (pointerX < midX)
                {
                    insertIndex = i;
                    lineViewportX = tabRect.X - 1.0;
                    foundSlot = true;
                    break;
                }

                lastTabRight = tabRect.Right;
            }

            if (!foundSlot && lastTabRight.HasValue)
            {
                lineViewportX = lastTabRight.Value + 1.0;
            }

            if (hasViewportBounds)
            {
                lineViewportX = Math.Clamp(lineViewportX, viewportRect.X, viewportRect.Right);
            }

            _dropStripGroupId = group.Id;
            _dropStripInsertIndex = insertIndex;
            _dropStripLineX = Math.Clamp(lineViewportX - stripRect.X, 2.0, Math.Max(2.0, stripRect.Width - 4.0));
            return;
        }

        // 2. Group body hit-test (Left / Right / Top / Bottom split or Center cross-group merge)
        for (var g = 0; g < groups.Count; g++)
        {
            var group = groups[g];
            if (!_groupBodyRefs.TryGetValue(group.Id, out var bodyRef)
                || bodyRef.Current is not { } bodyEl)
            {
                continue;
            }

            var bodyRect = bodyEl.GetBoundingRect();
            if (bodyRect.Width <= 0.0 || bodyRect.Height <= 0.0 || !ContainsPoint(bodyRect, pointerX, pointerY))
            {
                continue;
            }

            var isSelfGroup = ReferenceEquals(_pendingDragPane.Group, group)
                || ReferenceEquals(_pendingDragGroup, group);
            var isSelfSinglePane = isSelfGroup && group.Panes.Count <= 1;
            var zone = ComputeBodyDropZone(
                pointerX - bodyRect.X,
                pointerY - bodyRect.Y,
                bodyRect.Width,
                bodyRect.Height,
                isSelfSinglePane);

            if (zone == DockDropZone.Center && isSelfGroup)
            {
                zone = null;
            }

            if (zone is not null && zone != DockDropZone.Center)
            {
                var createsAdditionalGroup = _pendingDragPane.Group is null || _pendingDragPane.Group.Panes.Count > 1;
                if (createsAdditionalGroup && !SplitScreenPolicy.CanCreateSplitGroup(groups.Count))
                {
                    zone = null;
                }
            }

            if (zone is not null)
            {
                _dropBodyGroupId = group.Id;
                _dropBodyZone = zone;
            }

            return;
        }
    }

    private static bool ContainsPoint(Rect rect, double x, double y) =>
        x >= rect.X && x <= rect.Right && y >= rect.Y && y <= rect.Bottom;

    private void ClearDropTargets()
    {
        _dropStripGroupId = null;
        _dropStripInsertIndex = 0;
        _dropStripLineX = 0.0;
        _dropBodyGroupId = null;
        _dropBodyZone = null;
    }

    private void ResetTabDragState(bool clearSuppressClick)
    {
        _pendingDragPane = null;
        _pendingDragGroup = null;
        _isDraggingTab = false;
        ClearDropTargets();
        if (clearSuppressClick)
        {
            _suppressNextTabClick = false;
        }
    }

    private void CloseAllPopovers()
    {
        _openMenuGroupId = null;
        _openTabListGroupId = null;
        _tabListFilter = string.Empty;
        _tabListHighlightIndex = 0;
        _focusTabListSearchOnNextLayout = false;
    }

    private void ToggleGroupTabList(string groupId)
    {
        _openMenuGroupId = null;
        if (string.Equals(_openTabListGroupId, groupId, StringComparison.Ordinal))
        {
            _openTabListGroupId = null;
            _tabListFilter = string.Empty;
            _tabListHighlightIndex = 0;
            _focusTabListSearchOnNextLayout = false;
        }
        else
        {
            _openTabListGroupId = groupId;
            _tabListFilter = string.Empty;
            _tabListHighlightIndex = 0;
            _focusTabListSearchOnNextLayout = true;
        }

        Bump();
    }

    private void SelectPaneFromTabList(DockGroup group, DockPane pane)
    {
        CloseAllPopovers();
        ActivatePane(pane);
        RequestRevealPane(group.Id, pane.Id, instant: false);
    }

    private GroupTabStripState GetOrCreateGroupStripState(string groupId)
    {
        if (_groupStripStates.TryGetValue(groupId, out var existing))
        {
            return existing;
        }

        var controller = new ScrollController
        {
            ScrollbarWidth = ScrollbarWidth.None,
            OverscrollBehaviorX = OverscrollBehavior.Contain,
            ScrollAnchoring = false,
        };
        var state = new GroupTabStripState(controller);
        Action<ScrollEvent> onScrolled = _ => UpdateGroupScrollVisuals(state);
        state.ScrolledHandler = onScrolled;
        controller.Scrolled += onScrolled;
        _groupStripStates[groupId] = state;
        return state;
    }

    private void PruneStaleGroupStripStates(HashSet<string> liveGroupIds)
    {
        List<string>? stale = null;
        foreach (var groupId in _groupStripStates.Keys)
        {
            if (!liveGroupIds.Contains(groupId))
            {
                stale ??= [];
                stale.Add(groupId);
            }
        }

        if (stale is null)
        {
            return;
        }

        for (var i = 0; i < stale.Count; i++)
        {
            if (_groupStripStates.Remove(stale[i], out var state))
            {
                state.Dispose();
            }
        }
    }

    private void ClearGroupStripStates()
    {
        foreach (var state in _groupStripStates.Values)
        {
            state.Dispose();
        }

        _groupStripStates.Clear();
    }

    private void QueueInitialGroupReveals()
    {
        if (Workspace is null)
        {
            return;
        }

        foreach (var group in Workspace.AllGroups())
        {
            var activePane = group.ActivePane ?? group.Panes.FirstOrDefault();
            if (activePane is null)
            {
                continue;
            }

            var state = GetOrCreateGroupStripState(group.Id);
            state.LastActivePaneId = activePane.Id;
            state.PendingRevealPaneId = activePane.Id;
            state.PendingRevealInstant = true;
            state.PendingRevealRetries = 3;
        }
    }

    private void RequestRevealPaneById(string paneId, bool instant)
    {
        if (Workspace is null)
        {
            return;
        }

        foreach (var group in Workspace.AllGroups())
        {
            for (var i = 0; i < group.Panes.Count; i++)
            {
                if (string.Equals(group.Panes[i].Id, paneId, StringComparison.Ordinal))
                {
                    RequestRevealPane(group.Id, paneId, instant);
                    return;
                }
            }
        }
    }

    private void RequestRevealPane(string groupId, string paneId, bool instant)
    {
        var state = GetOrCreateGroupStripState(groupId);
        state.LastActivePaneId = paneId;
        state.PendingRevealPaneId = paneId;
        state.PendingRevealInstant = instant;
        state.PendingRevealRetries = 3;

        if (IsMounted && Root is not null)
        {
            Root.RequestAfterLayout(() => SyncAllGroupTabStrips());
        }
    }

    private void SubscribeRootLayout()
    {
        var root = Root;
        if (ReferenceEquals(_subscribedRoot, root))
        {
            return;
        }

        UnsubscribeRootLayout();
        if (root is not null)
        {
            _subscribedRoot = root;
            _subscribedRoot.LayoutCompleted += HandleRootLayoutCompleted;
        }
    }

    private void UnsubscribeRootLayout()
    {
        if (_subscribedRoot is null)
        {
            return;
        }

        _subscribedRoot.LayoutCompleted -= HandleRootLayoutCompleted;
        _subscribedRoot = null;
    }

    private void HandleRootLayoutCompleted(UIRoot root)
    {
        if (!IsMounted)
        {
            return;
        }

        if (_focusTabListSearchOnNextLayout && _tabListSearchRef.Current is { IsAttached: true } searchEl)
        {
            _focusTabListSearchOnNextLayout = false;
            searchEl.Focus();
        }

        SyncAllGroupTabStrips();
    }

    private void SyncAllGroupTabStrips()
    {
        if (!IsMounted || Workspace is null)
        {
            return;
        }

        var needsRebuild = false;
        foreach (var group in Workspace.AllGroups())
        {
            if (!_groupStripStates.TryGetValue(group.Id, out var state))
            {
                continue;
            }

            var controller = state.ScrollController;
            var viewportRect = state.ViewportRef.Current is { IsAttached: true } viewportEl
                ? viewportEl.GetBoundingRect()
                : default;
            var metricsSynced = viewportRect.Width > 0.0
                && Math.Abs(controller.ViewportSize.Width - viewportRect.Width) <= 1.0;
            var maxX = double.IsFinite(controller.MaxOffset.X) ? Math.Max(0.0, controller.MaxOffset.X) : 0.0;
            var hasOverflow = maxX > 1.0;
            var overflowJustAppeared = !state.HasOverflow && hasOverflow;
            var viewportShrank = metricsSynced
                && state.LastSyncedViewportWidth > 0.0
                && viewportRect.Width < state.LastSyncedViewportWidth - 1.0;

            if (viewportShrank
                && string.IsNullOrEmpty(state.PendingRevealPaneId)
                && state.ActiveWasVisibleBeforeResize
                && group.ActivePane is { } resizedActive)
            {
                state.PendingRevealPaneId = resizedActive.Id;
                state.PendingRevealInstant = true;
                state.PendingRevealRetries = 3;
            }

            if (metricsSynced)
            {
                state.LastSyncedViewportWidth = viewportRect.Width;
            }

            var revealedThisPass = false;

            if (!string.IsNullOrEmpty(state.PendingRevealPaneId))
            {
                var revealPaneId = state.PendingRevealPaneId;
                if (!metricsSynced)
                {
                    if (state.PendingRevealRetries > 0)
                    {
                        state.PendingRevealRetries--;
                        Root?.RequestAfterLayout(SyncAllGroupTabStrips);
                    }
                    else
                    {
                        state.PendingRevealPaneId = null;
                    }
                }
                else if (TryRevealPaneInStrip(state, revealPaneId, maxX))
                {
                    state.PendingRevealPaneId = null;
                    state.PendingRevealRetries = 0;
                    revealedThisPass = true;
                }
                else if (state.PendingRevealRetries > 0)
                {
                    state.PendingRevealRetries--;
                    Root?.RequestAfterLayout(SyncAllGroupTabStrips);
                }
                else
                {
                    state.PendingRevealPaneId = null;
                }
            }

            // When overflow controls appear for the first time, the next layout pass narrows the viewport;
            // re-queue reveal for the active pane so it stays completely visible after the buttons appear.
            if (overflowJustAppeared && (revealedThisPass || group.ActivePane is not null))
            {
                var activeId = group.ActivePane?.Id;
                if (!string.IsNullOrEmpty(activeId))
                {
                    state.PendingRevealPaneId = activeId;
                    state.PendingRevealInstant = true;
                    state.PendingRevealRetries = 3;
                }
            }

            if (metricsSynced && group.ActivePane is { } currentActive)
            {
                state.ActiveWasVisibleBeforeResize = revealedThisPass || IsPaneVisibleInStrip(state, currentActive.Id, viewportRect);
            }

            if (UpdateGroupScrollVisuals(state, triggerBump: false))
            {
                needsRebuild = true;
            }
        }

        if (needsRebuild)
        {
            Bump();
        }
    }

    private bool IsPaneVisibleInStrip(GroupTabStripState state, string paneId, Rect viewportRect)
    {
        if (viewportRect.Width <= 0.0
            || !_tabRefs.TryGetValue(paneId, out var tabRef)
            || tabRef.Current is not { IsAttached: true } tabEl)
        {
            return false;
        }

        var tabRect = tabEl.GetBoundingRect();
        return tabRect.Width > 0.0
            && tabRect.Left >= viewportRect.Left - 1.0
            && tabRect.Right <= viewportRect.Right + 1.0;
    }

    private bool TryRevealPaneInStrip(GroupTabStripState state, string paneId, double maxX)
    {
        if (state.ViewportRef.Current is not { IsAttached: true } viewportEl
            || !_tabRefs.TryGetValue(paneId, out var tabRef)
            || tabRef.Current is not { IsAttached: true } tabEl)
        {
            return false;
        }

        var viewportRect = viewportEl.GetBoundingRect();
        var tabRect = tabEl.GetBoundingRect();
        if (viewportRect.Width <= 0.0 || tabRect.Width <= 0.0)
        {
            return false;
        }

        var controller = state.ScrollController;
        if (maxX <= 0.5)
        {
            if (controller.OffsetX > 0.5)
            {
                ScrollTabStripTo(controller, 0.0, instant: true);
            }

            return true;
        }

        var currentX = Math.Clamp(controller.OffsetX, 0.0, maxX);
        var targetX = ComputeScrollOffsetToRevealTab(
            currentX,
            maxX,
            viewportRect.Left,
            viewportRect.Right,
            tabRect.Left,
            tabRect.Right,
            TabRevealEdgePadding);

        if (Math.Abs(targetX - currentX) > 0.5)
        {
            ScrollTabStripTo(controller, targetX, state.PendingRevealInstant);
        }

        return true;
    }

    private bool UpdateGroupScrollVisuals(GroupTabStripState state, bool triggerBump = true)
    {
        var controller = state.ScrollController;
        var maxX = double.IsFinite(controller.MaxOffset.X) ? Math.Max(0.0, controller.MaxOffset.X) : 0.0;
        var offsetX = double.IsFinite(controller.OffsetX) ? Math.Clamp(controller.OffsetX, 0.0, maxX) : 0.0;

        var leftOpacity = maxX > 1.0 ? Math.Clamp((float)(offsetX / TabFadeMaskWidthPx), 0f, 1f) : 0f;
        var rightOpacity = maxX > 1.0 ? Math.Clamp((float)((maxX - offsetX) / TabFadeMaskWidthPx), 0f, 1f) : 0f;

        ApplyFadeOpacity(state.LeftFadeRef.Current, ref state.LastLeftFadeOpacity, leftOpacity);
        ApplyFadeOpacity(state.RightFadeRef.Current, ref state.LastRightFadeOpacity, rightOpacity);

        var hasOverflow = maxX > 1.0;
        var canScrollLeft = hasOverflow && offsetX > 1.0;
        var canScrollRight = hasOverflow && (maxX - offsetX) > 1.0;

        var changed = hasOverflow != state.HasOverflow
            || canScrollLeft != state.CanScrollLeft
            || canScrollRight != state.CanScrollRight;

        if (!changed)
        {
            return false;
        }

        state.HasOverflow = hasOverflow;
        state.CanScrollLeft = canScrollLeft;
        state.CanScrollRight = canScrollRight;

        if (triggerBump && IsMounted)
        {
            Bump();
        }

        return true;
    }

    private static void ApplyFadeOpacity(Element? element, ref float cached, float next)
    {
        if (MathF.Abs(cached - next) <= 0.005f)
        {
            return;
        }

        cached = next;
        if (element is { IsAttached: true })
        {
            element.SetStyleOverride("opacity", next.ToString("0.###", CultureInfo.InvariantCulture));
        }
    }

    private void HandleTabsWheel(GroupTabStripState state, WheelEvent e)
    {
        var controller = state.ScrollController;
        var maxX = double.IsFinite(controller.MaxOffset.X) ? Math.Max(0.0, controller.MaxOffset.X) : 0.0;
        if (maxX <= 0.5)
        {
            return;
        }

        // Let native horizontal trackpad / Shift+Wheel scrolling pass directly to AwAUI ScrollManager.
        if (Math.Abs(e.DeltaX) > 0.01f || Math.Abs(e.DeltaY) <= 0.01f)
        {
            return;
        }

        var deltaPx = e.DeltaMode switch
        {
            WheelDeltaMode.Line => e.DeltaY * 36.0,
            WheelDeltaMode.Page => e.DeltaY * Math.Max(120.0, controller.ViewportSize.Width * 0.8),
            _ => e.DeltaY,
        };

        var targetX = Math.Clamp(controller.OffsetX + deltaPx, 0.0, maxX);
        if (Math.Abs(targetX - controller.OffsetX) > 0.25)
        {
            controller.JumpTo(targetX, 0.0);
            UpdateGroupScrollVisuals(state);
        }

        e.PreventDefault();
        e.StopPropagation();
    }

    private void ScrollGroupTabsBy(GroupTabStripState state, int direction)
    {
        var controller = state.ScrollController;
        var maxX = double.IsFinite(controller.MaxOffset.X) ? Math.Max(0.0, controller.MaxOffset.X) : 0.0;
        if (maxX <= 0.5)
        {
            return;
        }

        var viewportWidth = controller.ViewportSize.Width;
        var step = Math.Max(140.0, viewportWidth * 0.65);
        var targetX = Math.Clamp(controller.OffsetX + (direction * step), 0.0, maxX);
        ScrollTabStripTo(controller, targetX, instant: false);
        UpdateGroupScrollVisuals(state);
    }

    private void ScrollTabStripTo(ScrollController controller, double targetX, bool instant)
    {
        if (instant || AwProjectSwitchMotion.ResolveEffectiveMotionLevel(Root) != ArcMotionLevel.Full)
        {
            controller.JumpTo(targetX, 0.0);
        }
        else
        {
            _ = controller.ScrollTo(targetX, 0.0, TabRevealAnimation);
        }
    }

    private sealed class GroupTabStripState : IDisposable
    {
        public GroupTabStripState(ScrollController scrollController)
        {
            ScrollController = scrollController;
        }

        public ScrollController ScrollController { get; }

        public Ref<Element> ViewportRef { get; } = new();

        public Ref<Element> LeftFadeRef { get; } = new();

        public Ref<Element> RightFadeRef { get; } = new();

        public Ref<Element> PickerTriggerRef { get; } = new();

        public Ref<Element> MenuTriggerRef { get; } = new();

        public Action<ScrollEvent>? ScrolledHandler { get; set; }

        public bool HasOverflow { get; set; }

        public bool CanScrollLeft { get; set; }

        public bool CanScrollRight { get; set; }

        public float LastLeftFadeOpacity = -1f;

        public float LastRightFadeOpacity = -1f;

        public string? LastActivePaneId { get; set; }

        public string? PendingRevealPaneId { get; set; }

        public bool PendingRevealInstant { get; set; }

        public int PendingRevealRetries { get; set; }

        public double LastSyncedViewportWidth { get; set; }

        public bool ActiveWasVisibleBeforeResize { get; set; }

        public void Dispose()
        {
            if (ScrolledHandler is not null)
            {
                ScrollController.Scrolled -= ScrolledHandler;
                ScrolledHandler = null;
            }
        }
    }
}
