using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using AwA.Arc;
using AwAUI.UI;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.Acp.Protocol;
using Octopus.App.Collab;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.Core.Common;
using Octopus.Core.Settings;
using StreamMark.AwAUI;

namespace Octopus.App.AgentGui;

/// <summary>
/// Markup-friendly wrapper around <see cref="AwSmoothCollapse"/> accepting <see cref="NodeList"/> <see cref="Children"/>
/// so <c>.awaui</c> components can wrap collapsible subtrees naturally while delegating height/opacity animation to
/// <see cref="AwSmoothCollapse"/>.
/// </summary>
public sealed class AwCollapsibleSection : Component
{
    public bool IsExpanded { get; set; }

    public bool LazyMount { get; set; } = true;

    public TimeSpan Duration { get; set; } = AwSmoothCollapse.DefaultDuration;

    public string? Class { get; set; }

    public string? Style { get; set; }

    public string? DataSlot { get; set; }

    public NodeList Children { get; set; } = new();

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var next = (AwCollapsibleSection)other;
        IsExpanded = next.IsExpanded;
        LazyMount = next.LazyMount;
        Duration = next.Duration;
        Class = next.Class;
        Style = next.Style;
        DataSlot = next.DataSlot;
        Children = next.Children;
    }

    protected override Node Build()
    {
        var content = Children.Count switch
        {
            0 => null,
            1 => Children[0],
            _ => BuildColumnWrapper(),
        };

        var effectiveStyle = string.IsNullOrWhiteSpace(Style)
            ? "width:100%;"
            : (Style.Contains("width:", StringComparison.OrdinalIgnoreCase) ? Style : $"width:100%;{Style}");

        return new AwSmoothCollapse
        {
            IsExpanded = IsExpanded,
            LazyMount = LazyMount,
            Duration = Duration,
            Class = Class,
            Style = effectiveStyle,
            DataSlot = DataSlot,
            Child = content,
        };
    }

    private Div BuildColumnWrapper()
    {
        var div = new Div { Style = "display:flex;flex-direction:column;width:100%;" };
        foreach (var child in Children)
        {
            div.Children.Add(child);
        }

        return div;
    }
}

/// <summary>One file modified, created, or deleted by tool calls during an AgentGui session (#51).</summary>
public sealed record AwImpactedFileItem(
    string Path,
    string FileName,
    string DirectoryPath,
    string Status,
    int Added,
    int Removed,
    string? DiffOriginal = null,
    string? DiffModified = null)
{
    public bool IsCreated => string.Equals(Status, "A", StringComparison.OrdinalIgnoreCase);

    public bool IsDeleted => string.Equals(Status, "D", StringComparison.OrdinalIgnoreCase);

    public bool IsModified => !IsCreated && !IsDeleted;

    public bool HasDirectoryPath => !string.IsNullOrWhiteSpace(DirectoryPath);

    public bool HasDiffContent => DiffOriginal is not null || DiffModified is not null;

    public string AddedText => Added > 0 ? $"+{Added}" : string.Empty;

    public string RemovedText => Removed > 0 ? $"-{Removed}" : string.Empty;
}

/// <summary>One MCP server attachment reported for the active AgentGui session (#333).</summary>
public sealed record AwSessionMcpItem(
    string Name,
    string Transport,
    string State,
    string? Reason = null)
{
    public bool IsLoaded => string.Equals(State, "loaded", StringComparison.OrdinalIgnoreCase);

    public bool IsFailed => string.Equals(State, "failed", StringComparison.OrdinalIgnoreCase);

    public bool IsSkipped => !IsLoaded && !IsFailed;
}

/// <summary>One past session row displayed in the AgentGui header session history popover (#213).</summary>
public sealed record AwSessionHistoryEntry(
    string SessionId,
    string Title,
    string? Model = null,
    int? MessageCount = null,
    string? UpdatedAtText = null,
    string? Cwd = null,
    bool IsCurrent = false,
    string? WorkspaceLabel = null,
    DateTimeOffset? UpdatedAt = null,
    string? ProjectPath = null)
{
    public string EffectiveWorkspaceLabel =>
        !string.IsNullOrWhiteSpace(WorkspaceLabel)
            ? WorkspaceLabel
            : (!string.IsNullOrWhiteSpace(Cwd)
                ? Path.GetFileName(Cwd.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                : string.Empty);
}

/// <summary>1:1 AwAUI model mirroring <c>Octopus.App.AgentGui.BackgroundActivity</c> (commit 314d7392).</summary>
public sealed record AwBackgroundActivityItem(
    string Id,
    string? Name,
    string? Description,
    string? State,
    string? Summary)
{
    public bool IsCompleted => State is "completed";

    public bool IsFailed => State is "failed";

    public bool IsStopped => State is "stopped";

    public bool IsSettled => IsCompleted || IsFailed || IsStopped;

    public bool IsRunning => !IsSettled;

    public bool IsMuted => IsCompleted || IsStopped;

    public bool HasTitleAndDetail =>
        !string.IsNullOrWhiteSpace(Name)
        && !string.Equals(Name, Detail, StringComparison.Ordinal);

    public string Label => AppLangResources.Get(State switch
    {
        "completed" => AppLangResourceKind.AgentGuiToolDone,
        "failed" => AppLangResourceKind.AgentGuiToolFailed,
        "stopped" => AppLangResourceKind.AgentGuiClaudeAsyncStopped,
        _ => AppLangResourceKind.AgentGuiToolRunning,
    });

    public string Detail =>
        Summary ?? Description ?? Name ?? AppLangResources.Get(AppLangResourceKind.AgentGuiClaudeAsyncTask);

    public static void Apply(ObservableCollection<AwBackgroundActivityItem> items, AcpAsyncTaskEvent update)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(update);

        var old = items.FirstOrDefault(item => string.Equals(item.Id, update.Id, StringComparison.Ordinal));
        if (old is null && update.Name is null && update.Description is null)
        {
            return;
        }

        var next = new AwBackgroundActivityItem(
            update.Id,
            update.Name ?? old?.Name,
            update.Description ?? old?.Description,
            update.State ?? old?.State,
            update.Summary ?? old?.Summary);

        if (old is not null)
        {
            items.Remove(old);
        }

        items.Insert(0, next);
        // Keep the latest settled task record until the next task arrives without accumulating unbounded history.
        for (var i = items.Count - 1; i > 0; i--)
        {
            if (items[i].State is "completed" or "failed" or "stopped")
            {
                items.RemoveAt(i);
            }
        }
    }
}

/// <summary>
/// Permission or approval request bubbled up from a child collab session into the parent AgentGui tab.
/// </summary>
public sealed record AwBubbledApprovalItem(
    string Id,
    string ChildSessionId,
    string ChildAgentName,
    string Title,
    string? Detail = null,
    Action? OnApprove = null,
    Action? OnDeny = null,
    string? ChildAgentId = null)
{
    public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);
}

public sealed record AwBackgroundShellLogLine(
    string Text,
    string? Timestamp = null,
    string Severity = "normal")
{
    public bool IsError => string.Equals(Severity, "error", StringComparison.OrdinalIgnoreCase);

    public bool IsSuccess => string.Equals(Severity, "success", StringComparison.OrdinalIgnoreCase);

    public bool IsInfo => string.Equals(Severity, "info", StringComparison.OrdinalIgnoreCase);
}

public sealed record AwBackgroundShellItem(
    string Id,
    string Command,
    string StatusText,
    bool IsRunning,
    bool IsFailed = false,
    IReadOnlyList<AwBackgroundShellLogLine>? Logs = null,
    int? Port = null,
    int UnreadCount = 0)
{
    public bool HasLogs => Logs is { Count: > 0 };

    public bool HasPort => Port is > 0;

    public bool HasUnread => UnreadCount > 0;
}

public sealed record AwCollabActivityItem(
    string Id,
    string Label,
    string AgentId,
    string StatusText,
    bool IsRunning,
    bool IsWaiting = false,
    string? MetaText = null)
{
    public bool HasMeta => !string.IsNullOrWhiteSpace(MetaText);
}

public sealed record AwWorkflowTaskItem(
    string Id,
    string DisplayId,
    string DisplayTitle,
    string Status,
    string? ActiveForm = null,
    string? Owner = null,
    string? BlockedByText = null)
{
    public bool IsInProgress => string.Equals(Status, "in_progress", StringComparison.OrdinalIgnoreCase);

    public bool IsPaused =>
        string.Equals(Status, "paused", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Status, "interrupted", StringComparison.OrdinalIgnoreCase);

    public bool IsCompleted => string.Equals(Status, "completed", StringComparison.OrdinalIgnoreCase);

    public bool IsFailed => string.Equals(Status, "failed", StringComparison.OrdinalIgnoreCase);

    public bool IsPending => !IsInProgress && !IsPaused && !IsCompleted && !IsFailed;

    public bool HasDisplayTitle => !string.IsNullOrWhiteSpace(DisplayTitle);

    public bool HasDisplayId => !string.IsNullOrWhiteSpace(DisplayId);

    public bool HasActiveForm => IsInProgress && !string.IsNullOrWhiteSpace(ActiveForm);

    public bool HasOwner => !string.IsNullOrWhiteSpace(Owner);

    public bool HasBlockedBy => !string.IsNullOrWhiteSpace(BlockedByText);
}

/// <summary>
/// Unified docked ActivityTray state (commit 314d7392): combines subagents, background shells,
/// background async tasks (with muted settled state, failed highlight, per-item dismiss, and clear-all),
/// collab sessions, and workflow tasks above the composer.
/// </summary>
public sealed partial class AwActivityTrayState : ObservableObject
{
    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private string? _selectedSubagentId;

    private bool _isHostVisible = true;
    private bool _lastHasAny;
    private bool _lastHasRunning;
    private bool _lastHasFailed;
    private bool _lastHasPaused;
    private bool _lastIsMuted;
    private bool _lastHasBackgroundActivities;
    private bool _lastHasSubagents;
    private bool _lastHasBackgroundShells;
    private bool _lastHasCollabSessions;
    private AwSubagentActivityItem? _lastSelectedSubagent;
    private bool _lastHasWorkflowTasks;
    private bool _lastIsOnlyWorkflowTasks;
    private bool _lastIsAllWorkflowTasksCompleted;
    private string _lastActiveWorkflowTaskTitle = string.Empty;
    private bool _lastShowCollapsedActiveTaskPreview;
    private bool _lastShowHeaderSummary;
    private int _lastWorkflowCompletedCount;
    private int _lastWorkflowTotalCount;
    private double _lastWorkflowProgressFraction;
    private string _lastWorkflowProgressBadgeText = string.Empty;
    private string _lastTitle = string.Empty;
    private string _lastSummaryText = string.Empty;

    public bool IsHostVisible => _isHostVisible;

    public event EventHandler<bool>? HostVisibilityChanged;

    /// <summary>Raised about once a second while a subagent runs, so elapsed times on visible rows can move.</summary>
    public event EventHandler? ElapsedChanged;

    internal void NotifyElapsedChanged() => ElapsedChanged?.Invoke(this, EventArgs.Empty);

    internal void SetHostVisible(bool visible)
    {
        if (_isHostVisible == visible)
        {
            return;
        }

        _isHostVisible = visible;
        OnPropertyChanged(nameof(IsHostVisible));
        HostVisibilityChanged?.Invoke(this, visible);
    }

    public AwSubagentActivityItem? SelectedSubagent =>
        string.IsNullOrWhiteSpace(SelectedSubagentId)
            ? null
            : Subagents.FirstOrDefault(s => string.Equals(s.Id, SelectedSubagentId, StringComparison.Ordinal));

    partial void OnIsExpandedChanged(bool value)
    {
        var showCollapsed = ShowCollapsedActiveTaskPreview;
        if (_lastShowCollapsedActiveTaskPreview != showCollapsed)
        {
            _lastShowCollapsedActiveTaskPreview = showCollapsed;
            OnPropertyChanged(nameof(ShowCollapsedActiveTaskPreview));
        }
    }

    partial void OnSelectedSubagentIdChanged(string? value)
    {
        _lastSelectedSubagent = SelectedSubagent;
        OnPropertyChanged(nameof(SelectedSubagent));
    }

    public ObservableCollection<AwSubagentActivityItem> Subagents { get; } = [];

    public ObservableCollection<AwBackgroundShellItem> BackgroundShells { get; } = [];

    public ObservableCollection<AwBackgroundActivityItem> BackgroundActivities { get; } = [];

    public ObservableCollection<AwCollabActivityItem> CollabSessions { get; } = [];

    public ObservableCollection<AwWorkflowTaskItem> WorkflowTasks { get; } = [];

    public bool HasSubagents => Subagents.Count > 0;

    public bool HasBackgroundShells => BackgroundShells.Count > 0;

    public bool HasBackgroundActivities => BackgroundActivities.Count > 0;

    public bool HasCollabSessions => CollabSessions.Count > 0;

    public bool HasWorkflowTasks => WorkflowTasks.Count > 0;

    public bool IsOnlyWorkflowTasks =>
        HasWorkflowTasks
        && !HasSubagents
        && !HasBackgroundShells
        && !HasBackgroundActivities
        && !HasCollabSessions;

    public bool IsAllWorkflowTasksCompleted =>
        HasWorkflowTasks
        && WorkflowCompletedCount == WorkflowTasks.Count
        && !HasFailed;

    public string ActiveWorkflowTaskTitle =>
        WorkflowTasks.FirstOrDefault(static t => t.IsInProgress)?.DisplayTitle ?? string.Empty;

    public bool ShowCollapsedActiveTaskPreview =>
        IsOnlyWorkflowTasks
        && !IsExpanded
        && !string.IsNullOrWhiteSpace(ActiveWorkflowTaskTitle);

    public bool ShowHeaderSummary =>
        !IsOnlyWorkflowTasks && !string.IsNullOrEmpty(SummaryText);

    public bool HasAny =>
        HasSubagents
        || HasBackgroundShells
        || HasBackgroundActivities
        || HasCollabSessions
        || HasWorkflowTasks;

    public int RunningBackgroundCount => BackgroundActivities.Count(static a => a.IsRunning);

    public int FailedBackgroundCount => BackgroundActivities.Count(static a => a.IsFailed);

    public int WorkflowCompletedCount => WorkflowTasks.Count(static t => t.IsCompleted);

    public int WorkflowTotalCount => WorkflowTasks.Count;

    public double WorkflowProgressFraction =>
        WorkflowTasks.Count > 0 ? Math.Clamp((double)WorkflowCompletedCount / WorkflowTasks.Count, 0.0, 1.0) : 0.0;

    public string WorkflowProgressBadgeText =>
        WorkflowTasks.Count > 0
            ? $"{WorkflowCompletedCount.ToString(CultureInfo.InvariantCulture)}/{WorkflowTasks.Count.ToString(CultureInfo.InvariantCulture)}"
            : string.Empty;

    public bool HasRunning =>
        Subagents.Any(static s => s.IsRunning)
        || BackgroundShells.Any(static s => s.IsRunning)
        || BackgroundActivities.Any(static a => a.IsRunning)
        || CollabSessions.Any(static c => c.IsRunning)
        || WorkflowTasks.Any(static t => t.IsInProgress);

    public bool HasFailed =>
        BackgroundShells.Any(static s => s.IsFailed)
        || BackgroundActivities.Any(static a => a.IsFailed)
        || WorkflowTasks.Any(static t => t.IsFailed)
        || (!HasRunning && Subagents.Any(static s => s.IsFailed));

    public bool HasPaused => WorkflowTasks.Any(static t => t.IsPaused);

    /// <summary>True when items remain visible in settled/completed state without any running or failed tasks.</summary>
    public bool IsMuted => HasAny && !HasRunning && !HasFailed;

    public string Title
    {
        get
        {
            var categories = 0;
            if (HasSubagents) categories++;
            if (HasBackgroundShells) categories++;
            if (HasBackgroundActivities) categories++;
            if (HasCollabSessions) categories++;
            if (HasWorkflowTasks) categories++;

            if (categories > 1)
            {
                return AppLangResources.Get(AppLangResourceKind.AgentGuiActivityTrayTitleMixed);
            }

            if (HasBackgroundActivities)
            {
                return AppLangResources.Get(AppLangResourceKind.AgentGuiActivityTrayTitleBackgroundTasks);
            }

            if (HasSubagents)
            {
                return AppLangResources.Get(AppLangResourceKind.AgentGuiActivityTrayTitleSubagents);
            }

            if (HasBackgroundShells)
            {
                return AppLangResources.Get(AppLangResourceKind.AgentGuiActivityTrayTitleShells);
            }

            if (HasCollabSessions)
            {
                return AppLangResources.Get(AppLangResourceKind.AgentGuiActivityTrayTitleCollab);
            }

            return AppLangResources.Get(AppLangResourceKind.AgentGuiActivityTrayTitleTasks);
        }
    }

    public string SummaryText
    {
        get
        {
            var parts = new List<string>(5);
            if (HasBackgroundActivities)
            {
                if (RunningBackgroundCount > 0)
                {
                    parts.Add(AppLangResources.Format(AppLangResourceKind.AgentGuiActivityTrayBgTasksRunningSummary, RunningBackgroundCount));
                }
                else if (FailedBackgroundCount > 0)
                {
                    parts.Add(AppLangResources.Format(AppLangResourceKind.AgentGuiActivityTrayBgTasksFailedSummary, FailedBackgroundCount));
                }
                else
                {
                    parts.Add(AppLangResources.Format(AppLangResourceKind.AgentGuiActivityTrayBgTasksCountSummary, BackgroundActivities.Count));
                }
            }

            if (HasSubagents)
            {
                parts.Add(AppLangResources.Format(
                    AppLangResourceKind.AgentGuiActivityTraySubagentsSummary,
                    Subagents.Count(static s => s.IsDone),
                    Subagents.Count));
            }

            if (HasBackgroundShells)
            {
                var runningShells = BackgroundShells.Count(static s => s.IsRunning);
                parts.Add(runningShells > 0
                    ? AppLangResources.Format(AppLangResourceKind.AgentGuiActivityTrayShellsRunningSummary, runningShells)
                    : AppLangResources.Format(AppLangResourceKind.AgentGuiActivityTrayShellsCountSummary, BackgroundShells.Count));
            }

            if (HasWorkflowTasks)
            {
                var done = WorkflowTasks.Count(static t => t.IsCompleted);
                parts.Add(AppLangResources.Format(AppLangResourceKind.AgentGuiActivityTrayTasksSummary, done, WorkflowTasks.Count));
            }

            if (HasCollabSessions)
            {
                var runningCollab = CollabSessions.Count(static c => c.IsRunning);
                parts.Add(runningCollab > 0
                    ? AppLangResources.Format(AppLangResourceKind.AgentGuiActivityTrayCollabRunningSummary, runningCollab, CollabSessions.Count)
                    : AppLangResources.Format(
                        AppLangResourceKind.AgentGuiActivityTrayCollabCountSummary,
                        CollabSessions.Count(static c => !c.IsWaiting),
                        CollabSessions.Count));
            }

            return string.Join(" · ", parts);
        }
    }

    public void UpsertBackgroundActivity(AwBackgroundActivityItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var existing = BackgroundActivities.FirstOrDefault(x => string.Equals(x.Id, item.Id, StringComparison.Ordinal));
        if (existing is not null)
        {
            var index = BackgroundActivities.IndexOf(existing);
            BackgroundActivities[index] = item;
        }
        else
        {
            BackgroundActivities.Insert(0, item);
        }

        NotifyDerivedChanged();
    }

    public void ApplyAsyncTask(AcpAsyncTaskEvent update)
    {
        AwBackgroundActivityItem.Apply(BackgroundActivities, update);
        NotifyDerivedChanged();
    }

    public bool DismissBackgroundActivity(string id)
    {
        var existing = BackgroundActivities.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.Ordinal));
        if (existing is null)
        {
            return false;
        }

        BackgroundActivities.Remove(existing);
        NotifyDerivedChanged();
        return true;
    }

    public void ClearBackgroundActivities()
    {
        if (BackgroundActivities.Count == 0)
        {
            return;
        }

        BackgroundActivities.Clear();
        NotifyDerivedChanged();
    }

    /// <summary>
    /// Transitions any remaining <c>in_progress</c> workflow tasks to <c>paused</c> when the active turn ends,
    /// cancels, fails, disconnects, or finishes replay so idle checklists stop spinning while preserving position (#433).
    /// </summary>
    public bool SettleInProgressWorkflowTasks()
    {
        var changed = false;
        for (var i = 0; i < WorkflowTasks.Count; i++)
        {
            if (WorkflowTasks[i].IsInProgress)
            {
                WorkflowTasks[i] = WorkflowTasks[i] with { Status = "paused" };
                changed = true;
            }
        }

        if (changed)
        {
            NotifyDerivedChanged();
        }

        return changed;
    }

    public void NotifyDerivedChanged()
    {
        var hasSubagents = HasSubagents;
        var hasBackgroundShells = HasBackgroundShells;
        var hasBackgroundActivities = HasBackgroundActivities;
        var hasCollabSessions = HasCollabSessions;
        var hasWorkflowTasks = HasWorkflowTasks;
        var hasAny = hasSubagents || hasBackgroundShells || hasBackgroundActivities || hasCollabSessions || hasWorkflowTasks;
        var hasRunning = hasAny && HasRunning;
        var hasFailed = hasAny && HasFailed;
        var hasPaused = hasWorkflowTasks && HasPaused;
        var isMuted = hasAny && !hasRunning && !hasFailed;
        var selectedSubagent = SelectedSubagent;
        var isOnlyWorkflowTasks = hasWorkflowTasks && !hasSubagents && !hasBackgroundShells && !hasBackgroundActivities && !hasCollabSessions;
        var workflowTotalCount = WorkflowTasks.Count;
        var workflowCompletedCount = workflowTotalCount > 0 ? WorkflowCompletedCount : 0;
        var isAllWorkflowTasksCompleted = hasWorkflowTasks && workflowCompletedCount == workflowTotalCount && !hasFailed;
        var activeWorkflowTaskTitle = hasWorkflowTasks ? ActiveWorkflowTaskTitle : string.Empty;
        var showCollapsedActiveTaskPreview = isOnlyWorkflowTasks && !IsExpanded && !string.IsNullOrWhiteSpace(activeWorkflowTaskTitle);
        var title = hasAny ? Title : string.Empty;
        var summaryText = hasAny ? SummaryText : string.Empty;
        var showHeaderSummary = !isOnlyWorkflowTasks && !string.IsNullOrEmpty(summaryText);
        var workflowProgressFraction = workflowTotalCount > 0
            ? Math.Clamp((double)workflowCompletedCount / workflowTotalCount, 0.0, 1.0)
            : 0.0;
        var workflowProgressBadgeText = workflowTotalCount > 0
            ? $"{workflowCompletedCount.ToString(CultureInfo.InvariantCulture)}/{workflowTotalCount.ToString(CultureInfo.InvariantCulture)}"
            : string.Empty;

        if (_lastHasAny != hasAny)
        {
            _lastHasAny = hasAny;
            OnPropertyChanged(nameof(HasAny));
        }

        if (_lastHasRunning != hasRunning)
        {
            _lastHasRunning = hasRunning;
            OnPropertyChanged(nameof(HasRunning));
        }

        if (_lastHasFailed != hasFailed)
        {
            _lastHasFailed = hasFailed;
            OnPropertyChanged(nameof(HasFailed));
        }

        if (_lastHasPaused != hasPaused)
        {
            _lastHasPaused = hasPaused;
            OnPropertyChanged(nameof(HasPaused));
        }

        if (_lastIsMuted != isMuted)
        {
            _lastIsMuted = isMuted;
            OnPropertyChanged(nameof(IsMuted));
        }

        if (_lastHasBackgroundActivities != hasBackgroundActivities)
        {
            _lastHasBackgroundActivities = hasBackgroundActivities;
            OnPropertyChanged(nameof(HasBackgroundActivities));
        }

        if (_lastHasSubagents != hasSubagents)
        {
            _lastHasSubagents = hasSubagents;
            OnPropertyChanged(nameof(HasSubagents));
        }

        if (_lastHasBackgroundShells != hasBackgroundShells)
        {
            _lastHasBackgroundShells = hasBackgroundShells;
            OnPropertyChanged(nameof(HasBackgroundShells));
        }

        if (_lastHasCollabSessions != hasCollabSessions)
        {
            _lastHasCollabSessions = hasCollabSessions;
            OnPropertyChanged(nameof(HasCollabSessions));
        }

        if (!Equals(_lastSelectedSubagent, selectedSubagent))
        {
            _lastSelectedSubagent = selectedSubagent;
            OnPropertyChanged(nameof(SelectedSubagent));
        }

        if (_lastHasWorkflowTasks != hasWorkflowTasks)
        {
            _lastHasWorkflowTasks = hasWorkflowTasks;
            OnPropertyChanged(nameof(HasWorkflowTasks));
        }

        if (_lastIsOnlyWorkflowTasks != isOnlyWorkflowTasks)
        {
            _lastIsOnlyWorkflowTasks = isOnlyWorkflowTasks;
            OnPropertyChanged(nameof(IsOnlyWorkflowTasks));
        }

        if (_lastIsAllWorkflowTasksCompleted != isAllWorkflowTasksCompleted)
        {
            _lastIsAllWorkflowTasksCompleted = isAllWorkflowTasksCompleted;
            OnPropertyChanged(nameof(IsAllWorkflowTasksCompleted));
        }

        if (!string.Equals(_lastActiveWorkflowTaskTitle, activeWorkflowTaskTitle, StringComparison.Ordinal))
        {
            _lastActiveWorkflowTaskTitle = activeWorkflowTaskTitle;
            OnPropertyChanged(nameof(ActiveWorkflowTaskTitle));
        }

        if (_lastShowCollapsedActiveTaskPreview != showCollapsedActiveTaskPreview)
        {
            _lastShowCollapsedActiveTaskPreview = showCollapsedActiveTaskPreview;
            OnPropertyChanged(nameof(ShowCollapsedActiveTaskPreview));
        }

        if (_lastShowHeaderSummary != showHeaderSummary)
        {
            _lastShowHeaderSummary = showHeaderSummary;
            OnPropertyChanged(nameof(ShowHeaderSummary));
        }

        if (_lastWorkflowCompletedCount != workflowCompletedCount)
        {
            _lastWorkflowCompletedCount = workflowCompletedCount;
            OnPropertyChanged(nameof(WorkflowCompletedCount));
        }

        if (_lastWorkflowTotalCount != workflowTotalCount)
        {
            _lastWorkflowTotalCount = workflowTotalCount;
            OnPropertyChanged(nameof(WorkflowTotalCount));
        }

        if (!_lastWorkflowProgressFraction.Equals(workflowProgressFraction))
        {
            _lastWorkflowProgressFraction = workflowProgressFraction;
            OnPropertyChanged(nameof(WorkflowProgressFraction));
        }

        if (!string.Equals(_lastWorkflowProgressBadgeText, workflowProgressBadgeText, StringComparison.Ordinal))
        {
            _lastWorkflowProgressBadgeText = workflowProgressBadgeText;
            OnPropertyChanged(nameof(WorkflowProgressBadgeText));
        }

        if (!string.Equals(_lastTitle, title, StringComparison.Ordinal))
        {
            _lastTitle = title;
            OnPropertyChanged(nameof(Title));
        }

        if (!string.Equals(_lastSummaryText, summaryText, StringComparison.Ordinal))
        {
            _lastSummaryText = summaryText;
            OnPropertyChanged(nameof(SummaryText));
        }
    }
}

public enum AwTimelineItemKind
{
    User,
    Assistant,
    Approval,
    System,
    Error,
    Interrupted,
}

public enum AwApprovalKind
{
    None,
    Plan,
    ToolPermission,
    UserInput,
    UrlAuth,
}

public enum AwDiffLineKind
{
    Context,
    Add,
    Remove,
}

public sealed record AwDiffLine(AwDiffLineKind Kind, string Text);

public sealed partial class AwToolCallStep : ObservableObject
{
    public required string Id { get; init; }

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private string _target = string.Empty;

    [ObservableProperty]
    private string _status = "running";

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private string _commandPreview = string.Empty;

    [ObservableProperty]
    private string _terminalOutput = string.Empty;

    [ObservableProperty]
    private string _stderrOutput = string.Empty;

    [ObservableProperty]
    private bool _showStderr;

    [ObservableProperty]
    private string? _diffFilePath;

    [ObservableProperty]
    private string? _diffOriginal;

    [ObservableProperty]
    private string? _diffModified;

    [ObservableProperty]
    private string _durationText = string.Empty;

    [ObservableProperty]
    private int? _exitCode;

    [ObservableProperty]
    private string? _fullOutputFilePath;

    /// <summary>ACP tool kind (execute / read / edit / search / fetch / think / ...); drives localized step verbs.</summary>
    [ObservableProperty]
    private string _kind = "other";

    [ObservableProperty]
    private string _description = string.Empty;

    /// <summary>First diff or location path reported for the tool (fallback display title).</summary>
    [ObservableProperty]
    private string _primaryPath = string.Empty;

    public ObservableCollection<AwDiffLine> DiffLines { get; } = [];

    public bool HasCommand => !string.IsNullOrWhiteSpace(CommandPreview);

    /// <summary>
    /// Always a clean single-line header (Avalonia <c>ToolCallItemViewModel.DisplayTitle</c>): the command description,
    /// the single-line title, the single-line command preview, the primary path, then the kind.
    /// </summary>
    public string DisplayTitle
    {
        get
        {
            if (HasCommand && !string.IsNullOrWhiteSpace(Description))
            {
                return AwWorkFormat.ToSingleLine(Description) ?? string.Empty;
            }

            if (!string.IsNullOrWhiteSpace(Title))
            {
                var singleTitle = AwWorkFormat.ToSingleLine(Title) ?? string.Empty;
                if (HasCommand && Title.Contains('\n'))
                {
                    var preview = AwWorkFormat.BuildSingleLineCommandPreview(CommandPreview);
                    return string.IsNullOrEmpty(preview) ? singleTitle : preview;
                }

                return singleTitle;
            }

            if (HasCommand)
            {
                return AwWorkFormat.BuildSingleLineCommandPreview(CommandPreview) ?? string.Empty;
            }

            if (!string.IsNullOrWhiteSpace(PrimaryPath))
            {
                return AwWorkFormat.ToSingleLine(PrimaryPath) ?? string.Empty;
            }

            return Kind;
        }
    }

    public bool IsRunning => string.Equals(Status, "running", StringComparison.OrdinalIgnoreCase);

    public bool IsFailed => string.Equals(Status, "failed", StringComparison.OrdinalIgnoreCase);

    public bool IsWaiting => string.Equals(Status, "waiting", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Status, "awaiting_approval", StringComparison.OrdinalIgnoreCase);

    public bool IsDone => string.Equals(Status, "done", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Status, "completed", StringComparison.OrdinalIgnoreCase);

    public bool HasTerminalOutput => !string.IsNullOrEmpty(TerminalOutput);

    public bool HasStderrOutput => !string.IsNullOrEmpty(StderrOutput);

    public bool HasExitCode => ExitCode.HasValue;

    public string ExitCodeText => ExitCode.HasValue ? $"exit {ExitCode.Value}" : string.Empty;

    public int OutputLineCount
    {
        get
        {
            if (string.IsNullOrEmpty(TerminalOutput))
            {
                return 0;
            }

            var lines = 1;
            foreach (var ch in TerminalOutput)
            {
                if (ch == '\n')
                {
                    lines++;
                }
            }

            return lines;
        }
    }

    public bool HasOutputLineCount => OutputLineCount > 0;

    public string OutputLineCountText => OutputLineCount == 1 ? "1 line" : $"{OutputLineCount} lines";

    public bool CanOpenScriptPreview =>
        !string.IsNullOrWhiteSpace(CommandPreview)
        && (CommandPreview.Length > 100 || CommandPreview.Contains('\n'));

    public bool HasFullOutputFile => !string.IsNullOrWhiteSpace(FullOutputFilePath);

    partial void OnFullOutputFilePathChanged(string? value)
    {
        OnPropertyChanged(nameof(HasFullOutputFile));
        OnPropertyChanged(nameof(HasDetails));
    }

    public bool HasDetails =>
        !string.IsNullOrWhiteSpace(CommandPreview)
        || HasTerminalOutput
        || HasStderrOutput
        || HasDiff
        || HasFullOutputFile;

    public string CopyableOutput =>
        HasTerminalOutput
            ? TerminalOutput
            : (HasStderrOutput ? StderrOutput : CommandPreview);

    public bool HasDiff =>
        DiffLines.Count > 0
        || (DiffOriginal is not null && DiffModified is not null);

    public int AddedLineCount => DiffLines.Count(static l => l.Kind == AwDiffLineKind.Add);

    public int RemovedLineCount => DiffLines.Count(static l => l.Kind == AwDiffLineKind.Remove);

    public bool HasDiffStats => AddedLineCount > 0 || RemovedLineCount > 0;

    public string AddedStatsText => AddedLineCount > 0 ? $"+{AddedLineCount}" : string.Empty;

    public string RemovedStatsText => RemovedLineCount > 0 ? $"-{RemovedLineCount}" : string.Empty;

    public string DiffStatsText
    {
        get
        {
            var added = AddedStatsText;
            var removed = RemovedStatsText;
            return added.Length > 0 && removed.Length > 0 ? $"{added} {removed}" : added + removed;
        }
    }

    /// <summary>Maps a tool name to an ACP kind for sources that only record a name (local transcript hydration).</summary>
    public static string InferKind(string? toolName)
    {
        var name = toolName?.Trim().ToLowerInvariant() ?? string.Empty;
        return name switch
        {
            "bash" or "shell" or "exec" or "exec_command" or "run_shell_command" or "terminal" or "powershell" => "execute",
            "read" or "read_file" or "view" or "cat" or "notebookread" => "read",
            "edit" or "write" or "multiedit" or "apply_patch" or "write_file" or "replace" or "notebookedit" => "edit",
            "grep" or "glob" or "search" or "find" or "ls" or "list_directory" or "search_file_content" => "search",
            "webfetch" or "websearch" or "fetch" or "web_fetch" or "google_web_search" => "fetch",
            _ => "other",
        };
    }

    public string StatusLabel => AppLangResources.Get(Status.ToLowerInvariant() switch
    {
        "done" or "completed" => AppLangResourceKind.AgentGuiToolDone,
        "failed" => AppLangResourceKind.AgentGuiToolFailed,
        _ => AppLangResourceKind.AgentGuiToolRunning,
    });
}

public sealed partial class AwApprovalQuestionState : ObservableObject
{
    public required string Id { get; init; }

    public required string Prompt { get; init; }

    public bool MultiSelect { get; init; }

    public bool AllowFreeText { get; init; } = true;

    public ObservableCollection<AwChoiceItem> Options { get; } = [];

    public ObservableCollection<string> SelectedOptionIds { get; } = [];

    [ObservableProperty]
    private string _freeTextAnswer = string.Empty;

    public bool HasOptions => Options.Count > 0;

    public bool IsOptionSelected(string optionId) =>
        SelectedOptionIds.Any(id => string.Equals(id, optionId, StringComparison.Ordinal));

    public void ToggleOption(string optionId)
    {
        if (string.IsNullOrWhiteSpace(optionId))
        {
            return;
        }

        if (MultiSelect)
        {
            var existingIdx = -1;
            for (var i = 0; i < SelectedOptionIds.Count; i++)
            {
                if (string.Equals(SelectedOptionIds[i], optionId, StringComparison.Ordinal))
                {
                    existingIdx = i;
                    break;
                }
            }

            if (existingIdx >= 0)
            {
                SelectedOptionIds.RemoveAt(existingIdx);
            }
            else
            {
                SelectedOptionIds.Add(optionId);
            }
        }
        else
        {
            SelectedOptionIds.Clear();
            SelectedOptionIds.Add(optionId);
        }

        OnPropertyChanged(nameof(SelectedOptionIds));
    }

    public IReadOnlyList<string> BuildAnswers()
    {
        var answers = new List<string>(SelectedOptionIds.Count + 1);
        foreach (var id in SelectedOptionIds)
        {
            if (!string.IsNullOrWhiteSpace(id))
            {
                answers.Add(id);
            }
        }

        var trimmedFreeText = FreeTextAnswer?.Trim() ?? string.Empty;
        if (trimmedFreeText.Length > 0 && !answers.Contains(trimmedFreeText, StringComparer.Ordinal))
        {
            answers.Add(trimmedFreeText);
        }

        return answers;
    }

    public string BuildDisplaySummary()
    {
        var labels = new List<string>(SelectedOptionIds.Count + 1);
        foreach (var id in SelectedOptionIds)
        {
            var opt = Options.FirstOrDefault(o => string.Equals(o.Id, id, StringComparison.Ordinal));
            labels.Add(opt is not null && !string.IsNullOrWhiteSpace(opt.Label) ? opt.Label : id);
        }

        var trimmedFreeText = FreeTextAnswer?.Trim() ?? string.Empty;
        if (trimmedFreeText.Length > 0 && !labels.Any(l => string.Equals(l, trimmedFreeText, StringComparison.Ordinal)))
        {
            labels.Add(trimmedFreeText);
        }

        return string.Join(", ", labels);
    }
}

public sealed record AwApprovalActionOption(
    string Id,
    string Label,
    string Variant = "secondary");

public sealed partial class AwApprovalCardState : ObservableObject
{
    public required string Id { get; init; }

    public AwApprovalKind Kind { get; init; }

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private string _description = string.Empty;

    [ObservableProperty]
    private string _toolName = string.Empty;

    [ObservableProperty]
    private string _toolArguments = string.Empty;

    [ObservableProperty]
    private string _url = string.Empty;

    [ObservableProperty]
    private string _questionPrompt = string.Empty;

    [ObservableProperty]
    private string _selectedOption = string.Empty;

    [ObservableProperty]
    private string _freeTextAnswer = string.Empty;

    [ObservableProperty]
    private bool _supportsApproveAlways = true;

    [ObservableProperty]
    private bool _isRevisionFeedbackOpen;

    [ObservableProperty]
    private string _revisionFeedbackText = string.Empty;

    [ObservableProperty]
    private bool _isResolved;

    [ObservableProperty]
    private string _resolutionText = string.Empty;

    [ObservableProperty]
    private string _planMarkdown = string.Empty;

    [ObservableProperty]
    private string _warningMessage = string.Empty;

    [ObservableProperty]
    private string _forwardedChannelNotice = string.Empty;

    public ObservableCollection<AwApprovalActionOption> ActionOptions { get; } = [];

    public ObservableCollection<string> PlanSteps { get; } = [];

    public ObservableCollection<string> QuestionOptions { get; } = [];

    public ObservableCollection<AwApprovalQuestionState> Questions { get; } = [];

    public bool HasPlanMarkdown => !string.IsNullOrWhiteSpace(PlanMarkdown);

    // Cached rendered height of the plan MarkdownView across ItemsRepeater mount/unmount cycles.
    internal double LastMeasuredPlanHeight { get; set; }

    public bool HasWarningMessage => !string.IsNullOrWhiteSpace(WarningMessage);

    public bool HasForwardedChannelNotice => !string.IsNullOrWhiteSpace(ForwardedChannelNotice);

    public bool HasActionOptions => ActionOptions.Count > 0;

    public Action<AwApprovalCardState>? OnApprove { get; set; }

    public Action<AwApprovalCardState>? OnApproveAlways { get; set; }

    public Action<AwApprovalCardState>? OnReject { get; set; }

    public Action<AwApprovalCardState>? OnDecline { get; set; }

    public Action<AwApprovalCardState, string>? OnSelectActionOption { get; set; }

    public Action<AwApprovalCardState, string>? OnSubmitAnswer { get; set; }

    public Action<AwApprovalCardState, IReadOnlyDictionary<string, IReadOnlyList<string>>>? OnSubmitAnswers { get; set; }

    public Action<AwApprovalCardState, string>? OnRequestRevisions { get; set; }
}

public sealed record AwMentionSegment(string Text, bool IsMention);

/// <summary>
/// Splits plain message text into normal text and highlighted <c>@mention</c> runs (NativeAOT-safe, zero regex).
/// </summary>
public static class AwMentionHighlighter
{
    public static IReadOnlyList<AwMentionSegment> Parse(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        var segments = new List<AwMentionSegment>();
        var cursor = 0;
        var length = text.Length;

        while (cursor < length)
        {
            var at = text.IndexOf('@', cursor);
            if (at < 0)
            {
                segments.Add(new AwMentionSegment(text[cursor..], false));
                break;
            }

            var validStart = at == 0 || char.IsWhiteSpace(text[at - 1]) || text[at - 1] is '(' or '[' or '{' or ',' or ':';
            if (!validStart || at + 1 >= length || !IsMentionChar(text[at + 1]))
            {
                segments.Add(new AwMentionSegment(text[cursor..(at + 1)], false));
                cursor = at + 1;
                continue;
            }

            if (at > cursor)
            {
                segments.Add(new AwMentionSegment(text[cursor..at], false));
            }

            var end = at + 1;
            while (end < length && IsMentionChar(text[end]))
            {
                end++;
            }

            segments.Add(new AwMentionSegment(text[at..end], true));
            cursor = end;
        }

        return segments;
    }

    private static bool IsMentionChar(char ch) =>
        char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.' or '/' or ':';
}

/// <summary>
/// Resolves local file paths in timeline messages using <see cref="FilePathDetector"/> (PR #379)
/// and produces localized <see cref="ArcMenuItem"/> actions when <paramref name="localPathActionsEnabled"/> is true.
/// </summary>
public static class AwTimelinePathContextHelper
{
    public static IReadOnlyList<ArcMenuItem> BuildContextMenuItems(
        string? messageText,
        string? workingDirectory,
        bool localPathActionsEnabled,
        Action<string>? onCopyText = null,
        Action<FilePathReference>? onCopyPath = null,
        Action<FilePathReference>? onRevealPath = null,
        Action<FilePathReference>? onOpenPath = null,
        Func<string, bool>? pathExists = null,
        string? hoveredLinkUrl = null,
        string? selectedText = null,
        bool allowTextScan = true)
    {
        var items = new List<ArcMenuItem>(5);

        var copyPayload = !string.IsNullOrEmpty(selectedText) ? selectedText : messageText;
        if (!string.IsNullOrEmpty(copyPayload))
        {
            items.Add(new ArcMenuItem(
                Id: "copy-message",
                Label: AppLangResources.Get(AppLangResourceKind.TextMenuCopy),
                Icon: ArcIcons.Copy,
                OnClick: () => onCopyText?.Invoke(copyPayload)));
        }

        if (!localPathActionsEnabled)
        {
            return items;
        }

        var exists = pathExists ?? (static p => File.Exists(p) || Directory.Exists(p));
        // Prefer the exact link currently under the pointer (works while streaming and across multi-link messages, #409)
        // before falling back to scanning the message text.
        var detected = FilePathDetector.ResolveTarget(hoveredLinkUrl, workingDirectory, exists)
            ?? (allowTextScan ? FilePathDetector.FindFirst(messageText, workingDirectory, exists) : null);

        if (detected is null)
        {
            return items;
        }

        if (items.Count > 0)
        {
            items.Add(new ArcMenuItem(Id: "sep-path", Label: string.Empty, IsSeparator: true));
        }

        var pathLabel = detected.Line is { } line
            ? $"{detected.Token}"
            : detected.Token;

        items.Add(new ArcMenuItem(
            Id: "copy-path",
            Label: $"{AppLangResources.Get(AppLangResourceKind.ExplorerCopyPath)} ({pathLabel})",
            Icon: ArcIcons.Copy,
            OnClick: () => onCopyPath?.Invoke(detected)));

        items.Add(new ArcMenuItem(
            Id: "reveal-path",
            Label: AppLangResources.Get(AppLangResourceKind.ExplorerReveal),
            Icon: ArcIcons.FolderOpen,
            OnClick: () => onRevealPath?.Invoke(detected)));

        items.Add(new ArcMenuItem(
            Id: "open-path",
            Label: AppLangResources.Get(AppLangResourceKind.ExplorerOpenSourceFile),
            Icon: ArcIcons.FileCode,
            OnClick: () => onOpenPath?.Invoke(detected)));

        return items;
    }
}

public sealed partial class AwTimelineMessageItem : ObservableObject
{
    public required string Id { get; init; }

    public AwTimelineItemKind Kind { get; init; }

    [ObservableProperty]
    private string _authorName = string.Empty;

    [ObservableProperty]
    private string _agentId = string.Empty;

    [ObservableProperty]
    private string _timestampText = string.Empty;

    [ObservableProperty]
    private string _text = string.Empty;

    [ObservableProperty]
    private string _markdownText = string.Empty;

    [ObservableProperty]
    private bool _isStreaming;

    [ObservableProperty]
    private string _thinkingText = string.Empty;

    [ObservableProperty]
    private bool _isThinkingExpanded;

    [ObservableProperty]
    private bool _isWorkGroupExpanded;

    [ObservableProperty]
    private string _liveStatusText = string.Empty;

    [ObservableProperty]
    private string _liveElapsedText = string.Empty;

    [ObservableProperty]
    private bool _isCollapsedUserTurn = true;

    [ObservableProperty]
    private AwApprovalCardState? _approval;

    [ObservableProperty]
    private string? _compactionNotice;

    [ObservableProperty]
    private string? _sessionNotice;

    [ObservableProperty]
    private string _sessionNoticeSeverity = "info";

    [ObservableProperty]
    private string? _beforeTurnCursorId;

    [ObservableProperty]
    private bool _isBeingEdited;

    [ObservableProperty]
    private string _workGroupDurationText = string.Empty;

    [ObservableProperty]
    private bool _showAgentBadge;

    [ObservableProperty]
    private string _liveNoticeText = string.Empty;

    [ObservableProperty]
    private string _channelLabel = string.Empty;

    [ObservableProperty]
    private bool _isGuest;

    [ObservableProperty]
    private bool _isCollabTaskMessage;

    [ObservableProperty]
    private bool _isCollabSignal;

    public DateTimeOffset? WorkGroupStartedAtUtc { get; set; }

    public ObservableCollection<AwQuoteChip> SentQuotes { get; } = [];

    public ObservableCollection<AwAttachmentChip> Attachments { get; } = [];

    public ObservableCollection<AwToolCallStep> ToolCalls { get; } = [];

    public bool HasSentQuotes => SentQuotes.Count > 0 || GetParsedQuotedPrompt().HasQuotes;

    public IReadOnlyList<AwQuoteChip> EffectiveSentQuotes =>
        SentQuotes.Count > 0 ? SentQuotes : GetParsedQuotedPrompt().Quotes;

    private string? _cachedParsedSource;
    private AwTimelineItemKind _cachedParsedKind;
    private bool _cachedParsedIsCollab;
    private AwParsedQuotePrompt? _cachedParsedPrompt;

    private AwParsedQuotePrompt GetParsedQuotedPrompt()
    {
        var isCollab = IsCollabTaskMessage || IsCollabSignal;
        if (Kind != AwTimelineItemKind.User || isCollab)
        {
            return AwParsedQuotePrompt.Empty;
        }

        var source = VisibleUserText;
        if (_cachedParsedPrompt is not null
            && string.Equals(_cachedParsedSource, source, StringComparison.Ordinal)
            && _cachedParsedKind == Kind
            && _cachedParsedIsCollab == isCollab)
        {
            return _cachedParsedPrompt;
        }

        var parsed = AwComposerState.SplitQuotedPrompt(source);
        _cachedParsedSource = source;
        _cachedParsedKind = Kind;
        _cachedParsedIsCollab = isCollab;
        _cachedParsedPrompt = parsed;
        return parsed;
    }

    public bool HasLiveNotice => !string.IsNullOrWhiteSpace(LiveNoticeText);

    public bool HasChannelLabel => !string.IsNullOrWhiteSpace(ChannelLabel);

    public bool HasCompactionNotice => !string.IsNullOrWhiteSpace(CompactionNotice);

    public bool HasSessionNotice => !string.IsNullOrWhiteSpace(SessionNotice);

    public bool HasWorkGroupDuration => !string.IsNullOrWhiteSpace(WorkGroupDurationText);

    public bool HasWaitingWorkSteps => ToolCalls.Any(static t => t.IsWaiting);

    public string WorkGroupWaitingText => HasWaitingWorkSteps
        ? AppLangResources.Get(AppLangResourceKind.AgentGuiWorkWaiting)
        : string.Empty;

    partial void OnWorkGroupDurationTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasWorkGroupDuration));
    }

    partial void OnCompactionNoticeChanged(string? value)
    {
        OnPropertyChanged(nameof(HasCompactionNotice));
    }

    partial void OnSessionNoticeChanged(string? value)
    {
        OnPropertyChanged(nameof(HasSessionNotice));
    }

    public bool HasThinking => !string.IsNullOrWhiteSpace(ThinkingText);

    public bool HasToolCalls => ToolCalls.Count > 0;

    public bool HasWorkCluster => HasThinking || HasToolCalls;

    public int TotalWorkSteps => ToolCalls.Count + (HasThinking ? 1 : 0);

    public int FailedWorkSteps => ToolCalls.Count(static t => t.IsFailed);

    public bool HasFailedWorkSteps => FailedWorkSteps > 0;

    public bool IsEffectiveWorkGroupExpanded =>
        IsWorkGroupExpanded
        || IsThinkingExpanded
        || ToolCalls.Any(static t => t.IsExpanded);

    // ---- Interleaved chronological segment stream (Avalonia Scheme A) ----
    // Live and replayed agent turns build explicit segments (work cluster -> prose -> work cluster -> prose ...).
    // Items built from flat snapshots (remote mirrors, saved timelines) derive one cluster + one prose block.
    private MarkdownStream? _ownStream;
    private AwWorkClusterSegment? _activeCluster;
    private AwWorkStep? _activeThoughtStep;
    private AwMarkdownSegment? _activeMarkdownSegment;
    private bool _isWritingReply;
    private int _segmentSequence;
    private AwWorkClusterSegment? _derivedCluster;
    private AwMarkdownSegment? _derivedMarkdown;
    private AwWorkStep? _derivedThought;
    private readonly Dictionary<string, AwWorkStep> _derivedToolSteps = new(StringComparer.Ordinal);
    private readonly List<AwAssistantSegment> _derivedSegments = [];
    private int _phraseIndex = Random.Shared.Next(AwWorkingPhrases.Count);
    private int _statusTicks;

    /// <summary>Chronological work clusters and prose blocks of an explicitly segmented assistant turn.</summary>
    public ObservableCollection<AwAssistantSegment> Segments { get; } = [];

    /// <summary>True once the producer builds <see cref="Segments"/> explicitly (live and replayed agent turns).</summary>
    public bool UsesSegments { get; private set; }

    /// <summary>Bumped whenever the segment structure changes so views and auto-follow can react.</summary>
    public int SegmentsVersion { get; private set; }

    /// <summary>Wall-clock start of the streaming turn (drives the live elapsed text).</summary>
    public DateTimeOffset? TurnStartedAtUtc { get; set; }

    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    public AwMarkdownSegment? ActiveMarkdownSegment => _activeMarkdownSegment;

    public AwWorkClusterSegment? ActiveWorkCluster => _activeCluster;

    /// <summary>
    /// Stream of the newest prose block. For segmented turns it reads/writes the active (or last) markdown segment,
    /// otherwise the turn-level stream that is adopted by the first prose segment.
    /// </summary>
    public MarkdownStream? MarkdownStream
    {
        get => UsesSegments && (_activeMarkdownSegment ?? LastMarkdownSegment()) is { } segment ? segment.Stream : _ownStream;
        set
        {
            if (UsesSegments && (_activeMarkdownSegment ?? LastMarkdownSegment()) is { } segment)
            {
                if (ReferenceEquals(segment.Stream, value))
                {
                    return;
                }

                segment.Stream = value;
            }
            else
            {
                if (ReferenceEquals(_ownStream, value))
                {
                    return;
                }

                _ownStream = value;
            }

            OnPropertyChanged();
        }
    }

    /// <summary>Stream that live deltas must be pushed into: the active tail prose segment (or the unadopted turn stream).</summary>
    public MarkdownStream? ActiveMarkdownStream
    {
        get
        {
            if (!UsesSegments)
            {
                return _ownStream;
            }

            if (_activeMarkdownSegment is { } segment)
            {
                return segment.Stream;
            }

            return LastMarkdownSegment() is null ? _ownStream : null;
        }
    }

    public void SetActiveMarkdownStream(MarkdownStream? stream)
    {
        if (UsesSegments && _activeMarkdownSegment is { } segment)
        {
            segment.Stream = stream;
        }
        else if (!UsesSegments || LastMarkdownSegment() is null)
        {
            _ownStream = stream;
        }
        else
        {
            return;
        }

        OnPropertyChanged(nameof(MarkdownStream));
    }

    public bool IsWaitingForInput => HasWaitingWorkSteps;

    public bool ShowLiveStatus => IsStreaming && !IsWaitingForInput;

    /// <summary>Switches this item to explicit segments; a streaming turn starts with an empty "Preparing…" cluster.</summary>
    public void EnableSegments(bool startPreparing)
    {
        if (UsesSegments)
        {
            return;
        }

        UsesSegments = true;
        if (startPreparing)
        {
            var startedAt = TurnStartedAtUtc ?? (IsStreaming ? TimeProvider.GetUtcNow() : null);
            _activeCluster = new AwWorkClusterSegment
            {
                Id = NextSegmentId("work"),
                IsActive = true,
                StartedAtUtc = startedAt,
            };
            Segments.Add(_activeCluster);
        }

        BumpSegments();
    }

    /// <summary>Appends a reasoning delta: continues the trailing thought step or opens a new one in the tail cluster.</summary>
    public AwWorkStep? AppendThought(string delta, bool? isActive = null)
    {
        if (string.IsNullOrEmpty(delta) || !UsesSegments)
        {
            return null;
        }

        if (_activeThoughtStep is { } thought
            && _activeCluster is { } cluster
            && Segments.Count > 0
            && ReferenceEquals(Segments[^1], cluster)
            && cluster.StepCount > 0
            && ReferenceEquals(cluster.Steps[^1], thought))
        {
            thought.AppendThought(delta);
            _isWritingReply = false;
            return thought;
        }

        if (string.IsNullOrWhiteSpace(delta))
        {
            return null;
        }

        SealActiveMarkdown();
        _activeThoughtStep?.FinishThought();
        var tail = EnsureTailWorkCluster();
        var step = AwWorkStep.CreateThought(NextSegmentId("thought"), delta, isActive ?? IsStreaming, TimeProvider);
        _activeThoughtStep = step;
        tail.AddStep(step);
        _isWritingReply = false;
        SyncLiveTicker();
        BumpSegments();
        return step;
    }

    /// <summary>Places a newly created tool call into the tail work cluster (opening a new cluster after prose).</summary>
    public AwWorkStep? AddToolStep(AwToolCallStep tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        if (!UsesSegments)
        {
            return null;
        }

        _activeThoughtStep?.FinishThought();
        _activeThoughtStep = null;
        SealActiveMarkdown();
        var tail = EnsureTailWorkCluster();
        var step = AwWorkStep.CreateTool(tool);
        tail.AddStep(step);
        _isWritingReply = false;
        SyncLiveTicker();
        BumpSegments();
        return step;
    }

    /// <summary>Called after an existing tool step was updated in place (status, output, diff).</summary>
    public void NotifyToolStepUpdated()
    {
        if (!UsesSegments)
        {
            return;
        }

        _isWritingReply = false;
        SyncLiveTicker();
    }

    /// <summary>
    /// Ensures prose is streaming into a tail markdown segment. Returns <c>null</c> when a new block would start with
    /// whitespace only (dropped like the Avalonia timeline).
    /// </summary>
    public (AwMarkdownSegment? Segment, bool IsNew) BeginMarkdown(string delta)
    {
        if (!UsesSegments)
        {
            return (null, false);
        }

        _activeThoughtStep?.FinishThought();
        _activeThoughtStep = null;

        AwMarkdownSegment segment;
        var isNew = false;
        if (_activeMarkdownSegment is { } existing && Segments.Count > 0 && ReferenceEquals(Segments[^1], existing))
        {
            segment = existing;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(delta))
            {
                return (null, false);
            }

            if (_activeCluster is { StepCount: 0 } empty && Segments.Count == 1 && ReferenceEquals(Segments[0], empty))
            {
                // A lone "Preparing…" cluster at the start of a pure-text reply is dropped cleanly.
                empty.Seal();
                Segments.RemoveAt(0);
                _activeCluster = null;
            }
            else if (_activeCluster is { } previous && !previous.HasAnyRunningTool())
            {
                FinalizeClusterTiming(previous, TimeProvider.GetUtcNow());
                previous.IsActive = false;
            }

            segment = new AwMarkdownSegment { Id = NextSegmentId("md") };
            if (_ownStream is not null)
            {
                segment.Stream = _ownStream;
                _ownStream = null;
            }

            _activeMarkdownSegment = segment;
            Segments.Add(segment);
            isNew = true;
        }

        var changed = isNew;
        if (!HasAnyRunningTool() && !_isWritingReply)
        {
            // Collapse the live ticker as soon as reply prose starts streaming (unless a tool is still running).
            _isWritingReply = true;
            SyncLiveTicker();
            changed = true;
        }

        if (changed)
        {
            BumpSegments();
        }

        return (segment, isNew);
    }

    /// <summary>Appends already-complete prose (history replay) to the tail markdown segment.</summary>
    public void AppendStaticMarkdown(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var (segment, _) = BeginMarkdown(text);
        if (segment is null)
        {
            return;
        }

        segment.Text += text;
        segment.IsSealed = !IsStreaming;
    }

    /// <summary>Seals the active prose block so the next delta starts a new segment.</summary>
    public void SealActiveMarkdown()
    {
        if (_activeMarkdownSegment is null)
        {
            return;
        }

        _activeMarkdownSegment.IsSealed = true;
        _activeMarkdownSegment = null;
    }

    /// <summary>Seals every segment in place on turn completion without ever reordering prose or tools.</summary>
    public void CompleteSegments(string? durationText)
    {
        if (!UsesSegments)
        {
            return;
        }

        var now = TimeProvider.GetUtcNow();
        _activeThoughtStep?.FinishThought();
        _activeThoughtStep = null;
        for (var i = Segments.Count - 1; i >= 0; i--)
        {
            switch (Segments[i])
            {
                case AwMarkdownSegment markdown:
                    markdown.IsSealed = true;
                    break;
                case AwWorkClusterSegment { StepCount: 0 } empty:
                    empty.Seal();
                    Segments.RemoveAt(i);
                    break;
                case AwWorkClusterSegment cluster:
                    if (cluster.StartedAtUtc is not null)
                    {
                        FinalizeClusterTiming(cluster, now);
                        cluster.Seal();
                    }
                    else
                    {
                        cluster.Seal(ReferenceEquals(cluster, _activeCluster) ? durationText : null);
                    }
                    break;
            }
        }

        _activeMarkdownSegment = null;
        _activeCluster = null;
        _isWritingReply = false;
        BumpSegments();
    }

    /// <summary>Advances the live elapsed text and the rotating working phrase (called once per second).</summary>
    public void TickElapsed()
    {
        if (!IsStreaming)
        {
            return;
        }

        var now = TimeProvider.GetUtcNow();
        TurnStartedAtUtc ??= now;
        var nextTurn = AwWorkFormat.FormatLiveElapsed(now - TurnStartedAtUtc.Value);
        var turnChanged = !string.Equals(LiveElapsedText, nextTurn, StringComparison.Ordinal);
        var clusterChanged = false;

        if (UsesSegments && _activeCluster is { IsActive: true } cluster)
        {
            cluster.StartedAtUtc ??= now;
            var nextCluster = AwWorkFormat.FormatLiveElapsed(now - cluster.StartedAtUtc.Value);
            if (!string.Equals(cluster.DurationText, nextCluster, StringComparison.Ordinal))
            {
                cluster.DurationText = nextCluster;
                clusterChanged = true;
            }
        }

        if (turnChanged)
        {
            LiveElapsedText = nextTurn;
        }
        else if (clusterChanged)
        {
            BumpSegments();
        }

        if (IsWaitingForInput)
        {
            return;
        }

        _statusTicks++;
        if (_statusTicks % AwWorkingPhrases.RotateIntervalSeconds == 0)
        {
            _phraseIndex = (_phraseIndex + 1) % AwWorkingPhrases.Count;
            OnPropertyChanged(nameof(EffectiveLiveStatusText));
        }
    }

    /// <summary>Segments to render: explicit segments, or one derived cluster plus one prose block for flat items.</summary>
    public IReadOnlyList<AwAssistantSegment> GetRenderSegments()
    {
        if (UsesSegments)
        {
            return Segments;
        }

        _derivedSegments.Clear();
        var steps = new List<AwWorkStep>(ToolCalls.Count + 1);
        var hasMarkdown = _ownStream is not null || !string.IsNullOrEmpty(MarkdownText);
        if (HasThinking)
        {
            _derivedThought ??= AwWorkStep.CreateThought(Id + "-thinking", string.Empty, isActive: false, TimeProvider);
            _derivedThought.SyncThought(ThinkingText, IsStreaming && ToolCalls.Count == 0 && !hasMarkdown);
            _derivedThought.IsExpanded = IsThinkingExpanded;
            steps.Add(_derivedThought);
        }

        foreach (var tool in ToolCalls)
        {
            if (!_derivedToolSteps.TryGetValue(tool.Id, out var step) || !ReferenceEquals(step.Tool, tool))
            {
                step = AwWorkStep.CreateTool(tool);
                _derivedToolSteps[tool.Id] = step;
            }

            steps.Add(step);
        }

        if (steps.Count > 0 || (IsStreaming && !hasMarkdown))
        {
            _derivedCluster ??= new AwWorkClusterSegment { Id = Id + "-work" };
            _derivedCluster.SyncSteps(steps);
            _derivedCluster.IsActive = IsStreaming && (!hasMarkdown || HasAnyRunningTool());
            _derivedCluster.IsWaitingForInput = IsWaitingForInput;
            _derivedCluster.IsExpanded = steps.Count > 0 && IsEffectiveWorkGroupExpanded;
            _derivedCluster.DurationText = IsStreaming ? LiveElapsedText : WorkGroupDurationText;
            _derivedSegments.Add(_derivedCluster);
        }

        if (hasMarkdown)
        {
            _derivedMarkdown ??= new AwMarkdownSegment { Id = Id + "-md" };
            _derivedMarkdown.Stream = _ownStream;
            _derivedMarkdown.Text = MarkdownText;
            _derivedMarkdown.IsSealed = !IsStreaming;
            _derivedSegments.Add(_derivedMarkdown);
        }

        return _derivedSegments;
    }

    /// <summary>Toggles a work cluster open/closed; collapsing also folds every step detail inside it.</summary>
    public void ToggleClusterExpanded(AwWorkClusterSegment cluster)
    {
        ArgumentNullException.ThrowIfNull(cluster);
        if (!cluster.CanExpand)
        {
            return;
        }

        if (!UsesSegments)
        {
            if (IsEffectiveWorkGroupExpanded)
            {
                IsWorkGroupExpanded = false;
                IsThinkingExpanded = false;
                foreach (var tool in ToolCalls)
                {
                    tool.IsExpanded = false;
                }
            }
            else
            {
                IsWorkGroupExpanded = true;
            }

            return;
        }

        var next = !cluster.IsExpanded;
        cluster.IsExpanded = next;
        if (!next)
        {
            foreach (var step in cluster.Steps)
            {
                step.IsExpanded = false;
            }
        }

        BumpSegments();
    }

    /// <summary>Toggles one step's lazy detail pane.</summary>
    public void ToggleStepExpanded(AwWorkStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        if (!step.CanExpand)
        {
            return;
        }

        step.IsExpanded = !step.IsExpanded;
        if (!UsesSegments && step.IsThought)
        {
            IsThinkingExpanded = step.IsExpanded;
        }

        BumpSegments();
    }

    /// <summary>Raises <see cref="SegmentsVersion"/> after a coalesced in-place change (e.g. throttled thought text).</summary>
    public void NotifySegmentsChanged() => BumpSegments();

    partial void OnIsWorkGroupExpandedChanged(bool value)
    {
        if (!UsesSegments)
        {
            return;
        }

        foreach (var segment in Segments)
        {
            if (segment is AwWorkClusterSegment { CanExpand: true } cluster)
            {
                cluster.IsExpanded = value;
            }
        }

        BumpSegments();
    }

    public string WorkGroupHeaderTitle => LastRenderCluster()?.Summary.Title ?? string.Empty;

    public string WorkGroupHeaderCounts => LastRenderCluster()?.Summary.Counts ?? string.Empty;

    public string WorkGroupFailedText => LastRenderCluster()?.Summary.FailedText ?? string.Empty;

    public string EffectiveLiveStatusText =>
        !string.IsNullOrWhiteSpace(LiveStatusText) ? LiveStatusText : AwWorkingPhrases.Get(_phraseIndex);

    private AwWorkClusterSegment? LastRenderCluster()
    {
        var segments = GetRenderSegments();
        for (var i = segments.Count - 1; i >= 0; i--)
        {
            if (segments[i] is AwWorkClusterSegment cluster)
            {
                return cluster;
            }
        }

        return null;
    }

    private AwMarkdownSegment? LastMarkdownSegment()
    {
        for (var i = Segments.Count - 1; i >= 0; i--)
        {
            if (Segments[i] is AwMarkdownSegment markdown)
            {
                return markdown;
            }
        }

        return null;
    }

    private AwWorkClusterSegment EnsureTailWorkCluster()
    {
        if (_activeCluster is not null && Segments.Count > 0 && ReferenceEquals(Segments[^1], _activeCluster))
        {
            if (IsStreaming)
            {
                _activeCluster.IsActive = true;
                _activeCluster.StartedAtUtc ??= TimeProvider.GetUtcNow();
                _activeCluster.CompletedAtUtc = null;
            }

            return _activeCluster;
        }

        var now = IsStreaming ? TimeProvider.GetUtcNow() : (DateTimeOffset?)null;
        if (_activeCluster is { } previous)
        {
            if (now is { } timestamp)
            {
                FinalizeClusterTiming(previous, timestamp);
            }

            previous.IsActive = false;
        }

        var created = new AwWorkClusterSegment
        {
            Id = NextSegmentId("work"),
            IsActive = IsStreaming,
            IsWaitingForInput = IsWaitingForInput,
            StartedAtUtc = now,
        };
        _activeCluster = created;
        Segments.Add(created);
        return created;
    }

    private void SyncLiveTicker()
    {
        if (_activeCluster is not { } cluster)
        {
            return;
        }

        var waiting = IsWaitingForInput;
        cluster.IsWaitingForInput = waiting;
        if (IsStreaming && !waiting && !_isWritingReply)
        {
            cluster.IsActive = true;
            cluster.StartedAtUtc ??= TimeProvider.GetUtcNow();
            cluster.CompletedAtUtc = null;
        }
        else if (!IsStreaming || _isWritingReply)
        {
            if (cluster.IsActive)
            {
                FinalizeClusterTiming(cluster, TimeProvider.GetUtcNow());
            }

            cluster.IsActive = false;
        }
    }

    private static void FinalizeClusterTiming(AwWorkClusterSegment cluster, DateTimeOffset now)
    {
        if (cluster.StartedAtUtc is not { } start)
        {
            return;
        }

        if (cluster.CompletedAtUtc is null)
        {
            cluster.CompletedAtUtc = now >= start ? now : start;
        }

        var elapsed = cluster.CompletedAtUtc.Value - start;
        if (elapsed.TotalMilliseconds >= 100)
        {
            cluster.DurationText = AwWorkFormat.FormatShortDuration(elapsed.TotalSeconds);
        }
    }

    private bool HasAnyRunningTool()
    {
        foreach (var tool in ToolCalls)
        {
            if (tool.IsRunning)
            {
                return true;
            }
        }

        return false;
    }

    private string NextSegmentId(string kind) =>
        string.Create(CultureInfo.InvariantCulture, $"{Id}-{kind}-{++_segmentSequence}");

    private void BumpSegments()
    {
        SegmentsVersion++;
        OnPropertyChanged(nameof(SegmentsVersion));
    }

    public bool HasAttachments => Attachments.Count > 0;

    public bool CanCollapseUserTurn
    {
        get
        {
            if (Kind != AwTimelineItemKind.User)
            {
                return false;
            }

            var visible = UserBodyText;
            if (visible.Length > 420)
            {
                return true;
            }

            var newlines = 0;
            foreach (var ch in visible)
            {
                if (ch == '\n' && ++newlines >= 8)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// User-visible prompt text with injected internal context wrappers (e.g. <c>&lt;octopus-edited-context&gt;</c>
    /// and <c>&lt;octopus-mentions&gt;</c>) stripped, matching Avalonia <c>UserMessageItem.VisibleText</c>.
    /// </summary>
    public string VisibleUserText => StripInternalPromptWrappers(Text);

    /// <summary>
    /// User-authored body text with leading quoted blocks extracted into <see cref="EffectiveSentQuotes"/>,
    /// so sent quote blocks render in their own quote component rather than raw blockquote text.
    /// </summary>
    public string UserBodyText
    {
        get
        {
            if (Kind != AwTimelineItemKind.User || IsCollabTaskMessage || IsCollabSignal)
            {
                return VisibleUserText;
            }

            var parsed = GetParsedQuotedPrompt();
            return parsed.HasQuotes ? parsed.Body : VisibleUserText;
        }
    }

    public bool HasUserBodyText => !string.IsNullOrEmpty(UserBodyText);

    public string EffectiveSearchableText =>
        !string.IsNullOrEmpty(Text) ? VisibleUserText : MarkdownText;

    public static string StripInternalPromptWrappers(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        var text = raw;
        text = StripTagBlock(text, "<octopus-edited-context>", "</octopus-edited-context>");
        text = StripTagBlock(text, "<session_handoff>", "</session_handoff>");
        text = StripTagBlock(text, "<octopus-mentions>", "</octopus-mentions>");
        text = text.Trim();
        return string.IsNullOrEmpty(text) ? raw.Trim() : text;
    }

    public static string BuildCollapsedUserPreview(string visible)
    {
        if (string.IsNullOrEmpty(visible))
        {
            return string.Empty;
        }

        const int maxLines = 8;
        const int maxChars = 420;
        var limit = Math.Min(visible.Length, maxChars);
        var lineCount = 0;
        var cut = limit;
        for (var i = 0; i < limit; i++)
        {
            if (visible[i] == '\n')
            {
                lineCount++;
                if (lineCount >= maxLines)
                {
                    cut = i;
                    break;
                }
            }
        }

        return cut < visible.Length ? visible[..cut].TrimEnd() + "…" : visible;
    }

    private static string StripTagBlock(string input, string openTag, string closeTag)
    {
        var current = input;
        while (true)
        {
            var start = current.IndexOf(openTag, StringComparison.OrdinalIgnoreCase);
            if (start < 0)
            {
                break;
            }

            var end = current.IndexOf(closeTag, start + openTag.Length, StringComparison.OrdinalIgnoreCase);
            if (end < 0)
            {
                break;
            }

            current = current[..start] + current[(end + closeTag.Length)..];
        }

        return current;
    }
}

public sealed record AwAttachmentChip(
    string Id,
    string Label,
    string? FullPath = null,
    bool IsImage = false,
    string? ThumbnailTooltip = null,
    bool CanRemove = true)
{
    public bool HasThumbnail =>
        IsImage
        && !string.IsNullOrWhiteSpace(FullPath)
        && AwAgentGuiStyles.TryLoadAttachmentImage(FullPath) is not null;

    public bool ShowPlainChip => !HasThumbnail;

    public string Tooltip => ThumbnailTooltip ?? FullPath ?? Label;
}

public sealed record AwChoiceItem(
    string Id,
    string Label,
    string? Description = null,
    string? Meta = null,
    string? ModelIconKey = null,
    bool IsSelected = false,
    bool IsDanger = false,
    bool IsCustomAgent = false)
{
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);

    public bool HasMeta => !string.IsNullOrWhiteSpace(Meta);
}

public sealed partial class AwCustomConfigOption : ObservableObject
{
    public required string Id { get; init; }

    public required string Name { get; init; }

    public string? Description { get; init; }

    public bool IsBoolean { get; init; }

    public bool IsSelect => !IsBoolean;

    [ObservableProperty]
    private bool _boolValue;

    [ObservableProperty]
    private string _selectedChoiceId = string.Empty;

    public ObservableCollection<AwChoiceItem> Choices { get; } = [];

    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
}

public enum AwMentionPickerMode
{
    None,
    Mention,
    SlashCommand,
}

public enum AwMentionCategory
{
    None,
    Sessions,
    Agents,
    Files,
    Devices,
    Plugins,
    Commands,
}

public sealed record AwMentionRow(
    string Id,
    string Title,
    string InsertText,
    AwMentionCategory Category,
    string? Subtitle = null,
    string? BadgeText = null,
    string? AgentId = null,
    string? FileIconKey = null,
    bool IsCategoryEntry = false,
    bool IsRunning = false,
    string? PluginSlashCommandId = null,
    bool IsBuiltIn = false);

public enum AwMentionDisplayRowKind
{
    SectionHeader,
    CategoryEntry,
    Suggestion,
}

public sealed record AwMentionDisplayRow(
    string Key,
    AwMentionDisplayRowKind Kind,
    AwMentionCategory Category,
    string Title,
    string? Subtitle = null,
    string? CountText = null,
    string? BadgeText = null,
    AwMentionRow? Source = null,
    string? AgentId = null,
    string? AgentName = null,
    string? FileIconKey = null,
    bool ShowStatusDot = false,
    bool IsStatusRunning = false,
    bool IsFirstSection = false,
    bool IsFileSubtitleMono = false,
    bool IsSlashCommand = false)
{
    public bool IsSectionHeader => Kind == AwMentionDisplayRowKind.SectionHeader;

    public bool IsCategoryEntry => Kind == AwMentionDisplayRowKind.CategoryEntry;

    public bool IsSuggestion => Kind == AwMentionDisplayRowKind.Suggestion;

    public bool IsSelectable => IsCategoryEntry || IsSuggestion;

    public bool HasSubtitle => !string.IsNullOrWhiteSpace(Subtitle);

    public bool HasCountText => !string.IsNullOrWhiteSpace(CountText);

    public bool HasBadge => !string.IsNullOrWhiteSpace(BadgeText);

    public bool HasAgentIcon => !string.IsNullOrWhiteSpace(AgentId);
}

public sealed partial class AwMentionPickerState : ObservableObject
{
    private const int MaxSuggestedSessions = 2;
    private const int MaxSuggestedFiles = 2;
    private const int MinSuggestedFallbackCount = 2;
    private const int MaxGlobalSearchPerCategory = 8;
    private const int MaxCategoryDisplayItems = 60;

    private static readonly AwMentionCategory[] CategoryOrder =
    [
        AwMentionCategory.Sessions,
        AwMentionCategory.Files,
        AwMentionCategory.Agents,
        AwMentionCategory.Devices,
        AwMentionCategory.Plugins,
    ];

    private static readonly HashSet<string> GenericBadgePlaceholders = new(StringComparer.OrdinalIgnoreCase)
    {
        "file",
        "device",
        "session",
        "agent",
        "plugin",
        "gui",
        "terminal",
        "acp",
        "cli",
    };

    [ObservableProperty]
    private AwMentionPickerMode _mode = AwMentionPickerMode.None;

    [ObservableProperty]
    private AwMentionCategory _activeCategory = AwMentionCategory.None;

    [ObservableProperty]
    private string _query = string.Empty;

    [ObservableProperty]
    private int _selectedIndex;

    public ObservableCollection<AwMentionRow> AllItems { get; } = [];

    public bool IsOpen => Mode != AwMentionPickerMode.None;

    public bool IsInCategory => Mode == AwMentionPickerMode.Mention && ActiveCategory != AwMentionCategory.None;

    public bool IsSearchMode => Mode == AwMentionPickerMode.Mention
        && ActiveCategory == AwMentionCategory.None
        && !string.IsNullOrWhiteSpace(Query);

    public bool IsRootMode => Mode == AwMentionPickerMode.Mention
        && ActiveCategory == AwMentionCategory.None
        && string.IsNullOrWhiteSpace(Query);

    public int SelectedMentionIndex
    {
        get => Mode == AwMentionPickerMode.Mention ? SelectedIndex : 0;
        set
        {
            if (Mode == AwMentionPickerMode.Mention)
            {
                SelectedIndex = value;
            }
        }
    }

    public int SelectedSlashIndex
    {
        get => Mode == AwMentionPickerMode.SlashCommand ? SelectedIndex : 0;
        set
        {
            if (Mode == AwMentionPickerMode.SlashCommand)
            {
                SelectedIndex = value;
            }
        }
    }

    partial void OnSelectedIndexChanged(int value)
    {
        OnPropertyChanged(nameof(SelectedMentionIndex));
        OnPropertyChanged(nameof(SelectedSlashIndex));
        OnPropertyChanged(nameof(SelectedDisplayRow));
    }

    public AwMentionDisplayRow? SelectedDisplayRow
    {
        get
        {
            var selectable = GetSelectableRows(DisplayRows);
            if (selectable.Count == 0)
            {
                return null;
            }

            var idx = Math.Clamp(SelectedIndex, 0, selectable.Count - 1);
            return selectable[idx];
        }
    }

    public bool ShowEmptyCategoryState =>
        IsInCategory && GetSelectableRows(DisplayRows).Count == 0;

    public bool HasHeaderSummary => !string.IsNullOrWhiteSpace(HeaderSummary);

    public AwMentionCategory HeaderCategory
    {
        get
        {
            if (Mode == AwMentionPickerMode.SlashCommand)
            {
                return AwMentionCategory.Commands;
            }

            if (IsInCategory)
            {
                return ActiveCategory;
            }

            if (IsRootMode)
            {
                var nonEmpty = GetNonEmptyRootCategories(BucketMentionItems(string.Empty));
                if (nonEmpty.Count == 1)
                {
                    return nonEmpty[0];
                }
            }

            return AwMentionCategory.None;
        }
    }

    public string HeaderTitle
    {
        get
        {
            if (Mode == AwMentionPickerMode.SlashCommand)
            {
                return AppLangResources.Get(AppLangResourceKind.AgentGuiSlashCommands);
            }

            if (IsInCategory)
            {
                return CategoryLabel(ActiveCategory);
            }

            var trimmed = Query.Trim();
            if (!string.IsNullOrEmpty(trimmed))
            {
                return AppLangResources.Format(AppLangResourceKind.MentionPickerSearchHeader, (object?)trimmed);
            }

            var buckets = BucketMentionItems(string.Empty);
            var nonEmpty = GetNonEmptyRootCategories(buckets);
            if (nonEmpty.Count == 1)
            {
                return CategoryLabel(nonEmpty[0]);
            }

            return AppLangResources.Get(AppLangResourceKind.MentionPickerHeaderTitle);
        }
    }

    public string HeaderSummary
    {
        get
        {
            if (Mode == AwMentionPickerMode.SlashCommand)
            {
                var cmdCount = FilteredRows.Count;
                return cmdCount > 0 ? cmdCount.ToString(CultureInfo.InvariantCulture) : string.Empty;
            }

            var trimmed = Query.Trim();
            var buckets = BucketMentionItems(trimmed);

            if (IsInCategory)
            {
                return BuildCategoryCountBadge(ActiveCategory, buckets[ActiveCategory]);
            }

            if (!string.IsNullOrEmpty(trimmed))
            {
                var total = CountBucketItems(buckets);
                return AppLangResources.Format(AppLangResourceKind.MentionPickerItemCount, total);
            }

            var nonEmpty = GetNonEmptyRootCategories(buckets);
            if (nonEmpty.Count == 1)
            {
                var only = nonEmpty[0];
                return BuildCategoryCountBadge(only, buckets[only]);
            }

            var totalRoot = CountBucketItems(buckets);
            return AppLangResources.Format(AppLangResourceKind.MentionPickerItemCount, totalRoot);
        }
    }

    public string FooterHint
    {
        get
        {
            if (Mode == AwMentionPickerMode.SlashCommand)
            {
                return AppLangResources.Get(AppLangResourceKind.MentionPickerFooterSearch);
            }

            if (IsInCategory)
            {
                return AppLangResources.Get(AppLangResourceKind.MentionPickerFooterCategory);
            }

            if (IsSearchMode)
            {
                return AppLangResources.Get(AppLangResourceKind.MentionPickerFooterSearch);
            }

            var nonEmpty = GetNonEmptyRootCategories(BucketMentionItems(string.Empty));
            if (nonEmpty.Count <= 1)
            {
                return AppLangResources.Get(AppLangResourceKind.MentionPickerFooterSearch);
            }

            return AppLangResources.Get(AppLangResourceKind.MentionPickerFooterRoot);
        }
    }

    public bool MoveSelection(int delta)
    {
        if (delta == 0)
        {
            return false;
        }

        var selectable = GetSelectableRows(DisplayRows);
        if (selectable.Count == 0)
        {
            SelectedIndex = 0;
            return false;
        }

        var current = Math.Clamp(SelectedIndex, 0, selectable.Count - 1);
        var next = (current + (delta % selectable.Count) + selectable.Count) % selectable.Count;
        SelectedIndex = next;
        return true;
    }

    public AwMentionRow? GetSelectedRow()
    {
        var row = SelectedDisplayRow;
        if (row is null)
        {
            return null;
        }

        if (row.IsCategoryEntry)
        {
            return new AwMentionRow(
                Id: row.Key,
                Title: row.Title,
                InsertText: string.Empty,
                Category: row.Category,
                Subtitle: row.Subtitle,
                BadgeText: row.CountText,
                IsCategoryEntry: true);
        }

        return row.Source;
    }

    public bool TryDrillIntoSelected()
    {
        if (Mode != AwMentionPickerMode.Mention || IsInCategory)
        {
            return false;
        }

        if (SelectedDisplayRow is not { IsCategoryEntry: true } row)
        {
            return false;
        }

        EnterCategory(row.Category);
        return true;
    }

    public bool TryGoBack()
    {
        if (!IsInCategory)
        {
            return false;
        }

        var previous = ActiveCategory;
        ActiveCategory = AwMentionCategory.None;
        SelectedIndex = FindCategorySelectableIndex(previous);
        NotifyDerivedProperties();
        return true;
    }

    public void SearchAllCategories()
    {
        if (!IsInCategory)
        {
            return;
        }

        ActiveCategory = AwMentionCategory.None;
        SelectedIndex = 0;
        NotifyDerivedProperties();
    }

    /// <summary>
    /// Structured display rows matching the two-level Cursor-style picker layout:
    /// Root (Suggested picks + Browse category entries), Level-2 Category drill-down (with Device sub-headers),
    /// or grouped Global Search when typing a query.
    /// </summary>
    public IReadOnlyList<AwMentionDisplayRow> DisplayRows
    {
        get
        {
            if (Mode == AwMentionPickerMode.None)
            {
                return [];
            }

            var q = Query.Trim();
            if (Mode == AwMentionPickerMode.SlashCommand)
            {
                return BuildSlashCommandDisplayRows(q);
            }

            var buckets = BucketMentionItems(q);
            var rows = new List<AwMentionDisplayRow>();

            if (ActiveCategory != AwMentionCategory.None)
            {
                BuildCategoryDrillDownRows(ActiveCategory, buckets[ActiveCategory], rows);
            }
            else if (!string.IsNullOrEmpty(q))
            {
                BuildGlobalSearchRows(buckets, rows);
            }
            else
            {
                BuildRootRows(buckets, rows);
            }

            return rows;
        }
    }

    public IReadOnlyList<AwMentionRow> FilteredRows
    {
        get
        {
            var q = Query.Trim();
            if (Mode == AwMentionPickerMode.SlashCommand)
            {
                var slashRows = GetBuiltInSlashCommandRows()
                    .Where(r => MatchesQuery(r, q))
                    .ToList();
                slashRows.AddRange(AllItems.Where(r => r.Category == AwMentionCategory.Commands && MatchesQuery(r, q)));
                return slashRows;
            }

            var buckets = BucketMentionItems(q);
            if (ActiveCategory != AwMentionCategory.None)
            {
                var items = buckets[ActiveCategory];
                return ActiveCategory == AwMentionCategory.Sessions
                    ? OrderSessionsRunningFirst(items)
                    : items;
            }

            var result = new List<AwMentionRow>();
            foreach (var category in CategoryOrder)
            {
                var items = buckets[category];
                if (items.Count == 0)
                {
                    continue;
                }

                result.AddRange(category == AwMentionCategory.Sessions
                    ? OrderSessionsRunningFirst(items)
                    : items);
            }

            return result;
        }
    }

    public void OpenMention(string query = "", bool preserveCategory = false)
    {
        var trimmed = query ?? string.Empty;
        var wasMention = Mode == AwMentionPickerMode.Mention;
        var queryChanged = !string.Equals(Query, trimmed, StringComparison.Ordinal);

        Mode = AwMentionPickerMode.Mention;
        if (!preserveCategory || !wasMention)
        {
            ActiveCategory = AwMentionCategory.None;
        }

        Query = trimmed;
        if (!wasMention || queryChanged)
        {
            SelectedIndex = 0;
        }

        NotifyDerivedProperties();
    }

    public void OpenSlashCommands(string query = "")
    {
        var trimmed = query ?? string.Empty;
        var wasSlash = Mode == AwMentionPickerMode.SlashCommand;
        var queryChanged = !string.Equals(Query, trimmed, StringComparison.Ordinal);

        Mode = AwMentionPickerMode.SlashCommand;
        ActiveCategory = AwMentionCategory.Commands;
        Query = trimmed;
        if (!wasSlash || queryChanged)
        {
            SelectedIndex = 0;
        }

        NotifyDerivedProperties();
    }

    public void EnterCategory(AwMentionCategory category)
    {
        if (category is AwMentionCategory.None or AwMentionCategory.Commands)
        {
            return;
        }

        Mode = AwMentionPickerMode.Mention;
        ActiveCategory = category;
        SelectedIndex = 0;
        NotifyDerivedProperties();
    }

    public void GoBack() => TryGoBack();

    public void Close()
    {
        Mode = AwMentionPickerMode.None;
        ActiveCategory = AwMentionCategory.None;
        Query = string.Empty;
        SelectedIndex = 0;
        NotifyDerivedProperties();
    }

    private void NotifyDerivedProperties()
    {
        OnPropertyChanged(nameof(IsOpen));
        OnPropertyChanged(nameof(IsInCategory));
        OnPropertyChanged(nameof(IsSearchMode));
        OnPropertyChanged(nameof(IsRootMode));
        OnPropertyChanged(nameof(ShowEmptyCategoryState));
        OnPropertyChanged(nameof(HeaderCategory));
        OnPropertyChanged(nameof(HeaderTitle));
        OnPropertyChanged(nameof(HeaderSummary));
        OnPropertyChanged(nameof(HasHeaderSummary));
        OnPropertyChanged(nameof(FooterHint));
        OnPropertyChanged(nameof(DisplayRows));
        OnPropertyChanged(nameof(FilteredRows));
        OnPropertyChanged(nameof(SelectedDisplayRow));
    }

    private int FindCategorySelectableIndex(AwMentionCategory category)
    {
        var selectable = GetSelectableRows(DisplayRows);
        for (var i = 0; i < selectable.Count; i++)
        {
            if (selectable[i].IsCategoryEntry && selectable[i].Category == category)
            {
                return i;
            }
        }

        return 0;
    }

    public Func<IReadOnlyList<AwMentionRow>>? PluginSlashCommandsProvider { get; set; }

    public void NotifySlashCommandsChanged()
    {
        if (Mode == AwMentionPickerMode.SlashCommand)
        {
            NotifyDerivedProperties();
        }
    }

    private static IEnumerable<AwMentionRow> GetBuiltInSlashCommandRows()
    {
        yield return new AwMentionRow(
            Id: "builtin-sessions",
            Title: "/sessions",
            InsertText: "/sessions",
            Category: AwMentionCategory.Commands,
            Subtitle: AppLangResources.Get(AppLangResourceKind.AgentGuiSlashSessionsDescription),
            IsBuiltIn: true);
    }

    private List<AwMentionDisplayRow> BuildSlashCommandDisplayRows(string query)
    {
        var rows = new List<AwMentionDisplayRow>();
        foreach (var item in GetBuiltInSlashCommandRows())
        {
            if (!MatchesQuery(item, query))
            {
                continue;
            }

            rows.Add(new AwMentionDisplayRow(
                Key: "builtin:" + item.Id,
                Kind: AwMentionDisplayRowKind.Suggestion,
                Category: AwMentionCategory.Commands,
                Title: item.Title,
                Subtitle: item.Subtitle,
                BadgeText: item.BadgeText,
                Source: item,
                IsSlashCommand: true));
        }

        foreach (var item in AllItems)
        {
            if (item.Category != AwMentionCategory.Commands || !MatchesQuery(item, query))
            {
                continue;
            }

            rows.Add(new AwMentionDisplayRow(
                Key: "cmd:" + item.Id,
                Kind: AwMentionDisplayRowKind.Suggestion,
                Category: AwMentionCategory.Commands,
                Title: item.Title,
                Subtitle: item.Subtitle,
                BadgeText: item.BadgeText,
                Source: item,
                IsSlashCommand: true));
        }

        if (PluginSlashCommandsProvider?.Invoke() is { Count: > 0 } pluginCommands)
        {
            foreach (var item in pluginCommands)
            {
                if (!MatchesQuery(item, query))
                {
                    continue;
                }

                rows.Add(new AwMentionDisplayRow(
                    Key: "plugin-cmd:" + item.Id,
                    Kind: AwMentionDisplayRowKind.Suggestion,
                    Category: AwMentionCategory.Commands,
                    Title: item.Title,
                    Subtitle: item.Subtitle,
                    BadgeText: item.BadgeText,
                    Source: item,
                    IsSlashCommand: true));
            }
        }

        return rows;
    }

    private Dictionary<AwMentionCategory, List<AwMentionRow>> BucketMentionItems(string query)
    {
        var buckets = new Dictionary<AwMentionCategory, List<AwMentionRow>>(CategoryOrder.Length);
        foreach (var category in CategoryOrder)
        {
            buckets[category] = [];
        }

        foreach (var item in AllItems)
        {
            if (item.IsCategoryEntry || item.Category is AwMentionCategory.None or AwMentionCategory.Commands)
            {
                continue;
            }

            if (!MatchesQuery(item, query))
            {
                continue;
            }

            if (buckets.TryGetValue(item.Category, out var list))
            {
                list.Add(item);
            }
        }

        return buckets;
    }

    private static List<AwMentionCategory> GetNonEmptyRootCategories(
        Dictionary<AwMentionCategory, List<AwMentionRow>> buckets)
    {
        var result = new List<AwMentionCategory>(CategoryOrder.Length);
        foreach (var category in CategoryOrder)
        {
            if (buckets[category].Count > 0)
            {
                result.Add(category);
            }
        }

        return result;
    }

    private static int CountBucketItems(Dictionary<AwMentionCategory, List<AwMentionRow>> buckets)
    {
        var total = 0;
        foreach (var category in CategoryOrder)
        {
            total += buckets[category].Count;
        }

        return total;
    }

    private static void BuildRootRows(
        Dictionary<AwMentionCategory, List<AwMentionRow>> buckets,
        List<AwMentionDisplayRow> next)
    {
        var nonEmpty = GetNonEmptyRootCategories(buckets);
        if (nonEmpty.Count == 0)
        {
            return;
        }

        // When only a single category has candidates, skip the extra drill-down level and display items directly.
        if (nonEmpty.Count == 1)
        {
            var only = nonEmpty[0];
            if (only == AwMentionCategory.Devices)
            {
                AppendDeviceGroupedRows(buckets[only], next, isFirstSection: true);
            }
            else
            {
                var ordered = only == AwMentionCategory.Sessions
                    ? OrderSessionsRunningFirst(buckets[only])
                    : buckets[only];
                var limit = Math.Min(ordered.Count, MaxCategoryDisplayItems);
                for (var i = 0; i < limit; i++)
                {
                    next.Add(CreateSuggestionDisplayRow(ordered[i], only, includeBadge: false, groupedUnderDevice: false, keyPrefix: "root"));
                }
            }

            return;
        }

        // Section 1: High-signal quick picks (up to 2 Sessions running-first + 2 Files; fallback Agents when < 2).
        var suggested = BuildSuggestedPicks(buckets);
        if (suggested.Count > 0)
        {
            next.Add(new AwMentionDisplayRow(
                Key: "section:suggested",
                Kind: AwMentionDisplayRowKind.SectionHeader,
                Category: AwMentionCategory.Sessions,
                Title: AppLangResources.Get(AppLangResourceKind.MentionPickerSectionSuggested),
                IsFirstSection: true));

            foreach (var (item, category) in suggested)
            {
                next.Add(CreateSuggestionDisplayRow(item, category, includeBadge: true, groupedUnderDevice: false, keyPrefix: "suggested"));
            }
        }

        // Section 2: Compact two-level category directory in strict priority order.
        next.Add(new AwMentionDisplayRow(
            Key: "section:browse",
            Kind: AwMentionDisplayRowKind.SectionHeader,
            Category: AwMentionCategory.None,
            Title: AppLangResources.Get(AppLangResourceKind.MentionPickerSectionBrowse),
            IsFirstSection: suggested.Count == 0));

        foreach (var category in nonEmpty)
        {
            var items = buckets[category];
            next.Add(new AwMentionDisplayRow(
                Key: "category:" + category,
                Kind: AwMentionDisplayRowKind.CategoryEntry,
                Category: category,
                Title: CategoryLabel(category),
                Subtitle: BuildCategoryPreview(category, items),
                CountText: BuildCategoryCountBadge(category, items)));
        }
    }

    private static void BuildCategoryDrillDownRows(
        AwMentionCategory category,
        List<AwMentionRow> items,
        List<AwMentionDisplayRow> next)
    {
        if (items.Count == 0)
        {
            return;
        }

        if (category == AwMentionCategory.Devices)
        {
            AppendDeviceGroupedRows(items, next, isFirstSection: true);
            return;
        }

        var ordered = category == AwMentionCategory.Sessions
            ? OrderSessionsRunningFirst(items)
            : items;
        var limit = Math.Min(ordered.Count, MaxCategoryDisplayItems);
        for (var i = 0; i < limit; i++)
        {
            next.Add(CreateSuggestionDisplayRow(ordered[i], category, includeBadge: false, groupedUnderDevice: false, keyPrefix: "cat"));
        }
    }

    private static void BuildGlobalSearchRows(
        Dictionary<AwMentionCategory, List<AwMentionRow>> buckets,
        List<AwMentionDisplayRow> next)
    {
        var nonEmpty = GetNonEmptyRootCategories(buckets);
        if (nonEmpty.Count == 0)
        {
            return;
        }

        var isFirst = true;
        foreach (var category in nonEmpty)
        {
            var items = category == AwMentionCategory.Sessions
                ? OrderSessionsRunningFirst(buckets[category])
                : buckets[category];

            next.Add(new AwMentionDisplayRow(
                Key: "section:search:" + category,
                Kind: AwMentionDisplayRowKind.SectionHeader,
                Category: category,
                Title: CategoryLabel(category),
                CountText: items.Count.ToString(CultureInfo.InvariantCulture),
                IsFirstSection: isFirst));
            isFirst = false;

            var limit = nonEmpty.Count == 1
                ? Math.Min(items.Count, MaxCategoryDisplayItems)
                : Math.Min(items.Count, MaxGlobalSearchPerCategory);
            for (var i = 0; i < limit; i++)
            {
                next.Add(CreateSuggestionDisplayRow(items[i], category, includeBadge: false, groupedUnderDevice: false, keyPrefix: "search"));
            }
        }
    }

    private static List<(AwMentionRow Row, AwMentionCategory Category)> BuildSuggestedPicks(
        Dictionary<AwMentionCategory, List<AwMentionRow>> buckets)
    {
        var picks = new List<(AwMentionRow, AwMentionCategory)>(4);

        var sessions = OrderSessionsRunningFirst(buckets[AwMentionCategory.Sessions]);
        for (var i = 0; i < Math.Min(MaxSuggestedSessions, sessions.Count); i++)
        {
            picks.Add((sessions[i], AwMentionCategory.Sessions));
        }

        var files = buckets[AwMentionCategory.Files];
        for (var i = 0; i < Math.Min(MaxSuggestedFiles, files.Count); i++)
        {
            picks.Add((files[i], AwMentionCategory.Files));
        }

        if (picks.Count < MinSuggestedFallbackCount)
        {
            var agents = buckets[AwMentionCategory.Agents];
            var needed = Math.Min(MinSuggestedFallbackCount - picks.Count, agents.Count);
            for (var i = 0; i < needed; i++)
            {
                picks.Add((agents[i], AwMentionCategory.Agents));
            }
        }

        return picks;
    }

    private static void AppendDeviceGroupedRows(
        List<AwMentionRow> deviceItems,
        List<AwMentionDisplayRow> next,
        bool isFirstSection)
    {
        var groups = new List<(string DeviceName, List<AwMentionRow> Items)>();
        var byDevice = new Dictionary<string, List<AwMentionRow>>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in deviceItems)
        {
            var (deviceName, _) = SplitDeviceAgentName(item);
            if (!byDevice.TryGetValue(deviceName, out var list))
            {
                list = [];
                byDevice[deviceName] = list;
                groups.Add((deviceName, list));
            }

            list.Add(item);
        }

        var first = isFirstSection;
        foreach (var (deviceName, items) in groups)
        {
            next.Add(new AwMentionDisplayRow(
                Key: "section:device:" + deviceName,
                Kind: AwMentionDisplayRowKind.SectionHeader,
                Category: AwMentionCategory.Devices,
                Title: deviceName,
                CountText: items.Count.ToString(CultureInfo.InvariantCulture),
                IsFirstSection: first));
            first = false;

            foreach (var item in items)
            {
                next.Add(CreateSuggestionDisplayRow(item, AwMentionCategory.Devices, includeBadge: false, groupedUnderDevice: true, keyPrefix: "dev"));
            }
        }
    }

    private static AwMentionDisplayRow CreateSuggestionDisplayRow(
        AwMentionRow item,
        AwMentionCategory category,
        bool includeBadge,
        bool groupedUnderDevice,
        string keyPrefix)
    {
        var title = item.Title;
        var subtitle = item.Subtitle;
        var showStatusDot = false;
        var isStatusRunning = false;
        var isFileMono = false;
        var agentName = item.Title;

        switch (category)
        {
            case AwMentionCategory.Sessions:
                title = EnsureAtPrefix(item.Title);
                showStatusDot = true;
                isStatusRunning = item.IsRunning;
                break;

            case AwMentionCategory.Agents:
                title = EnsureAtPrefix(item.Title);
                break;

            case AwMentionCategory.Files:
                title = ExtractFileName(item.Title);
                subtitle = NormalizeFileSubtitle(title, item.Subtitle);
                isFileMono = true;
                break;

            case AwMentionCategory.Devices:
                var (deviceName, agentLabel) = SplitDeviceAgentName(item);
                title = EnsureAtPrefix(agentLabel);
                agentName = agentLabel;
                subtitle = groupedUnderDevice
                    ? AppLangResources.Get(AppLangResourceKind.MentionPickerDeviceNewBranchShort)
                    : deviceName;
                break;
        }

        var badge = includeBadge ? ResolveBadgeText(item, category) : null;
        return new AwMentionDisplayRow(
            Key: $"{keyPrefix}:{item.Id}",
            Kind: AwMentionDisplayRowKind.Suggestion,
            Category: category,
            Title: title,
            Subtitle: subtitle,
            BadgeText: badge,
            Source: item,
            AgentId: item.AgentId,
            AgentName: agentName,
            FileIconKey: item.FileIconKey,
            ShowStatusDot: showStatusDot,
            IsStatusRunning: isStatusRunning,
            IsFileSubtitleMono: isFileMono);
    }

    private static List<AwMentionDisplayRow> GetSelectableRows(IReadOnlyList<AwMentionDisplayRow> rows)
    {
        var selectable = new List<AwMentionDisplayRow>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].IsSelectable)
            {
                selectable.Add(rows[i]);
            }
        }

        return selectable;
    }

    private static bool MatchesQuery(AwMentionRow row, string query)
    {
        if (string.IsNullOrEmpty(query))
        {
            return true;
        }

        return row.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
            || (row.Subtitle?.Contains(query, StringComparison.OrdinalIgnoreCase) == true)
            || row.InsertText.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private static List<AwMentionRow> OrderSessionsRunningFirst(List<AwMentionRow> sessions)
    {
        if (sessions.Count <= 1)
        {
            return sessions;
        }

        var running = new List<AwMentionRow>(sessions.Count);
        var others = new List<AwMentionRow>(sessions.Count);
        foreach (var s in sessions)
        {
            if (s.IsRunning)
            {
                running.Add(s);
            }
            else
            {
                others.Add(s);
            }
        }

        if (running.Count == 0 || others.Count == 0)
        {
            return sessions;
        }

        running.AddRange(others);
        return running;
    }

    private static string BuildCategoryPreview(AwMentionCategory category, List<AwMentionRow> items)
    {
        if (items.Count == 0)
        {
            return string.Empty;
        }

        if (category == AwMentionCategory.Devices)
        {
            var deviceNames = new List<string>(3);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                var (deviceName, _) = SplitDeviceAgentName(item);
                if (seen.Add(deviceName))
                {
                    deviceNames.Add(deviceName);
                    if (deviceNames.Count >= 3)
                    {
                        break;
                    }
                }
            }

            return string.Join(" · ", deviceNames);
        }

        var ordered = category == AwMentionCategory.Sessions
            ? OrderSessionsRunningFirst(items)
            : items;
        var previews = new List<string>(2);
        for (var i = 0; i < Math.Min(2, ordered.Count); i++)
        {
            var raw = ordered[i].Title.TrimStart('@');
            var label = category == AwMentionCategory.Files
                ? ExtractFileName(raw)
                : raw;
            previews.Add(label);
        }

        return string.Join(", ", previews);
    }

    private static string BuildCategoryCountBadge(AwMentionCategory category, List<AwMentionRow> items)
    {
        if (category == AwMentionCategory.Devices)
        {
            var deviceCount = items
                .Select(static i => SplitDeviceAgentName(i).DeviceName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();
            return AppLangResources.Format(AppLangResourceKind.MentionPickerDeviceCountSummary, deviceCount, items.Count);
        }

        return items.Count.ToString(CultureInfo.InvariantCulture);
    }

    private static (string DeviceName, string AgentName) SplitDeviceAgentName(AwMentionRow item)
    {
        var raw = item.Title.TrimStart('@');
        var slash = raw.IndexOf('/');
        if (slash > 0 && slash + 1 < raw.Length)
        {
            return (raw[..slash], raw[(slash + 1)..]);
        }

        var deviceName = !string.IsNullOrWhiteSpace(item.Subtitle) ? item.Subtitle : raw;
        return (deviceName, raw);
    }

    private static string EnsureAtPrefix(string title) =>
        string.IsNullOrWhiteSpace(title) || title.StartsWith('@') ? title : "@" + title;

    private static string ExtractFileName(string path)
    {
        var normalized = path.Replace('\\', '/');
        var slash = normalized.LastIndexOf('/');
        return slash >= 0 && slash + 1 < normalized.Length ? normalized[(slash + 1)..] : path;
    }

    private static string? NormalizeFileSubtitle(string fileName, string? subtitle)
    {
        if (string.IsNullOrWhiteSpace(subtitle))
        {
            return null;
        }

        var normalized = subtitle.Replace('\\', '/').TrimStart('/');
        if (string.Equals(normalized, fileName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var suffix = "/" + fileName;
        if (normalized.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && normalized.Length > suffix.Length)
        {
            return normalized[..^suffix.Length];
        }

        return normalized;
    }

    public static string CategoryLabel(AwMentionCategory category) => category switch
    {
        AwMentionCategory.Sessions => AppLangResources.Get(AppLangResourceKind.MentionPickerCategorySessions),
        AwMentionCategory.Files => AppLangResources.Get(AppLangResourceKind.MentionPickerCategoryFiles),
        AwMentionCategory.Agents => AppLangResources.Get(AppLangResourceKind.MentionPickerCategoryAgents),
        AwMentionCategory.Devices => AppLangResources.Get(AppLangResourceKind.MentionPickerCategoryDevices),
        AwMentionCategory.Plugins => AppLangResources.Get(AppLangResourceKind.MentionPickerCategoryPlugins),
        AwMentionCategory.Commands => AppLangResources.Get(AppLangResourceKind.AgentGuiSlashCommands),
        _ => AppLangResources.Get(AppLangResourceKind.MentionPickerHeaderTitle),
    };

    private static string ResolveBadgeText(AwMentionRow item, AwMentionCategory category)
    {
        if (!string.IsNullOrWhiteSpace(item.BadgeText) && !GenericBadgePlaceholders.Contains(item.BadgeText.Trim()))
        {
            return item.BadgeText.Trim();
        }

        return category switch
        {
            AwMentionCategory.Sessions => AppLangResources.Get(AppLangResourceKind.MentionPickerBadgeSession),
            AwMentionCategory.Files => AppLangResources.Get(AppLangResourceKind.MentionPickerBadgeFile),
            AwMentionCategory.Agents => AppLangResources.Get(AppLangResourceKind.MentionPickerBadgeAgent),
            AwMentionCategory.Devices => AppLangResources.Get(AppLangResourceKind.MentionPickerBadgeDevice),
            AwMentionCategory.Plugins => AppLangResources.Get(AppLangResourceKind.MentionPickerBadgePlugin),
            _ => string.Empty,
        };
    }
}

public sealed record AwPermissionStop(
    string Id,
    string Label,
    string Description,
    bool IsDanger = false);

public sealed record AwEngineTabItem(
    string Id,
    string Name,
    string AgentId,
    bool IsRunning = false);

public sealed record AwEngineBackendOption(
    string BackendRef,
    string Label,
    string? Meta = null,
    bool IsAccount = false,
    bool IsTunnel = false);

public sealed record AwEngineModelItem(
    string Id,
    string EngineId,
    string Label,
    string? Description = null,
    string? Meta = null,
    string? ModelIconKey = null,
    bool IsPinned = false,
    bool IsSelected = false);

/// <summary>One section of the engine picker model list: pinned favorites or models of one agent/provider.</summary>
public sealed record AwEngineModelGroup(
    string Key,
    string EngineId,
    string Title,
    string? Subtitle,
    bool IsPinnedGroup,
    IReadOnlyList<AwEngineModelItem> Models);

public sealed partial class AwEnginePickerState : ObservableObject
{
    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private string _selectedEngineId = "claude";

    [ObservableProperty]
    private string _selectedBackendRef = string.Empty;

    [ObservableProperty]
    private string _selectedModelId = string.Empty;

    [ObservableProperty]
    private bool _isFavoritesMode;

    [ObservableProperty]
    private bool _isLoadingModels;

    [ObservableProperty]
    private bool _isRefreshing;

    [ObservableProperty]
    private bool _showPreviewHeader;

    [ObservableProperty]
    private string _previewAgentName = string.Empty;

    [ObservableProperty]
    private bool _showActiveRunGuard;

    [ObservableProperty]
    private bool _showCarryContext;

    [ObservableProperty]
    private bool _carryContextOnSwitch = true;

    [ObservableProperty]
    private bool _showProviderLock;

    [ObservableProperty]
    private string _providerLockText = string.Empty;

    [ObservableProperty]
    private string _previewEffortModelLabel = string.Empty;

    [ObservableProperty]
    private string _previewEffortModelIconKey = string.Empty;

    [ObservableProperty]
    private int _effortIndex = 1;

    [ObservableProperty]
    private bool _fastMode;

    [ObservableProperty]
    private bool _thinkingEnabled;

    [ObservableProperty]
    private bool _supportsFastMode;

    [ObservableProperty]
    private bool _supportsThinkingToggle;

    [ObservableProperty]
    private int _highlightedIndex = -1;

    public ObservableCollection<AwEngineTabItem> Engines { get; } = [];

    public ObservableCollection<AwEngineBackendOption> Backends { get; } = [];

    public ObservableCollection<AwEngineModelItem> Models { get; } = [];

    public ObservableCollection<string> EffortLabels { get; } = ["Low", "Medium", "High", "Max"];

    /// <summary>Models in display order: pinned favorites first, then grouped by agent and provider.</summary>
    public IReadOnlyList<AwEngineModelItem> FilteredModels => FilteredModelGroups.SelectMany(static g => g.Models).ToList();

    /// <summary>
    /// Models split into visible sections. Pinned favorites form the first section when present; the remaining models
    /// are grouped by agent and, when the rows come from different providers (for example OpenCode with several
    /// configured providers), by provider so a long search result list stays readable.
    /// </summary>
    public IReadOnlyList<AwEngineModelGroup> FilteredModelGroups
    {
        get
        {
            var q = SearchQuery.Trim();
            IEnumerable<AwEngineModelItem> items = Models;

            if (IsFavoritesMode && string.IsNullOrEmpty(q))
            {
                items = items.Where(static m => m.IsPinned);
            }
            else if (!string.IsNullOrEmpty(SelectedEngineId) && string.IsNullOrEmpty(q))
            {
                items = items.Where(m => string.Equals(m.EngineId, SelectedEngineId, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrEmpty(q))
            {
                items = items.Where(m =>
                    m.Label.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || m.Id.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || (m.Description?.Contains(q, StringComparison.OrdinalIgnoreCase) == true)
                    || (m.Meta?.Contains(q, StringComparison.OrdinalIgnoreCase) == true)
                    || EngineNameOf(m.EngineId).Contains(q, StringComparison.OrdinalIgnoreCase));
            }

            var visible = items.ToList();
            if (visible.Count == 0)
            {
                return [];
            }

            var groups = new List<AwEngineModelGroup>();
            var pinned = visible.Where(static m => m.IsPinned).ToList();
            if (pinned.Count > 0)
            {
                groups.Add(new AwEngineModelGroup("pinned", string.Empty, string.Empty, null, IsPinnedGroup: true, pinned));
            }

            var bucketOrder = new List<string>();
            var buckets = new Dictionary<string, (string EngineId, string Provider, List<AwEngineModelItem> Models)>(StringComparer.Ordinal);
            foreach (var model in visible)
            {
                if (model.IsPinned)
                {
                    continue;
                }

                var provider = ResolveModelProviderTag(model);
                var key = $"{model.EngineId.Trim().ToLowerInvariant()}\u001f{provider.ToLowerInvariant()}";
                if (!buckets.TryGetValue(key, out var bucket))
                {
                    bucket = (model.EngineId, provider, []);
                    buckets[key] = bucket;
                    bucketOrder.Add(key);
                }

                bucket.Models.Add(model);
            }

            foreach (var key in bucketOrder)
            {
                var bucket = buckets[key];
                var engineName = EngineNameOf(bucket.EngineId);
                var title = bucket.Provider.Length > 0 ? bucket.Provider : engineName;
                var subtitle = bucket.Provider.Length > 0
                    && !string.Equals(bucket.Provider, engineName, StringComparison.OrdinalIgnoreCase)
                        ? engineName
                        : null;
                groups.Add(new AwEngineModelGroup(key, bucket.EngineId, title, subtitle, IsPinnedGroup: false, bucket.Models));
            }

            return groups;
        }
    }

    private string EngineNameOf(string engineId)
    {
        foreach (var engine in Engines)
        {
            if (string.Equals(engine.Id, engineId, StringComparison.OrdinalIgnoreCase))
            {
                return string.IsNullOrWhiteSpace(engine.Name) ? engine.Id : engine.Name;
            }
        }

        return engineId;
    }

    /// <summary>
    /// Provider/source label used to group rows. Native catalogs often prefix display names as
    /// <c>provider / model</c>; OpenCode-style ids also start with <c>provider/</c>. Managed provider models use the
    /// provider name kept in <see cref="AwEngineModelItem.Meta"/>.
    /// </summary>
    private static string ResolveModelProviderTag(AwEngineModelItem model)
    {
        var label = model.Label ?? string.Empty;
        var labelSlash = label.IndexOf(" / ", StringComparison.Ordinal);
        if (labelSlash > 0)
        {
            return label[..labelSlash].Trim();
        }

        var id = model.Id ?? string.Empty;
        var idSlash = id.IndexOf('/');
        if (idSlash > 0)
        {
            return id[..idSlash].Trim();
        }

        return string.IsNullOrWhiteSpace(model.Meta) ? string.Empty : model.Meta.Trim();
    }

    private void NotifyModelListChanged()
    {
        OnPropertyChanged(nameof(FilteredModelGroups));
        OnPropertyChanged(nameof(FilteredModels));
    }

    public void ToggleFavorites()
    {
        IsFavoritesMode = !IsFavoritesMode;
        NotifyModelListChanged();
    }

    /// <summary>Pins or unpins one model of <paramref name="engineId"/>; the same id under another agent is untouched.</summary>
    public bool TogglePin(string engineId, string modelId)
    {
        for (var i = 0; i < Models.Count; i++)
        {
            if (string.Equals(Models[i].Id, modelId, StringComparison.Ordinal)
                && (string.IsNullOrWhiteSpace(engineId)
                    || string.Equals(Models[i].EngineId, engineId, StringComparison.OrdinalIgnoreCase)))
            {
                Models[i] = Models[i] with { IsPinned = !Models[i].IsPinned };
                NotifyModelListChanged();
                return Models[i].IsPinned;
            }
        }

        return false;
    }

    /// <summary>Synchronizes the pinned flag of one model without toggling, e.g. across sibling tabs.</summary>
    public bool SetPin(string engineId, string modelId, bool isPinned)
    {
        for (var i = 0; i < Models.Count; i++)
        {
            if (string.Equals(Models[i].Id, modelId, StringComparison.Ordinal)
                && (string.IsNullOrWhiteSpace(engineId)
                    || string.Equals(Models[i].EngineId, engineId, StringComparison.OrdinalIgnoreCase)))
            {
                if (Models[i].IsPinned != isPinned)
                {
                    Models[i] = Models[i] with { IsPinned = isPinned };
                    NotifyModelListChanged();
                    return true;
                }

                return false;
            }
        }

        return false;
    }

    public void SelectModel(string modelId, string? engineId = null)
    {
        SelectedModelId = modelId;
        for (var i = 0; i < Models.Count; i++)
        {
            var isSel = string.Equals(Models[i].Id, modelId, StringComparison.Ordinal)
                && (string.IsNullOrWhiteSpace(engineId)
                    || string.Equals(Models[i].EngineId, engineId, StringComparison.OrdinalIgnoreCase));
            if (Models[i].IsSelected != isSel)
            {
                Models[i] = Models[i] with { IsSelected = isSel };
            }
        }

        NotifyModelListChanged();
    }
}

public sealed record AwQueuedPromptItem(
    string Id,
    string PreviewText,
    string FullTooltip,
    int QuoteCount = 0,
    int AttachmentCount = 0,
    AwComposerSendPayload? Payload = null)
{
    public bool HasQuotes => QuoteCount > 0;

    public bool HasAttachments => AttachmentCount > 0;
}

public sealed partial class AwQueuedPromptsState : ObservableObject
{
    private bool _isHostVisible = true;

    [ObservableProperty]
    private bool _isQueuePaused;

    [ObservableProperty]
    private bool _isQueueExpanded = true;

    public bool IsHostVisible => _isHostVisible;

    public event EventHandler<bool>? HostVisibilityChanged;

    internal void SetHostVisible(bool visible)
    {
        if (_isHostVisible == visible)
        {
            return;
        }

        _isHostVisible = visible;
        OnPropertyChanged(nameof(IsHostVisible));
        HostVisibilityChanged?.Invoke(this, visible);
    }

    public ObservableCollection<AwQueuedPromptItem> QueuedPrompts { get; } = [];

    public bool HasQueuedPrompts => QueuedPrompts.Count > 0;

    public string QueuedBadgeText =>
        AppLangResources.Format(AppLangResourceKind.AgentGuiQueuedBadge, QueuedPrompts.Count);

    public string FirstQueuedPreview =>
        QueuedPrompts.Count > 0 ? QueuedPrompts[0].PreviewText : string.Empty;

    public AwQueuedPromptItem Enqueue(AwComposerSendPayload payload) => Insert(QueuedPrompts.Count, payload);

    /// <summary>Puts a prompt that could not be sent back in front of the ones still waiting.</summary>
    public AwQueuedPromptItem EnqueueFirst(AwComposerSendPayload payload) => Insert(0, payload);

    private AwQueuedPromptItem Insert(int index, AwComposerSendPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var raw = payload.Text ?? string.Empty;
        var parsed = AwComposerState.SplitQuotedPrompt(raw);
        var summarySource = !string.IsNullOrWhiteSpace(payload.RawText)
            ? payload.RawText
            : (parsed.HasBody ? parsed.Body : (parsed.HasQuotes ? parsed.Quotes[0].Text : raw));
        var preview = AwAgentGuiTabState.BuildSingleLinePreview(summarySource, 120);
        if (string.IsNullOrWhiteSpace(preview) && payload.Attachments.Count > 0)
        {
            preview = string.Join(", ", payload.Attachments.Select(static a => a.Label));
        }

        var item = new AwQueuedPromptItem(
            Id: "queued-" + Guid.NewGuid().ToString("N")[..8],
            PreviewText: preview,
            FullTooltip: raw,
            QuoteCount: payload.Quotes?.Count ?? parsed.Quotes.Count,
            AttachmentCount: payload.Attachments.Count,
            Payload: payload);

        QueuedPrompts.Insert(index, item);
        NotifyChanged();
        return item;
    }

    public AwQueuedPromptItem? DequeueFirst()
    {
        if (QueuedPrompts.Count == 0)
        {
            return null;
        }

        var first = QueuedPrompts[0];
        QueuedPrompts.RemoveAt(0);
        NotifyChanged();
        return first;
    }

    public AwQueuedPromptItem? TakeById(string id)
    {
        var idx = FindIndex(id);
        if (idx < 0)
        {
            return null;
        }

        var item = QueuedPrompts[idx];
        QueuedPrompts.RemoveAt(idx);
        NotifyChanged();
        return item;
    }

    public void Pause()
    {
        if (!IsQueuePaused)
        {
            IsQueuePaused = true;
            NotifyChanged();
        }
    }

    public void Resume()
    {
        if (IsQueuePaused)
        {
            IsQueuePaused = false;
            NotifyChanged();
        }
    }

    public void MoveUp(string id)
    {
        var idx = FindIndex(id);
        if (idx > 0)
        {
            QueuedPrompts.Move(idx, idx - 1);
            NotifyChanged();
        }
    }

    public void MoveDown(string id)
    {
        var idx = FindIndex(id);
        if (idx >= 0 && idx < QueuedPrompts.Count - 1)
        {
            QueuedPrompts.Move(idx, idx + 1);
            NotifyChanged();
        }
    }

    public bool Remove(string id)
    {
        var idx = FindIndex(id);
        if (idx < 0)
        {
            return false;
        }

        QueuedPrompts.RemoveAt(idx);
        NotifyChanged();
        return true;
    }

    public void Clear()
    {
        QueuedPrompts.Clear();
        NotifyChanged();
    }

    public void NotifyChanged()
    {
        OnPropertyChanged(nameof(HasQueuedPrompts));
        OnPropertyChanged(nameof(QueuedBadgeText));
        OnPropertyChanged(nameof(FirstQueuedPreview));
    }

    private int FindIndex(string id)
    {
        for (var i = 0; i < QueuedPrompts.Count; i++)
        {
            if (string.Equals(QueuedPrompts[i].Id, id, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }
}

public sealed record AwScriptLine(int LineNumber, string Text);

public sealed partial class AwScriptPreviewState : ObservableObject
{
    [ObservableProperty]
    private bool _isOpen;

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private string _language = string.Empty;

    [ObservableProperty]
    private string _fullScript = string.Empty;

    public ObservableCollection<AwScriptLine> Lines { get; } = [];

    public bool HasLanguage => !string.IsNullOrWhiteSpace(Language);

    public string LineCountText => $"{Lines.Count} lines";

    public void Open(string title, string script, string? language = null)
    {
        Title = title;
        Language = language ?? string.Empty;
        FullScript = script;
        Lines.Clear();
        var rawLines = script.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (var i = 0; i < rawLines.Length; i++)
        {
            Lines.Add(new AwScriptLine(i + 1, rawLines[i]));
        }

        IsOpen = true;
        OnPropertyChanged(nameof(LineCountText));
    }

    public void Close()
    {
        IsOpen = false;
    }
}

public sealed partial class AwComposerState : ObservableObject
{
    private bool _isHostVisible = true;

    public AwComposerState()
    {
        ModeChoices.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(ShowAgentPicker));
            OnPropertyChanged(nameof(HasMultipleModes));
        };
        CustomAgentChoices.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasCustomAgents));
            OnPropertyChanged(nameof(ShowAgentPicker));
        };
    }

    public bool IsHostVisible => _isHostVisible;

    public event EventHandler<bool>? HostVisibilityChanged;

    internal void SetHostVisible(bool visible)
    {
        if (_isHostVisible == visible)
        {
            return;
        }

        _isHostVisible = visible;
        OnPropertyChanged(nameof(IsHostVisible));
        HostVisibilityChanged?.Invoke(this, visible);
    }

    [ObservableProperty]
    private string _agentId = "claude";

    [ObservableProperty]
    private string _agentName = "Claude";

    /// <summary>
    /// True while <see cref="SetSelectedModel"/> is updating the composer display for a cross-agent or cross-backend
    /// switch so <see cref="Live.AwAcpSessionController"/> does not forward the new model to the outgoing transport.
    /// </summary>
    public bool IsSuppressingModelTransportSync { get; private set; }

    public void SetSelectedModel(string modelId, string label, string iconKey, bool suppressTransportSync = false)
    {
        var previous = IsSuppressingModelTransportSync;
        IsSuppressingModelTransportSync = suppressTransportSync;
        try
        {
            SelectedModelId = modelId;
            SelectedModelLabel = label;
            SelectedModelIconKey = iconKey;
            if (string.IsNullOrWhiteSpace(EnginePicker.SelectedEngineId)
                || string.Equals(EnginePicker.SelectedEngineId, AgentId, StringComparison.OrdinalIgnoreCase))
            {
                EnginePicker.PreviewEffortModelLabel = string.IsNullOrWhiteSpace(label) ? modelId : label;
                EnginePicker.PreviewEffortModelIconKey = !string.IsNullOrWhiteSpace(iconKey) ? iconKey : AgentId;
            }
        }
        finally
        {
            IsSuppressingModelTransportSync = previous;
        }
    }

    [ObservableProperty]
    private string _runningBackendLabel = string.Empty;

    [ObservableProperty]
    private string _runningBackendRef = string.Empty;

    [ObservableProperty]
    private string _accountBadgeLabel = string.Empty;

    [ObservableProperty]
    private string _inputText = string.Empty;

    [ObservableProperty]
    private bool _isInputEnabled = true;

    [ObservableProperty]
    private bool _isTurnActive;

    [ObservableProperty]
    private bool _isCancelling;

    [ObservableProperty]
    private bool _hasQueuedPrompts;

    [ObservableProperty]
    private bool _supportsSlashCommands = true;

    [ObservableProperty]
    private bool _supportsFileMentions = true;

    [ObservableProperty]
    private bool _supportsImageAttachments = true;

    [ObservableProperty]
    private bool _showFanOutDispatch;

    [ObservableProperty]
    private bool _hasSessionMention;

    [ObservableProperty]
    private bool _isDirectRelayMode;

    [ObservableProperty]
    private bool _showModeSelector = true;

    [ObservableProperty]
    private bool _showPermissionSelector = true;

    [ObservableProperty]
    private bool _showModelSelector = true;

    [ObservableProperty]
    private bool _showEffortSelector = true;

    [ObservableProperty]
    private bool _showFastToggle = true;

    [ObservableProperty]
    private bool _showThinkingToggle = true;

    [ObservableProperty]
    private bool _supportsVoiceInput;

    [ObservableProperty]
    private bool _isVoiceRecording;

    [ObservableProperty]
    private string _voiceTranscriptPreview = string.Empty;

    [ObservableProperty]
    private string _selectedModeId = "default";

    [ObservableProperty]
    private string _selectedModeLabel = "模式";

    [ObservableProperty]
    private string? _selectedCustomAgentId;

    [ObservableProperty]
    private string _selectedPermissionId = "default";

    [ObservableProperty]
    private string _selectedModelId = "claude-sonnet-4-5";

    [ObservableProperty]
    private string _selectedModelLabel = "Claude Sonnet 4.5";

    [ObservableProperty]
    private string _selectedModelIconKey = "claude";

    [ObservableProperty]
    private int _selectedEffortIndex = 1;

    [ObservableProperty]
    private bool _fastMode;

    [ObservableProperty]
    private bool _thinkingEnabled;

    [ObservableProperty]
    private string _contextUsageText = string.Empty;

    [ObservableProperty]
    private double _contextUsagePercent;

    [ObservableProperty]
    private string _cacheUsageText = string.Empty;

    [ObservableProperty]
    private string _telemetrySpeedText = string.Empty;

    [ObservableProperty]
    private bool _isEditingTurn;

    [ObservableProperty]
    private string? _editingTurnId;

    [ObservableProperty]
    private string _editingTurnPreview = string.Empty;

    public const int MinComposerRows = 2;
    public const int MaxComposerRows = 12;
    public const int DefaultComposerRows = 2;

    private int _composerRows = DefaultComposerRows;

    [ObservableProperty]
    private string _sendShortcut = ComposerSendShortcuts.Enter;

    [ObservableProperty]
    private string? _promptSuggestion;

    [ObservableProperty]
    private bool _enablePromptSuggestions = true;

    [ObservableProperty]
    private bool _globalPromptSuggestionsEnabled = true;

    [ObservableProperty]
    private bool _supportsNativePromptSuggestions = true;

    [ObservableProperty]
    private bool _showPromptSuggestionsReconnectHint;

    [ObservableProperty]
    private string _promptSuggestionsAgentMode = "follow";

    [ObservableProperty]
    private string? _promptSuggestionsStatusHint;

    [ObservableProperty]
    private bool _isEnhancingPrompt;

    [ObservableProperty]
    private string? _promptBeforeEnhance;

    [ObservableProperty]
    private string? _enhancePromptError;

    [ObservableProperty]
    private string _telemetryStatusText = string.Empty;

    [ObservableProperty]
    private string _telemetryCurrentTpsText = string.Empty;

    [ObservableProperty]
    private string _telemetryAverageTpsText = string.Empty;

    [ObservableProperty]
    private string _telemetryCacheHitText = string.Empty;

    [ObservableProperty]
    private string _telemetrySessionCacheHitText = string.Empty;

    [ObservableProperty]
    private string _telemetryInputTokensText = string.Empty;

    [ObservableProperty]
    private string _telemetryCacheReadText = string.Empty;

    [ObservableProperty]
    private string _telemetryCacheWriteText = string.Empty;

    [ObservableProperty]
    private string _telemetryOutputTokensText = string.Empty;

    [ObservableProperty]
    private string _telemetryThoughtTokensText = string.Empty;

    [ObservableProperty]
    private string _telemetryLastDurationText = string.Empty;

    [ObservableProperty]
    private string _telemetrySessionCostText = string.Empty;

    public bool HasDetailedTelemetry =>
        !string.IsNullOrWhiteSpace(TelemetryCurrentTpsText)
        || !string.IsNullOrWhiteSpace(TelemetryAverageTpsText)
        || !string.IsNullOrWhiteSpace(TelemetryCacheHitText)
        || !string.IsNullOrWhiteSpace(TelemetryInputTokensText)
        || !string.IsNullOrWhiteSpace(TelemetryOutputTokensText)
        || !string.IsNullOrWhiteSpace(TelemetrySessionCostText)
        || !string.IsNullOrWhiteSpace(ContextUsageText)
        || !string.IsNullOrWhiteSpace(CacheUsageText)
        || !string.IsNullOrWhiteSpace(TelemetrySpeedText);

    public int ComposerRows
    {
        get => _composerRows;
        set => SetProperty(ref _composerRows, Math.Clamp(value, MinComposerRows, MaxComposerRows));
    }

    public bool HasPromptSuggestion =>
        EnablePromptSuggestions
        && !string.IsNullOrWhiteSpace(PromptSuggestion)
        && string.IsNullOrEmpty(InputText)
        && !IsEditingTurn
        && !IsTurnActive
        && !HasQueuedPrompts
        && !MentionPicker.IsOpen;

    public bool ShowComposerLoading => IsTurnActive && !CanSend;

    public bool CanStopFromComposerButton => ShowComposerLoading && !IsCancelling;

    public bool IsStoppingFromComposerButton => ShowComposerLoading && IsCancelling;

    public bool CanEnhancePrompt => IsInputEnabled && !string.IsNullOrWhiteSpace(InputText);

    public bool CanUndoEnhancePrompt => PromptBeforeEnhance is not null;

    public bool HasEnhancePromptError => !string.IsNullOrWhiteSpace(EnhancePromptError);

    public void ApplyEnhancedPrompt(string originalDraft, string enhancedPrompt)
    {
        ArgumentNullException.ThrowIfNull(originalDraft);
        ArgumentNullException.ThrowIfNull(enhancedPrompt);
        PromptBeforeEnhance = originalDraft;
        EnhancePromptError = null;
        IsEnhancingPrompt = false;
        InputText = enhancedPrompt;
    }

    public bool RestorePromptBeforeEnhance()
    {
        if (PromptBeforeEnhance is null)
        {
            return false;
        }

        var original = PromptBeforeEnhance;
        PromptBeforeEnhance = null;
        EnhancePromptError = null;
        IsEnhancingPrompt = false;
        InputText = original;
        return true;
    }

    public void ClearEnhancePromptState()
    {
        IsEnhancingPrompt = false;
        PromptBeforeEnhance = null;
        EnhancePromptError = null;
    }

    public void DismissEnhancePromptError()
    {
        if (EnhancePromptError is not null)
        {
            EnhancePromptError = null;
        }
    }

    public bool AcceptPromptSuggestion()
    {
        if (!HasPromptSuggestion)
        {
            return false;
        }

        var accepted = PromptSuggestion!.Trim();
        PromptSuggestion = null;
        InputText = accepted;
        return true;
    }

    public void DismissPromptSuggestion()
    {
        if (PromptSuggestion is not null)
        {
            PromptSuggestion = null;
        }
    }

    public ObservableCollection<AwAttachmentChip> Attachments { get; } = [];

    public ObservableCollection<AwQuoteChip> Quotes { get; } = [];

    public ObservableCollection<AwChoiceItem> ModeChoices { get; } = [];

    /// <summary>Alias for <see cref="ModeChoices"/>.</summary>
    public ObservableCollection<AwChoiceItem> Modes => ModeChoices;

    public ObservableCollection<AwChoiceItem> CustomAgentChoices { get; } = [];

    public ObservableCollection<AwPermissionStop> PermissionStops { get; } =
    [
        new("default", AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsPermDefault), AppLangResources.Get(AppLangResourceKind.PermissionDefaultDesc)),
        new("acceptEdits", AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsPermAcceptEdits), AppLangResources.Get(AppLangResourceKind.PermissionAcceptEditsDesc)),
        new("plan", AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsPermPlan), AppLangResources.Get(AppLangResourceKind.PermissionPlanDesc)),
        new("auto", AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsPermAuto), AppLangResources.Get(AppLangResourceKind.PermissionAutoDesc)),
        new("dontAsk", AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsPermDontAsk), AppLangResources.Get(AppLangResourceKind.PermissionDontAskDesc)),
        new("bypassPermissions", AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsPermFull), AppLangResources.Get(AppLangResourceKind.PermissionFullDesc), IsDanger: true),
    ];

    public ObservableCollection<string> EffortLabels { get; } = ["Low", "Medium", "High", "Max"];

    public ObservableCollection<AwCustomConfigOption> CustomConfigOptions { get; } = [];

    public ObservableCollection<string> CapabilityBadges { get; } = [];

    public AwMentionPickerState MentionPicker { get; } = new();

    public AwEnginePickerState EnginePicker { get; } = new();

    public bool HasAttachments => Attachments.Count > 0;

    public bool HasQuotes => Quotes.Count > 0;

    public bool HasMultipleQuotes => Quotes.Count > 1;

    public string QuotesHeaderText =>
        AppLangResources.Format(AppLangResourceKind.AgentGuiQuoteCountHeader, Quotes.Count);

    public bool HasCustomAgents => CustomAgentChoices.Count > 0;

    public bool HasMultipleModes => ModeChoices.Count > 1;

    public bool ShowAgentPicker => (ShowModeSelector && ModeChoices.Count > 1) || HasCustomAgents;

    public bool ShowCustomOptionsButton => CustomConfigOptions.Count > 0;

    public bool HasAccountBadge => !string.IsNullOrWhiteSpace(AccountBadgeLabel);

    public string EffectiveCapsuleBadgeLabel =>
        !string.IsNullOrWhiteSpace(AccountBadgeLabel) ? AccountBadgeLabel : RunningBackendLabel;

    public bool HasEffectiveCapsuleBadge => !string.IsNullOrWhiteSpace(EffectiveCapsuleBadgeLabel);

    public bool HasContextUsagePercent => ContextUsagePercent > 0.0;

    public AwPermissionStop SelectedPermissionStop =>
        PermissionStops.FirstOrDefault(p => string.Equals(p.Id, SelectedPermissionId, StringComparison.Ordinal))
        ?? PermissionStops[0];

    public bool IsPermissionDanger => SelectedPermissionStop.IsDanger;

    public string SelectedPermissionQuickLabel
    {
        get
        {
            var stop = SelectedPermissionStop;
            return stop.Id.ToLowerInvariant() switch
            {
                "default" => AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionQuickDefault),
                "acceptedits" => AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionQuickAcceptEdits),
                "plan" => AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionQuickPlan),
                "auto" => AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionQuickAuto),
                "dontask" => AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionQuickDontAsk),
                "bypasspermissions" => AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionQuickFull),
                _ => stop.Label,
            };
        }
    }

    public string SelectedEffortLabel =>
        EffortLabels.Count > 0
            ? EffortLabels[Math.Clamp(SelectedEffortIndex, 0, EffortLabels.Count - 1)]
            : string.Empty;

    public bool ShowSplitEffortInCapsule => ShowEffortSelector && EffortLabels.Count > 1;

    public bool HasRunningBackend => !string.IsNullOrWhiteSpace(RunningBackendLabel);

    public bool IsEffortBar1On => EffortLevelNormalized >= 1;

    public bool IsEffortBar2On => EffortLevelNormalized >= 2;

    public bool IsEffortBar3On => EffortLevelNormalized >= 3;

    public bool IsEffortBar4On => EffortLevelNormalized >= 4;

    private int EffortLevelNormalized
    {
        get
        {
            if (EffortLabels.Count <= 1)
            {
                return 0;
            }

            var idx = Math.Clamp(SelectedEffortIndex, 0, EffortLabels.Count - 1);
            return (int)Math.Ceiling((idx + 1) * 4.0 / EffortLabels.Count);
        }
    }

    /// <summary>The keys that send when Enter alone makes a new line, as this platform writes them.</summary>
    public static string ModEnterKeyLabel => OperatingSystem.IsMacOS() ? "⌘Enter" : "Ctrl+Enter";

    public string ComposerPlaceholder
    {
        get
        {
            if (HasQuotes)
            {
                return AppLangResources.Get(AppLangResourceKind.AgentGuiQuoteComposerPlaceholder);
            }

            var name = string.IsNullOrWhiteSpace(AgentName) ? "Agent" : AgentName;
            if (string.Equals(ComposerSendShortcuts.Normalize(SendShortcut), ComposerSendShortcuts.ModEnter, StringComparison.Ordinal))
            {
                var modTemplate = AppLangResources.Get(AppLangResourceKind.AgentGuiComposerPlaceholderModEnter);
                var keyLabel = ModEnterKeyLabel;
                return string.Format(CultureInfo.CurrentCulture, modTemplate, name, keyLabel);
            }

            var template = AppLangResources.Get(AppLangResourceKind.AgentGuiComposerPlaceholder);
            return template.Contains("{0}", StringComparison.Ordinal)
                ? string.Format(CultureInfo.CurrentCulture, template, name)
                : template;
        }
    }

    public string EffectiveComposerPlaceholder =>
        HasPromptSuggestion && !string.IsNullOrWhiteSpace(PromptSuggestion)
            ? PromptSuggestion.Trim()
            : ComposerPlaceholder;

    public string ComposerHint
    {
        get
        {
            if (string.Equals(ComposerSendShortcuts.Normalize(SendShortcut), ComposerSendShortcuts.ModEnter, StringComparison.Ordinal))
            {
                var modTemplate = AppLangResources.Get(AppLangResourceKind.AgentGuiComposerHintModEnter);
                var keyLabel = ModEnterKeyLabel;
                return string.Format(CultureInfo.CurrentCulture, modTemplate, keyLabel);
            }

            return AppLangResources.Get(AppLangResourceKind.AgentGuiComposerHint);
        }
    }

    public string FooterShortcutHint => AppLangResources.Get(
        OperatingSystem.IsMacOS()
            ? AppLangResourceKind.AgentGuiComposerFooterShortcutsMac
            : AppLangResourceKind.AgentGuiComposerFooterShortcutsOther);

    public string AgentPromptSuggestionsLabel
    {
        get
        {
            var name = string.IsNullOrWhiteSpace(AgentName) ? "Agent" : AgentName;
            return AppLangResources.Format(AppLangResourceKind.AgentGuiPromptSuggestionsAgentLabel, (object?)name);
        }
    }

    public string PromptSuggestionsUnsupportedHint
    {
        get
        {
            var name = string.IsNullOrWhiteSpace(AgentName) ? "Agent" : AgentName;
            return AppLangResources.Format(AppLangResourceKind.AgentGuiPromptSuggestionsUnsupportedHint, (object?)name);
        }
    }

    public string FooterTelemetryText
    {
        get
        {
            var parts = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(TelemetrySpeedText))
            {
                parts.Add(TelemetrySpeedText);
            }

            if (!string.IsNullOrWhiteSpace(CacheUsageText))
            {
                parts.Add(CacheUsageText);
            }

            return string.Join(" · ", parts);
        }
    }

    public bool HasFooterTelemetry => !string.IsNullOrWhiteSpace(FooterTelemetryText);

    public void CycleEffort()
    {
        if (EffortLabels.Count <= 1)
        {
            return;
        }

        SelectedEffortIndex = (SelectedEffortIndex + 1) % EffortLabels.Count;
        EnginePicker.EffortIndex = SelectedEffortIndex;
        OnPropertyChanged(nameof(SelectedEffortLabel));
        OnPropertyChanged(nameof(IsEffortBar1On));
        OnPropertyChanged(nameof(IsEffortBar2On));
        OnPropertyChanged(nameof(IsEffortBar3On));
        OnPropertyChanged(nameof(IsEffortBar4On));
    }

    partial void OnAgentNameChanged(string value)
    {
        OnPropertyChanged(nameof(ComposerPlaceholder));
        OnPropertyChanged(nameof(EffectiveComposerPlaceholder));
        OnPropertyChanged(nameof(AgentPromptSuggestionsLabel));
        OnPropertyChanged(nameof(PromptSuggestionsUnsupportedHint));
    }

    partial void OnInputTextChanged(string value)
    {
        if (string.IsNullOrEmpty(value) && PromptBeforeEnhance is not null && !IsEnhancingPrompt)
        {
            PromptBeforeEnhance = null;
        }

        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(CanEnhancePrompt));
        OnPropertyChanged(nameof(ShowComposerLoading));
        OnPropertyChanged(nameof(CanStopFromComposerButton));
        OnPropertyChanged(nameof(IsStoppingFromComposerButton));
        OnPropertyChanged(nameof(HasPromptSuggestion));
        OnPropertyChanged(nameof(EffectiveComposerPlaceholder));
    }

    partial void OnIsTurnActiveChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowComposerLoading));
        OnPropertyChanged(nameof(CanStopFromComposerButton));
        OnPropertyChanged(nameof(IsStoppingFromComposerButton));
        OnPropertyChanged(nameof(HasPromptSuggestion));
        OnPropertyChanged(nameof(EffectiveComposerPlaceholder));
    }

    partial void OnIsCancellingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanStopFromComposerButton));
        OnPropertyChanged(nameof(IsStoppingFromComposerButton));
    }

    partial void OnIsEditingTurnChanged(bool value)
    {
        OnPropertyChanged(nameof(HasPromptSuggestion));
        OnPropertyChanged(nameof(EffectiveComposerPlaceholder));
    }

    partial void OnHasQueuedPromptsChanged(bool value)
    {
        OnPropertyChanged(nameof(HasPromptSuggestion));
        OnPropertyChanged(nameof(EffectiveComposerPlaceholder));
    }

    partial void OnSendShortcutChanged(string value)
    {
        OnPropertyChanged(nameof(ComposerPlaceholder));
        OnPropertyChanged(nameof(EffectiveComposerPlaceholder));
        OnPropertyChanged(nameof(ComposerHint));
    }

    partial void OnIsInputEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(CanEnhancePrompt));
        OnPropertyChanged(nameof(ShowComposerLoading));
        OnPropertyChanged(nameof(CanStopFromComposerButton));
        OnPropertyChanged(nameof(IsStoppingFromComposerButton));
    }

    partial void OnPromptBeforeEnhanceChanged(string? value)
    {
        OnPropertyChanged(nameof(CanUndoEnhancePrompt));
    }

    partial void OnEnhancePromptErrorChanged(string? value)
    {
        OnPropertyChanged(nameof(HasEnhancePromptError));
    }

    public void NotifyMentionPickerStateChanged()
    {
        OnPropertyChanged(nameof(HasPromptSuggestion));
        OnPropertyChanged(nameof(EffectiveComposerPlaceholder));
    }

    partial void OnPromptSuggestionChanged(string? value)
    {
        OnPropertyChanged(nameof(HasPromptSuggestion));
        OnPropertyChanged(nameof(EffectiveComposerPlaceholder));
    }

    partial void OnEnablePromptSuggestionsChanged(bool value)
    {
        OnPropertyChanged(nameof(HasPromptSuggestion));
        OnPropertyChanged(nameof(EffectiveComposerPlaceholder));
    }

    partial void OnShowModeSelectorChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowAgentPicker));
    }

    partial void OnAccountBadgeLabelChanged(string value)
    {
        OnPropertyChanged(nameof(HasAccountBadge));
        OnPropertyChanged(nameof(EffectiveCapsuleBadgeLabel));
        OnPropertyChanged(nameof(HasEffectiveCapsuleBadge));
    }

    partial void OnRunningBackendLabelChanged(string value)
    {
        OnPropertyChanged(nameof(HasRunningBackend));
        OnPropertyChanged(nameof(EffectiveCapsuleBadgeLabel));
        OnPropertyChanged(nameof(HasEffectiveCapsuleBadge));
    }

    partial void OnSelectedPermissionIdChanged(string value)
    {
        OnPropertyChanged(nameof(SelectedPermissionStop));
        OnPropertyChanged(nameof(SelectedPermissionQuickLabel));
        OnPropertyChanged(nameof(IsPermissionDanger));
    }

    partial void OnContextUsagePercentChanged(double value)
    {
        OnPropertyChanged(nameof(HasContextUsagePercent));
    }

    partial void OnSelectedEffortIndexChanged(int value)
    {
        OnPropertyChanged(nameof(SelectedEffortLabel));
        OnPropertyChanged(nameof(IsEffortBar1On));
        OnPropertyChanged(nameof(IsEffortBar2On));
        OnPropertyChanged(nameof(IsEffortBar3On));
        OnPropertyChanged(nameof(IsEffortBar4On));
    }

    private bool _hasPendingFocusRequest;
    private UIRoot? _pendingFocusRoot;

    public bool HasPendingFocusRequest => _hasPendingFocusRequest;

    public event EventHandler<UIRoot?>? FocusRequested;

    public void RequestFocus(UIRoot? targetRoot = null)
    {
        _hasPendingFocusRequest = true;
        _pendingFocusRoot = targetRoot;
        FocusRequested?.Invoke(this, targetRoot);
    }

    public bool ConsumePendingFocusRequest(UIRoot? currentRoot = null)
    {
        if (!_hasPendingFocusRequest)
        {
            return false;
        }

        if (_pendingFocusRoot is not null && !ReferenceEquals(_pendingFocusRoot, currentRoot))
        {
            return false;
        }

        _hasPendingFocusRequest = false;
        _pendingFocusRoot = null;
        return true;
    }

    public bool CanSend =>
        IsInputEnabled
        && (!string.IsNullOrWhiteSpace(InputText) || Attachments.Count > 0 || Quotes.Count > 0);

    public void SelectMode(string id)
    {
        SelectedCustomAgentId = null;
        SelectedModeId = id;
        for (var i = 0; i < ModeChoices.Count; i++)
        {
            var match = string.Equals(ModeChoices[i].Id, id, StringComparison.Ordinal);
            if (match)
            {
                SelectedModeLabel = ModeChoices[i].Label;
            }

            if (ModeChoices[i].IsSelected != match)
            {
                ModeChoices[i] = ModeChoices[i] with { IsSelected = match };
            }
        }

        for (var i = 0; i < CustomAgentChoices.Count; i++)
        {
            if (CustomAgentChoices[i].IsSelected)
            {
                CustomAgentChoices[i] = CustomAgentChoices[i] with { IsSelected = false };
            }
        }
    }

    public void SelectCustomAgent(string id)
    {
        SelectedCustomAgentId = id;
        for (var i = 0; i < CustomAgentChoices.Count; i++)
        {
            var match = string.Equals(CustomAgentChoices[i].Id, id, StringComparison.Ordinal);
            if (match)
            {
                SelectedModeLabel = CustomAgentChoices[i].Label;
            }

            if (CustomAgentChoices[i].IsSelected != match)
            {
                CustomAgentChoices[i] = CustomAgentChoices[i] with { IsSelected = match };
            }
        }

        for (var i = 0; i < ModeChoices.Count; i++)
        {
            if (ModeChoices[i].IsSelected)
            {
                ModeChoices[i] = ModeChoices[i] with { IsSelected = false };
            }
        }
    }

    public void SelectPermission(string id)
    {
        SelectedPermissionId = id;
        OnPropertyChanged(nameof(SelectedPermissionStop));
        OnPropertyChanged(nameof(SelectedPermissionQuickLabel));
        OnPropertyChanged(nameof(IsPermissionDanger));
    }

    public void AddAttachment(AwAttachmentChip chip)
    {
        ArgumentNullException.ThrowIfNull(chip);
        Attachments.Add(chip);
        NotifyAttachmentsChanged();
    }

    public bool RemoveAttachment(string id)
    {
        for (var i = 0; i < Attachments.Count; i++)
        {
            if (string.Equals(Attachments[i].Id, id, StringComparison.Ordinal))
            {
                Attachments.RemoveAt(i);
                NotifyAttachmentsChanged();
                return true;
            }
        }

        return false;
    }

    public void ClearAttachments()
    {
        if (Attachments.Count == 0)
        {
            return;
        }

        Attachments.Clear();
        NotifyAttachmentsChanged();
    }

    private void NotifyAttachmentsChanged()
    {
        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(ShowComposerLoading));
        OnPropertyChanged(nameof(CanStopFromComposerButton));
        OnPropertyChanged(nameof(IsStoppingFromComposerButton));
    }

    public AwQuoteChip? AddQuote(string sourceRole, string text, string? messageId = null)
    {
        var normalized = AwQuoteChip.NormalizeText(text);
        if (normalized.Length == 0)
        {
            return null;
        }

        var normalizedRole = string.IsNullOrWhiteSpace(sourceRole) ? "message" : sourceRole.Trim();
        for (var i = 0; i < Quotes.Count; i++)
        {
            var existing = Quotes[i];
            if (string.Equals(existing.Text, normalized, StringComparison.Ordinal)
                && string.Equals(existing.MessageId, messageId, StringComparison.Ordinal))
            {
                return existing;
            }
        }

        var chip = new AwQuoteChip(
            Id: "quote-" + Guid.NewGuid().ToString("N")[..8],
            SourceRole: normalizedRole,
            Text: normalized,
            MessageId: messageId);
        Quotes.Add(chip);
        NotifyQuotesChanged();
        return chip;
    }

    public bool RemoveQuote(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        for (var i = 0; i < Quotes.Count; i++)
        {
            if (string.Equals(Quotes[i].Id, id, StringComparison.Ordinal))
            {
                Quotes.RemoveAt(i);
                NotifyQuotesChanged();
                return true;
            }
        }

        return false;
    }

    public void ClearQuotes()
    {
        if (Quotes.Count == 0)
        {
            return;
        }

        Quotes.Clear();
        NotifyQuotesChanged();
    }

    public string FormatQuotedPrompt(string prompt) =>
        FormatQuotedPrompt(Quotes, prompt);

    public static string FormatQuotedPrompt(IReadOnlyList<AwQuoteChip>? quotes, string prompt)
    {
        var body = prompt ?? string.Empty;
        if (quotes is null || quotes.Count == 0)
        {
            return body;
        }

        var blocks = new List<string>(quotes.Count);
        for (var i = 0; i < quotes.Count; i++)
        {
            var quote = quotes[i];
            if (quote is null)
            {
                continue;
            }

            var normalized = AwQuoteChip.NormalizeText(quote.Text);
            if (normalized.Length == 0)
            {
                continue;
            }

            var role = string.IsNullOrWhiteSpace(quote.SourceRole) ? "message" : quote.SourceRole.Trim();
            var sb = new StringBuilder(normalized.Length + 32);
            sb.Append("> [Quoted ").Append(role).Append(']');
            var lines = normalized.Split('\n');
            for (var li = 0; li < lines.Length; li++)
            {
                sb.Append('\n');
                var line = lines[li].TrimEnd();
                if (line.Length == 0)
                {
                    sb.Append('>');
                }
                else
                {
                    sb.Append("> ").Append(line);
                }
            }

            blocks.Add(sb.ToString());
        }

        if (blocks.Count == 0)
        {
            return body;
        }

        var head = string.Join("\n\n", blocks);
        return string.IsNullOrWhiteSpace(body) ? head : head + "\n\n" + body;
    }

    internal static bool HasFormattedQuotePrefix(string? text) =>
        !string.IsNullOrEmpty(text)
        && text.AsSpan().TrimStart().StartsWith("> [Quoted ", StringComparison.Ordinal);

    /// <summary>
    /// Splits leading Markdown quote blocks (both AwAUI <c>&gt; [Quoted role]</c> blocks and plain <c>&gt; </c>
    /// blocks from Avalonia/Mobile history) out of a composed prompt into structured quotes and the remaining body.
    /// Non-leading quote lines stay untouched in <see cref="AwParsedQuotePrompt.Body"/>.
    /// </summary>
    public static AwParsedQuotePrompt SplitQuotedPrompt(string? prompt)
    {
        if (string.IsNullOrEmpty(prompt))
        {
            return new AwParsedQuotePrompt([], prompt ?? string.Empty);
        }

        var normalized = prompt.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n');
        var i = 0;

        while (i < lines.Length && string.IsNullOrWhiteSpace(lines[i]))
        {
            i++;
        }

        if (i >= lines.Length || !IsQuoteLine(lines[i]))
        {
            return new AwParsedQuotePrompt([], prompt);
        }

        var quotes = new List<AwQuoteChip>();
        var current = new List<string>();
        var bodyStart = lines.Length;

        while (i < lines.Length)
        {
            if (IsQuoteLine(lines[i]))
            {
                current.Add(StripQuotePrefix(lines[i]));
                i++;
                continue;
            }

            if (current.Count > 0)
            {
                TryAddParsedQuote(quotes, current);
                current.Clear();
            }

            while (i < lines.Length && string.IsNullOrWhiteSpace(lines[i]))
            {
                i++;
            }

            if (i < lines.Length && IsQuoteLine(lines[i]))
            {
                continue;
            }

            bodyStart = i < lines.Length ? i : lines.Length;
            break;
        }

        if (current.Count > 0)
        {
            TryAddParsedQuote(quotes, current);
        }

        if (quotes.Count == 0)
        {
            return new AwParsedQuotePrompt([], prompt);
        }

        var body = bodyStart >= lines.Length
            ? string.Empty
            : string.Join('\n', lines, bodyStart, lines.Length - bodyStart);
        return new AwParsedQuotePrompt(quotes, body);
    }

    private static bool IsQuoteLine(string line) => line.Length > 0 && line[0] == '>';

    private static string StripQuotePrefix(string line)
    {
        if (line.Length <= 1)
        {
            return string.Empty;
        }

        return line[1] == ' ' ? line[2..] : line[1..];
    }

    private static void TryAddParsedQuote(List<AwQuoteChip> quotes, List<string> blockLines)
    {
        const string headerPrefix = "[Quoted ";
        var sourceRole = "selection";
        var startIndex = 0;

        if (blockLines.Count >= 2)
        {
            var firstLine = blockLines[0].Trim();
            if (firstLine.StartsWith(headerPrefix, StringComparison.Ordinal)
                && firstLine.EndsWith(']')
                && firstLine.Length > headerPrefix.Length + 1)
            {
                var candidateRole = firstLine[headerPrefix.Length..^1].Trim();
                if (!string.IsNullOrEmpty(candidateRole))
                {
                    var candidateBody = AwQuoteChip.NormalizeText(string.Join('\n', blockLines.Skip(1)));
                    if (candidateBody.Length > 0)
                    {
                        sourceRole = candidateRole;
                        startIndex = 1;
                    }
                }
            }
        }

        var quoteText = startIndex == 0
            ? AwQuoteChip.NormalizeText(string.Join('\n', blockLines))
            : AwQuoteChip.NormalizeText(string.Join('\n', blockLines.Skip(startIndex)));
        if (quoteText.Length == 0)
        {
            return;
        }

        quotes.Add(new AwQuoteChip(
            Id: $"sent-quote-{quotes.Count}",
            SourceRole: sourceRole,
            Text: quoteText));
    }

    private void NotifyQuotesChanged()
    {
        OnPropertyChanged(nameof(HasQuotes));
        OnPropertyChanged(nameof(HasMultipleQuotes));
        OnPropertyChanged(nameof(QuotesHeaderText));
        OnPropertyChanged(nameof(ComposerPlaceholder));
        OnPropertyChanged(nameof(EffectiveComposerPlaceholder));
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(ShowComposerLoading));
        OnPropertyChanged(nameof(CanStopFromComposerButton));
        OnPropertyChanged(nameof(IsStoppingFromComposerButton));
    }

    public void ToggleVoiceRecording()
    {
        IsVoiceRecording = !IsVoiceRecording;
        if (!IsVoiceRecording)
        {
            VoiceTranscriptPreview = string.Empty;
        }
    }
}

/// <summary>Structured result of splitting a composed prompt into leading sent quotes and follow-up body.</summary>
public sealed record AwParsedQuotePrompt(IReadOnlyList<AwQuoteChip> Quotes, string Body)
{
    public static AwParsedQuotePrompt Empty { get; } = new([], string.Empty);

    public bool HasQuotes => Quotes.Count > 0;

    public bool HasBody => !string.IsNullOrWhiteSpace(Body);
}

/// <summary>One quoted message excerpt staged above the composer to include as structured context on submit.</summary>
public sealed record AwQuoteChip(
    string Id,
    string SourceRole,
    string Text,
    string? MessageId = null)
{
    public const int MaxExcerptChars = 600;
    public const int MaxQuoteChars = 4000;

    public bool IsUserSource =>
        string.Equals(SourceRole, "user", StringComparison.OrdinalIgnoreCase);

    public bool IsAssistantSource =>
        string.Equals(SourceRole, "assistant", StringComparison.OrdinalIgnoreCase);

    public bool CanExpand => Text.Contains('\n', StringComparison.Ordinal) || Text.Length > 120;

    public int LineCount => CountLines(Text);

    public bool HasMultipleLines => LineCount > 1;

    public bool CanExpandSent => LineCount > 3 || Text.Length > 200;

    public string CollapsedSentText => BuildExcerpt(Text, maxLines: 3, maxChars: 240);

    public string LineCountLabel => LineCount > 1
        ? AppLangResources.Format(AppLangResourceKind.AgentGuiQuoteLineCount, LineCount)
        : string.Empty;

    public string MetaText => string.IsNullOrWhiteSpace(MessageId) ? string.Empty : $"#{MessageId[..Math.Min(6, MessageId.Length)]}";

    public string PreviewText => AwAgentGuiTabState.BuildSingleLinePreview(Text, 120);

    public string RoleDisplayLabel => SourceRole?.Trim().ToLowerInvariant() switch
    {
        "user" => AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "用户" : "User",
        "assistant" => AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "助手" : "Assistant",
        "selection" => AppLangResources.Get(AppLangResourceKind.AgentGuiQuoteLabel),
        { Length: > 0 } other => other,
        _ => AppLangResources.Get(AppLangResourceKind.AgentGuiQuoteLabel),
    };

    public static int CountLines(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var count = 1;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                count++;
            }
        }

        return count;
    }

    public static string BuildExcerpt(string? text, int maxLines = 3, int maxChars = 240)
    {
        var normalized = NormalizeText(text);
        if (normalized.Length == 0)
        {
            return string.Empty;
        }

        var lines = normalized.Split('\n');
        var sb = new StringBuilder(Math.Min(normalized.Length, maxChars + 1));
        var emittedLines = 0;
        var cut = false;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (emittedLines >= maxLines)
            {
                cut = true;
                break;
            }

            if (emittedLines > 0)
            {
                if (sb.Length + 1 >= maxChars)
                {
                    cut = true;
                    break;
                }

                sb.Append('\n');
            }

            var remaining = maxChars - sb.Length;
            if (line.Length > remaining)
            {
                var sliceLen = remaining;
                if (sliceLen > 0 && char.IsHighSurrogate(line[sliceLen - 1]))
                {
                    sliceLen--;
                }

                sb.Append(line, 0, Math.Max(0, sliceLen));
                cut = true;
                break;
            }

            sb.Append(line);
            emittedLines++;
        }

        if (cut)
        {
            var result = sb.ToString().TrimEnd();
            return result.EndsWith('…') ? result : result + "…";
        }

        return sb.ToString();
    }

    public static string NormalizeText(string? text, int maxChars = MaxQuoteChars)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var rawLines = normalized.Split('\n');
        var start = 0;
        while (start < rawLines.Length && string.IsNullOrWhiteSpace(rawLines[start]))
        {
            start++;
        }

        var end = rawLines.Length - 1;
        while (end >= start && string.IsNullOrWhiteSpace(rawLines[end]))
        {
            end--;
        }

        if (start > end)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(Math.Min(normalized.Length, maxChars + 8));
        for (var i = start; i <= end; i++)
        {
            if (i > start)
            {
                sb.Append('\n');
            }

            var trimmed = rawLines[i].TrimEnd();
            if (trimmed.Length > 0)
            {
                sb.Append(trimmed);
            }
        }

        var result = sb.ToString();
        if (result.Length <= maxChars)
        {
            return result;
        }

        var cut = maxChars;
        if (cut > 0 && char.IsHighSurrogate(result[cut - 1]))
        {
            cut--;
        }

        var head = result[..cut].TrimEnd();
        return head.Length == 0 ? "…" : head + "…";
    }

    public static string TruncateExcerpt(string? text, int maxChars = MaxExcerptChars) =>
        NormalizeText(text, maxChars);
}

public sealed record AwComposerSendPayload(
    string Text,
    IReadOnlyList<AwAttachmentChip> Attachments,
    string ModeId,
    string? CustomAgentId,
    string ModelId,
    string PermissionId,
    int EffortIndex,
    bool FastMode,
    bool ThinkingEnabled,
    IReadOnlyList<CollabMentionReference>? Mentions = null,
    IReadOnlyList<AwQuoteChip>? Quotes = null,
    string? RawText = null);

/// <summary>
/// Root state model for <see cref="AwAgentGuiTabView"/>.
/// </summary>
public sealed partial class AwAgentGuiTabState : ObservableObject
{
    public const int MaxDiagnosticsChars = 16 * 1024;
    public const int MaxSentPromptHistory = 50;

    private readonly List<string> _sentPromptHistory = [];
    private int _promptHistoryIndex = -1;
    private string _promptHistoryDraft = string.Empty;
    private string? _draftBeforeEdit;
    private List<AwAttachmentChip>? _attachmentsBeforeEdit;
    private List<AwQuoteChip>? _quotesBeforeEdit;
    private int _messageBatchDepth;
    private bool _isHostVisible = true;

    public AwAgentGuiTabState()
    {
        Messages.CollectionChanged += (_, _) =>
        {
            if (_messageBatchDepth > 0)
            {
                return;
            }

            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(ShowLoadingPlaceholder));
        };
        ActivityTray.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(AwActivityTrayState.SelectedSubagentId)
                or nameof(AwActivityTrayState.SelectedSubagent))
            {
                OnPropertyChanged(nameof(SelectedSubagentId));
                OnPropertyChanged(nameof(SelectedSubagent));
            }
        };
        ActivityTray.Subagents.CollectionChanged += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(ActivityTray.SelectedSubagentId))
            {
                OnPropertyChanged(nameof(SelectedSubagent));
            }
        };
        BubbledApprovals.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasBubbledApprovals));
        };
        QueuedPrompts.QueuedPrompts.CollectionChanged += (_, _) =>
        {
            Composer.HasQueuedPrompts = QueuedPrompts.HasQueuedPrompts;
        };
    }

    public bool IsBatchUpdatingMessages => _messageBatchDepth > 0;

    public bool IsHostVisible => _isHostVisible;

    /// <summary>Last vertical scroll offset saved for this session so switching between chats restores scroll position (#415).</summary>
    public double SavedScrollOffsetY { get; set; }

    /// <summary>True once this session has recorded an explicit scroll state.</summary>
    public bool HasSavedScrollPosition { get; set; }

    /// <summary>Whether this session was pinned to the bottom when last scrolled or hidden.</summary>
    public bool SavedPinnedToBottom { get; set; } = true;

    public event EventHandler? MessagesBatchCommitted;

    public event EventHandler? HostBecameVisible;

    public event EventHandler<bool>? HostVisibilityChanged;

    public event EventHandler? StreamingChunkReceived;

    public void BeginMessageBatch() => _messageBatchDepth++;

    public void EndMessageBatch()
    {
        if (_messageBatchDepth <= 0)
        {
            return;
        }

        _messageBatchDepth--;
        if (_messageBatchDepth == 0)
        {
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(ShowLoadingPlaceholder));
            MessagesBatchCommitted?.Invoke(this, EventArgs.Empty);
        }
    }

    public void SetHostVisible(bool visible)
    {
        var changed = _isHostVisible != visible;
        _isHostVisible = visible;
        if (changed)
        {
            ActivityTray.SetHostVisible(visible);
            QueuedPrompts.SetHostVisible(visible);
            Composer.SetHostVisible(visible);
            OnPropertyChanged(nameof(IsHostVisible));
            HostVisibilityChanged?.Invoke(this, visible);
        }

        if (visible)
        {
            HostBecameVisible?.Invoke(this, EventArgs.Empty);
        }
    }

    public void NotifyHostVisible() => SetHostVisible(true);

    internal void NotifyStreamingChunkReceived()
    {
        if (!_isHostVisible)
        {
            return;
        }

        StreamingChunkReceived?.Invoke(this, EventArgs.Empty);
    }

    [ObservableProperty]
    private string _agentId = "claude";

    [ObservableProperty]
    private string _agentName = "Claude";

    [ObservableProperty]
    private string _acpProtocolBadgeText = "ACP";

    [ObservableProperty]
    private string _sourceLabel = string.Empty;

    [ObservableProperty]
    private string _workingDirectory = string.Empty;

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isConnecting;

    [ObservableProperty]
    private bool _isLoadingHistory;

    [ObservableProperty]
    private bool _isDetached;

    [ObservableProperty]
    private string _loadingStatusText = string.Empty;

    [ObservableProperty]
    private string? _errorBanner;

    [ObservableProperty]
    private bool _isAuthRequired;

    [ObservableProperty]
    private bool _showDiagnostics;

    [ObservableProperty]
    private string _diagnosticsText = string.Empty;

    [ObservableProperty]
    private bool _hasCollabParent;

    [ObservableProperty]
    private string _collabParentLabel = string.Empty;

    [ObservableProperty]
    private bool _localPathActionsEnabled = true;

    [ObservableProperty]
    private string _streamRevealEffect = "fade";

    [ObservableProperty]
    private string _streamRevealUnit = "character";

    [ObservableProperty]
    private string? _pendingSelectionQuote;

    [ObservableProperty]
    private string? _pendingSelectionSourceRole;

    [ObservableProperty]
    private string? _pendingSelectionMessageId;

    public bool HasPendingSelectionQuote => !string.IsNullOrWhiteSpace(PendingSelectionQuote);

    partial void OnPendingSelectionQuoteChanged(string? value) =>
        OnPropertyChanged(nameof(HasPendingSelectionQuote));

    public void SetPendingSelectionQuote(string? text, string? sourceRole = null, string? messageId = null)
    {
        var normalized = AwQuoteChip.NormalizeText(text);
        if (normalized.Length == 0)
        {
            ClearPendingSelectionQuote();
            return;
        }

        PendingSelectionSourceRole = string.IsNullOrWhiteSpace(sourceRole) ? "selection" : sourceRole.Trim();
        PendingSelectionMessageId = messageId;
        PendingSelectionQuote = normalized;
    }

    public event Action? SelectionClearRequested;

    public void ClearPendingSelectionQuote()
    {
        PendingSelectionQuote = null;
        PendingSelectionSourceRole = null;
        PendingSelectionMessageId = null;
    }

    public void RequestClearSelection() => SelectionClearRequested?.Invoke();

    public ObservableCollection<AwTimelineMessageItem> Messages { get; } = [];

    public ObservableCollection<string> QuickPrompts { get; } =
    [
        AppLangResources.Get(AppLangResourceKind.AgentGuiQuickPromptOverview),
        AppLangResources.Get(AppLangResourceKind.AgentGuiQuickPromptDiff),
        AppLangResources.Get(AppLangResourceKind.AgentGuiQuickPromptTests),
    ];

    public AwActivityTrayState ActivityTray { get; } = new();

    public AwQueuedPromptsState QueuedPrompts { get; } = new();

    public AwComposerState Composer { get; } = new();

    [ObservableProperty]
    private bool _isSearchBarOpen;

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private int _activeSearchMatchIndex;

    [ObservableProperty]
    private int _visibleTailCount = 256;

    [ObservableProperty]
    private bool _isPlanPreviewModalOpen;

    [ObservableProperty]
    private string _expandedPlanTitle = string.Empty;

    [ObservableProperty]
    private string _expandedPlanMarkdown = string.Empty;

    [ObservableProperty]
    private string _exportFormat = "markdown";

    [ObservableProperty]
    private bool _exportRedactSecrets = true;

    [ObservableProperty]
    private bool _exportIncludeFullToolOutput;

    [ObservableProperty]
    private bool _exportIncludeDiffs = true;

    [ObservableProperty]
    private bool _canLogout;

    public const int DefaultVisibleTailCount = 256;

    public void OpenPlanPreview(string title, string markdown)
    {
        ExpandedPlanTitle = title ?? string.Empty;
        ExpandedPlanMarkdown = markdown ?? string.Empty;
        IsPlanPreviewModalOpen = true;
    }

    public void ClosePlanPreview()
    {
        IsPlanPreviewModalOpen = false;
    }

    public AwScriptPreviewState ScriptPreview { get; } = new();

    public bool IsEmpty => Messages.Count == 0;

    public bool HasErrorBanner => !string.IsNullOrWhiteSpace(ErrorBanner);

    public bool HasDiagnostics => !string.IsNullOrWhiteSpace(DiagnosticsText);

    public bool ShowLoadingPlaceholder => IsEmpty && (IsLoadingHistory || IsBusy);

    public void AppendDiagnosticLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        var trimmed = line.TrimEnd('\r', '\n');
        var next = string.IsNullOrEmpty(DiagnosticsText)
            ? trimmed
            : DiagnosticsText + "\n" + trimmed;

        if (next.Length > MaxDiagnosticsChars)
        {
            next = next[^MaxDiagnosticsChars..];
            var nl = next.IndexOf('\n');
            if (nl >= 0 && nl + 1 < next.Length)
            {
                next = next[(nl + 1)..];
            }
        }

        DiagnosticsText = next;
    }

    public string WorkingDirectoryName =>
        string.IsNullOrWhiteSpace(WorkingDirectory)
            ? string.Empty
            : Path.GetFileName(WorkingDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

    [ObservableProperty]
    private int _impactedFilesCount;

    [ObservableProperty]
    private int _impactedAdded;

    [ObservableProperty]
    private int _impactedRemoved;

    [ObservableProperty]
    private int _mcpServerCount;

    [ObservableProperty]
    private bool _hasMcpIssues;

    [ObservableProperty]
    private long _contextUsedTokens;

    [ObservableProperty]
    private long _contextWindowTokens;

    [ObservableProperty]
    private long _sessionInputTokens;

    [ObservableProperty]
    private long _sessionOutputTokens;

    [ObservableProperty]
    private long _sessionCacheReadTokens;

    [ObservableProperty]
    private long _sessionCacheWriteTokens;

    [ObservableProperty]
    private long _sessionTotalTokens;

    [ObservableProperty]
    private double _sessionCostAmount;

    [ObservableProperty]
    private string _sessionCostCurrency = "USD";

    [ObservableProperty]
    private int _sessionTurnCount;

    [ObservableProperty]
    private int _sessionToolCallCount;

    [ObservableProperty]
    private bool _isSessionHistoryLoading;

    [ObservableProperty]
    private string? _sessionHistoryError;

    [ObservableProperty]
    private string _historyScope = "workspace";

    [ObservableProperty]
    private string _historySort = "updated";

    [ObservableProperty]
    private bool _hasMoreHistory;

    [ObservableProperty]
    private bool _isLoadingMoreHistory;

    [ObservableProperty]
    private string _projectDirectory = string.Empty;

    public string? SelectedSubagentId
    {
        get => ActivityTray.SelectedSubagentId;
        set
        {
            if (string.Equals(ActivityTray.SelectedSubagentId, value, StringComparison.Ordinal))
            {
                return;
            }

            ActivityTray.SelectedSubagentId = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedSubagent));
        }
    }

    public AwSubagentActivityItem? SelectedSubagent => ActivityTray.SelectedSubagent;

    public ObservableCollection<AwBubbledApprovalItem> BubbledApprovals { get; } = [];

    public bool HasBubbledApprovals => BubbledApprovals.Count > 0;

    public bool ResolveBubbledApproval(string id, bool approve)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        for (var i = 0; i < BubbledApprovals.Count; i++)
        {
            if (string.Equals(BubbledApprovals[i].Id, id, StringComparison.Ordinal))
            {
                var item = BubbledApprovals[i];
                BubbledApprovals.RemoveAt(i);
                if (approve)
                {
                    item.OnApprove?.Invoke();
                }
                else
                {
                    item.OnDeny?.Invoke();
                }

                return true;
            }
        }

        return false;
    }

    [ObservableProperty]
    private string? _forkBannerText;

    [ObservableProperty]
    private bool _isEditingTurn;

    [ObservableProperty]
    private string? _editingTurnId;

    [ObservableProperty]
    private string _editingTurnPreview = string.Empty;

    public IReadOnlyList<string> SentPromptHistory => _sentPromptHistory;

    public bool IsQueuePaused
    {
        get => QueuedPrompts.IsQueuePaused;
        set
        {
            if (QueuedPrompts.IsQueuePaused == value)
            {
                return;
            }

            QueuedPrompts.IsQueuePaused = value;
            OnPropertyChanged();
        }
    }

    public AwQueuedPromptItem EnqueuePrompt(AwComposerSendPayload payload) =>
        QueuedPrompts.Enqueue(payload);

    /// <summary>
    /// Enters edit-and-resend mode for a sent user message (#215): saves any unsent composer draft,
    /// highlights the target user bubble, and loads its original text, attachments, and quotes into the composer.
    /// </summary>
    public void BeginEditUserTurn(
        string messageId,
        string? originalText,
        IReadOnlyList<AwAttachmentChip>? attachments = null,
        IReadOnlyList<AwQuoteChip>? quotes = null)
    {
        if (string.IsNullOrWhiteSpace(messageId))
        {
            return;
        }

        var targetItem = FindMessageById(messageId);
        var resolvedAttachments = attachments is not null
            ? attachments.ToList()
            : (targetItem is { Attachments.Count: > 0 } ? targetItem.Attachments.ToList() : null);
        var resolvedQuotes = quotes is not null
            ? quotes.ToList()
            : (targetItem is { HasSentQuotes: true } ? targetItem.EffectiveSentQuotes.ToList() : null);

        var text = originalText ?? string.Empty;
        if (quotes is null
            && targetItem is { HasSentQuotes: true }
            && string.Equals(text, targetItem.VisibleUserText, StringComparison.Ordinal))
        {
            text = targetItem.UserBodyText;
        }
        var hasAttachments = resolvedAttachments is { Count: > 0 };
        var hasQuotes = resolvedQuotes is { Count: > 0 };
        if (string.IsNullOrWhiteSpace(text) && !hasAttachments && !hasQuotes)
        {
            return;
        }

        if (!IsEditingTurn)
        {
            _draftBeforeEdit = Composer.InputText;
            _attachmentsBeforeEdit = Composer.Attachments.Count > 0
                ? Composer.Attachments.ToList()
                : null;
            _quotesBeforeEdit = Composer.Quotes.Count > 0
                ? Composer.Quotes.ToList()
                : null;
        }
        else if (!string.Equals(EditingTurnId, messageId, StringComparison.Ordinal))
        {
            SetMessageEditingFlag(EditingTurnId, false);
        }

        var previewSource = !string.IsNullOrWhiteSpace(text)
            ? text
            : hasAttachments
                ? string.Join(", ", resolvedAttachments!.Select(static a => a.Label))
                : resolvedQuotes![0].Text;

        EditingTurnId = messageId;
        EditingTurnPreview = BuildSingleLinePreview(previewSource, 80);
        IsEditingTurn = true;
        SetMessageEditingFlag(messageId, true);

        Composer.EditingTurnId = EditingTurnId;
        Composer.EditingTurnPreview = EditingTurnPreview;
        Composer.IsEditingTurn = true;
        Composer.InputText = text;
        Composer.ClearAttachments();
        if (hasAttachments)
        {
            foreach (var chip in resolvedAttachments!)
            {
                Composer.AddAttachment(chip with { CanRemove = true });
            }
        }

        Composer.ClearQuotes();
        if (hasQuotes)
        {
            foreach (var quote in resolvedQuotes!)
            {
                Composer.AddQuote(quote.SourceRole, quote.Text, quote.MessageId);
            }
        }

        ResetPromptHistoryNavigation();
    }

    /// <summary>Exits edit-and-resend mode and restores the prior composer draft.</summary>
    public void CancelEditTurn() => ClearEditingTurnState(restoreDraft: true);

    /// <summary>Clears edit-and-resend state, optionally restoring the saved composer draft.</summary>
    public void ClearEditingTurnState(bool restoreDraft = false)
    {
        var wasEditing = IsEditingTurn || Composer.IsEditingTurn;
        var previousId = !string.IsNullOrWhiteSpace(EditingTurnId) ? EditingTurnId : Composer.EditingTurnId;
        var savedDraft = _draftBeforeEdit;
        var savedAttachments = _attachmentsBeforeEdit;
        var savedQuotes = _quotesBeforeEdit;

        _draftBeforeEdit = null;
        _attachmentsBeforeEdit = null;
        _quotesBeforeEdit = null;

        if (!string.IsNullOrWhiteSpace(previousId))
        {
            SetMessageEditingFlag(previousId, false);
        }

        EditingTurnId = null;
        EditingTurnPreview = string.Empty;
        IsEditingTurn = false;

        Composer.EditingTurnId = null;
        Composer.EditingTurnPreview = string.Empty;
        Composer.IsEditingTurn = false;

        if (restoreDraft && wasEditing)
        {
            Composer.InputText = savedDraft ?? string.Empty;
            Composer.ClearAttachments();
            if (savedAttachments is { Count: > 0 })
            {
                foreach (var chip in savedAttachments)
                {
                    Composer.AddAttachment(chip with { CanRemove = true });
                }
            }

            Composer.ClearQuotes();
            if (savedQuotes is { Count: > 0 })
            {
                foreach (var quote in savedQuotes)
                {
                    Composer.AddQuote(quote.SourceRole, quote.Text, quote.MessageId);
                }
            }
        }
    }

    /// <summary>Records a sent user prompt into the capped history ring (max 50 entries).</summary>
    public void RecordSentPrompt(string? text)
    {
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            ResetPromptHistoryNavigation();
            return;
        }

        if (_sentPromptHistory.Count == 0
            || !string.Equals(_sentPromptHistory[^1], trimmed, StringComparison.Ordinal))
        {
            _sentPromptHistory.Add(trimmed);
            if (_sentPromptHistory.Count > MaxSentPromptHistory)
            {
                _sentPromptHistory.RemoveAt(0);
            }
        }

        ResetPromptHistoryNavigation();
    }

    public void ResetPromptHistoryNavigation()
    {
        _promptHistoryIndex = -1;
        _promptHistoryDraft = string.Empty;
    }

    /// <summary>
    /// Cycles through sent prompt history (<paramref name="direction"/> &lt; 0 for older / ArrowUp,
    /// &gt; 0 for newer / ArrowDown). Returns false when no history navigation occurred.
    /// </summary>
    public bool TryNavigatePromptHistory(int direction, string currentText, out string nextText)
    {
        nextText = currentText;
        if (_sentPromptHistory.Count == 0 || direction == 0)
        {
            return false;
        }

        if (direction < 0)
        {
            if (_promptHistoryIndex < 0)
            {
                _promptHistoryDraft = currentText ?? string.Empty;
                _promptHistoryIndex = _sentPromptHistory.Count - 1;
            }
            else if (_promptHistoryIndex > 0)
            {
                _promptHistoryIndex--;
            }
            else
            {
                return false;
            }

            nextText = _sentPromptHistory[_promptHistoryIndex];
            return true;
        }

        if (_promptHistoryIndex < 0)
        {
            return false;
        }

        if (_promptHistoryIndex < _sentPromptHistory.Count - 1)
        {
            _promptHistoryIndex++;
            nextText = _sentPromptHistory[_promptHistoryIndex];
            return true;
        }

        _promptHistoryIndex = -1;
        nextText = _promptHistoryDraft;
        _promptHistoryDraft = string.Empty;
        return true;
    }

    private AwTimelineMessageItem? FindMessageById(string? messageId)
    {
        if (string.IsNullOrWhiteSpace(messageId))
        {
            return null;
        }

        for (var i = 0; i < Messages.Count; i++)
        {
            if (string.Equals(Messages[i].Id, messageId, StringComparison.Ordinal))
            {
                return Messages[i];
            }
        }

        return null;
    }

    private void SetMessageEditingFlag(string? messageId, bool editing)
    {
        if (FindMessageById(messageId) is { } message)
        {
            message.IsBeingEdited = editing;
        }
    }

    internal static string BuildSingleLinePreview(string? text, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var trimmed = text.Trim();
        var sb = new System.Text.StringBuilder(Math.Min(trimmed.Length, maxChars + 1));
        var prevSpace = false;
        foreach (var ch in trimmed)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }

            if (sb.Length > maxChars)
            {
                break;
            }
        }

        var singleLine = sb.ToString().Trim();
        if (singleLine.Length <= maxChars)
        {
            return singleLine;
        }

        return maxChars > 1 ? singleLine[..(maxChars - 1)].TrimEnd() + "…" : "…";
    }

    public ObservableCollection<AwImpactedFileItem> ImpactedFiles { get; } = [];

    public ObservableCollection<AwSessionMcpItem> SessionMcpServers { get; } = [];

    public ObservableCollection<AwSessionHistoryEntry> SessionHistoryEntries { get; } = [];

    public bool HasForkBanner => !string.IsNullOrWhiteSpace(ForkBannerText);

    public bool HasContextWindowLimit => ContextWindowTokens > 0;

    public string ContextUsageDetailText => ContextWindowTokens > 0
        ? $"{FormatCompactTokens(ContextUsedTokens)} / {FormatCompactTokens(ContextWindowTokens)}"
        : (ContextUsedTokens > 0 ? FormatCompactTokens(ContextUsedTokens) : ContextUsageLabel);

    public bool HasSessionTokenUsage => SessionTotalTokens > 0 || SessionInputTokens > 0 || SessionOutputTokens > 0;

    public bool HasSessionStats =>
        HasSessionTokenUsage || SessionCostAmount > 0.0 || SessionTurnCount > 0 || SessionToolCallCount > 0;

    public string SessionTotalTokensText =>
        FormatCompactTokens(SessionTotalTokens > 0 ? SessionTotalTokens : SessionInputTokens + SessionOutputTokens);

    public string SessionTokenBreakdownText
    {
        get
        {
            var parts = new List<string>(4);
            if (SessionInputTokens > 0)
            {
                parts.Add($"In {FormatCompactTokens(SessionInputTokens)}");
            }

            if (SessionOutputTokens > 0)
            {
                parts.Add($"Out {FormatCompactTokens(SessionOutputTokens)}");
            }

            if (SessionCacheReadTokens > 0)
            {
                parts.Add($"Cache {FormatCompactTokens(SessionCacheReadTokens)}");
            }

            if (SessionCacheWriteTokens > 0)
            {
                parts.Add($"Write {FormatCompactTokens(SessionCacheWriteTokens)}");
            }

            return string.Join(" · ", parts);
        }
    }

    public string SessionCostText => SessionCostAmount > 0.0
        ? string.Create(
            CultureInfo.InvariantCulture,
            $"{(string.Equals(SessionCostCurrency, "USD", StringComparison.OrdinalIgnoreCase) ? "$" : SessionCostCurrency + " ")}{SessionCostAmount:0.####}")
        : string.Empty;

    public string ImpactedFilesSummaryText
    {
        get
        {
            var parts = new List<string>(3) { ImpactedFilesCountText };
            if (ImpactedAdded > 0)
            {
                parts.Add(ImpactedAddedText);
            }

            if (ImpactedRemoved > 0)
            {
                parts.Add(ImpactedRemovedText);
            }

            return string.Join(" ", parts);
        }
    }

    internal static string FormatCompactTokens(long tokens)
    {
        if (tokens >= 1_000_000)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{tokens / 1_000_000.0:0.##}M");
        }

        if (tokens >= 1_000)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{tokens / 1_000.0:0.#}k");
        }

        return tokens.ToString(CultureInfo.InvariantCulture);
    }

    public int EditedFileCount
    {
        get => ImpactedFilesCount;
        set => ImpactedFilesCount = value;
    }

    public int AddedLines
    {
        get => ImpactedAdded;
        set => ImpactedAdded = value;
    }

    public int RemovedLines
    {
        get => ImpactedRemoved;
        set => ImpactedRemoved = value;
    }

    public string ContextUsageLabel
    {
        get => Composer.ContextUsageText;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(Composer.ContextUsageText, next, StringComparison.Ordinal))
            {
                return;
            }

            Composer.ContextUsageText = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasHeaderTelemetry));
        }
    }

    public double ContextUsagePercent
    {
        get => Composer.ContextUsagePercent;
        set
        {
            var clamped = Math.Clamp(value, 0.0, 100.0);
            if (Composer.ContextUsagePercent.Equals(clamped))
            {
                return;
            }

            Composer.ContextUsagePercent = clamped;
            OnPropertyChanged();
        }
    }

    public bool ShowMcpCountBadge => McpServerCount > 0;

    public bool HasImpactedFiles => ImpactedFilesCount > 0;

    public bool HasHeaderTelemetry => HasImpactedFiles || !string.IsNullOrWhiteSpace(Composer.ContextUsageText);

    public string ImpactedFilesCountText => AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
        ? $"{ImpactedFilesCount} 个文件"
        : (ImpactedFilesCount == 1 ? "1 file" : $"{ImpactedFilesCount} files");

    public string ImpactedAddedText => ImpactedAdded > 0 ? $"+{ImpactedAdded}" : string.Empty;

    public string ImpactedRemovedText => ImpactedRemoved > 0 ? $"-{ImpactedRemoved}" : string.Empty;

    public string EmptyTitle =>
        AppLangResources.Format(AppLangResourceKind.AgentGuiEmptyTitle, (object?)AgentName);

    partial void OnImpactedFilesCountChanged(int value)
    {
        OnPropertyChanged(nameof(EditedFileCount));
        OnPropertyChanged(nameof(HasImpactedFiles));
        OnPropertyChanged(nameof(HasHeaderTelemetry));
        OnPropertyChanged(nameof(ImpactedFilesCountText));
    }

    partial void OnImpactedAddedChanged(int value)
    {
        OnPropertyChanged(nameof(AddedLines));
        OnPropertyChanged(nameof(ImpactedAddedText));
    }

    partial void OnImpactedRemovedChanged(int value)
    {
        OnPropertyChanged(nameof(RemovedLines));
        OnPropertyChanged(nameof(ImpactedRemovedText));
    }

    partial void OnMcpServerCountChanged(int value)
    {
        OnPropertyChanged(nameof(ShowMcpCountBadge));
    }

    partial void OnAgentIdChanged(string value)
    {
        Composer.AgentId = value;
    }

    partial void OnAgentNameChanged(string value)
    {
        Composer.AgentName = value;
        OnPropertyChanged(nameof(EmptyTitle));
    }

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowLoadingPlaceholder));
    }

    partial void OnIsLoadingHistoryChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowLoadingPlaceholder));
    }

    partial void OnErrorBannerChanged(string? value)
    {
        OnPropertyChanged(nameof(HasErrorBanner));
    }

    partial void OnDiagnosticsTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasDiagnostics));
    }
}

public enum AwRemoteLifecycleState
{
    Connected,
    Connecting,
    Hibernated,
    Offline,
}

/// <summary>
/// Root state model for <see cref="AwRemoteAgentGuiTabView"/> (remote device or cloud host conversation shell).
/// Automatically disables <see cref="AwAgentGuiTabState.LocalPathActionsEnabled"/> per PR #379 so remote paths
/// are never probed or opened on the local machine.
/// </summary>
public sealed partial class AwRemoteAgentGuiTabState : ObservableObject
{
    public AwRemoteAgentGuiTabState()
    {
        Session.LocalPathActionsEnabled = false;
    }

    public AwAgentGuiTabState Session { get; } = new();

    [ObservableProperty]
    private bool _isCloudHost;

    [ObservableProperty]
    private string _hostName = string.Empty;

    [ObservableProperty]
    private string _hostConnectionDetail = string.Empty;

    [ObservableProperty]
    private string _modelSourceDetail = string.Empty;

    [ObservableProperty]
    private bool _hasTunnelBadge;

    [ObservableProperty]
    private AwRemoteLifecycleState _lifecycleState = AwRemoteLifecycleState.Connected;

    [ObservableProperty]
    private bool _hasParentSession;

    [ObservableProperty]
    private string _parentSessionTitle = string.Empty;

    [ObservableProperty]
    private bool _isTeamReadOnlyViewer;

    [ObservableProperty]
    private bool _hasDeviceWorkspace;

    [ObservableProperty]
    private string _workspaceBranch = string.Empty;

    [ObservableProperty]
    private string _workspaceBaseRef = string.Empty;

    [ObservableProperty]
    private string _workspaceSyncStatus = string.Empty;

    [ObservableProperty]
    private string? _errorBanner;

    public bool HasErrorBanner => !string.IsNullOrWhiteSpace(ErrorBanner);

    partial void OnErrorBannerChanged(string? value)
    {
        OnPropertyChanged(nameof(HasErrorBanner));
    }

    partial void OnHostNameChanged(string value)
    {
        OnPropertyChanged(nameof(LifecycleBannerText));
    }

    partial void OnIsCloudHostChanged(bool value)
    {
        OnPropertyChanged(nameof(LifecycleBannerText));
    }

    partial void OnLifecycleStateChanged(AwRemoteLifecycleState value)
    {
        OnPropertyChanged(nameof(ShowLifecycleBanner));
        OnPropertyChanged(nameof(LifecycleBannerText));
    }

    public bool ShowLifecycleBanner => LifecycleState != AwRemoteLifecycleState.Connected;

    public string LifecycleBannerText
    {
        get
        {
            var hostDisplay = !string.IsNullOrWhiteSpace(HostName)
                ? HostName.Trim()
                : IsCloudHost
                    ? AppLangResources.Get(AppLangResourceKind.AccountCloudDeviceBadge)
                    : AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
                        ? "远端主机"
                        : "Remote Host";
            return LifecycleState switch
            {
                AwRemoteLifecycleState.Connecting => AppLangResources.Format(
                    AppLangResourceKind.RemoteHostSettingsConnectingTitle,
                    hostDisplay),
                AwRemoteLifecycleState.Hibernated => AppLangResources.Get(AppLangResourceKind.RemoteHostSettingsCloudHibernatedBody),
                AwRemoteLifecycleState.Offline => AppLangResources.Format(
                    AppLangResourceKind.RemoteHostSettingsOfflineTitle,
                    hostDisplay),
                _ => AppLangResources.Get(AppLangResourceKind.SettingsRemoteHostsStateConnected),
            };
        }
    }
}
