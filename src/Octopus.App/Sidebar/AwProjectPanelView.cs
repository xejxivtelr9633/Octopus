using System.Globalization;
using AwA.Arc;
using AwA.Arc.Motion;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Shell;
using Octopus.Core.Settings;
using ArcButton = AwA.Arc.Button;
using UiInput = AwAUI.UI.Input;

namespace Octopus.App.Sidebar;

public sealed record AwSessionDropTarget(string TargetSessionId, bool InsertAfter, double IndicatorTop);

/// <summary>
/// Classic primary project sidebar panel:
/// Row 1: Group Name (when project belongs to a group),
/// Row 2: Project Name (hover pencil + inline rename),
/// Row 3: Project Path + Run/Test pill,
/// Row 4: Arc <see cref="SearchField"/>,
/// Row 5: Neutral 3-segment status filter pill bar,
/// Row 6: Section header ("终端和智能体" / workspaces) with "+ New branch", Fan-out dispatch, and "+" New Item,
/// Row 7: Compact reorderable session rows / collapsible Git worktree groups and localized empty states.
/// 1:1 AwAUI counterpart of <c>ProjectPanelView</c>.
/// </summary>
public sealed class AwProjectPanelView : Component
{
    public const double DragThreshold = 6.0;
    private const double LiftScale = 1.015;
    private const double TierEdgeOvershoot = 8.0;
    private const double AutoScrollEdgeZone = 28.0;
    private const double AutoScrollMaxStep = 10.0;
    private static readonly TimeSpan AutoScrollInterval = TimeSpan.FromMilliseconds(16);

    private readonly Ref<Element> _contentHostRef = new();
    private readonly Ref<Element> _scrollHostRef = new();
    private readonly Ref<Element> _sessionListRef = new();
    private readonly ScrollController _sessionScrollController = new();
    private readonly Func<bool> _suppressClickCallback;
    private AwProjectSwitchMotion.ContentEntranceTransition? _switchMotion;
    private string? _lastProjectId;
    private bool _isRenamingProject;
    private string? _renamingProjectId;
    private string _renameDraft = string.Empty;

    // Session drag-and-drop reorder state (live lift + ArcSpring.Snappy slot displacement + settle)
    private string? _pressedSessionId;
    private string? _pressedSessionWorkspaceId;
    private bool _pressedSessionPinned;
    private double _sessionPressX;
    private double _sessionPressY;
    private bool _isDraggingSession;
    private string? _draggingSessionId;
    private AwSessionDropTarget? _sessionDropTarget;
    private DragSession? _dragSession;
    private (AwSidebarState State, string ProjectId, PendingDragCommit Move)? _deferredCommit;
    private IDisposable? _autoScrollTimer;
    private int _dragGeneration;
    private bool _committingDrag;
    private bool _suppressNextClick;

    public AwProjectPanelView()
    {
        _suppressClickCallback = ConsumeSuppressedClick;
    }

    public AwSidebarState? State { get; set; }

    /// <summary>Optional test clock override for deterministic headless animation tests.</summary>
    public UIClock? ClockOverride { get; set; }

    /// <summary>Optional motion level override for deterministic tests.</summary>
    public Func<ArcMotionLevel>? MotionLevelOverride { get; set; }

    /// <summary>True while the project-switch entrance transition is running.</summary>
    public bool IsSwitchAnimating => _switchMotion?.IsAnimating == true;

    public bool IsDraggingSession => _isDraggingSession;

    public string? DraggingSessionId => _draggingSessionId;

    /// <summary>True while a released or cancelled session drag is springing to its landing slot.</summary>
    public bool IsSettlingSessionDrag => _dragSession?.IsSettling == true;

    public AwSessionDropTarget? CurrentSessionDropTarget => _sessionDropTarget;

    internal double GetActiveDragOffsetY(string sessionId)
    {
        if (_dragSession is not { } session)
        {
            return 0.0;
        }

        for (var i = 0; i < session.Entries.Count; i++)
        {
            if (string.Equals(session.Entries[i].SessionId, sessionId, StringComparison.Ordinal))
            {
                return session.Entries[i].CurrentOffsetY;
            }
        }

        return 0.0;
    }

    internal double GetActiveDragScale(string sessionId)
    {
        if (_dragSession is not { } session)
        {
            return 1.0;
        }

        for (var i = 0; i < session.Entries.Count; i++)
        {
            if (string.Equals(session.Entries[i].SessionId, sessionId, StringComparison.Ordinal))
            {
                return session.Entries[i].CurrentScale;
            }
        }

        return 1.0;
    }

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
        AwSidebarStyles.EnsureRegistered();
        _switchMotion = new AwProjectSwitchMotion.ContentEntranceTransition(
            () => _contentHostRef.Current,
            () => Root,
            () => ClockOverride,
            () => AwProjectSwitchMotion.ResolveEffectiveMotionLevel(Root, MotionLevelOverride, ClockOverride));
        _lastProjectId = State?.CurrentProject?.Id;
        State?.Changed += OnStateChanged;

        AppLangResources.LanguageChanged += OnLanguageChanged;
    }

    protected override void OnUnmount()
    {
        State?.Changed -= OnStateChanged;

        AppLangResources.LanguageChanged -= OnLanguageChanged;
        if (_dragSession is { IsSettling: true, PendingCommit: { } pending } && State is { } state)
        {
            var projectId = _dragSession.ProjectId;
            AbortDragImmediate(invalidate: false);
            CommitMove(state, projectId, pending);
        }
        else
        {
            AbortDragImmediate(invalidate: false);
        }

        FlushDeferredCommit();
        _switchMotion?.Dispose();
        _switchMotion = null;
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        CheckProjectSwitch();
        if (!_committingDrag && _dragSession is not null)
        {
            ValidateActiveDragAgainstState();
        }

        Invalidate();
    }

    private void CheckProjectSwitch()
    {
        var nextProjectId = State?.CurrentProject?.Id;
        var prevProjectId = _lastProjectId;
        if (string.Equals(prevProjectId, nextProjectId, StringComparison.Ordinal))
        {
            return;
        }

        _lastProjectId = nextProjectId;
        if (_dragSession is { IsSettling: true, PendingCommit: { } pending } && State is { } state)
        {
            var commitProjectId = _dragSession.ProjectId;
            AbortDragImmediate(invalidate: false);
            ScheduleDeferredCommit(state, commitProjectId, pending);
        }
        else
        {
            AbortDragImmediate(invalidate: false);
        }
        if (!string.IsNullOrEmpty(prevProjectId) && !string.IsNullOrEmpty(nextProjectId))
        {
            var direction = AwProjectSwitchMotion.ResolveDirection(State, prevProjectId, nextProjectId);
            _switchMotion?.Play(direction, AwProjectSwitchMotion.SidePanelEnterOffset, horizontal: false);
        }
        else if (string.IsNullOrEmpty(nextProjectId))
        {
            _switchMotion?.CancelAndReset();
        }
    }

    private void OnLanguageChanged(object? sender, string e) => Invalidate();

    protected override Node Build()
    {
        AwSidebarStyles.EnsureRegistered();
        var state = State;
        var children = new NodeList();
        var currentProject = state?.CurrentProject;

        // Cancel inline rename if the active project changed
        if (_isRenamingProject
            && (currentProject is null || !string.Equals(currentProject.Id, _renamingProjectId, StringComparison.Ordinal)))
        {
            _isRenamingProject = false;
            _renamingProjectId = null;
        }

        var contentChildren = new NodeList();

        // Empty project state
        if (currentProject is null)
        {
            var isLocalDevice = state is null
                || string.Equals(state.ActiveDeviceId, "local", StringComparison.OrdinalIgnoreCase);
            var emptyChildren = new NodeList
            {
                new Svg(ArcIcons.FolderOpen) { Style = "width:20px;height:20px;color:var(--arc-text-muted);opacity:0.75;" },
                new Text(AppLangResources.Get(AppLangResourceKind.ExplorerNoProject))
                {
                    Style = "font-size:12px;color:var(--arc-text-muted);",
                },
                new ArcButton
                {
                    Variant = ButtonVariant.Secondary,
                    Size = ControlSize.Small,
                    OnClick = _ => state?.RequestNewProject(),
                    Children = [new Text(AppLangResources.Get(AppLangResourceKind.NewProject))],
                },
            };

            if (isLocalDevice)
            {
                emptyChildren.Add(new ArcButton
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = _ => state?.RequestImportExternal(),
                    Rest = new AttributeDictionary { ["data-action"] = "panel-import-external" },
                    Children = [new Text(AppLangResources.Get(AppLangResourceKind.ExternalImportTooltip))],
                });
            }

            contentChildren.Add(new Div
            {
                Style = "display:flex;flex-direction:column;align-items:center;justify-content:center;flex:1;padding:24px 16px;gap:10px;text-align:center;",
                Children = emptyChildren,
            });
        }
        else
        {
            var isLocalProject = string.Equals(currentProject.DeviceId, "local", StringComparison.OrdinalIgnoreCase);
            // Row 1: Group Name (only when project belongs to a group)
            if (state!.GetProjectGroup(currentProject.GroupId) is { } group)
            {
                var groupNodes = new NodeList
                {
                    new Text(group.Name) { Class = "octopus-panel-group-name" },
                };
                if (group.IsMergedWorkspaces)
                {
                    var mergedIcon = new Svg(ArcIcons.Link)
                    {
                        Style = "width:11px;height:11px;color:var(--arc-text-muted);flex-shrink:0;",
                    };
                    mergedIcon.Attributes["title"] = AppLangResources.Get(AppLangResourceKind.GroupMergedWorkspacesTag);
                    groupNodes.Add(mergedIcon);
                }

                var groupRow = new Div
                {
                    Class = "octopus-panel-group-row",
                    Attributes = { ["data-slot"] = "panel-group-name" },
                    Children = groupNodes,
                };
                contentChildren.Add(new ContextMenu
                {
                    Key = $"panel-group-ctx-{group.Id}",
                    Items = AwProjectGroupView.BuildGroupContextMenuItems(state, group),
                    Children = [groupRow],
                });
            }

            // Row 2: Project Name (hover pencil + inline rename)
            contentChildren.Add(BuildProjectNameRow(state, currentProject));

            // Row 3: Project Path + Run/Test Pill
            contentChildren.Add(BuildProjectPathAndPills(state, currentProject));

            // Row 4: Arc SearchField
            var searchWrap = new Div
            {
                Class = "octopus-panel-search-wrap",
                Children =
                [
                    new SearchField
                    {
                        Value = state.FilterQuery,
                        ValueChanged = q => state.SetFilterQuery(q),
                        Placeholder = AppLangResources.Get(AppLangResourceKind.SearchInProject),
                        Size = ControlSize.Small,
                        Class = "octopus-panel-search-field",
                    },
                ],
            };
            searchWrap.Attributes["data-slot"] = "panel-search-input";
            contentChildren.Add(searchWrap);

            // Row 5: 3-Segment Status Filter Pill Bar (visible when project has >= 1 session)
            var allSessions = state.GetAllSessions(currentProject.Id);
            if (allSessions.Count > 0)
            {
                var counts = state.CountSessions(currentProject.Id);
                contentChildren.Add(new Div
                {
                    Class = "octopus-status-filter-bar octopus-panel-status-filter",
                    Attributes = { ["data-slot"] = "panel-status-filter" },
                    Children =
                    [
                        BuildFilterPill(state, SessionStatusFilter.All, AppLangResources.Get(AppLangResourceKind.SidebarFilterAll), counts.All, showWarningDot: false),
                        BuildFilterPill(state, SessionStatusFilter.Working, AppLangResources.Get(AppLangResourceKind.SidebarFilterWorking), counts.Working, showWarningDot: counts.HasWaiting),
                        BuildFilterPill(state, SessionStatusFilter.Completed, AppLangResources.Get(AppLangResourceKind.SidebarFilterCompleted), counts.Completed, showWarningDot: false),
                    ],
                });
            }

            // Row 6 & Row 7 inside ScrollArea: Section Header + Session Rows / Worktree Tree
            var workspaces = state.GetWorkspaces(currentProject.Id);
            var listNodes = new NodeList
            {
                BuildSectionHeader(state, workspaces.Count > 0, isLocalProject),
            };

            var filtered = state.GetFilteredSessions(currentProject.Id);
            if (workspaces.Count > 0)
            {
                var worktreeIds = workspaces.Where(static w => !w.IsDefault).Select(static w => w.Id).ToHashSet(StringComparer.Ordinal);
                var nestedWorktreeIds = AwSessionTree.CollectNestedWorkspaceIds(state.GetSessionTree(currentProject.Id));
                foreach (var ws in workspaces)
                {
                    // The default group also takes sessions of a worktree this project does not have, so none goes missing.
                    var wsSessions = filtered.Where(s =>
                        ws.IsDefault
                            ? string.IsNullOrEmpty(s.WorkspaceId) || !worktreeIds.Contains(s.WorkspaceId)
                            : string.Equals(s.WorkspaceId, ws.Id, StringComparison.Ordinal)).ToList();
                    if (ws.IsDelegated && wsSessions.Count == 0 && nestedWorktreeIds.Contains(ws.Id))
                    {
                        // Its sessions are listed under the one that delegated to them.
                        continue;
                    }

                    listNodes.Add(new AwWorkspaceGroupView
                    {
                        Key = $"ws-group-{ws.Id}",
                        Workspace = ws,
                        Sessions = wsSessions,
                        State = state,
                        IsLocalProject = isLocalProject,
                        IsExpanded = state.IsWorkspaceExpanded(ws.Id),
                        DraggingSessionId = _isDraggingSession ? _draggingSessionId : null,
                        ShouldSuppressClick = _suppressClickCallback,
                    });
                }
            }
            else if (filtered.Count > 0)
            {
                var tierCounts = new Dictionary<(string WorkspaceId, bool IsPinned), int>();
                for (var i = 0; i < filtered.Count; i++)
                {
                    if (!filtered[i].CanReorder)
                    {
                        continue;
                    }

                    var tierKey = (filtered[i].WorkspaceId ?? string.Empty, filtered[i].IsPinned);
                    tierCounts[tierKey] = tierCounts.TryGetValue(tierKey, out var count) ? count + 1 : 1;
                }

                foreach (var session in filtered)
                {
                    var canReorder = session.CanReorder
                        && tierCounts.TryGetValue((session.WorkspaceId ?? string.Empty, session.IsPinned), out var tierCount)
                        && tierCount >= 2;
                    var isDraggingThis = _isDraggingSession
                        && string.Equals(_draggingSessionId, session.Id, StringComparison.Ordinal);

                    listNodes.Add(new AwItemRowView
                    {
                        Key = $"session-{session.Id}",
                        Item = session,
                        State = state,
                        IsLocalProject = isLocalProject,
                        IsActive = string.Equals(state.ActiveSessionId, session.Id, StringComparison.Ordinal),
                        IsSubagentsExpanded = state.AreSubagentsExpanded(session.Id),
                        IsFinishedSubagentsExpanded = state.AreFinishedSubagentsExpanded(session.Id),
                        IsTopLevel = true,
                        CanReorder = canReorder,
                        IsDragging = isDraggingThis,
                        ShouldSuppressClick = _suppressClickCallback,
                    });
                }
            }
            else if (allSessions.Count > 0 && state.StatusFilter != SessionStatusFilter.All)
            {
                listNodes.Add(new Div
                {
                    Class = "octopus-panel-empty",
                    Children =
                    [
                        new Text(state.StatusFilter == SessionStatusFilter.Working
                            ? AppLangResources.Get(AppLangResourceKind.SidebarFilterEmptyWorking)
                            : AppLangResources.Get(AppLangResourceKind.SidebarFilterEmptyCompleted))
                        {
                            Style = "font-size:11.5px;color:var(--arc-text-muted);",
                        },
                        new ArcButton
                        {
                            Variant = ButtonVariant.Secondary,
                            Size = ControlSize.Small,
                            OnClick = _ => state.SetStatusFilter(SessionStatusFilter.All),
                            Children = [new Text(AppLangResources.Get(AppLangResourceKind.SidebarFilterShowAll))],
                        },
                    ],
                });
            }
            else
            {
                listNodes.Add(new Div
                {
                    Class = "octopus-panel-empty",
                    Attributes = { ["data-slot"] = "panel-empty-sessions" },
                    Children =
                    [
                        new Text(AppLangResources.Get(AppLangResourceKind.GroupEmpty))
                        {
                            Style = "font-size:11.5px;color:var(--arc-text-muted);",
                        },
                        new ArcButton
                        {
                            Variant = ButtonVariant.Secondary,
                            Size = ControlSize.Small,
                            OnClick = _ => state.RequestNewSession(null),
                            Children =
                            [
                                new Svg(ArcIcons.Plus) { Style = "width:12px;height:12px;margin-right:4px;" },
                                new Text(AppLangResources.Get(AppLangResourceKind.NewItem)),
                            ],
                        },
                    ],
                });
            }

            var listInner = new Div
            {
                Ref = _sessionListRef,
                Class = _isDraggingSession ? "octopus-panel-list-inner dragging" : "octopus-panel-list-inner",
                TabIndex = -1,
                OnPointerDown = HandleSessionListPointerDown,
                OnPointerMove = HandleSessionListPointerMove,
                OnPointerUp = HandleSessionListPointerUp,
                OnPointerCancel = HandleSessionListPointerCancel,
                OnKeyDown = HandleSessionListKeyDown,
                Children = listNodes,
            };
            listInner.Attributes["data-slot"] = "panel-session-list";
            if (_isDraggingSession && _draggingSessionId is not null)
            {
                listInner.Attributes["data-dragging-session"] = _draggingSessionId;
            }

            contentChildren.Add(new Div
            {
                Ref = _scrollHostRef,
                Style = "display:flex;flex-direction:column;flex:1;min-height:0;",
                Children =
                [
                    new ScrollArea
                    {
                        Class = "flex-1 min-h-0",
                        ScrollController = _sessionScrollController,
                        ShowFadeMask = false,
                        Children = [listInner],
                    },
                ],
            });
        }

        children.Add(new Div
        {
            Key = "project-panel-content",
            Ref = _contentHostRef,
            Style = "display:flex;flex-direction:column;flex:1;min-height:0;overflow:hidden;",
            Attributes = { ["data-slot"] = "panel-project-content" },
            Children = contentChildren,
        });

        var panel = new Div
        {
            Class = "octopus-sidebar-panel octopus-project-panel",
            Children = children,
        };
        panel.Attributes["data-slot"] = "octopus-project-panel";
        return panel;
    }

    private Div BuildProjectNameRow(AwSidebarState state, AwProjectChipItem project)
    {
        if (_isRenamingProject && string.Equals(_renamingProjectId, project.Id, StringComparison.Ordinal))
        {
            var saveLabel = AppLangResources.Get(AppLangResourceKind.Save);
            var cancelLabel = AppLangResources.Get(AppLangResourceKind.Cancel);
            var input = new UiInput
            {
                Value = _renameDraft,
                Placeholder = AppLangResources.Get(AppLangResourceKind.ProjectName),
                Class = "octopus-project-name-input",
                OnInput = e =>
                {
                    _renameDraft = e.Value ?? string.Empty;
                    Invalidate();
                },
                OnSubmit = _ => CommitProjectRename(state, project.Id),
                OnKeyDown = e =>
                {
                    if (string.Equals(e.Key, "Escape", StringComparison.Ordinal))
                    {
                        CancelProjectRename();
                    }
                    else if (string.Equals(e.Key, "Enter", StringComparison.Ordinal))
                    {
                        CommitProjectRename(state, project.Id);
                    }
                },
            };
            input.Attributes["data-slot"] = "panel-project-name-input";

            var saveBtn = new Div
            {
                Class = "octopus-inline-action-btn primary",
                OnClick = _ => CommitProjectRename(state, project.Id),
                Children = [new Svg(ArcIcons.Check) { Style = "width:12px;height:12px;" }],
            };
            saveBtn.Attributes["title"] = saveLabel;
            saveBtn.Attributes["aria-label"] = saveLabel;

            var cancelBtn = new Div
            {
                Class = "octopus-inline-action-btn",
                OnClick = _ => CancelProjectRename(),
                Children = [new Svg(ArcIcons.X) { Style = "width:12px;height:12px;" }],
            };
            cancelBtn.Attributes["title"] = cancelLabel;
            cancelBtn.Attributes["aria-label"] = cancelLabel;

            return new Div
            {
                Class = "octopus-panel-name-host",
                Children =
                [
                    new Div
                    {
                        Class = "octopus-project-name-editor",
                        Children =
                        [
                            input,
                            new Div
                            {
                                Style = "display:flex;flex-direction:row;align-items:center;gap:2px;flex-shrink:0;",
                                Children = [saveBtn, cancelBtn],
                            },
                        ],
                    },
                ],
            };
        }

        var renameLabel = AppLangResources.Get(AppLangResourceKind.ProjectName);
        var nameBtn = new Div
        {
            Class = "octopus-project-name-btn",
            OnClick = _ => BeginProjectRename(project),
            Children =
            [
                new Text(project.Name) { Class = "octopus-panel-project-name" },
                new Svg(ArcIcons.Pencil) { Class = "octopus-project-name-pencil" },
            ],
        };
        nameBtn.Attributes["data-slot"] = "panel-project-name";
        nameBtn.Attributes["title"] = renameLabel;
        nameBtn.Attributes["aria-label"] = project.Name;

        return new Div
        {
            Class = "octopus-panel-name-host",
            Children = [nameBtn],
        };
    }

    private static Div BuildProjectPathAndPills(AwSidebarState state, AwProjectChipItem project)
    {
        var isLocal = string.Equals(project.DeviceId, "local", StringComparison.OrdinalIgnoreCase);
        var pills = new NodeList();
        if (isLocal)
        {
            var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            var runLabel = project.RunConfigCount > 0
                ? (isZh
                    ? string.Create(CultureInfo.InvariantCulture, $"运行 · {project.RunConfigCount}")
                    : string.Create(CultureInfo.InvariantCulture, $"Run · {project.RunConfigCount}"))
                : (isZh ? "运行 / 测试" : "Run / Test");
            var runTip = isZh
                ? "查看、编辑或按当前 worktree 启动命令"
                : "Configure and launch Run/Test commands in the active worktree";

            var runBtn = new Div
            {
                Class = "octopus-panel-run-btn",
                OnClick = _ => state.RequestRunConfigs(),
                Children =
                [
                    new Svg(ArcIcons.Play)
                    {
                        Style = "width:11px;height:11px;color:var(--arc-accent-strong);flex-shrink:0;",
                    },
                    new Text(runLabel)
                    {
                        Style = "font-size:12px;font-weight:500;color:var(--arc-foreground);white-space:nowrap;",
                    },
                ],
            };
            runBtn.Attributes["data-slot"] = "panel-run-configs-btn";
            runBtn.Attributes["title"] = runTip;
            runBtn.Attributes["aria-label"] = runLabel;
            pills.Add(runBtn);

            if (!string.IsNullOrWhiteSpace(project.SandboxBadge))
            {
                var sandboxTip = AppLangResources.Get(AppLangResourceKind.SettingsNavSandboxes);
                var sandboxBtn = new Div
                {
                    Class = "octopus-panel-run-btn",
                    Style = "cursor:pointer;",
                    OnClick = _ => state.RequestProjectSandbox(project),
                    Children =
                    [
                        new Svg(ArcIcons.Box)
                        {
                            Style = "width:11px;height:11px;color:var(--arc-accent-strong);flex-shrink:0;",
                        },
                        new Text(project.SandboxBadge)
                        {
                            Style = "font-size:var(--arc-type-xs, 11px);font-weight:500;color:var(--arc-accent-strong);white-space:nowrap;",
                        },
                    ],
                };
                sandboxBtn.Attributes["data-slot"] = "panel-sandbox-btn";
                sandboxBtn.Attributes["title"] = sandboxTip;
                sandboxBtn.Attributes["aria-label"] = sandboxTip;
                pills.Add(sandboxBtn);
            }
        }

        var pathBlockChildren = new NodeList
        {
            new Text(project.Path)
            {
                Class = "octopus-panel-project-path",
                Attributes = { ["title"] = project.Path },
            },
        };
        if (pills.Count > 0)
        {
            pathBlockChildren.Add(new Div
            {
                Class = "octopus-panel-pills-row",
                Children = pills,
            });
        }

        return new Div
        {
            Class = "octopus-panel-path-block",
            Children = pathBlockChildren,
        };
    }

    private static Div BuildSectionHeader(AwSidebarState state, bool hasWorkspaces, bool isLocalProject)
    {
        var sectionTitle = AppLangResources.Get(
            hasWorkspaces ? AppLangResourceKind.WorkspaceSectionHeader : AppLangResourceKind.ItemList);

        var actions = new NodeList();
        if (isLocalProject)
        {
            var newBranchLabel = AppLangResources.Get(AppLangResourceKind.WorkspaceNewBranch);
            var newBranchTip = AppLangResources.Get(AppLangResourceKind.WorkspaceNewBranchTip);
            var newBranchBtn = new Div
            {
                Class = "octopus-panel-branch-btn",
                OnClick = _ => state.RequestNewWorkspace(),
                Children =
                [
                    new Svg(ArcIcons.GitBranch) { Style = "width:12px;height:12px;color:var(--arc-accent-strong);" },
                    new Text(newBranchLabel),
                ],
            };
            newBranchBtn.Attributes["data-slot"] = "panel-new-branch-btn";
            newBranchBtn.Attributes["title"] = newBranchTip;
            newBranchBtn.Attributes["aria-label"] = newBranchLabel;

            var fanOutTip = AppLangResources.Get(AppLangResourceKind.CollabFanOutTip);
            var fanOutBtn = new Div
            {
                Class = "octopus-panel-icon-btn",
                OnClick = _ => state.RequestFanOutDispatch(),
                Children = [new Svg(AwSidebarStyles.GitForkIcon) { Style = "width:13px;height:13px;" }],
            };
            fanOutBtn.Attributes["data-slot"] = "panel-fanout-btn";
            fanOutBtn.Attributes["title"] = fanOutTip;
            fanOutBtn.Attributes["aria-label"] = fanOutTip;

            actions.Add(newBranchBtn);
            actions.Add(fanOutBtn);

            if (hasWorkspaces)
            {
                var mergeBtn = new Div
                {
                    Class = "octopus-panel-icon-btn",
                    OnClick = _ => state.RequestWorktreeConvergence(),
                    Children = [new Svg(AwSidebarStyles.GitMergeIcon) { Style = "width:13px;height:13px;" }],
                };
                mergeBtn.Attributes["data-slot"] = "panel-convergence-btn";
                actions.Add(mergeBtn);
            }
        }

        actions.Add(BuildNewSessionHeaderButton(state));

        return new Div
        {
            Class = "octopus-panel-section-header",
            Children =
            [
                new Text(sectionTitle) { Class = "octopus-panel-section-title" },
                new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:center;gap:2px;flex-shrink:0;",
                    Children = actions,
                },
            ],
        };
    }

    private static Div BuildNewSessionHeaderButton(AwSidebarState state)
    {
        var label = AppLangResources.Get(AppLangResourceKind.NewItem);
        var btn = new Div
        {
            Class = "octopus-panel-icon-btn",
            OnClick = _ => state.RequestNewSession(null),
            Children = [new Svg(ArcIcons.Plus) { Style = "width:14px;height:14px;" }],
        };
        btn.Attributes["data-slot"] = "panel-new-session-btn";
        btn.Attributes["title"] = label;
        btn.Attributes["aria-label"] = label;
        return btn;
    }

    private static Div BuildFilterPill(
        AwSidebarState state,
        SessionStatusFilter filter,
        string label,
        int count,
        bool showWarningDot)
    {
        var active = state.StatusFilter == filter;
        var pillChildren = new NodeList();
        if (showWarningDot)
        {
            pillChildren.Add(new Div
            {
                Style = "width:5px;height:5px;border-radius:999px;background-color:var(--arc-warning);flex-shrink:0;",
            });
        }

        pillChildren.Add(new Text(label));
        pillChildren.Add(new Text(count.ToString(CultureInfo.InvariantCulture))
        {
            Class = "octopus-status-filter-count",
        });

        var pill = new Div
        {
            Class = active ? "octopus-status-filter-pill active" : "octopus-status-filter-pill",
            OnClick = _ => state.SetStatusFilter(filter),
            Children = pillChildren,
        };
        pill.Attributes["data-status-filter"] = filter.ToString();
        return pill;
    }

    private void BeginProjectRename(AwProjectChipItem project)
    {
        _isRenamingProject = true;
        _renamingProjectId = project.Id;
        _renameDraft = project.Name;
        Invalidate();
    }

    private void CommitProjectRename(AwSidebarState state, string projectId)
    {
        var trimmed = _renameDraft.Trim();
        _isRenamingProject = false;
        _renamingProjectId = null;
        if (!string.IsNullOrEmpty(trimmed))
        {
            state.RenameProject(projectId, trimmed);
        }

        Invalidate();
    }

    private void CancelProjectRename()
    {
        _isRenamingProject = false;
        _renamingProjectId = null;
        Invalidate();
    }

    private bool ConsumeSuppressedClick()
    {
        if (!_suppressNextClick)
        {
            return false;
        }

        _suppressNextClick = false;
        return true;
    }

    private void ClearPendingPress()
    {
        _pressedSessionId = null;
        _pressedSessionWorkspaceId = null;
        _pressedSessionPinned = false;
    }

    private void HandleSessionListPointerDown(PointerEvent e)
    {
        _suppressNextClick = false;
        ClearPendingPress();
        FlushDeferredCommit();

        if (_dragSession is { IsSettling: true })
        {
            CompletePendingSettleImmediate();
        }

        if (_dragSession is not null || AwSidebarStyles.IsContextMenuGesture(e))
        {
            return;
        }

        if (e.PointerType == PointerType.Mouse
            && !e.Buttons.HasFlag(PointerButtons.Left)
            && e.Button != PointerButtons.Left)
        {
            return;
        }

        var state = State;
        var project = state?.CurrentProject;
        if (state is null || project is null)
        {
            return;
        }

        if (ShouldIgnoreDragStart(e.Target, out var sessionId) || string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        var session = state.GetFilteredSessions(project.Id)
            .FirstOrDefault(s => string.Equals(s.Id, sessionId, StringComparison.Ordinal));
        if (session is null || !session.CanReorder)
        {
            return;
        }

        _pressedSessionId = session.Id;
        _pressedSessionWorkspaceId = session.WorkspaceId ?? string.Empty;
        _pressedSessionPinned = session.IsPinned;
        _sessionPressX = e.Position.X;
        _sessionPressY = e.Position.Y;
    }

    private void HandleSessionListPointerMove(PointerEvent e)
    {
        if (_dragSession is { IsSettling: false } active)
        {
            if (e.PointerType == PointerType.Mouse && !e.Buttons.HasFlag(PointerButtons.Left))
            {
                if (_sessionListRef.Current is not null)
                {
                    active.LastPointerGlobalY = e.Position.Y;
                    var finalPanelY = ResolvePanelY(active, e.Position.Y);
                    active.LastPointerPanelY = finalPanelY;
                    UpdateDragPosition(active, finalPanelY);
                }

                FinishDrag(active, commit: true);
                e.StopPropagation();
                return;
            }

            if (_sessionListRef.Current is not null)
            {
                active.LastPointerGlobalY = e.Position.Y;
                var panelY = ResolvePanelY(active, e.Position.Y);
                active.LastPointerPanelY = panelY;
                UpdateAutoScrollState(active, e.Position.Y);
                UpdateDragPosition(active, panelY);
            }

            e.StopPropagation();
            return;
        }

        if (_pressedSessionId is null || _dragSession is not null)
        {
            return;
        }

        if (e.PointerType == PointerType.Mouse && !e.Buttons.HasFlag(PointerButtons.Left))
        {
            ClearPendingPress();
            return;
        }

        var dx = e.Position.X - _sessionPressX;
        var dy = e.Position.Y - _sessionPressY;
        if (Math.Abs(dx) < DragThreshold && Math.Abs(dy) < DragThreshold)
        {
            return;
        }

        if (TryBeginDrag(e))
        {
            e.StopPropagation();
        }
        else
        {
            ClearPendingPress();
        }
    }

    private void HandleSessionListPointerUp(PointerEvent e)
    {
        ClearPendingPress();
        if (_dragSession is { IsSettling: false } active)
        {
            if (_sessionListRef.Current is not null)
            {
                active.LastPointerGlobalY = e.Position.Y;
                var panelY = ResolvePanelY(active, e.Position.Y);
                active.LastPointerPanelY = panelY;
                UpdateDragPosition(active, panelY);
            }

            e.StopPropagation();
            FinishDrag(active, commit: true);
        }
    }

    private void HandleSessionListPointerCancel(PointerEvent e)
    {
        ClearPendingPress();
        if (_dragSession is { IsSettling: false } active)
        {
            FinishDrag(active, commit: false);
        }
    }

    private void HandleSessionListKeyDown(KeyEvent e)
    {
        if (_dragSession is { IsSettling: false } active
            && (e.PhysicalKey == PhysicalKey.Escape || string.Equals(e.Key, "Escape", StringComparison.Ordinal)))
        {
            e.StopPropagation();
            FinishDrag(active, commit: false);
        }
    }

    private bool TryBeginDrag(PointerEvent e)
    {
        var listEl = _sessionListRef.Current;
        var state = State;
        var project = state?.CurrentProject;
        var draggedId = _pressedSessionId;
        if (listEl is null || state is null || project is null || string.IsNullOrEmpty(draggedId))
        {
            return false;
        }

        var filtered = state.GetFilteredSessions(project.Id);
        var sessionsById = new Dictionary<string, AwSessionRowItem>(filtered.Count, StringComparer.Ordinal);
        for (var i = 0; i < filtered.Count; i++)
        {
            sessionsById[filtered[i].Id] = filtered[i];
        }

        if (!sessionsById.TryGetValue(draggedId, out var draggedSession) || !draggedSession.CanReorder)
        {
            return false;
        }

        var expectedWorkspace = _pressedSessionWorkspaceId ?? (draggedSession.WorkspaceId ?? string.Empty);
        var expectedPinned = _pressedSessionPinned;
        var listTop = listEl.GetBoundingRect().Y;
        var initialScrollY = _sessionScrollController.OffsetY;
        var initialScrollHostTop = _scrollHostRef.Current?.GetBoundingRect().Top ?? listTop;
        var entries = new List<DragEntry>();
        CollectTierEntries(listEl, listTop, sessionsById, expectedWorkspace, expectedPinned, entries);
        entries.Sort(static (a, b) => a.RestTop.CompareTo(b.RestTop));

        var originIndex = entries.FindIndex(entry => string.Equals(entry.SessionId, draggedId, StringComparison.Ordinal));
        if (originIndex < 0 || entries.Count < 2)
        {
            return false;
        }

        var gap = 1.0;
        var measuredGap = entries[1].RestTop - (entries[0].RestTop + entries[0].Height);
        if (measuredGap >= 0.0 && measuredGap <= 16.0)
        {
            gap = measuredGap;
        }

        var tierTop = entries[0].RestTop;
        var tierBottom = entries[^1].RestTop + entries[^1].Height;
        var pressPanelY = _sessionPressY - listTop;
        var currentPanelY = e.Position.Y - listTop;

        var session = new DragSession
        {
            Generation = ++_dragGeneration,
            ProjectId = project.Id,
            DraggedSessionId = draggedId,
            WorkspaceId = expectedWorkspace,
            IsPinned = expectedPinned,
            Entries = entries,
            OriginIndex = originIndex,
            TargetIndex = originIndex,
            InitialListTop = listTop,
            InitialScrollY = initialScrollY,
            InitialScrollHostTop = initialScrollHostTop,
            PointerStartPanelY = pressPanelY,
            LastPointerGlobalY = e.Position.Y,
            LastPointerPanelY = currentPanelY,
            Gap = gap,
            TierTop = tierTop,
            TierBottom = tierBottom,
            PointerId = e.PointerId,
        };

        ClearPendingPress();
        _dragSession = session;
        _isDraggingSession = true;
        _draggingSessionId = draggedId;
        _sessionDropTarget = null;

        listEl.SetPointerCapture(e.PointerId);
        listEl.Focus();

        var (useSpring, clock) = ResolveDragMotion();
        var draggedEntry = entries[originIndex];
        draggedEntry.SetElevated(true);
        draggedEntry.AnimateScale(LiftScale, clock, useSpring);

        UpdateAutoScrollState(session, e.Position.Y);
        UpdateDragPosition(session, currentPanelY);
        Invalidate();
        return true;
    }

    private void UpdateDragPosition(DragSession session, double pointerInPanelY)
    {
        var dragged = session.Entries[session.OriginIndex];
        var rawOffset = pointerInPanelY - session.PointerStartPanelY;
        var minOffset = (session.TierTop - TierEdgeOvershoot) - dragged.RestTop;
        var maxOffset = (session.TierBottom + TierEdgeOvershoot - dragged.Height) - dragged.RestTop;
        var clampedOffset = Math.Clamp(rawOffset, minOffset, maxOffset);

        dragged.SetOffsetImmediate(clampedOffset);

        var draggedTop = dragged.RestTop + clampedOffset;
        var draggedBottom = draggedTop + dragged.Height;
        var changed = false;

        // Swap with the neighbor above once the dragged row's top edge crosses the neighbor's center.
        while (session.TargetIndex > 0)
        {
            var prevOrigIdx = GetOriginalIndexAtSlot(session, session.TargetIndex - 1);
            var prevSlotTop = ComputeSlotTop(session, session.TargetIndex - 1);
            var prevCenter = prevSlotTop + (session.Entries[prevOrigIdx].Height * 0.5);
            if (draggedTop < prevCenter)
            {
                session.TargetIndex--;
                changed = true;
            }
            else
            {
                break;
            }
        }

        // Swap with the neighbor below once the dragged row's bottom edge crosses the neighbor's center.
        while (session.TargetIndex < session.Entries.Count - 1)
        {
            var nextOrigIdx = GetOriginalIndexAtSlot(session, session.TargetIndex + 1);
            var nextSlotTop = ComputeSlotTop(session, session.TargetIndex + 1);
            var nextCenter = nextSlotTop + (session.Entries[nextOrigIdx].Height * 0.5);
            if (draggedBottom > nextCenter)
            {
                session.TargetIndex++;
                changed = true;
            }
            else
            {
                break;
            }
        }

        if (changed)
        {
            _sessionDropTarget = ComputeLogicalDropTarget(session);
            ApplyNeighborDisplacements(session);
        }
    }

    private void ApplyNeighborDisplacements(DragSession session)
    {
        var (useSpring, clock) = ResolveDragMotion();
        var top = session.TierTop;
        for (var slot = 0; slot < session.Entries.Count; slot++)
        {
            var origIdx = GetOriginalIndexAtSlot(session, slot);
            var entry = session.Entries[origIdx];
            if (origIdx != session.OriginIndex)
            {
                var targetOffset = top - entry.RestTop;
                if (Math.Abs(entry.TargetOffsetY - targetOffset) > 0.1)
                {
                    entry.AnimateOffset(targetOffset, clock, useSpring, onSettled: null);
                }
            }

            top += entry.Height + session.Gap;
        }
    }

    private void FinishDrag(DragSession session, bool commit)
    {
        if (!ReferenceEquals(_dragSession, session) || session.IsSettling)
        {
            return;
        }

        session.IsSettling = true;
        StopAutoScroll();
        _sessionListRef.Current?.ReleasePointerCapture(session.PointerId);

        _isDraggingSession = false;
        _draggingSessionId = null;
        _suppressNextClick = true;

        var (useSpring, clock) = ResolveDragMotion();
        var dragged = session.Entries[session.OriginIndex];

        double landingOffset;
        if (commit && session.TargetIndex != session.OriginIndex)
        {
            session.PendingCommit = ComputeCommitTarget(session);
            landingOffset = ComputeSlotTop(session, session.TargetIndex) - dragged.RestTop;
        }
        else
        {
            landingOffset = 0.0;
            _sessionDropTarget = null;
            for (var i = 0; i < session.Entries.Count; i++)
            {
                if (i == session.OriginIndex)
                {
                    continue;
                }

                var entry = session.Entries[i];
                if (Math.Abs(entry.TargetOffsetY) > 0.1 || Math.Abs(entry.CurrentOffsetY) > 0.1)
                {
                    entry.AnimateOffset(0.0, clock, useSpring, onSettled: null);
                }
            }
        }

        dragged.AnimateScale(1.0, clock, useSpring);

        // Remove .dragging immediately so the lift backdrop fades out while the row springs into place.
        Invalidate();

        var expectedGen = session.Generation;
        dragged.AnimateOffset(
            landingOffset,
            clock,
            useSpring,
            onSettled: () =>
            {
                if (!IsMounted || !ReferenceEquals(_dragSession, session) || session.Generation != expectedGen)
                {
                    return;
                }

                CompleteSettle(session);
            });
    }

    private void CompleteSettle(DragSession session)
    {
        var pendingCommit = session.PendingCommit;
        CleanupDragVisuals(session);
        _dragSession = null;
        _sessionDropTarget = null;

        if (pendingCommit is { } move)
        {
            CommitMove(session.ProjectId, move);
        }

        Invalidate();
    }

    private void CompletePendingSettleImmediate()
    {
        if (_dragSession is not { } session)
        {
            return;
        }

        var pendingCommit = session.PendingCommit;
        var projectId = session.ProjectId;
        AbortDragImmediate(invalidate: false);
        if (pendingCommit is { } move)
        {
            CommitMove(projectId, move);
        }

        Invalidate();
    }

    private void AbortDragImmediate(bool invalidate = true)
    {
        ClearPendingPress();
        StopAutoScroll();
        _isDraggingSession = false;
        _draggingSessionId = null;
        _sessionDropTarget = null;

        if (_dragSession is { } session)
        {
            session.IsSettling = true;
            _sessionListRef.Current?.ReleasePointerCapture(session.PointerId);
            CleanupDragVisuals(session);
            _dragSession = null;
        }

        if (invalidate)
        {
            Invalidate();
        }
    }

    private void ValidateActiveDragAgainstState()
    {
        var session = _dragSession;
        var state = State;
        var project = state?.CurrentProject;
        if (session is null || state is null || project is null
            || !string.Equals(project.Id, session.ProjectId, StringComparison.Ordinal))
        {
            if (session is { IsSettling: true, PendingCommit: { } pending } && state is not null)
            {
                var commitProjectId = session.ProjectId;
                AbortDragImmediate(invalidate: false);
                ScheduleDeferredCommit(state, commitProjectId, pending);
            }
            else
            {
                AbortDragImmediate(invalidate: false);
            }

            return;
        }

        var tierIds = state.GetFilteredSessions(project.Id)
            .Where(s => s.CanReorder
                && string.Equals(s.WorkspaceId ?? string.Empty, session.WorkspaceId, StringComparison.Ordinal)
                && s.IsPinned == session.IsPinned)
            .Select(static s => s.Id)
            .ToList();

        var membershipMatches = tierIds.Count == session.Entries.Count;
        if (membershipMatches)
        {
            var tierSet = tierIds.ToHashSet(StringComparer.Ordinal);
            for (var i = 0; i < session.Entries.Count; i++)
            {
                if (!tierSet.Contains(session.Entries[i].SessionId))
                {
                    membershipMatches = false;
                    break;
                }
            }
        }

        var orderMatches = membershipMatches;
        if (orderMatches)
        {
            for (var i = 0; i < session.Entries.Count; i++)
            {
                if (!string.Equals(tierIds[i], session.Entries[i].SessionId, StringComparison.Ordinal))
                {
                    orderMatches = false;
                    break;
                }
            }
        }

        if (session.IsSettling)
        {
            if (!orderMatches)
            {
                if (session.PendingCommit is { } pending)
                {
                    var commitProjectId = session.ProjectId;
                    AbortDragImmediate(invalidate: false);
                    ScheduleDeferredCommit(state, commitProjectId, pending);
                }
                else
                {
                    AbortDragImmediate(invalidate: false);
                }
            }

            return;
        }

        if (!membershipMatches)
        {
            AbortDragImmediate(invalidate: false);
        }
    }

    private void ScheduleDeferredCommit(AwSidebarState state, string projectId, PendingDragCommit move)
    {
        _deferredCommit = (state, projectId, move);
        if (Root is { } root)
        {
            // Defer outside AwWorkbenchRuntime's _syncingSidebar guard so SessionReordered persists to ProjectService.
            root.RequestAfterLayout(FlushDeferredCommit);
        }
        else
        {
            FlushDeferredCommit();
        }
    }

    private void FlushDeferredCommit()
    {
        if (_deferredCommit is not { } deferred)
        {
            return;
        }

        _deferredCommit = null;
        CommitMove(deferred.State, deferred.ProjectId, deferred.Move);
        if (IsMounted)
        {
            Invalidate();
        }
    }

    private void CommitMove(string projectId, PendingDragCommit move)
    {
        if (State is { } state)
        {
            CommitMove(state, projectId, move);
        }
    }

    private void CommitMove(AwSidebarState state, string projectId, PendingDragCommit move)
    {
        if (string.IsNullOrEmpty(projectId))
        {
            return;
        }

        var anchorSessionId = move.AnchorSessionId;
        var insertAfter = move.InsertAfter;
        if (move.TargetEdge is DragTargetEdge.Top or DragTargetEdge.Bottom)
        {
            // Re-resolve edge anchor against the live tier so background auto-sort cannot steal slot 0 / last slot.
            var siblings = state.GetFilteredSessions(projectId)
                .Where(s => s.CanReorder
                    && string.Equals(s.WorkspaceId ?? string.Empty, move.WorkspaceId, StringComparison.Ordinal)
                    && s.IsPinned == move.IsPinned
                    && !string.Equals(s.Id, move.SourceSessionId, StringComparison.Ordinal))
                .ToList();
            if (siblings.Count > 0)
            {
                if (move.TargetEdge == DragTargetEdge.Top)
                {
                    anchorSessionId = siblings[0].Id;
                    insertAfter = false;
                }
                else
                {
                    anchorSessionId = siblings[^1].Id;
                    insertAfter = true;
                }
            }
        }

        _committingDrag = true;
        try
        {
            state.ReorderSession(projectId, move.SourceSessionId, anchorSessionId, insertAfter);
        }
        finally
        {
            _committingDrag = false;
        }
    }

    private double ResolvePanelY(DragSession session, double pointerGlobalY)
    {
        var scrollHostTop = _scrollHostRef.Current?.GetBoundingRect().Top ?? session.InitialScrollHostTop;
        var hostShift = scrollHostTop - session.InitialScrollHostTop;
        var scrollDelta = _sessionScrollController.OffsetY - session.InitialScrollY;
        var currentListTop = session.InitialListTop + hostShift - scrollDelta;
        return pointerGlobalY - currentListTop;
    }

    private (bool UseSpring, UIClock? Clock) ResolveDragMotion()
    {
        var clock = ClockOverride ?? Root?.Clock;
        var level = AwProjectSwitchMotion.ResolveEffectiveMotionLevel(Root, MotionLevelOverride, ClockOverride);
        return (level == ArcMotionLevel.Full && clock is not null, clock);
    }

    private void UpdateAutoScrollState(DragSession session, double pointerGlobalY)
    {
        var scrollHost = _scrollHostRef.Current;
        var clock = ClockOverride ?? Root?.Clock;
        if (scrollHost is null || clock is null)
        {
            StopAutoScroll();
            return;
        }

        var bounds = scrollHost.GetBoundingRect();
        if (bounds.Height <= AutoScrollEdgeZone * 2.0 || _sessionScrollController.MaxOffset.Y <= 0.5)
        {
            StopAutoScroll();
            return;
        }

        var viewportY = pointerGlobalY - bounds.Top;
        session.LastPointerViewportY = viewportY;
        var nearEdge = viewportY < AutoScrollEdgeZone || viewportY > bounds.Height - AutoScrollEdgeZone;
        if (nearEdge)
        {
            if (_autoScrollTimer is null)
            {
                ScheduleAutoScrollTick(clock, session.Generation);
            }
        }
        else
        {
            StopAutoScroll();
        }
    }

    private void ScheduleAutoScrollTick(UIClock clock, int expectedGeneration)
    {
        StopAutoScroll();
        _autoScrollTimer = clock.Schedule(AutoScrollInterval, () =>
        {
            _autoScrollTimer = null;
            if (!IsMounted
                || _dragSession is not { IsSettling: false } session
                || session.Generation != expectedGeneration
                || _scrollHostRef.Current is not { } scrollHost)
            {
                return;
            }

            var height = scrollHost.GetBoundingRect().Height;
            var y = session.LastPointerViewportY;
            var step = 0.0;
            if (y < AutoScrollEdgeZone)
            {
                var factor = Math.Clamp((AutoScrollEdgeZone - y) / AutoScrollEdgeZone, 0.0, 1.0);
                step = -Math.Max(2.0, AutoScrollMaxStep * factor);
            }
            else if (y > height - AutoScrollEdgeZone)
            {
                var factor = Math.Clamp((y - (height - AutoScrollEdgeZone)) / AutoScrollEdgeZone, 0.0, 1.0);
                step = Math.Max(2.0, AutoScrollMaxStep * factor);
            }

            if (Math.Abs(step) < 0.1)
            {
                return;
            }

            var currentY = _sessionScrollController.OffsetY;
            var maxY = _sessionScrollController.MaxOffset.Y;
            var nextY = Math.Clamp(currentY + step, 0.0, maxY);
            var delta = nextY - currentY;
            if (Math.Abs(delta) < 0.1)
            {
                return;
            }

            _sessionScrollController.JumpTo(0.0, nextY);
            var panelY = ResolvePanelY(session, session.LastPointerGlobalY);
            session.LastPointerPanelY = panelY;
            UpdateDragPosition(session, panelY);
            ScheduleAutoScrollTick(clock, expectedGeneration);
        });
    }

    private void StopAutoScroll()
    {
        _autoScrollTimer?.Dispose();
        _autoScrollTimer = null;
    }

    private static void CleanupDragVisuals(DragSession session)
    {
        for (var i = 0; i < session.Entries.Count; i++)
        {
            session.Entries[i].ResetAndDispose();
        }
    }

    private static PendingDragCommit ComputeCommitTarget(DragSession session)
    {
        var dragged = session.Entries[session.OriginIndex];
        var edge = session.TargetIndex == 0
            ? DragTargetEdge.Top
            : session.TargetIndex == session.Entries.Count - 1
                ? DragTargetEdge.Bottom
                : DragTargetEdge.None;

        if (session.TargetIndex > session.OriginIndex)
        {
            var aboveOrigIdx = GetOriginalIndexAtSlot(session, session.TargetIndex - 1);
            return new PendingDragCommit(
                dragged.SessionId,
                session.Entries[aboveOrigIdx].SessionId,
                InsertAfter: true,
                session.WorkspaceId,
                session.IsPinned,
                edge);
        }

        var belowOrigIdx = GetOriginalIndexAtSlot(session, session.TargetIndex + 1);
        return new PendingDragCommit(
            dragged.SessionId,
            session.Entries[belowOrigIdx].SessionId,
            InsertAfter: false,
            session.WorkspaceId,
            session.IsPinned,
            edge);
    }

    private static AwSessionDropTarget? ComputeLogicalDropTarget(DragSession session)
    {
        if (session.TargetIndex == session.OriginIndex)
        {
            return null;
        }

        var commit = ComputeCommitTarget(session);
        var slotTop = ComputeSlotTop(session, session.TargetIndex);
        return new AwSessionDropTarget(commit.AnchorSessionId, commit.InsertAfter, slotTop);
    }

    private static int GetOriginalIndexAtSlot(DragSession session, int slot)
    {
        var origin = session.OriginIndex;
        var target = session.TargetIndex;
        if (slot == target)
        {
            return origin;
        }

        if (target > origin)
        {
            return slot >= origin && slot < target ? slot + 1 : slot;
        }

        if (target < origin)
        {
            return slot > target && slot <= origin ? slot - 1 : slot;
        }

        return slot;
    }

    private static double ComputeSlotTop(DragSession session, int slot)
    {
        var top = session.TierTop;
        for (var k = 0; k < slot; k++)
        {
            var origIdx = GetOriginalIndexAtSlot(session, k);
            top += session.Entries[origIdx].Height + session.Gap;
        }

        return top;
    }

    private static void CollectTierEntries(
        Element node,
        double listTop,
        Dictionary<string, AwSessionRowItem> sessionsById,
        string expectedWorkspaceId,
        bool expectedPinned,
        List<DragEntry> results)
    {
        var sessionId = node.GetAttribute("data-session-drag-slot");
        if (!string.IsNullOrEmpty(sessionId))
        {
            if (sessionsById.TryGetValue(sessionId, out var session)
                && session.CanReorder
                && string.Equals(session.WorkspaceId ?? string.Empty, expectedWorkspaceId, StringComparison.Ordinal)
                && session.IsPinned == expectedPinned)
            {
                var bounds = node.GetBoundingRect();
                if (bounds.Height > 0.0)
                {
                    results.Add(new DragEntry(sessionId, node, bounds.Top - listTop, bounds.Height));
                }
            }

            return;
        }

        var children = node.ElementChildren;
        for (var i = 0; i < children.Count; i++)
        {
            CollectTierEntries(children[i], listTop, sessionsById, expectedWorkspaceId, expectedPinned, results);
        }
    }

    private static bool ShouldIgnoreDragStart(Element? target, out string? topSessionId)
    {
        topSessionId = null;
        for (var cur = target; cur is not null; cur = cur.Parent)
        {
            var slot = cur.GetAttribute("data-slot");
            if (string.Equals(slot, "session-row-close", StringComparison.Ordinal)
                || string.Equals(slot, "session-row-popout", StringComparison.Ordinal)
                || string.Equals(slot, "session-subagents-toggle", StringComparison.Ordinal))
            {
                return true;
            }

            var topRowId = cur.GetAttribute("data-session-top-row");
            if (!string.IsNullOrEmpty(topRowId))
            {
                topSessionId = topRowId;
                return false;
            }

            // Nested child row or expanded subagent/spawned-children gutter below the primary row must not initiate a drag.
            if (cur.GetAttribute("data-session-row") is not null
                || cur.GetAttribute("data-session-drag-slot") is not null)
            {
                return true;
            }
        }

        return true;
    }

    private enum DragTargetEdge
    {
        None,
        Top,
        Bottom,
    }

    private sealed record PendingDragCommit(
        string SourceSessionId,
        string AnchorSessionId,
        bool InsertAfter,
        string WorkspaceId,
        bool IsPinned,
        DragTargetEdge TargetEdge);

    private sealed class DragEntry(string sessionId, Element element, double restTop, double height)
    {
        private MotionValue? _offsetMotion;
        private MotionValue? _scaleMotion;
        private int _offsetGeneration;
        private int _scaleGeneration;
        private bool _disposed;

        public string SessionId { get; } = sessionId;

        public Element Element { get; } = element;

        public double RestTop { get; } = restTop;

        public double Height { get; } = height;

        public double CurrentOffsetY { get; private set; }

        public double TargetOffsetY { get; private set; }

        public double CurrentScale { get; private set; } = 1.0;

        public void SetElevated(bool elevated)
        {
            Element.SetStyleOverride("z-index", elevated ? "100" : null);
            Element.SetStyleOverride("will-change", elevated ? "transform" : null);
        }

        public void SetOffsetImmediate(double y)
        {
            _offsetGeneration++;
            _offsetMotion?.Stop();
            _offsetMotion?.Jump(y);
            CurrentOffsetY = y;
            TargetOffsetY = y;
            ApplyTransform();
        }

        public void AnimateOffset(double targetY, UIClock? clock, bool useSpring, Action? onSettled)
        {
            var generation = ++_offsetGeneration;
            TargetOffsetY = targetY;

            if (!useSpring || clock is null || Math.Abs(CurrentOffsetY - targetY) < 0.25)
            {
                _offsetMotion?.Stop();
                _offsetMotion?.Jump(targetY);
                CurrentOffsetY = targetY;
                ApplyTransform();
                onSettled?.Invoke();
                return;
            }

            Element.SetStyleOverride("will-change", "transform");
            _offsetMotion ??= new MotionValue(CurrentOffsetY)
            {
                OnUpdate = value =>
                {
                    if (_disposed)
                    {
                        return;
                    }

                    CurrentOffsetY = value;
                    ApplyTransform();
                },
            };

            _offsetMotion.AnimateTo(
                clock,
                targetY,
                ArcSpring.Snappy,
                initialVelocity: null,
                onSettled: () =>
                {
                    if (_disposed || generation != _offsetGeneration)
                    {
                        return;
                    }

                    CurrentOffsetY = targetY;
                    ApplyTransform();
                    onSettled?.Invoke();
                });
        }

        public void AnimateScale(double targetScale, UIClock? clock, bool useSpring)
        {
            var generation = ++_scaleGeneration;

            if (!useSpring || clock is null || Math.Abs(CurrentScale - targetScale) < 0.0005)
            {
                _scaleMotion?.Stop();
                _scaleMotion?.Jump(targetScale);
                CurrentScale = targetScale;
                ApplyTransform();
                return;
            }

            _scaleMotion ??= new MotionValue(CurrentScale)
            {
                OnUpdate = value =>
                {
                    if (_disposed)
                    {
                        return;
                    }

                    CurrentScale = value;
                    ApplyTransform();
                },
            };

            _scaleMotion.AnimateTo(
                clock,
                targetScale,
                ArcSpring.Snappy,
                initialVelocity: null,
                onSettled: () =>
                {
                    if (_disposed || generation != _scaleGeneration)
                    {
                        return;
                    }

                    CurrentScale = targetScale;
                    ApplyTransform();
                });
        }

        public void ResetAndDispose()
        {
            _disposed = true;
            _offsetGeneration++;
            _scaleGeneration++;
            _offsetMotion?.Dispose();
            _offsetMotion = null;
            _scaleMotion?.Dispose();
            _scaleMotion = null;
            CurrentOffsetY = 0.0;
            TargetOffsetY = 0.0;
            CurrentScale = 1.0;
            Element.SetStyleOverride("transform", null);
            Element.SetStyleOverride("z-index", null);
            Element.SetStyleOverride("will-change", null);
        }

        private void ApplyTransform()
        {
            var hasOffset = Math.Abs(CurrentOffsetY) > 0.01;
            var hasScale = Math.Abs(CurrentScale - 1.0) > 0.0005;
            if (!hasOffset && !hasScale)
            {
                Element.SetStyleOverride("transform", null);
                return;
            }

            var value = hasScale
                ? FormattableString.Invariant($"translateY({CurrentOffsetY:0.##}px) scale({CurrentScale:0.####})")
                : FormattableString.Invariant($"translateY({CurrentOffsetY:0.##}px)");
            Element.SetStyleOverride("transform", value);
        }
    }

    private sealed class DragSession
    {
        public required int Generation { get; init; }

        public required string ProjectId { get; init; }

        public required string DraggedSessionId { get; init; }

        public required string WorkspaceId { get; init; }

        public required bool IsPinned { get; init; }

        public required List<DragEntry> Entries { get; init; }

        public required int OriginIndex { get; init; }

        public int TargetIndex { get; set; }

        public required double InitialListTop { get; init; }

        public required double InitialScrollY { get; init; }

        public required double InitialScrollHostTop { get; init; }

        public required double PointerStartPanelY { get; init; }

        public double LastPointerGlobalY { get; set; }

        public double LastPointerPanelY { get; set; }

        public double LastPointerViewportY { get; set; }

        public required double Gap { get; init; }

        public required double TierTop { get; init; }

        public required double TierBottom { get; init; }

        public required long PointerId { get; init; }

        public bool IsSettling { get; set; }

        public PendingDragCommit? PendingCommit { get; set; }
    }

    protected override bool PropsEqual(Component other) =>
        other is AwProjectPanelView o
        && ReferenceEquals(o.State, State)
        && ReferenceEquals(o.ClockOverride, ClockOverride)
        && ReferenceEquals(o.MotionLevelOverride, MotionLevelOverride);

    protected override void AdoptProps(Component other)
    {
        var o = (AwProjectPanelView)other;
        ClockOverride = o.ClockOverride;
        MotionLevelOverride = o.MotionLevelOverride;
        if (!ReferenceEquals(State, o.State))
        {
            if (IsMounted && State is not null)
            {
                State.Changed -= OnStateChanged;
            }

            State = o.State;
            _switchMotion?.CancelAndReset();
            _lastProjectId = State?.CurrentProject?.Id;
            if (IsMounted && State is not null)
            {
                State.Changed += OnStateChanged;
            }
        }
    }
}
