using System.Globalization;
using AwA.Arc;
using AwA.Arc.Motion;
using AwAUI;
using AwAUI.Controls.Primitives;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.Common.Icons;
using Octopus.App.Localization;
using Octopus.App.Shell;

namespace Octopus.App.Sidebar;

public enum AwRailDropKind
{
    None,
    InsertBefore,
    InsertAfter,
    GroupWith,
    MoveIntoGroup,
    UngroupToRail,
}

public sealed record AwRailDropPlan(
    AwRailDropKind Kind,
    string? TargetProjectId = null,
    string? TargetGroupId = null,
    int? InsertIndex = null);

/// <summary>
/// Leftmost 46px/54px vertical icon rail (<c>data-slot="octopus-rail"</c>):
/// Top fixed section (Bot entry chip + divider),
/// middle scrollable project list (chips, collapsible/expandable group capsules, pointer-capture drag-and-drop
/// reorder/grouping/ungrouping, gliding spring active pill, "+" New Project and FolderInput Import External ghost icon buttons),
/// and bottom utility dock ("..." hover-expanding overflow drawer, pinned Plugin Marketplace, and Settings gear).
/// 1:1 AwAUI counterpart of <c>ProjectRailView</c>.
/// </summary>
public sealed class AwProjectRailView : Component
{
    /// <summary>Pointer travel distance in pixels before a chip press enters drag mode.</summary>
    public const double DragThreshold = 6.0;

    /// <summary>Top/bottom edge fraction of a chip or group slot that inserts before/after instead of grouping.</summary>
    public const double EdgeZoneRatio = 0.28;

    private const double ActivePillHeight = 20.0;
    private static readonly SpringSpec SwitchSpring = SpringSpec.FromVisual(0.28, 0.15);
    private static readonly TimeSpan OverflowCloseDelay = TimeSpan.FromMilliseconds(220);
    private static readonly string[] FallbackBotPalette = ["#0EA5E9", "#6366F1", "#10B981", "#F59E0B"];

    private readonly Ref<Element> _railRootRef = new();
    private readonly Ref<Element> _entriesHostRef = new();
    private readonly Ref<Element> _activePillRef = new();
    private MotionValue? _activePillY;
    private IDisposable? _overflowCloseHandle;
    private bool _activePillPlaced;
    private double _activePillTargetY;
    private string? _lastActiveSelectionKey;
    private bool _pillSyncScheduled;

    // Pointer-capture drag-and-drop state
    private string? _pressedProjectId;
    private long _pressPointerId;
    private double _pressStartX;
    private double _pressStartY;
    private double _dragCurrentY;
    private bool _isDragging;
    private string? _draggingProjectId;
    private AwRailDropPlan? _currentDropPlan;
    private string? _suppressNextClickProjectId;

    public AwSidebarState? State { get; set; }

    public bool IsDragging => _isDragging;

    public string? DraggingProjectId => _draggingProjectId;

    public AwRailDropPlan? CurrentDropPlan => _currentDropPlan;

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
        AwSidebarStyles.EnsureRegistered();
        _activePillY = new MotionValue(0.0)
        {
            OnUpdate = ApplyPillY,
        };
        _activePillPlaced = false;
        _lastActiveSelectionKey = null;

        State?.Changed += OnStateChanged;

        AppLangResources.LanguageChanged += OnLanguageChanged;
        SchedulePillSync();
    }

    protected override void OnUnmount()
    {
        State?.Changed -= OnStateChanged;

        AppLangResources.LanguageChanged -= OnLanguageChanged;
        CancelOverflowCloseTimer();
        ResetDragState();
        _activePillY?.Dispose();
        _activePillY = null;
        _activePillPlaced = false;
        _lastActiveSelectionKey = null;
        _pillSyncScheduled = false;
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        Invalidate();
        SchedulePillSync();
    }

    private void OnLanguageChanged(object? sender, string e) => Invalidate();

    protected override Node Build()
    {
        AwSidebarStyles.EnsureRegistered();
        var state = State;

        // 1. TOP fixed section: Bot entry chip + fine divider
        var topChildren = new NodeList
        {
            BuildBotEntrySlot(state),
            new Div { Class = "octopus-rail-divider" },
        };

        // 2. MIDDLE scrollable project list + gliding spring active pill + "+" & Import External
        var projectEntries = new NodeList();
        var activeProjectId = state is not null && !state.IsBotMode && !state.IsPluginMarketplaceActive
            ? state.CurrentProject?.Id
            : null;
        var hasVisibleActiveTarget = false;

        if (state is not null)
        {
            var visibleProjects = state.VisibleProjectsForCurrentDevice();
            var ungrouped = visibleProjects.Where(static p => string.IsNullOrEmpty(p.GroupId)).ToList();
            foreach (var proj in ungrouped)
            {
                var isActive = string.Equals(proj.Id, activeProjectId, StringComparison.Ordinal);
                if (isActive)
                {
                    hasVisibleActiveTarget = true;
                }

                var isDragged = _isDragging && string.Equals(proj.Id, _draggingProjectId, StringComparison.Ordinal);
                var dropKind = _currentDropPlan is { } plan
                    && string.Equals(plan.TargetProjectId, proj.Id, StringComparison.Ordinal)
                        ? plan.Kind
                        : AwRailDropKind.None;

                projectEntries.Add(BuildProjectSlot(
                    proj,
                    isActive,
                    HandleProjectClick,
                    isDragged,
                    dropKind,
                    BeginProjectPress,
                    state));
            }

            foreach (var group in state.Groups)
            {
                var members = visibleProjects.Where(p => string.Equals(p.GroupId, group.Id, StringComparison.Ordinal)).ToList();
                if (members.Count == 0)
                {
                    continue;
                }

                if (activeProjectId is not null && members.Any(m => string.Equals(m.Id, activeProjectId, StringComparison.Ordinal)))
                {
                    hasVisibleActiveTarget = true;
                }

                projectEntries.Add(new AwProjectGroupView
                {
                    Key = $"rail-group-{group.Id}",
                    Group = group,
                    Members = members,
                    State = state,
                    ActiveProjectId = activeProjectId,
                    OnToggleGroup = HandleGroupToggleClick,
                    OnSelectProject = HandleProjectClick,
                    DraggingProjectId = _isDragging ? _draggingProjectId : null,
                    DropPlan = _isDragging ? _currentDropPlan : null,
                    OnProjectPointerDown = BeginProjectPress,
                    OnLayoutHeightChanged = SchedulePillSync,
                });
            }
        }

        var newProjectLabel = AppLangResources.Get(AppLangResourceKind.NewProject);
        var newProjectBtn = new Div
        {
            Class = "octopus-rail-icon-btn",
            OnClick = _ => state?.RequestNewProject(),
            Children = [new Svg(ArcIcons.Plus) { Style = "width:var(--octopus-top-icon-size, 14px);height:var(--octopus-top-icon-size, 14px);" }],
        };
        newProjectBtn.Attributes["data-slot"] = "rail-new-project-btn";
        newProjectBtn.Attributes["title"] = newProjectLabel;
        newProjectBtn.Attributes["aria-label"] = newProjectLabel;
        projectEntries.Add(WrapRailTooltip(newProjectBtn, newProjectLabel, "rail-new-project-tip"));

        var importLabel = AppLangResources.Get(AppLangResourceKind.ExternalImportTooltip);
        var importBtn = new Div
        {
            Class = "octopus-rail-icon-btn",
            OnClick = _ => state?.RequestImportExternal(),
            Children = [new Svg(AwSidebarStyles.FolderInputIcon) { Style = "width:var(--octopus-top-icon-size, 14px);height:var(--octopus-top-icon-size, 14px);" }],
        };
        importBtn.Attributes["data-slot"] = "rail-import-external-btn";
        importBtn.Attributes["title"] = importLabel;
        importBtn.Attributes["aria-label"] = importLabel;
        projectEntries.Add(WrapRailTooltip(importBtn, importLabel, "rail-import-external-tip"));

        // Single gliding spring active pill inside RailEntriesHost
        var currentPillY = _activePillY?.Peek() ?? 0.0;
        var pillClass = hasVisibleActiveTarget ? "octopus-rail-active-pill" : "octopus-rail-active-pill hidden";
        var activePill = new Div
        {
            Ref = _activePillRef,
            Class = pillClass,
            Style = FormattableString.Invariant($"transform:translateY({currentPillY:0.##}px);"),
        };
        activePill.Attributes["data-slot"] = "rail-active-pill";

        var entriesHostChildren = new NodeList
        {
            activePill,
            new Div
            {
                Class = "octopus-rail-entries-stack",
                Children = projectEntries,
            },
        };

        if (_isDragging && _draggingProjectId is not null && state is not null)
        {
            var draggedProject = state.Projects.FirstOrDefault(p => string.Equals(p.Id, _draggingProjectId, StringComparison.Ordinal));
            if (draggedProject is not null)
            {
                entriesHostChildren.Add(BuildDragGhost(draggedProject));
            }
        }

        var entriesHost = new Div
        {
            Ref = _entriesHostRef,
            Class = _isDragging ? "octopus-rail-entries-host dragging" : "octopus-rail-entries-host",
            Children = entriesHostChildren,
        };

        // 3. BOTTOM utility dock: subtle divider + "..." hover overflow drawer + pinned Marketplace + Settings
        var bottomChildren = BuildBottomDock(state);

        SchedulePillSync();

        var rail = new Div
        {
            Ref = _railRootRef,
            Class = _isDragging ? "octopus-rail-column dragging" : "octopus-rail-column",
            TabIndex = -1,
            OnPointerMove = HandleRailPointerMove,
            OnPointerUp = HandleRailPointerUp,
            OnPointerCancel = HandleRailPointerCancel,
            OnKeyDown = HandleRailKeyDown,
            Children =
            [
                new Div
                {
                    Class = "octopus-rail-top",
                    Children = topChildren,
                },
                new Div
                {
                    Class = "octopus-rail-projects-scroll",
                    Children = [entriesHost],
                },
                new Div
                {
                    Class = "octopus-rail-bottom",
                    Children = bottomChildren,
                },
            ],
        };
        rail.Attributes["data-slot"] = "octopus-rail";
        if (_isDragging && _draggingProjectId is not null)
        {
            rail.Attributes["data-dragging-project"] = _draggingProjectId;
        }

        return rail;
    }

    private Node BuildBotEntrySlot(AwSidebarState? state)
    {
        var botActive = state is not null && state.IsBotMode && !state.IsPluginMarketplaceActive;
        var effectiveBotCount = Math.Max(state?.BotCount ?? 0, state?.BotAvatars.Count ?? 0);
        var hasBots = effectiveBotCount > 0;
        var botTooltip = AppLangResources.Get(AppLangResourceKind.BotRailTooltip);

        var ringClass = botActive
            ? "octopus-rail-slot-ring active"
            : hasBots
                ? "octopus-rail-slot-ring bot-idle"
                : "octopus-rail-slot-ring bot-dashed";

        var botClass = "octopus-rail-tile bot-chip";
        if (hasBots)
        {
            botClass += " has-bots";
        }

        if (botActive)
        {
            botClass += " active";
        }

        Node botContent;
        if (!hasBots)
        {
            botContent = new Svg(AwSidebarStyles.BotIcon)
            {
                Style = "width:var(--octopus-project-chip-icon-size, 14px);height:var(--octopus-project-chip-icon-size, 14px);",
            };
        }
        else if (effectiveBotCount == 1)
        {
            var single = state is { BotAvatars.Count: > 0 }
                ? state.BotAvatars[0]
                : new AwBotRailAvatar("bot-1", "Bot", FallbackBotPalette[0]);
            botContent = BuildSingleBotAvatar(single);
        }
        else
        {
            botContent = BuildBotAvatarGrid(state, effectiveBotCount);
        }

        var botChip = new Div
        {
            Class = botClass,
            OnClick = _ => state?.EnterBotMode(),
            Children = [botContent],
        };
        botChip.Attributes["data-slot"] = "rail-bot-chip";
        botChip.Attributes["title"] = botTooltip;
        botChip.Attributes["aria-label"] = botTooltip;
        if (botActive)
        {
            botChip.Attributes["data-active"] = "true";
        }

        var slotChildren = new NodeList
        {
            new Div { Class = ringClass },
            botChip,
        };

        var attention = state?.BotAttentionCount ?? 0;
        if (attention > 0)
        {
            slotChildren.Add(new Div
            {
                Class = "octopus-rail-count-badge",
                Children = [new Text(attention > 9 ? "9+" : attention.ToString(CultureInfo.InvariantCulture))],
            });
        }
        else if (state?.IsBotWorking == true)
        {
            slotChildren.Add(new Div
            {
                Class = "octopus-rail-status-badge",
                Style = "right:-1px;bottom:-1px;",
                Children = [AwSidebarStyles.BuildCalmRing(10)],
            });
        }

        var slot = new Div
        {
            Class = "octopus-rail-slot",
            Children = slotChildren,
        };
        return WrapRailTooltip(slot, botTooltip, "rail-bot-tip");
    }

    private static Node BuildSingleBotAvatar(AwBotRailAvatar bot)
    {
        var image = AwSidebarStyles.TryLoadIconImage(bot.IconImagePath, "bot-" + bot.Id);
        if (image is not null)
        {
            return new Image
            {
                Source = image,
                Alt = bot.Name,
                Class = "octopus-rail-chip-img",
            };
        }

        var lucide = AwSidebarStyles.ResolveProjectLucideIcon(bot.LucideIconName);
        Node inner = lucide is not null
            ? new Svg(lucide) { Style = "width:var(--octopus-project-chip-icon-size, 14px);height:var(--octopus-project-chip-icon-size, 14px);color:#FFFFFF;" }
            : new Text(bot.Initial) { Style = "font-size:var(--arc-type-sm, 12px);font-weight:700;color:#FFFFFF;" };

        return new Div
        {
            Style = $"display:flex;align-items:center;justify-content:center;width:100%;height:100%;background-color:{bot.BackgroundHex};border-radius:var(--arc-radius-panel, 8px);",
            Children = [inner],
        };
    }

    private static Div BuildBotAvatarGrid(AwSidebarState? state, int count)
    {
        var tiles = new NodeList();
        var avatars = state?.BotAvatars ?? [];
        var shown = Math.Min(4, count);

        for (var i = 0; i < shown; i++)
        {
            var bot = i < avatars.Count
                ? avatars[i]
                : new AwBotRailAvatar($"bot-{i + 1}", $"B{i + 1}", FallbackBotPalette[i % FallbackBotPalette.Length]);
            var img = AwSidebarStyles.TryLoadIconImage(bot.IconImagePath, "bot-" + bot.Id);
            if (img is not null)
            {
                tiles.Add(new Div
                {
                    Class = "octopus-rail-bot-mini",
                    Children = [new Image { Source = img, Alt = bot.Name, Class = "octopus-rail-chip-img" }],
                });
            }
            else
            {
                var lucide = AwSidebarStyles.ResolveProjectLucideIcon(bot.LucideIconName);
                Node inner = lucide is not null
                    ? new Svg(lucide) { Style = "width:7.5px;height:7.5px;color:#FFFFFF;flex-shrink:0;" }
                    : new Text(bot.Initial) { Style = "font-size:7.5px;font-weight:700;line-height:1;color:#FFFFFF;" };
                tiles.Add(new Div
                {
                    Class = "octopus-rail-bot-mini",
                    Style = $"background-color:{bot.BackgroundHex};",
                    Children = [inner],
                });
            }
        }

        return new Div
        {
            Class = "octopus-rail-bot-grid",
            Children = tiles,
        };
    }

    private NodeList BuildBottomDock(AwSidebarState? state)
    {
        var bottomChildren = new NodeList
        {
            new Div { Class = "octopus-rail-divider subtle" },
        };

        var hiddenProjects = state?.HiddenProjectsForCurrentDevice() ?? [];
        var showPinnedMarketplace = state?.ShowPinnedMarketplace == true;
        var showMarketplaceInOverflow = !showPinnedMarketplace;
        var showOverflowDock = hiddenProjects.Count > 0 || showMarketplaceInOverflow;
        var isOverflowOpen = state?.IsOverflowOpen == true;
        var upgradeCount = state?.PluginMarketplaceUpgradeCount ?? 0;
        var upgradeBadgeText = upgradeCount > 99 ? "99+" : upgradeCount.ToString(CultureInfo.InvariantCulture);

        if (showOverflowDock)
        {
            var hasHiddenAttention = hiddenProjects.Any(static p => p.Activity == AwSessionActivity.Waiting);
            var isHiddenWorking = hiddenProjects.Any(static p => p.Activity == AwSessionActivity.Working);
            var showOverflowDot = !isOverflowOpen && (hasHiddenAttention || (showMarketplaceInOverflow && upgradeCount > 0));
            var showHiddenWorking = !isOverflowOpen && !hasHiddenAttention && isHiddenWorking;
            var showHiddenCount = !isOverflowOpen && hiddenProjects.Count > 0 && !showOverflowDot && !showHiddenWorking;

            var handleChildren = new NodeList
            {
                new Svg(ArcIcons.Ellipsis) { Style = "width:16px;height:16px;" },
            };
            if (showOverflowDot)
            {
                handleChildren.Add(new Div { Class = "octopus-rail-overflow-dot" });
            }
            else if (showHiddenWorking)
            {
                handleChildren.Add(new Div
                {
                    Class = "octopus-rail-status-badge",
                    Style = "width:12px;height:12px;right:1px;top:1px;bottom:auto;background-color:var(--arc-surface-muted);border:0;",
                    Children = [AwSidebarStyles.BuildCalmRing(9)],
                });
            }
            else if (showHiddenCount)
            {
                handleChildren.Add(new Div
                {
                    Class = "octopus-rail-overflow-count",
                    Children = [new Text(hiddenProjects.Count > 9 ? "9+" : hiddenProjects.Count.ToString(CultureInfo.InvariantCulture))],
                });
            }

            var overflowTip = AppLangResources.Get(AppLangResourceKind.RailOverflowMore);
            var handleBtn = new Div
            {
                Class = "octopus-rail-overflow-handle",
                OnClick = _ => state?.ToggleOverflow(),
                Children = handleChildren,
            };
            handleBtn.Attributes["data-slot"] = "rail-overflow-btn";
            handleBtn.Attributes["title"] = overflowTip;
            handleBtn.Attributes["aria-label"] = overflowTip;

            var trayChildren = new NodeList();
            if (hiddenProjects.Count > 0 && state is not null)
            {
                foreach (var hidden in hiddenProjects)
                {
                    trayChildren.Add(BuildProjectSlot(hidden, isActive: false, state.SelectProject, state: state));
                }
            }

            if (hiddenProjects.Count > 0 && showMarketplaceInOverflow)
            {
                trayChildren.Add(new Div
                {
                    Style = "width:22px;height:1px;background-color:var(--arc-border-subtle);flex-shrink:0;",
                });
            }

            if (showMarketplaceInOverflow)
            {
                trayChildren.Add(BuildMarketplaceSlot(state, isPinnedSlot: false, upgradeCount, upgradeBadgeText));
            }

            var capsule = new Div
            {
                Class = isOverflowOpen ? "octopus-rail-overflow-capsule open" : "octopus-rail-overflow-capsule",
                OnPointerEnter = _ =>
                {
                    CancelOverflowCloseTimer();
                    state?.SetOverflowOpen(true);
                },
                OnPointerLeave = _ => ScheduleOverflowClose(state),
                Children =
                [
                    WrapRailTooltip(handleBtn, overflowTip, "rail-overflow-tip"),
                    new Div
                    {
                        Class = "octopus-rail-overflow-tray",
                        Children = trayChildren,
                    },
                ],
            };
            capsule.Attributes["data-slot"] = "rail-overflow-dock";
            bottomChildren.Add(capsule);
        }

        if (showPinnedMarketplace)
        {
            bottomChildren.Add(BuildMarketplaceSlot(state, isPinnedSlot: true, upgradeCount, upgradeBadgeText));
        }

        var settingsLabel = AppLangResources.Get(AppLangResourceKind.Settings);
        var settingsBtn = new Div
        {
            Class = "octopus-rail-icon-btn",
            OnClick = _ => state?.RequestSettings(),
            Children = [new Svg(ArcIcons.Settings) { Style = "width:var(--octopus-top-icon-size, 14px);height:var(--octopus-top-icon-size, 14px);" }],
        };
        settingsBtn.Attributes["data-slot"] = "rail-settings-btn";
        settingsBtn.Attributes["title"] = settingsLabel;
        settingsBtn.Attributes["aria-label"] = settingsLabel;
        bottomChildren.Add(WrapRailTooltip(settingsBtn, settingsLabel, "rail-settings-tip"));

        return bottomChildren;
    }

    private static Div BuildMarketplaceSlot(AwSidebarState? state, bool isPinnedSlot, int upgradeCount, string upgradeBadgeText)
    {
        var marketplaceActive = state?.IsPluginMarketplaceActive == true;
        var isPinned = state?.IsPluginMarketplacePinned == true;
        var marketplaceTooltip = AppLangResources.Get(AppLangResourceKind.PluginMarketplace);
        var pinTooltip = AppLangResources.Get(
            isPinned ? AppLangResourceKind.UnpinPluginMarketplace : AppLangResourceKind.PinPluginMarketplace);

        var marketplaceBtn = new Div
        {
            Class = marketplaceActive ? "octopus-rail-util-btn active" : "octopus-rail-util-btn",
            OnClick = _ => state?.RequestPluginMarketplace(),
            Children = [new Svg(AwSidebarStyles.BlocksIcon) { Style = "width:17px;height:17px;" }],
        };
        marketplaceBtn.Attributes["data-slot"] = "rail-marketplace-btn";
        marketplaceBtn.Attributes["title"] = marketplaceTooltip;
        marketplaceBtn.Attributes["aria-label"] = marketplaceTooltip;
        if (marketplaceActive)
        {
            marketplaceBtn.Attributes["data-active"] = "true";
        }

        var pinBtn = new Div
        {
            Class = isPinned ? "octopus-rail-pin-mini pinned" : "octopus-rail-pin-mini",
            OnClick = e =>
            {
                e.StopPropagation();
                state?.TogglePluginMarketplacePinned();
            },
            Children = [new Svg(isPinned ? AwSidebarStyles.PinOffIcon : ArcIcons.Pin) { Style = "width:9px;height:9px;" }],
        };
        pinBtn.Attributes["data-slot"] = "rail-marketplace-pin";
        pinBtn.Attributes["title"] = pinTooltip;
        pinBtn.Attributes["aria-label"] = pinTooltip;

        var slotChildren = new NodeList();
        if (isPinnedSlot && marketplaceActive)
        {
            slotChildren.Add(new Div { Class = "octopus-rail-pinned-active-bar" });
        }

        slotChildren.Add(WrapRailTooltip(
            marketplaceBtn,
            marketplaceTooltip,
            isPinnedSlot ? "rail-marketplace-pinned-tip" : "rail-marketplace-overflow-tip"));

        if (upgradeCount > 0)
        {
            slotChildren.Add(new Div
            {
                Class = "octopus-rail-upgrade-badge",
                Children = [new Text(upgradeBadgeText)],
            });
        }

        slotChildren.Add(pinBtn);

        return new Div
        {
            Class = isPinnedSlot ? "octopus-rail-pinned-slot" : "octopus-rail-slot",
            Style = isPinnedSlot ? string.Empty : "width:38px;height:38px;",
            Children = slotChildren,
        };
    }

    internal static Node BuildProjectSlot(
        AwProjectChipItem project,
        bool isActive,
        Action<string>? onSelect,
        bool isDragging = false,
        AwRailDropKind dropMark = AwRailDropKind.None,
        Action<string, PointerEvent>? onPointerDown = null,
        AwSidebarState? state = null)
    {
        var image = AwSidebarStyles.TryLoadIconImage(project.IconImagePath, project.Id);
        var chip = BuildProjectChip(project, isActive, onSelect, image, isDragging, onPointerDown);

        var slotChildren = new NodeList();
        if (dropMark == AwRailDropKind.InsertBefore)
        {
            var beforeLine = new Div { Class = "octopus-rail-drop-line before" };
            beforeLine.Attributes["data-drop-mark"] = "before";
            slotChildren.Add(beforeLine);
        }
        else if (dropMark == AwRailDropKind.InsertAfter)
        {
            var afterLine = new Div { Class = "octopus-rail-drop-line after" };
            afterLine.Attributes["data-drop-mark"] = "after";
            slotChildren.Add(afterLine);
        }
        else if (dropMark == AwRailDropKind.GroupWith)
        {
            var dropRing = new Div { Class = "octopus-rail-drop-ring" };
            dropRing.Attributes["data-drop-mark"] = "group";
            slotChildren.Add(dropRing);
        }

        if (isActive)
        {
            slotChildren.Add(new Div { Class = "octopus-rail-slot-ring active" });
        }
        else if (image is null)
        {
            // Neutral backing behind inactive solid-color tiles so capsule tint never bleeds through.
            slotChildren.Add(new Div { Class = "octopus-rail-dim-backdrop" });
        }

        slotChildren.Add(chip);

        if (project.Activity != AwSessionActivity.Idle)
        {
            slotChildren.Add(BuildChipActivityBadge(project.Activity));
        }

        if (project.UnreadCount > 0)
        {
            slotChildren.Add(new Div
            {
                Class = "octopus-rail-plugin-badge",
                Children = [new Text(project.UnreadCount > 99 ? "99+" : project.UnreadCount.ToString(CultureInfo.InvariantCulture))],
            });
        }

        var slot = new Div
        {
            Class = isDragging ? "octopus-rail-slot dragging" : "octopus-rail-slot",
            Children = slotChildren,
        };
        slot.Attributes["data-rail-slot-kind"] = "project";
        slot.Attributes["data-rail-slot-id"] = project.Id;
        slot.Attributes["data-rail-group-id"] = project.GroupId ?? string.Empty;
        if (isDragging)
        {
            slot.Attributes["data-dragging"] = "true";
        }

        if (isActive)
        {
            slot.Attributes["data-rail-pill-target"] = "chip:" + project.Id;
        }

        var tip = string.IsNullOrWhiteSpace(project.Path) ? project.Name : $"{project.Name}\n{project.Path}";
        var slotted = isDragging
            ? slot
            : WrapRailTooltip(slot, tip, $"rail-project-tip-{project.Id}");

        if (state is null)
        {
            return slotted;
        }

        return new LazyProjectContextMenu
        {
            Key = $"rail-project-ctx-{project.Id}",
            State = state,
            Project = project,
            Child = slotted,
        };
    }

    internal static Node WrapRailTooltip(Node child, string? content, string key)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return child;
        }

        return new Tooltip
        {
            Key = key,
            Content = content,
            Side = Side.Right,
            SideOffset = 8f,
            Class = "octopus-rail-tooltip",
            Children = [child],
        };
    }

    internal static IReadOnlyList<ArcMenuItem> BuildProjectContextMenuItems(AwSidebarState state, AwProjectChipItem project)
    {
        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var projectGroup = project.GroupId ?? string.Empty;
        var foundSelf = false;
        var canMoveUp = false;
        var canMoveDown = false;
        var projects = state.Projects;
        for (var i = 0; i < projects.Count; i++)
        {
            var candidate = projects[i];
            if (candidate.IsHidden != project.IsHidden
                || !string.Equals(candidate.DeviceId, project.DeviceId, StringComparison.Ordinal)
                || !string.Equals(candidate.GroupId ?? string.Empty, projectGroup, StringComparison.Ordinal))
            {
                continue;
            }

            if (string.Equals(candidate.Id, project.Id, StringComparison.Ordinal))
            {
                foundSelf = true;
            }
            else if (!foundSelf)
            {
                canMoveUp = true;
            }
            else
            {
                canMoveDown = true;
                break;
            }
        }

        if (!foundSelf)
        {
            canMoveUp = false;
        }

        var isLocal = string.Equals(project.DeviceId, "local", StringComparison.OrdinalIgnoreCase);
        var items = new List<ArcMenuItem>
        {
            new(
                Id: "project-rename",
                Label: AppLangResources.Get(AppLangResourceKind.RenameProject),
                Icon: ArcIcons.Pencil,
                OnClick: () => state.RequestRenameProject(project)),
            new(
                Id: "project-appearance",
                Label: AppLangResources.Get(AppLangResourceKind.ChangeProjectIcon),
                Icon: ArcIcons.Image,
                OnClick: () => state.RequestProjectAppearance(project)),
            new(
                Id: "project-relocate",
                Label: AppLangResources.Get(AppLangResourceKind.RelocateProject),
                Icon: ArcIcons.FolderOpen,
                IsEnabled: isLocal,
                OnClick: () => state.RequestRelocateProject(project)),
            ArcMenuItem.Separator("project-ctx-sep-order"),
            new(
                Id: "project-move-up",
                Label: isZh ? "上移" : "Move Up",
                Icon: ArcIcons.ArrowUp,
                IsEnabled: canMoveUp,
                OnClick: () => state.RequestMoveProject(project.Id, moveUp: true)),
            new(
                Id: "project-move-down",
                Label: isZh ? "下移" : "Move Down",
                Icon: ArcIcons.ArrowDown,
                IsEnabled: canMoveDown,
                OnClick: () => state.RequestMoveProject(project.Id, moveUp: false)),
            ArcMenuItem.Separator("project-ctx-sep-tools"),
            new(
                Id: "project-sandbox",
                Label: isZh ? "配置沙盒" : "Configure Sandbox",
                Icon: ArcIcons.Box,
                IsEnabled: isLocal,
                OnClick: () => state.RequestProjectSandbox(project)),
            new(
                Id: "project-export-team-config",
                Label: AppLangResources.Get(AppLangResourceKind.TeamConfigExportAction),
                Icon: ArcIcons.Share2,
                IsEnabled: isLocal && !string.IsNullOrWhiteSpace(project.Path),
                OnClick: () => state.RequestExportTeamConfig(project)),
            new(
                Id: "project-reveal",
                Label: AppLangResources.Get(AppLangResourceKind.RevealInFileManager),
                Icon: ArcIcons.FolderOpen,
                IsEnabled: isLocal && !string.IsNullOrWhiteSpace(project.Path),
                OnClick: () => state.RequestRevealProject(project)),
            new(
                Id: "project-toggle-hidden",
                Label: AppLangResources.Get(project.IsHidden ? AppLangResourceKind.UnhideProject : AppLangResourceKind.HideProject),
                Icon: project.IsHidden ? ArcIcons.Eye : ArcIcons.EyeOff,
                OnClick: () => state.RequestSetProjectHidden(project.Id, !project.IsHidden)),
            ArcMenuItem.Separator("project-ctx-sep-danger"),
            new(
                Id: "project-remove",
                Label: AppLangResources.Get(AppLangResourceKind.RemoveProject),
                Icon: ArcIcons.Trash2,
                Danger: true,
                OnClick: () => state.RequestRemoveProject(project)),
        };

        if (state.ResolvePluginProjectMenuItems?.Invoke(project) is { Count: > 0 } pluginItems)
        {
            items.Add(ArcMenuItem.Separator("project-ctx-sep-plugins"));
            items.AddRange(pluginItems);
        }

        return items;
    }

    internal static Div BuildProjectChip(
        AwProjectChipItem project,
        bool isActive,
        Action<string>? onSelect,
        ImageSource? preloadedImage = null,
        bool isDragging = false,
        Action<string, PointerEvent>? onPointerDown = null,
        bool isDragGhost = false)
    {
        var image = preloadedImage ?? AwSidebarStyles.TryLoadIconImage(project.IconImagePath, project.Id);
        Node iconNode;
        if (image is not null)
        {
            iconNode = new Image
            {
                Source = image,
                Alt = project.Name,
                Class = "octopus-rail-chip-img",
            };
        }
        else if (project.Pixel is { } pixel)
        {
            iconNode = new PixelIconView { Icon = pixel, Size = 20, Foreground = Color.White };
        }
        else if (AwSidebarStyles.ResolveProjectLucideIcon(project.EffectiveLucideIconName) is { } lucideSvg)
        {
            iconNode = new Svg(lucideSvg)
            {
                Style = "width:var(--octopus-project-chip-icon-size, 14px);height:var(--octopus-project-chip-icon-size, 14px);color:#FFFFFF;",
            };
        }
        else
        {
            iconNode = new Text(project.Initial)
            {
                Style = "font-size:var(--arc-type-sm, 12px);font-weight:700;line-height:1;color:#FFFFFF;",
            };
        }

        var bg = image is not null ? "transparent" : project.BackgroundHex;
        var chipClass = isActive || image is not null
            ? "octopus-rail-tile active"
            : "octopus-rail-tile inactive";
        if (isDragging)
        {
            chipClass += " dragging";
        }

        var tip = string.IsNullOrWhiteSpace(project.Path) ? project.Name : $"{project.Name}\n{project.Path}";

        var chip = new Div
        {
            Class = chipClass,
            Style = $"background-color:{bg};color:#FFFFFF;",
            OnClick = onSelect is null
                ? null
                : e =>
                {
                    if (AwSidebarStyles.IsContextMenuGesture(e))
                    {
                        return;
                    }

                    onSelect(project.Id);
                },
            OnPointerDown = onPointerDown is null ? null : e => onPointerDown(project.Id, e),
            Children = [iconNode],
        };
        if (!isDragGhost)
        {
            chip.Attributes["data-project-chip"] = project.Id;
            chip.Attributes["data-draggable"] = "true";
        }
        chip.Attributes["title"] = tip;
        chip.Attributes["aria-label"] = project.Name;
        if (isActive)
        {
            chip.Attributes["data-active"] = "true";
        }

        if (isDragging)
        {
            chip.Attributes["data-dragging"] = "true";
        }

        return chip;
    }

    internal static Div BuildChipActivityBadge(AwSessionActivity activity)
    {
        Node inner = activity switch
        {
            AwSessionActivity.Working => AwSidebarStyles.BuildCalmRing(10),
            AwSessionActivity.Waiting => new Div { Class = "octopus-status-dot waiting" },
            AwSessionActivity.Error => new Div { Class = "octopus-status-dot danger" },
            _ => new Div { Class = "octopus-status-dot online" },
        };
        return new Div
        {
            Class = "octopus-rail-status-badge",
            Children = [inner],
        };
    }

    private void SchedulePillSync()
    {
        if (!IsMounted || _pillSyncScheduled || Root is null)
        {
            return;
        }

        _pillSyncScheduled = true;
        Root.RequestAfterLayout(SyncActivePillAfterLayout);
    }

    private void SyncActivePillAfterLayout()
    {
        _pillSyncScheduled = false;
        if (!IsMounted || _activePillY is not { } pillY)
        {
            return;
        }

        var hostEl = _entriesHostRef.Current;
        var pillEl = _activePillRef.Current;
        if (hostEl is null || pillEl is null)
        {
            return;
        }

        var target = FindPillTargetElement(hostEl);
        if (target is null)
        {
            pillEl.SetStyleOverride("opacity", "0");
            _activePillPlaced = false;
            _lastActiveSelectionKey = null;
            return;
        }

        var (targetEl, key) = target.Value;
        var hostRect = hostEl.GetBoundingRect();
        var targetRect = targetEl.GetBoundingRect();
        if (targetRect.Height <= 0)
        {
            return;
        }

        var targetY = Math.Round((targetRect.Y - hostRect.Y) + (targetRect.Height - ActivePillHeight) / 2.0);
        var keyChanged = !string.Equals(_lastActiveSelectionKey, key, StringComparison.Ordinal);
        _lastActiveSelectionKey = key;
        pillEl.SetStyleOverride("opacity", "1");

        var shouldGlide = keyChanged
            && _activePillPlaced
            && Math.Abs(targetY - _activePillTargetY) > 0.5
            && ArcThemeManager.MotionLevel == ArcMotionLevel.Full;

        _activePillTargetY = targetY;
        if (shouldGlide)
        {
            pillY.AnimateTo(Root?.Clock, targetY, SwitchSpring);
        }
        else if (!_activePillPlaced || (Math.Abs(pillY.Peek() - targetY) > 0.5 && !pillY.IsAnimating))
        {
            pillY.Jump(targetY);
        }

        _activePillPlaced = true;
    }

    private void ApplyPillY(double y)
    {
        if (_activePillRef.Current is { } pillEl)
        {
            pillEl.SetStyleOverride("transform", FormattableString.Invariant($"translateY({y:0.##}px)"));
        }
    }

    private static (Element Element, string Key)? FindPillTargetElement(Element root)
    {
        if (root.GetAttribute("data-rail-pill-target") is { Length: > 0 } key)
        {
            return (root, key);
        }

        var children = root.ElementChildren;
        for (var i = 0; i < children.Count; i++)
        {
            var match = FindPillTargetElement(children[i]);
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    private void ScheduleOverflowClose(AwSidebarState? state)
    {
        CancelOverflowCloseTimer();
        if (state is null || !state.IsOverflowOpen)
        {
            return;
        }

        if (Root?.Clock is { } clock)
        {
            _overflowCloseHandle = clock.Schedule(OverflowCloseDelay, () =>
            {
                _overflowCloseHandle = null;
                state.SetOverflowOpen(false);
            });
        }
        else
        {
            state.SetOverflowOpen(false);
        }
    }

    private void CancelOverflowCloseTimer()
    {
        _overflowCloseHandle?.Dispose();
        _overflowCloseHandle = null;
    }

    private void HandleProjectClick(string projectId)
    {
        if (string.Equals(_suppressNextClickProjectId, projectId, StringComparison.Ordinal))
        {
            _suppressNextClickProjectId = null;
            return;
        }

        _suppressNextClickProjectId = null;
        State?.SelectProject(projectId);
    }

    private void HandleGroupToggleClick(string groupId)
    {
        _suppressNextClickProjectId = null;
        State?.ToggleGroupExpanded(groupId);
    }

    private void BeginProjectPress(string projectId, PointerEvent e)
    {
        if (AwSidebarStyles.IsContextMenuGesture(e))
        {
            return;
        }

        if (e.PointerType == PointerType.Mouse
            && !e.Buttons.HasFlag(PointerButtons.Left)
            && e.Button != PointerButtons.Left)
        {
            return;
        }

        _pressedProjectId = projectId;
        _pressPointerId = e.PointerId;
        _pressStartX = e.Position.X;
        _pressStartY = e.Position.Y;
        _dragCurrentY = e.Position.Y;
        _isDragging = false;
        _draggingProjectId = null;
        _currentDropPlan = null;
        _suppressNextClickProjectId = null;
    }

    private void HandleRailPointerMove(PointerEvent e)
    {
        if (_pressedProjectId is null && !_isDragging)
        {
            return;
        }

        if (!_isDragging)
        {
            if (e.PointerType == PointerType.Mouse && !e.Buttons.HasFlag(PointerButtons.Left))
            {
                _pressedProjectId = null;
                return;
            }

            var dx = e.Position.X - _pressStartX;
            var dy = e.Position.Y - _pressStartY;
            if (Math.Abs(dx) < DragThreshold && Math.Abs(dy) < DragThreshold)
            {
                return;
            }

            _isDragging = true;
            _draggingProjectId = _pressedProjectId;
            _suppressNextClickProjectId = _pressedProjectId;
            _railRootRef.Current?.SetPointerCapture(e.PointerId);
            _railRootRef.Current?.Focus();
        }

        _dragCurrentY = e.Position.Y;
        _currentDropPlan = ComputeDropPlan(e.Position.Y);
        Invalidate();
        e.StopPropagation();
    }

    private void HandleRailPointerUp(PointerEvent e)
    {
        if (!_isDragging)
        {
            _pressedProjectId = null;
            return;
        }

        _railRootRef.Current?.ReleasePointerCapture(e.PointerId);
        var sourceId = _draggingProjectId;
        var plan = ComputeDropPlan(e.Position.Y);

        _isDragging = false;
        _draggingProjectId = null;
        _pressedProjectId = null;
        _currentDropPlan = null;

        if (sourceId is not null && plan.Kind != AwRailDropKind.None)
        {
            CommitDropPlan(sourceId, plan);
        }

        Invalidate();
        SchedulePillSync();
        e.StopPropagation();
    }

    private void HandleRailPointerCancel(PointerEvent e) => AbortDrag(e.PointerId);

    private void HandleRailKeyDown(KeyEvent e)
    {
        if (_isDragging
            && (e.PhysicalKey == PhysicalKey.Escape || string.Equals(e.Key, "Escape", StringComparison.Ordinal)))
        {
            AbortDrag(_pressPointerId);
            e.StopPropagation();
        }
    }

    private void AbortDrag(long pointerId)
    {
        if (!_isDragging && _pressedProjectId is null)
        {
            return;
        }

        _railRootRef.Current?.ReleasePointerCapture(pointerId);
        ResetDragState();
        Invalidate();
    }

    private void ResetDragState()
    {
        _isDragging = false;
        _draggingProjectId = null;
        _pressedProjectId = null;
        _currentDropPlan = null;
        _suppressNextClickProjectId = null;
    }

    private AwRailDropPlan ComputeDropPlan(double pointerY)
    {
        var state = State;
        var sourceId = _draggingProjectId;
        var host = _entriesHostRef.Current;
        if (state is null || sourceId is null || host is null)
        {
            return new AwRailDropPlan(AwRailDropKind.None);
        }

        var source = state.Projects.FirstOrDefault(p => string.Equals(p.Id, sourceId, StringComparison.Ordinal));
        if (source is null)
        {
            return new AwRailDropPlan(AwRailDropKind.None);
        }

        var ungroupedSlots = new List<(string Id, Rect Bounds)>();
        var groupSlots = new List<(string GroupId, bool Expanded, Rect Bounds, List<(string MemberId, Rect Bounds)> Members)>();
        CollectRailSlotBounds(host, ungroupedSlots, groupSlots);

        // 1. Check ungrouped project chip slots
        foreach (var (slotId, rect) in ungroupedSlots)
        {
            if (pointerY < rect.Top - 2.0 || pointerY > rect.Bottom + 2.0)
            {
                continue;
            }

            if (string.Equals(slotId, sourceId, StringComparison.Ordinal))
            {
                return new AwRailDropPlan(AwRailDropKind.None);
            }

            var ratio = (pointerY - rect.Top) / Math.Max(1.0, rect.Height);
            if (ratio < EdgeZoneRatio)
            {
                return new AwRailDropPlan(AwRailDropKind.InsertBefore, TargetProjectId: slotId);
            }

            if (ratio > 1.0 - EdgeZoneRatio)
            {
                return new AwRailDropPlan(AwRailDropKind.InsertAfter, TargetProjectId: slotId);
            }

            return new AwRailDropPlan(AwRailDropKind.GroupWith, TargetProjectId: slotId);
        }

        // 2. Check group folders and expanded group capsules
        foreach (var (groupId, expanded, groupRect, members) in groupSlots)
        {
            if (pointerY < groupRect.Top - 2.0 || pointerY > groupRect.Bottom + 2.0)
            {
                continue;
            }

            if (expanded)
            {
                for (var i = 0; i < members.Count; i++)
                {
                    var (memberId, memberRect) = members[i];
                    if (pointerY < memberRect.Top - 1.0 || pointerY > memberRect.Bottom + 1.0)
                    {
                        continue;
                    }

                    if (string.Equals(memberId, sourceId, StringComparison.Ordinal))
                    {
                        return new AwRailDropPlan(AwRailDropKind.None);
                    }

                    var memberRatio = (pointerY - memberRect.Top) / Math.Max(1.0, memberRect.Height);
                    return memberRatio < 0.5
                        ? new AwRailDropPlan(AwRailDropKind.InsertBefore, TargetProjectId: memberId, TargetGroupId: groupId, InsertIndex: i)
                        : new AwRailDropPlan(AwRailDropKind.InsertAfter, TargetProjectId: memberId, TargetGroupId: groupId, InsertIndex: i + 1);
                }

                // Over expanded group header or capsule rim
                var gRatio = (pointerY - groupRect.Top) / Math.Max(1.0, groupRect.Height);
                if (string.Equals(source.GroupId, groupId, StringComparison.Ordinal))
                {
                    return gRatio < 0.15
                        ? new AwRailDropPlan(AwRailDropKind.UngroupToRail)
                        : new AwRailDropPlan(AwRailDropKind.None);
                }

                return new AwRailDropPlan(AwRailDropKind.MoveIntoGroup, TargetGroupId: groupId);
            }

            // Collapsed group folder
            var folderRatio = (pointerY - groupRect.Top) / Math.Max(1.0, groupRect.Height);
            if (folderRatio < EdgeZoneRatio)
            {
                return string.Equals(source.GroupId, groupId, StringComparison.Ordinal)
                    ? new AwRailDropPlan(AwRailDropKind.UngroupToRail)
                    : new AwRailDropPlan(AwRailDropKind.InsertBefore, TargetGroupId: groupId, InsertIndex: 0);
            }

            if (folderRatio > 1.0 - EdgeZoneRatio)
            {
                return string.Equals(source.GroupId, groupId, StringComparison.Ordinal)
                    ? new AwRailDropPlan(AwRailDropKind.None)
                    : new AwRailDropPlan(AwRailDropKind.InsertAfter, TargetGroupId: groupId);
            }

            return string.Equals(source.GroupId, groupId, StringComparison.Ordinal)
                ? new AwRailDropPlan(AwRailDropKind.None)
                : new AwRailDropPlan(AwRailDropKind.MoveIntoGroup, TargetGroupId: groupId);
        }

        // 3. Above all slots
        var firstTop = double.PositiveInfinity;
        var lastBottom = double.NegativeInfinity;
        foreach (var (_, r) in ungroupedSlots)
        {
            firstTop = Math.Min(firstTop, r.Top);
            lastBottom = Math.Max(lastBottom, r.Bottom);
        }

        foreach (var (_, _, r, _) in groupSlots)
        {
            firstTop = Math.Min(firstTop, r.Top);
            lastBottom = Math.Max(lastBottom, r.Bottom);
        }

        if (pointerY < firstTop)
        {
            if (ungroupedSlots.Count > 0 && !string.Equals(ungroupedSlots[0].Id, sourceId, StringComparison.Ordinal))
            {
                return new AwRailDropPlan(AwRailDropKind.InsertBefore, TargetProjectId: ungroupedSlots[0].Id);
            }

            return !string.IsNullOrEmpty(source.GroupId)
                ? new AwRailDropPlan(AwRailDropKind.UngroupToRail)
                : new AwRailDropPlan(AwRailDropKind.None);
        }

        // 4. Below all slots (empty rail space)
        if (pointerY > lastBottom)
        {
            if (!string.IsNullOrEmpty(source.GroupId))
            {
                return new AwRailDropPlan(AwRailDropKind.UngroupToRail);
            }

            if (ungroupedSlots.Count > 0 && !string.Equals(ungroupedSlots[^1].Id, sourceId, StringComparison.Ordinal))
            {
                return new AwRailDropPlan(AwRailDropKind.InsertAfter, TargetProjectId: ungroupedSlots[^1].Id);
            }
        }

        return new AwRailDropPlan(AwRailDropKind.None);
    }

    private void CommitDropPlan(string sourceProjectId, AwRailDropPlan plan)
    {
        var state = State;
        if (state is null)
        {
            return;
        }

        switch (plan.Kind)
        {
            case AwRailDropKind.InsertBefore when !string.IsNullOrEmpty(plan.TargetProjectId):
                state.ReorderProject(sourceProjectId, plan.TargetProjectId, insertAfter: false);
                break;
            case AwRailDropKind.InsertAfter when !string.IsNullOrEmpty(plan.TargetProjectId):
                state.ReorderProject(sourceProjectId, plan.TargetProjectId, insertAfter: true);
                break;
            case AwRailDropKind.InsertBefore when !string.IsNullOrEmpty(plan.TargetGroupId):
                state.MoveProjectToGroup(sourceProjectId, plan.TargetGroupId, insertIndex: 0);
                break;
            case AwRailDropKind.InsertAfter when !string.IsNullOrEmpty(plan.TargetGroupId):
                state.MoveProjectToGroup(sourceProjectId, plan.TargetGroupId, insertIndex: null);
                break;
            case AwRailDropKind.GroupWith when !string.IsNullOrEmpty(plan.TargetProjectId):
                state.GroupProjects(sourceProjectId, plan.TargetProjectId);
                break;
            case AwRailDropKind.MoveIntoGroup when !string.IsNullOrEmpty(plan.TargetGroupId):
                state.MoveProjectToGroup(sourceProjectId, plan.TargetGroupId, plan.InsertIndex);
                break;
            case AwRailDropKind.UngroupToRail:
                state.UngroupProject(sourceProjectId, beforeProjectId: null);
                break;
        }
    }

    private Div BuildDragGhost(AwProjectChipItem project)
    {
        var hostY = _entriesHostRef.Current?.GetBoundingRect().Y ?? 0.0;
        var top = Math.Max(0.0, _dragCurrentY - hostY - 14.0);
        var tile = BuildProjectChip(project, isActive: true, onSelect: null, isDragGhost: true);
        var ghost = new Div
        {
            Class = "octopus-rail-drag-ghost",
            Style = FormattableString.Invariant($"top:{top:0.##}px;"),
            Children = [tile],
        };
        ghost.Attributes["data-slot"] = "rail-drag-ghost";
        return ghost;
    }

    private static void CollectRailSlotBounds(
        Element node,
        List<(string Id, Rect Bounds)> ungroupedSlots,
        List<(string GroupId, bool Expanded, Rect Bounds, List<(string MemberId, Rect Bounds)> Members)> groupSlots)
    {
        var kind = node.GetAttribute("data-rail-slot-kind");
        if (string.Equals(kind, "group", StringComparison.Ordinal))
        {
            var groupId = node.GetAttribute("data-rail-slot-id") ?? string.Empty;
            var expanded = string.Equals(node.GetAttribute("data-expanded"), "true", StringComparison.Ordinal);
            var bounds = node.GetBoundingRect();
            var members = new List<(string MemberId, Rect Bounds)>();
            if (expanded)
            {
                CollectGroupMemberBounds(node, groupId, members);
            }

            if (!string.IsNullOrEmpty(groupId) && bounds.Height > 0)
            {
                groupSlots.Add((groupId, expanded, bounds, members));
            }

            return;
        }

        if (string.Equals(kind, "project", StringComparison.Ordinal))
        {
            var projectId = node.GetAttribute("data-rail-slot-id") ?? string.Empty;
            var groupId = node.GetAttribute("data-rail-group-id") ?? string.Empty;
            var bounds = node.GetBoundingRect();
            if (!string.IsNullOrEmpty(projectId) && string.IsNullOrEmpty(groupId) && bounds.Height > 0)
            {
                ungroupedSlots.Add((projectId, bounds));
            }

            return;
        }

        var children = node.ElementChildren;
        for (var i = 0; i < children.Count; i++)
        {
            CollectRailSlotBounds(children[i], ungroupedSlots, groupSlots);
        }
    }

    private static void CollectGroupMemberBounds(Element node, string expectedGroupId, List<(string MemberId, Rect Bounds)> members)
    {
        var children = node.ElementChildren;
        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (string.Equals(child.GetAttribute("data-rail-slot-kind"), "project", StringComparison.Ordinal)
                && string.Equals(child.GetAttribute("data-rail-group-id"), expectedGroupId, StringComparison.Ordinal))
            {
                var id = child.GetAttribute("data-rail-slot-id") ?? string.Empty;
                var bounds = child.GetBoundingRect();
                if (!string.IsNullOrEmpty(id) && bounds.Height > 0)
                {
                    members.Add((id, bounds));
                }

                continue;
            }

            CollectGroupMemberBounds(child, expectedGroupId, members);
        }
    }

    protected override bool PropsEqual(Component other) =>
        other is AwProjectRailView o && ReferenceEquals(o.State, State);

    protected override void AdoptProps(Component other)
    {
        var o = (AwProjectRailView)other;
        if (!ReferenceEquals(State, o.State))
        {
            if (IsMounted && State is not null)
            {
                State.Changed -= OnStateChanged;
            }

            State = o.State;
            if (IsMounted && State is not null)
            {
                State.Changed += OnStateChanged;
            }

            _activePillPlaced = false;
            _lastActiveSelectionKey = null;
            SchedulePillSync();
        }
    }

    private sealed class LazyProjectContextMenu : Component
    {
        private bool _isOpen;

        public AwSidebarState? State { get; set; }

        public AwProjectChipItem? Project { get; set; }

        public Node? Child { get; set; }

        protected override Node Build()
        {
            var items = _isOpen && State is not null && Project is not null
                ? BuildProjectContextMenuItems(State, Project)
                : Array.Empty<ArcMenuItem>();

            return new ContextMenu
            {
                Items = items,
                OpenChanged = HandleOpenChanged,
                Children = Child is not null ? [Child] : [],
            };
        }

        private void HandleOpenChanged(bool open)
        {
            if (_isOpen == open)
            {
                return;
            }

            _isOpen = open;
            if (open)
            {
                Invalidate();
            }
        }

        protected override bool PropsEqual(Component other) =>
            other is LazyProjectContextMenu o
            && ReferenceEquals(State, o.State)
            && Equals(Project, o.Project)
            && ReferenceEquals(Child, o.Child);

        protected override void AdoptProps(Component other)
        {
            var o = (LazyProjectContextMenu)other;
            State = o.State;
            Project = o.Project;
            Child = o.Child;
        }
    }
}
