using AwA.Arc;
using AwAUI.Svg;
using AwAUI.UI;
using Octopus.App.Localization;
using ArcButton = AwA.Arc.Button;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Dialogs;

public sealed record AwInspectWorkspaceBadge(string Text, BadgeVariant Variant);

/// <summary>One branch workspace in the "Inspect workspaces" dialog.</summary>
public sealed record AwInspectWorkspaceItem(
    string WorkspaceId,
    string ProjectName,
    string BranchName,
    string FolderPath,
    string LastActivityText = "",
    IReadOnlyList<AwInspectWorkspaceBadge>? Badges = null,
    string? TaskKey = null,
    string? DeviceName = null,
    bool IsPinned = false,
    bool IsRecommended = false,
    bool IsProtected = false,
    bool CanSelect = true,
    bool RequiresForceWarning = false,
    bool CanOpenFolder = true);

/// <summary>A row the user chose to remove, and whether the force warning was on screen for it.</summary>
public sealed record AwInspectWorkspaceSelection(string WorkspaceId, bool AllowForceRemoval);

/// <summary>What a removal did; <see cref="Warning"/> names the workspaces that were kept and why.</summary>
public sealed record AwInspectWorkspacesOutcome(string Summary, string? Warning = null);

public sealed record AwInspectWorkspacesRequest(
    IReadOnlyList<AwInspectWorkspaceItem> Workspaces,
    bool LoadOnOpen = false,
    string BranchNote = "",
    Action<AwInspectWorkspaceItem>? OnOpenFolder = null,
    Action<AwInspectWorkspaceItem>? OnTogglePin = null,
    Func<IReadOnlyList<AwInspectWorkspaceSelection>, CancellationToken, Task<AwInspectWorkspacesOutcome>>? OnRemoveSelectedAsync = null,
    Func<CancellationToken, Task<IReadOnlyList<AwInspectWorkspaceItem>>>? OnRefreshAsync = null);

/// <summary>
/// Reviews every branch workspace and removes the selected ones. Selecting is the first step and the danger button
/// the second; rows that could lose work show a warning between the two.
/// </summary>
public sealed class AwInspectWorkspacesDialogView : Component
{
    public const string FilterAll = "all";
    public const string FilterSuggested = "eligible";
    public const string FilterProtected = "protected";
    public const string FilterRemote = "remote";

    private readonly List<AwInspectWorkspaceItem> _items = [];
    private readonly HashSet<string> _selected = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _life = new();
    private string _filter = FilterAll;
    private bool _isLoading;
    private bool _isRemoving;
    private string? _error;
    private string? _summary;
    private bool _initialized;

    public AwInspectWorkspacesRequest? Request { get; set; }

    public Action? OnClose { get; set; }

    public IReadOnlyList<AwInspectWorkspaceItem> CurrentWorkspaces => _items;

    public IReadOnlyCollection<string> SelectedIds => _selected;

    public string? ErrorMessage => _error;

    public bool ShowsForceWarning => ForceWarningCount > 0;

    private bool IsBusy => _isLoading || _isRemoving;

    private int ForceWarningCount => _items.Count(i => i.RequiresForceWarning && _selected.Contains(i.WorkspaceId));

    protected override void OnMount()
    {
        AwDialogStyles.EnsureRegistered();
        AwWorkflowDialogStyles.EnsureRegistered();
        EnsureInitialized();
        if (Request is { LoadOnOpen: true })
        {
            _ = LoadAsync(selectSuggested: true, _life.Token);
        }
    }

    protected override void OnUnmount()
    {
        // Stops a scan nobody will see; a removal that is under way is never cancelled half-way.
        _life.Cancel();
    }

    public void SetFilter(string filter)
    {
        _filter = filter;
        Invalidate();
    }

    public void SetSelected(string workspaceId, bool selected)
    {
        EnsureInitialized();
        if (FindItem(workspaceId) is not { CanSelect: true } || _isRemoving)
        {
            return;
        }

        if (selected)
        {
            _selected.Add(workspaceId);
        }
        else
        {
            _selected.Remove(workspaceId);
        }

        _summary = null;
        Invalidate();
    }

    public void SelectSuggested()
    {
        EnsureInitialized();
        _selected.Clear();
        _selected.UnionWith(_items.Where(static i => i is { IsRecommended: true, CanSelect: true }).Select(static i => i.WorkspaceId));
        Invalidate();
    }

    public void ClearSelection()
    {
        _selected.Clear();
        Invalidate();
    }

    public Task RefreshAsync(CancellationToken cancellationToken = default) => LoadAsync(selectSuggested: false, cancellationToken);

    public async Task RemoveSelectedAsync(CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        if (IsBusy || _selected.Count == 0 || Request?.OnRemoveSelectedAsync is not { } remove)
        {
            return;
        }

        var selections = _items
            .Where(i => i.CanSelect && _selected.Contains(i.WorkspaceId))
            .Select(static i => new AwInspectWorkspaceSelection(i.WorkspaceId, i.RequiresForceWarning))
            .ToList();
        _isRemoving = true;
        _error = null;
        _summary = null;
        Invalidate();
        string? summary = null;
        string? warning;
        try
        {
            var outcome = await remove(selections, cancellationToken).ConfigureAwait(false);
            summary = outcome.Summary;
            warning = outcome.Warning;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException)
        {
            warning = e.Message;
        }

        _isRemoving = false;
        await LoadAsync(selectSuggested: false, cancellationToken).ConfigureAwait(false);
        AwWorkflowUiThread.Post(() =>
        {
            _summary = summary;
            _error = warning ?? _error;
            Invalidate();
        });
    }

    public void HandleKeyDown(KeyEvent e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (AwDialogKeyHelper.IsEscape(e))
        {
            e.PreventDefault();
            e.StopPropagation();
            OnClose?.Invoke();
        }
    }

    protected override Node Build()
    {
        EnsureInitialized();
        var content = new NodeList { BuildToolbar(), BuildList() };
        if (ShowsForceWarning)
        {
            content.Add(new Alert
            {
                Tone = AlertTone.Warning,
                Description = AppLangResources.Format(AppLangResourceKind.WorkspaceInspectForceWarning, ForceWarningCount),
                Rest = new AttributeDictionary { ["data-dialog-warning"] = "force" },
            });
        }

        if (!string.IsNullOrWhiteSpace(_error))
        {
            content.Add(AwDialogUiHelper.BuildErrorBanner(_error));
        }

        if (!string.IsNullOrWhiteSpace(_summary))
        {
            content.Add(new Text(_summary) { Class = "octo-dialog-hint" });
        }

        if (Request is { BranchNote.Length: > 0 } request)
        {
            content.Add(new Text(request.BranchNote) { Class = "octo-dialog-hint", Style = "white-space: normal;" });
        }

        var root = new Div
        {
            Class = "octo-dialog-body",
            TabIndex = 0,
            OnKeyDown = HandleKeyDown,
            Children =
            [
                AwDialogUiHelper.BuildHeader(
                    AppLangResources.Get(AppLangResourceKind.WorkspaceInspectTitle),
                    AppLangResources.Get(AppLangResourceKind.WorkspaceInspectDescription),
                    OnClose),
                new Div { Class = "octo-dialog-content", Children = content },
                BuildFooter(),
            ],
        };
        root.Attributes["data-slot"] = "inspect-workspaces-dialog-body";
        return root;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwInspectWorkspacesDialogView o && Equals(o.Request, Request);

    protected override void AdoptProps(Component other)
    {
        var o = (AwInspectWorkspacesDialogView)other;
        if (!Equals(Request, o.Request))
        {
            _initialized = false;
            _error = null;
            _summary = null;
        }

        Request = o.Request;
        OnClose = o.OnClose;
    }

    private async Task LoadAsync(bool selectSuggested, CancellationToken cancellationToken)
    {
        EnsureInitialized();
        if (_isLoading || Request?.OnRefreshAsync is not { } refresh)
        {
            return;
        }

        _isLoading = true;
        _error = null;
        AwWorkflowUiThread.Post(Invalidate);
        IReadOnlyList<AwInspectWorkspaceItem>? loaded = null;
        string? error = null;
        try
        {
            loaded = await refresh(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The dialog was closed.
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            error = e.Message;
        }

        AwWorkflowUiThread.Post(() =>
        {
            _isLoading = false;
            _error = error;
            if (loaded is not null)
            {
                _items.Clear();
                _items.AddRange(loaded);
                _selected.IntersectWith(_items.Where(static i => i.CanSelect).Select(static i => i.WorkspaceId));
                if (selectSuggested)
                {
                    SelectSuggested();
                }
            }

            Invalidate();
        });
    }

    private Div BuildToolbar()
    {
        var filters = new Div
        {
            Class = "octo-dialog-segmented",
            Children =
            [
                BuildFilterButton(FilterAll, AppLangResourceKind.WorkspaceInspectFilterAll),
                BuildFilterButton(FilterSuggested, AppLangResourceKind.WorkspaceInspectFilterEligible),
                BuildFilterButton(FilterProtected, AppLangResourceKind.WorkspaceInspectFilterProtected),
                BuildFilterButton(FilterRemote, AppLangResourceKind.WorkspaceInspectFilterRemote),
            ],
        };
        var actions = new NodeList
        {
            BuildTextButton(
                "select-suggested",
                AppLangResources.Get(AppLangResourceKind.WorkspaceInspectSelectRecommended),
                ButtonVariant.Ghost,
                IsBusy || !_items.Any(static i => i is { IsRecommended: true, CanSelect: true }),
                SelectSuggested),
        };
        if (_selected.Count > 0)
        {
            actions.Add(BuildTextButton(
                "clear-selection",
                AppLangResources.Get(AppLangResourceKind.WorkspaceInspectClearSelection),
                ButtonVariant.Ghost,
                IsBusy,
                ClearSelection));
        }

        var refreshTip = AppLangResources.Get(AppLangResourceKind.WorkspaceInspectRefresh);
        actions.Add(new ArcButton
        {
            Variant = ButtonVariant.Secondary,
            Size = ControlSize.Small,
            IsLoading = _isLoading,
            Disabled = IsBusy,
            OnClick = e => _ = RefreshAsync(_life.Token),
            Rest = new AttributeDictionary { ["data-dialog-action"] = "refresh", ["title"] = refreshTip, ["aria-label"] = refreshTip },
            Children = [new Svg(ArcIcons.RefreshCw) { Style = "width:14px;height:14px;" }],
        });

        return new Div
        {
            Class = "octo-wf-inline-row",
            Children =
            [
                filters,
                new Text(_isLoading
                    ? string.Empty
                    : AppLangResources.Format(
                        AppLangResourceKind.WorkspaceInspectSummary,
                        _items.Count,
                        _items.Count(static i => i.IsRecommended),
                        _items.Count(static i => i.IsProtected)))
                {
                    Class = "octo-dialog-hint",
                    Style = "flex: 1; min-width: 0; white-space: nowrap; overflow: hidden; text-overflow: ellipsis;",
                },
                new Div { Class = "octo-wf-row-actions", Children = actions },
            ],
        };
    }

    private Div BuildList()
    {
        var rows = new NodeList();
        var visible = _items.Where(MatchesFilter).ToList();
        if (visible.Count == 0)
        {
            var message = _isLoading
                ? AppLangResourceKind.WorkspaceInspectLoading
                : _items.Count == 0 ? AppLangResourceKind.WorkspaceInspectEmpty : AppLangResourceKind.WorkspaceInspectNoFilterMatch;
            rows.Add(new Div { Class = "octo-wf-empty", Children = [new Text(AppLangResources.Get(message))] });
        }
        else
        {
            foreach (var item in visible)
            {
                rows.Add(BuildRow(item));
            }
        }

        var list = new Div { Class = "octo-wf-scroll-list tall", Style = "min-height: 180px;", Children = rows };
        list.Attributes["data-slot"] = "inspect-workspaces-list";
        return list;
    }

    private Div BuildRow(AwInspectWorkspaceItem item)
    {
        var title = new NodeList
        {
            new Badge { Variant = BadgeVariant.Secondary, Children = [new Text(item.ProjectName)] },
            new Svg(ArcIcons.GitBranch) { Style = "width:13px;height:13px;color:var(--arc-accent-strong);flex-shrink:0;" },
            new Text(item.BranchName) { Class = "octo-wf-row-title" },
        };
        foreach (var pill in new[] { item.DeviceName, item.TaskKey })
        {
            if (!string.IsNullOrWhiteSpace(pill))
            {
                title.Add(new Badge { Variant = BadgeVariant.Accent, Children = [new Text(pill)] });
            }
        }

        var main = new NodeList { new Div { Class = "octo-wf-meta-row", Children = title } };
        if (item.Badges is { Count: > 0 } badges)
        {
            var nodes = new NodeList();
            foreach (var badge in badges)
            {
                nodes.Add(new Badge { Variant = badge.Variant, Children = [new Text(badge.Text)] });
            }

            main.Add(new Div { Class = "octo-wf-meta-row", Children = nodes });
        }

        main.Add(new Div
        {
            Class = "octo-wf-inline-row",
            Children =
            [
                new Text(item.FolderPath) { Class = "octo-wf-mono-path" },
                new Text(item.LastActivityText) { Class = "octo-dialog-hint", Style = "flex-shrink:0;" },
            ],
        });

        var actions = new NodeList();
        if (Request?.OnTogglePin is { } togglePin)
        {
            actions.Add(BuildIconButton(
                $"toggle-pin-{item.WorkspaceId}",
                AppLangResources.Get(item.IsPinned ? AppLangResourceKind.WorkspaceUnpin : AppLangResourceKind.WorkspacePin),
                ArcIcons.Pin,
                item.IsPinned ? "color:var(--arc-accent-strong);" : "",
                () =>
                {
                    togglePin(item);
                    _ = RefreshAsync(_life.Token);
                }));
        }

        if (item.CanOpenFolder && Request?.OnOpenFolder is { } openFolder)
        {
            actions.Add(BuildIconButton(
                $"open-folder-{item.WorkspaceId}",
                AppLangResources.Get(AppLangResourceKind.WorkspaceRevealFolder),
                ArcIcons.FolderOpen,
                "",
                () => openFolder(item)));
        }

        var row = new Div
        {
            Key = item.WorkspaceId,
            Class = "octo-wf-workspace-row",
            Children =
            [
                new Checkbox
                {
                    Checked = _selected.Contains(item.WorkspaceId),
                    Disabled = !item.CanSelect || IsBusy,
                    CheckedChanged = selected => SetSelected(item.WorkspaceId, selected),
                    Rest = new AttributeDictionary { ["aria-label"] = item.BranchName },
                },
                new Div { Class = "octo-wf-row-main", Children = main },
                new Div { Class = "octo-wf-row-actions", Children = actions },
            ],
        };
        row.Attributes["data-dialog-workspace"] = item.WorkspaceId;
        row.Attributes["data-selected"] = _selected.Contains(item.WorkspaceId) ? "true" : "false";
        return row;
    }

    private Div BuildFooter() => new()
    {
        Class = "octo-dialog-footer",
        Children =
        [
            BuildTextButton(
                "close-footer",
                AppLangResources.Get(AppLangResourceKind.UpdateClose),
                ButtonVariant.Secondary,
                disabled: false,
                () => OnClose?.Invoke()),
            new ArcButton
            {
                Variant = ButtonVariant.Danger,
                Size = ControlSize.Small,
                IsLoading = _isRemoving,
                Disabled = IsBusy || _selected.Count == 0,
                OnClick = e => _ = RemoveSelectedAsync(),
                Rest = new AttributeDictionary { ["data-dialog-action"] = "remove-selected" },
                Children =
                [
                    new Text(_selected.Count > 0
                        ? AppLangResources.Format(AppLangResourceKind.WorkspaceInspectRemoveButton, _selected.Count)
                        : AppLangResources.Get(AppLangResourceKind.WorkspaceInspectRemoveDisabled)),
                ],
            },
        ],
    };

    private Div BuildFilterButton(string id, AppLangResourceKind label)
    {
        var active = string.Equals(_filter, id, StringComparison.Ordinal);
        var button = new Div
        {
            Class = active ? "octo-dialog-segment-btn active" : "octo-dialog-segment-btn",
            OnClick = _ => SetFilter(id),
            Children = [new Text(AppLangResources.Get(label))],
        };
        button.Attributes["data-dialog-filter"] = id;
        button.Attributes["data-selected"] = active ? "true" : "false";
        return button;
    }

    private static ArcButton BuildTextButton(string action, string label, ButtonVariant variant, bool disabled, Action onClick) => new()
    {
        Variant = variant,
        Size = ControlSize.Small,
        Disabled = disabled,
        OnClick = _ => onClick(),
        Rest = new AttributeDictionary { ["data-dialog-action"] = action },
        Children = [new Text(label)],
    };

    private static ArcButton BuildIconButton(string action, string tip, SvgDocument icon, string iconStyle, Action onClick) => new()
    {
        Variant = ButtonVariant.Ghost,
        Size = ControlSize.Small,
        OnClick = _ => onClick(),
        Rest = new AttributeDictionary { ["data-dialog-action"] = action, ["title"] = tip, ["aria-label"] = tip },
        Children = [new Svg(icon) { Style = "width:14px;height:14px;" + iconStyle }],
    };

    private bool MatchesFilter(AwInspectWorkspaceItem item) => _filter switch
    {
        FilterSuggested => item.IsRecommended,
        FilterProtected => item.IsProtected,
        FilterRemote => !string.IsNullOrWhiteSpace(item.DeviceName),
        _ => true,
    };

    private AwInspectWorkspaceItem? FindItem(string workspaceId) =>
        _items.Find(i => string.Equals(i.WorkspaceId, workspaceId, StringComparison.Ordinal));

    private void EnsureInitialized()
    {
        if (_initialized)
        {
            return;
        }

        _initialized = true;
        _items.Clear();
        _selected.Clear();
        _items.AddRange(Request?.Workspaces ?? []);
    }
}
