using System.Globalization;
using AwA.Arc;
using AwA.Arc.Motion;
using AwAUI.UI;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Shell;

namespace Octopus.App.Sidebar;

/// <summary>
/// Expandable project group folder/capsule rendered inside <see cref="AwProjectRailView"/>.
/// Shows a 2x2 color/thumbnail preview square when collapsed and a tinted 40px capsule of child project chips when expanded.
/// Opening and closing springs the frame height on <see cref="ArcSpring.Settle"/> (<c>0.33s</c>, bounce <c>0</c>) while
/// cross-fading the folder and capsule, reversing smoothly on mid-flight clicks and jumping under reduced motion.
/// 1:1 AwAUI counterpart of <c>ProjectGroupView</c>.
/// </summary>
public sealed class AwProjectGroupView : Component
{
    private const double DefaultFolderHeight = 36.0;

    private readonly Ref<Element> _frameRef = new();
    private readonly Ref<Element> _folderRef = new();
    private readonly Ref<Element> _capsuleRef = new();
    private MotionValue? _openness;
    private double _folderHeight = DefaultFolderHeight;
    private double _openHeight = DefaultFolderHeight;
    private bool _lastExpanded;
    private string? _lastGroupId;
    private int _lastMemberCount;
    private bool _isAnimating;
    private bool _pendingAnimate;
    private bool _pendingTargetExpanded;
    private bool _needsRemeasure;
    private int _generation;

    public AwProjectGroupItem? Group { get; set; }

    public IReadOnlyList<AwProjectChipItem> Members { get; set; } = [];

    public AwSidebarState? State { get; set; }

    public string? ActiveProjectId { get; set; }

    public Action<string>? OnToggleGroup { get; set; }

    public Action<string>? OnSelectProject { get; set; }

    public string? DraggingProjectId { get; set; }

    public AwRailDropPlan? DropPlan { get; set; }

    public Action<string, PointerEvent>? OnProjectPointerDown { get; set; }

    /// <summary>Notifies the parent rail whenever animated height changes so the active pill tracks in lockstep.</summary>
    public Action? OnLayoutHeightChanged { get; set; }

    /// <summary>Optional clock override for deterministic headless animation tests.</summary>
    public UIClock? ClockOverride { get; set; }

    /// <summary>Optional motion level override for deterministic tests.</summary>
    public Func<ArcMotionLevel>? MotionLevelOverride { get; set; }

    /// <summary>Current normalized openness in <c>[0, 1]</c> (<c>0</c> = folder, <c>1</c> = capsule).</summary>
    public double Openness => _openness?.Peek() ?? (Group?.IsExpanded == true ? 1.0 : 0.0);

    /// <summary>True while the folder-to-capsule height spring and cross-fade are running.</summary>
    public bool IsAnimating => _isAnimating;

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
        AwSidebarStyles.EnsureRegistered();
        var isExpanded = Group?.IsExpanded == true;
        _lastExpanded = isExpanded;
        _lastGroupId = Group?.Id;
        _lastMemberCount = Members.Count;
        _isAnimating = false;
        _pendingAnimate = false;
        _needsRemeasure = false;
        _openness = new MotionValue(isExpanded ? 1.0 : 0.0)
        {
            OnUpdate = OnOpennessUpdated,
        };
    }

    protected override void OnUnmount()
    {
        _generation++;
        _isAnimating = false;
        _pendingAnimate = false;
        _needsRemeasure = false;
        _openness?.Dispose();
        _openness = null;
    }

    protected override Node Build()
    {
        AwSidebarStyles.EnsureRegistered();
        var group = Group;
        if (group is null)
        {
            return new Fragment([]);
        }

        var hasActive = Members.Any(m => string.Equals(m.Id, ActiveProjectId, StringComparison.Ordinal));
        var countText = Members.Count == 1
            ? AppLangResources.Get(AppLangResourceKind.GroupProjectCountOne)
            : AppLangResources.Format(AppLangResourceKind.GroupProjectCount, Members.Count);
        var tip = $"{group.Name} · {countText}";

        var groupDropKind = DropPlan is { } plan
            && string.Equals(plan.TargetGroupId, group.Id, StringComparison.Ordinal)
            && string.IsNullOrEmpty(plan.TargetProjectId)
                ? plan.Kind
                : AwRailDropKind.None;

        var isExpanded = group.IsExpanded;
        var animating = _isAnimating;
        var openness = Math.Clamp(_openness?.Peek() ?? (isExpanded ? 1.0 : 0.0), 0.0, 1.0);
        var showFolder = animating || !isExpanded;
        var showCapsule = animating || isExpanded;

        var frameChildren = new NodeList();
        if (showFolder)
        {
            var folderLayer = new Div
            {
                Key = "folder",
                Ref = _folderRef,
                Class = "octopus-rail-group-layer folder",
                Style = animating
                    ? FormattableString.Invariant(
                        $"opacity:{1.0 - openness:0.###};pointer-events:{(!isExpanded ? "auto" : "none")};z-index:{(!isExpanded ? "2" : "1")};")
                    : null,
                Children = [BuildFolderContent(group, hasActive, tip, groupDropKind)],
            };
            frameChildren.Add(folderLayer);
        }

        if (showCapsule)
        {
            var capsuleLayer = new Div
            {
                Key = "capsule",
                Ref = _capsuleRef,
                Class = "octopus-rail-group-layer capsule",
                Style = animating
                    ? FormattableString.Invariant(
                        $"opacity:{openness:0.###};pointer-events:{(isExpanded ? "auto" : "none")};z-index:{(isExpanded ? "2" : "1")};")
                    : null,
                Children = [BuildCapsuleContent(group, tip, groupDropKind)],
            };
            frameChildren.Add(capsuleLayer);
        }

        var frame = new Div
        {
            Ref = _frameRef,
            Class = animating ? "octopus-rail-group-frame animating" : "octopus-rail-group-frame",
            Style = animating
                ? FormattableString.Invariant($"height:{ComputeFrameHeight(openness):0.##}px;")
                : null,
            Children = frameChildren,
        };
        frame.Attributes["data-slot"] = "rail-group-frame";

        var rootChildren = new NodeList { frame };
        if (groupDropKind == AwRailDropKind.InsertBefore)
        {
            var beforeLine = new Div { Class = "octopus-rail-drop-line before" };
            beforeLine.Attributes["data-drop-mark"] = "before";
            rootChildren.Add(beforeLine);
        }
        else if (groupDropKind == AwRailDropKind.InsertAfter)
        {
            var afterLine = new Div { Class = "octopus-rail-drop-line after" };
            afterLine.Attributes["data-drop-mark"] = "after";
            rootChildren.Add(afterLine);
        }

        var root = new Div
        {
            Class = "octopus-rail-group-root",
            Children = rootChildren,
        };
        root.Attributes["data-project-group"] = group.Id;
        root.Attributes["data-rail-slot-kind"] = "group";
        root.Attributes["data-rail-slot-id"] = group.Id;
        root.Attributes["data-expanded"] = isExpanded ? "true" : "false";
        root.Attributes["data-animating"] = animating ? "true" : "false";

        if ((_pendingAnimate || _needsRemeasure) && Root is { } uiRoot)
        {
            var startSpring = _pendingAnimate;
            var targetOpen = _pendingTargetExpanded;
            var expectedGen = _generation;
            _pendingAnimate = false;
            _needsRemeasure = false;
            uiRoot.RequestAfterLayout(() => MeasureAndRunAfterLayout(startSpring, targetOpen, expectedGen));
        }

        return root;
    }

    private Node BuildFolderContent(
        AwProjectGroupItem group,
        bool hasActive,
        string tip,
        AwRailDropKind groupDropKind)
    {
        var tiles = new NodeList();
        for (var i = 0; i < 4; i++)
        {
            if (i < Members.Count)
            {
                var member = Members[i];
                var thumb = AwSidebarStyles.TryLoadIconImage(member.IconImagePath, member.Id);
                if (thumb is not null)
                {
                    tiles.Add(new Div
                    {
                        Class = "octopus-rail-group-preview-cell",
                        Children =
                        [
                            new Image
                            {
                                Source = thumb,
                                Alt = member.Name,
                                Class = "octopus-rail-chip-img",
                            },
                        ],
                    });
                }
                else
                {
                    // 1:1 with Avalonia ProjectGroupView: clean solid color swatches (no illegible micro-letters inside 8x8 tiles).
                    tiles.Add(new Div
                    {
                        Class = "octopus-rail-group-preview-cell",
                        Style = $"background-color:{member.BackgroundHex};",
                    });
                }
            }
            else
            {
                tiles.Add(new Div
                {
                    Class = "octopus-rail-group-preview-cell",
                    Style = "background-color:#8080882E;",
                });
            }
        }

        var folderBg = AwSidebarStyles.WithAlpha(group.TintHex, 0.26);
        var folderBorder = AwSidebarStyles.WithAlpha(group.TintHex, 0.58);

        var folder = new Div
        {
            Class = hasActive ? "octopus-rail-tile active" : "octopus-rail-tile inactive",
            Style = $"background-color:{folderBg};",
            OnClick = e =>
            {
                if (AwSidebarStyles.IsContextMenuGesture(e))
                {
                    return;
                }

                OnToggleGroup?.Invoke(group.Id);
            },
            Children =
            [
                new Div
                {
                    Class = "octopus-rail-group-preview-grid",
                    Children = tiles,
                },
            ],
        };
        folder.Attributes["data-rail-group-folder"] = group.Id;
        folder.Attributes["title"] = tip;
        folder.Attributes["aria-label"] = tip;

        var slotChildren = new NodeList();
        if (groupDropKind == AwRailDropKind.MoveIntoGroup && !group.IsExpanded)
        {
            var dropRing = new Div { Class = "octopus-rail-drop-ring" };
            dropRing.Attributes["data-drop-mark"] = "into-group";
            slotChildren.Add(dropRing);
        }

        if (hasActive)
        {
            slotChildren.Add(new Div { Class = "octopus-rail-slot-ring active" });
        }
        else
        {
            slotChildren.Add(new Div
            {
                Class = "octopus-rail-slot-ring",
                Style = $"border:1px solid {folderBorder};",
            });
        }

        slotChildren.Add(folder);

        var groupActivity = AggregateActivity(Members);
        if (groupActivity != AwSessionActivity.Idle)
        {
            slotChildren.Add(AwProjectRailView.BuildChipActivityBadge(groupActivity));
        }

        var slot = new Div
        {
            Class = "octopus-rail-slot",
            Children = slotChildren,
        };
        if (hasActive && !group.IsExpanded)
        {
            slot.Attributes["data-rail-pill-target"] = "group:" + group.Id;
        }

        var slotted = AwProjectRailView.WrapRailTooltip(slot, tip, $"rail-group-folder-tip-{group.Id}");
        if (State is null)
        {
            return slotted;
        }

        return new ContextMenu
        {
            Key = $"rail-group-ctx-{group.Id}",
            Items = BuildGroupContextMenuItems(State, group),
            Children = [slotted],
        };
    }

    private Div BuildCapsuleContent(
        AwProjectGroupItem group,
        string tip,
        AwRailDropKind groupDropKind)
    {
        var capsuleBg = AwSidebarStyles.WithAlpha(group.TintHex, 0.14);
        var capsuleBorder = AwSidebarStyles.WithAlpha(group.TintHex, 0.52);

        var headerBtn = new Div
        {
            Class = "octopus-rail-group-header",
            OnClick = e =>
            {
                if (AwSidebarStyles.IsContextMenuGesture(e))
                {
                    return;
                }

                OnToggleGroup?.Invoke(group.Id);
            },
            Children = [new Svg(ArcIcons.FolderOpen) { Style = $"width:var(--octopus-project-chip-icon-size, 14px);height:var(--octopus-project-chip-icon-size, 14px);color:{group.TintHex};" }],
        };
        headerBtn.Attributes["data-rail-group-header"] = group.Id;
        headerBtn.Attributes["title"] = tip;
        headerBtn.Attributes["aria-label"] = tip;

        var tippedHeader = AwProjectRailView.WrapRailTooltip(headerBtn, tip, $"rail-group-hdr-tip-{group.Id}");
        var headerNode = State is null
            ? tippedHeader
            : new ContextMenu
            {
                Key = $"rail-group-hdr-ctx-{group.Id}",
                Items = BuildGroupContextMenuItems(State, group),
                Children = [tippedHeader],
            };

        var capsuleChildren = new NodeList { headerNode };
        foreach (var member in Members)
        {
            var isMemberActive = string.Equals(member.Id, ActiveProjectId, StringComparison.Ordinal);
            var isMemberDragging = string.Equals(member.Id, DraggingProjectId, StringComparison.Ordinal);
            var memberDropKind = DropPlan is { } memberPlan
                && string.Equals(memberPlan.TargetProjectId, member.Id, StringComparison.Ordinal)
                    ? memberPlan.Kind
                    : AwRailDropKind.None;
            capsuleChildren.Add(AwProjectRailView.BuildProjectSlot(
                member,
                isMemberActive,
                OnSelectProject,
                isMemberDragging,
                memberDropKind,
                OnProjectPointerDown,
                State));
        }

        if (groupDropKind == AwRailDropKind.MoveIntoGroup && group.IsExpanded)
        {
            var dropRing = new Div { Class = "octopus-rail-drop-ring group-capsule" };
            dropRing.Attributes["data-drop-mark"] = "into-group";
            capsuleChildren.Add(dropRing);
        }

        return new Div
        {
            Class = "octopus-rail-group-capsule",
            Style = $"background-color:{capsuleBg};border:1px solid {capsuleBorder};",
            Children = capsuleChildren,
        };
    }

    private void HandleExpandedChanged(bool open)
    {
        var level = AwProjectSwitchMotion.ResolveEffectiveMotionLevel(Root, MotionLevelOverride, ClockOverride);
        var clock = ClockOverride ?? Root?.Clock;
        if (level != ArcMotionLevel.Full || clock is null || _openness is null)
        {
            SnapTo(open);
            OnLayoutHeightChanged?.Invoke();
            return;
        }

        var measuredFolder = _folderRef.Current?.GetBoundingRect().Height ?? 0.0;
        if (measuredFolder > 0.0)
        {
            _folderHeight = measuredFolder;
        }

        var measuredCapsule = _capsuleRef.Current?.GetBoundingRect().Height ?? 0.0;
        if (measuredCapsule > 0.0)
        {
            _openHeight = Math.Max(_folderHeight, measuredCapsule);
        }

        var generation = ++_generation;
        _pendingTargetExpanded = open;

        // If already mid-flight with both layers mounted and measured, reverse immediately preserving spring velocity.
        if (_isAnimating
            && _folderRef.Current is not null
            && _capsuleRef.Current is not null
            && _openHeight > _folderHeight)
        {
            _pendingAnimate = false;
            StartSpring(clock, open, generation);
            return;
        }

        if (!_isAnimating)
        {
            _openness.Jump(open ? 0.0 : 1.0);
        }

        _isAnimating = true;
        _pendingAnimate = true;
    }

    private void MeasureAndRunAfterLayout(bool startSpring, bool targetOpen, int expectedGen)
    {
        if (!IsMounted || expectedGen != _generation || _openness is null)
        {
            return;
        }

        var measuredFolder = _folderRef.Current?.GetBoundingRect().Height ?? 0.0;
        if (measuredFolder > 0.0)
        {
            _folderHeight = measuredFolder;
        }

        var measuredCapsule = _capsuleRef.Current?.GetBoundingRect().Height ?? 0.0;
        if (measuredCapsule > 0.0)
        {
            _openHeight = Math.Max(_folderHeight, measuredCapsule);
        }

        if (measuredCapsule <= 0.0 && _openHeight <= _folderHeight)
        {
            SnapTo(targetOpen);
            Invalidate();
            OnLayoutHeightChanged?.Invoke();
            return;
        }

        ApplyOpenness(_openness.Peek());

        if (!startSpring)
        {
            return;
        }

        var clock = ClockOverride ?? Root?.Clock;
        if (clock is null)
        {
            FinishAnimation(targetOpen);
            return;
        }

        StartSpring(clock, targetOpen, expectedGen);
    }

    private void StartSpring(UIClock clock, bool open, int expectedGen)
    {
        if (_openness is not { } openness)
        {
            FinishAnimation(open);
            return;
        }

        var target = open ? 1.0 : 0.0;
        openness.AnimateTo(
            clock,
            target,
            ArcSpring.Settle,
            initialVelocity: null,
            onSettled: () =>
            {
                if (!IsMounted || expectedGen != _generation)
                {
                    return;
                }

                FinishAnimation(open);
            });
    }

    private void OnOpennessUpdated(double value)
    {
        if (!IsMounted || !_isAnimating)
        {
            return;
        }

        ApplyOpenness(value);
        OnLayoutHeightChanged?.Invoke();
    }

    private void ApplyOpenness(double value)
    {
        var openness = Math.Clamp(value, 0.0, 1.0);
        var height = ComputeFrameHeight(openness);
        _frameRef.Current?.SetStyleOverride("height", FormattableString.Invariant($"{height:0.##}px"));
        _folderRef.Current?.SetStyleOverride("opacity", (1.0 - openness).ToString("0.###", CultureInfo.InvariantCulture));
        _capsuleRef.Current?.SetStyleOverride("opacity", openness.ToString("0.###", CultureInfo.InvariantCulture));
    }

    private double ComputeFrameHeight(double openness) =>
        _folderHeight + ((_openHeight - _folderHeight) * Math.Clamp(openness, 0.0, 1.0));

    private void FinishAnimation(bool open)
    {
        _isAnimating = false;
        _pendingAnimate = false;
        _needsRemeasure = false;
        _openness?.Jump(open ? 1.0 : 0.0);
        ClearStyleOverrides();
        Invalidate();
        OnLayoutHeightChanged?.Invoke();
    }

    private void SnapTo(bool open)
    {
        _generation++;
        _isAnimating = false;
        _pendingAnimate = false;
        _needsRemeasure = false;
        _openness?.Jump(open ? 1.0 : 0.0);
        ClearStyleOverrides();
    }

    private void ClearStyleOverrides()
    {
        _frameRef.Current?.SetStyleOverride("height", null);
        _folderRef.Current?.SetStyleOverride("opacity", null);
        _capsuleRef.Current?.SetStyleOverride("opacity", null);
    }

    internal static IReadOnlyList<ArcMenuItem> BuildGroupContextMenuItems(AwSidebarState state, AwProjectGroupItem group)
    {
        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var groupIndex = -1;
        for (var i = 0; i < state.Groups.Count; i++)
        {
            if (string.Equals(state.Groups[i].Id, group.Id, StringComparison.Ordinal))
            {
                groupIndex = i;
                break;
            }
        }

        var canMoveUp = groupIndex > 0;
        var canMoveDown = groupIndex >= 0 && groupIndex < state.Groups.Count - 1;
        var mergeLabel = (group.IsMergedWorkspaces ? "✓ " : string.Empty)
            + AppLangResources.Get(AppLangResourceKind.GroupMergeWorkspaces);

        return
        [
            new ArcMenuItem(
                Id: "group-rename",
                Label: AppLangResources.Get(AppLangResourceKind.RenameGroup),
                Icon: ArcIcons.Pencil,
                OnClick: () => state.RequestRenameGroup(group)),
            new ArcMenuItem(
                Id: "group-appearance",
                Label: AppLangResources.Get(AppLangResourceKind.GroupColor),
                Icon: ArcIcons.Palette,
                OnClick: () => state.RequestGroupAppearance(group)),
            ArcMenuItem.Separator("group-ctx-sep-order"),
            new ArcMenuItem(
                Id: "group-move-up",
                Label: isZh ? "上移" : "Move Up",
                Icon: ArcIcons.ArrowUp,
                IsEnabled: canMoveUp,
                OnClick: () => state.RequestMoveGroup(group.Id, moveUp: true)),
            new ArcMenuItem(
                Id: "group-move-down",
                Label: isZh ? "下移" : "Move Down",
                Icon: ArcIcons.ArrowDown,
                IsEnabled: canMoveDown,
                OnClick: () => state.RequestMoveGroup(group.Id, moveUp: false)),
            ArcMenuItem.Separator("group-ctx-sep-merge"),
            new ArcMenuItem(
                Id: "group-toggle-merge",
                Label: mergeLabel,
                Icon: ArcIcons.Link,
                OnClick: () => state.RequestToggleGroupMergeWorkspaces(group.Id, !group.IsMergedWorkspaces)),
            ArcMenuItem.Separator("group-ctx-sep-danger"),
            new ArcMenuItem(
                Id: "group-remove",
                Label: AppLangResources.Get(AppLangResourceKind.RemoveGroup),
                Icon: ArcIcons.Trash2,
                Danger: true,
                OnClick: () => state.RequestRemoveGroup(group)),
        ];
    }

    private static AwSessionActivity AggregateActivity(IReadOnlyList<AwProjectChipItem> members)
    {
        var hasError = false;
        var hasWorking = false;
        var hasDone = false;
        foreach (var m in members)
        {
            switch (m.Activity)
            {
                case AwSessionActivity.Waiting:
                    return AwSessionActivity.Waiting;
                case AwSessionActivity.Error:
                    hasError = true;
                    break;
                case AwSessionActivity.Working:
                    hasWorking = true;
                    break;
                case AwSessionActivity.Done:
                    hasDone = true;
                    break;
            }
        }

        if (hasError)
        {
            return AwSessionActivity.Error;
        }

        if (hasWorking)
        {
            return AwSessionActivity.Working;
        }

        return hasDone ? AwSessionActivity.Done : AwSessionActivity.Idle;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwProjectGroupView o
        && Equals(o.Group, Group)
        && ReferenceEquals(o.Members, Members)
        && ReferenceEquals(o.State, State)
        && string.Equals(o.ActiveProjectId, ActiveProjectId, StringComparison.Ordinal)
        && string.Equals(o.DraggingProjectId, DraggingProjectId, StringComparison.Ordinal)
        && Equals(o.DropPlan, DropPlan)
        && ReferenceEquals(o.ClockOverride, ClockOverride)
        && ReferenceEquals(o.MotionLevelOverride, MotionLevelOverride);

    protected override void AdoptProps(Component other)
    {
        var o = (AwProjectGroupView)other;
        var prevGroupId = _lastGroupId;
        var prevExpanded = _lastExpanded;
        var prevMemberCount = _lastMemberCount;

        Group = o.Group;
        Members = o.Members;
        State = o.State;
        ActiveProjectId = o.ActiveProjectId;
        OnToggleGroup = o.OnToggleGroup;
        OnSelectProject = o.OnSelectProject;
        DraggingProjectId = o.DraggingProjectId;
        DropPlan = o.DropPlan;
        OnProjectPointerDown = o.OnProjectPointerDown;
        OnLayoutHeightChanged = o.OnLayoutHeightChanged;
        ClockOverride = o.ClockOverride;
        MotionLevelOverride = o.MotionLevelOverride;

        var nextGroupId = Group?.Id;
        var nextExpanded = Group?.IsExpanded == true;
        var nextMemberCount = Members.Count;

        if (!IsMounted)
        {
            _lastGroupId = nextGroupId;
            _lastExpanded = nextExpanded;
            _lastMemberCount = nextMemberCount;
            _isAnimating = false;
            _pendingAnimate = false;
            _needsRemeasure = false;
            _openness?.Jump(nextExpanded ? 1.0 : 0.0);
            return;
        }

        if (!string.Equals(prevGroupId, nextGroupId, StringComparison.Ordinal))
        {
            _lastGroupId = nextGroupId;
            _lastExpanded = nextExpanded;
            _lastMemberCount = nextMemberCount;
            SnapTo(nextExpanded);
            return;
        }

        if (prevExpanded != nextExpanded)
        {
            _lastExpanded = nextExpanded;
            _lastMemberCount = nextMemberCount;
            HandleExpandedChanged(nextExpanded);
            return;
        }

        if (_isAnimating && prevMemberCount != nextMemberCount)
        {
            _needsRemeasure = true;
        }

        _lastMemberCount = nextMemberCount;
    }
}
