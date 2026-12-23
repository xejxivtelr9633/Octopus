using AwA.Arc;
using Octopus.App.Activity;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Dialogs;
using Octopus.App.Localization;
using Octopus.App.Services.Workspaces;
using Octopus.Core.Projects;
using Octopus.Core.Sandboxes;

namespace Octopus.App.Runtime;

/// <summary>Manual inspection and scheduled cleanup of branch workspaces.</summary>
public sealed partial class AwWorkbenchRuntime
{
    private WorkspaceCleanupService? _workspaceCleanup;

    /// <summary>A background job has something short to tell the user; the shell shows it as a toast.</summary>
    public event EventHandler<string>? NoticeRaised;

    /// <summary>Null when the app host is not initialized, for example in isolated view tests.</summary>
    public WorkspaceCleanupService? WorkspaceCleanup
    {
        get
        {
            if (_workspaceCleanup is null
                && !_disposed
                && AwAppHost.IsInitialized
                && AwAppHost.TryGetExisting<PathComparer>() is { } paths)
            {
                _workspaceCleanup = new WorkspaceCleanupService(
                    _projects,
                    _git,
                    _settings,
                    new WorkspaceCleanupHost(this, paths),
                    paths,
                    AwAppHost.TryGetExisting<IGitHubTaskProvider>(),
                    ActivityService,
                    AwAppHost.TryGetExisting<WorkspaceCleanupOptions>());
                _workspaceCleanup.RunCompleted += OnWorkspaceCleanupCompleted;
            }

            return _workspaceCleanup;
        }
    }

    /// <summary>Opens the Inspect Workspaces dialog across all local projects.</summary>
    public async Task PromptInspectWorkspacesAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || WorkspaceCleanup is not { } cleanup)
        {
            return;
        }

        await Dialogs.ShowInspectWorkspacesAsync(
            new AwInspectWorkspacesRequest(
                Workspaces: [],
                LoadOnOpen: true,
                BranchNote: AppLangResources.Get(_settings.Current.WorkspaceCleanup.DeleteMergedBranch
                    ? AppLangResourceKind.WorkspaceCleanupBranchNoteDelete
                    : AppLangResourceKind.WorkspaceCleanupBranchNoteKeep),
                OnOpenFolder: item => RevealPathInFileManager(FindInspectedWorkspace(item.WorkspaceId)?.Workspace.Path),
                OnTogglePin: item =>
                {
                    if (FindInspectedWorkspace(item.WorkspaceId) is { } found)
                    {
                        _projects.SetWorkspacePinned(found.Project, item.WorkspaceId, !item.IsPinned);
                    }
                },
                OnRemoveSelectedAsync: (selections, ct) => RemoveInspectedWorkspacesAsync(cleanup, selections, ct),
                OnRefreshAsync: ct => BuildInspectWorkspaceItemsAsync(cleanup, ct)),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One line for a finished pass, shared by the dialog and the cleanup settings page.</summary>
    internal static string FormatCleanupSummary(WorkspaceCleanupRunSummary summary)
    {
        var parts = new List<string>(3);
        if (summary.RemovedCount > 0)
        {
            parts.Add(AppLangResources.Format(AppLangResourceKind.WorkspaceCleanupRunResultRemoved, summary.RemovedCount));
        }

        if (summary.SkippedCount > 0)
        {
            parts.Add(AppLangResources.Format(AppLangResourceKind.WorkspaceCleanupRunResultSkipped, summary.SkippedCount));
        }

        if (summary.FailedCount > 0)
        {
            parts.Add(AppLangResources.Format(AppLangResourceKind.WorkspaceCleanupRunResultFailed, summary.FailedCount));
        }

        return parts.Count > 0
            ? string.Join(" · ", parts)
            : AppLangResources.Format(AppLangResourceKind.WorkspaceCleanupRunResultNone, summary.InspectedCount);
    }

    private async Task<IReadOnlyList<AwInspectWorkspaceItem>> BuildInspectWorkspaceItemsAsync(
        WorkspaceCleanupService cleanup,
        CancellationToken cancellationToken)
    {
        var candidates = await cleanup.InspectAllAsync(fetchRemotes: false, cancellationToken).ConfigureAwait(false);
        var items = candidates
            .OrderByDescending(static c => c.IsRecommendedForManualCleanup)
            .ThenBy(static c => c.IsProtected)
            .ThenBy(static c => c.Project.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(static c => c.Workspace.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .Select(CreateInspectItem)
            .ToList();
        foreach (var project in _projects.Projects.Where(ProjectLocation.IsOnThisComputer))
        {
            items.AddRange(project.Workspaces.Where(static w => w.IsOnOtherDevice()).Select(w => CreateRemoteInspectItem(project, w)));
        }

        return items;
    }

    private static AwInspectWorkspaceItem CreateInspectItem(WorkspaceCleanupCandidate candidate)
    {
        var protections = candidate.Protections;
        var badges = new List<AwInspectWorkspaceBadge>();
        if (candidate.IsMerged)
        {
            Add(BadgeVariant.Success, candidate.MergedPullRequest is { } pr
                ? AppLangResources.Format(AppLangResourceKind.WorkspaceInspectBadgeMergedPr, pr.Number)
                : AppLangResources.Get(AppLangResourceKind.WorkspaceInspectBadgeMerged));
        }

        if (candidate.IsUnchanged) Add(BadgeVariant.Accent, AppLangResources.Get(AppLangResourceKind.WorkspaceInspectBadgeUnchanged));
        if (candidate.IsInactive) AddCount(AppLangResourceKind.WorkspaceInspectBadgeInactive, candidate.InactiveDays);
        if (Has(WorkspaceProtectionReason.Pinned)) Add(BadgeVariant.Secondary, AppLangResources.Get(AppLangResourceKind.WorkspaceInspectBadgePinned));
        if (Has(WorkspaceProtectionReason.RunningSession)) AddCount(AppLangResourceKind.WorkspaceInspectBadgeRunning, candidate.RunningItemCount);
        if (Has(WorkspaceProtectionReason.UnsavedEditorChanges)) Add(BadgeVariant.Danger, AppLangResources.Get(AppLangResourceKind.WorkspaceInspectBadgeUnsaved));
        if (Has(WorkspaceProtectionReason.UncommittedChanges)) AddCount(AppLangResourceKind.WorkspaceInspectBadgeUncommitted, candidate.UncommittedChangeCount);
        if (Has(WorkspaceProtectionReason.UnpushedCommits)) AddCount(AppLangResourceKind.WorkspaceInspectBadgeUnpushed, candidate.UnpushedCommitCount);
        if (Has(WorkspaceProtectionReason.GitStatusUnavailable)) Add(BadgeVariant.Secondary, AppLangResources.Get(AppLangResourceKind.WorkspaceInspectBadgeUnavailable));

        const WorkspaceProtectionReason neverRemovable = WorkspaceProtectionReason.Pinned | WorkspaceProtectionReason.UnsavedEditorChanges;
        return new AwInspectWorkspaceItem(
            WorkspaceId: candidate.Workspace.Id,
            ProjectName: candidate.Project.Name,
            BranchName: candidate.Workspace.DisplayName,
            FolderPath: candidate.ShortPath,
            LastActivityText: FormatLastActivity(candidate.InactiveDays),
            Badges: badges,
            TaskKey: candidate.Workspace.Task?.Key,
            IsPinned: candidate.Workspace.IsPinned,
            IsRecommended: candidate.IsRecommendedForManualCleanup,
            IsProtected: candidate.IsProtected,
            CanSelect: (protections & neverRemovable) == WorkspaceProtectionReason.None,
            RequiresForceWarning: candidate.IsProtected,
            CanOpenFolder: Directory.Exists(candidate.Workspace.Path));

        bool Has(WorkspaceProtectionReason reason) => protections.HasFlag(reason);
        void Add(BadgeVariant variant, string text) => badges.Add(new AwInspectWorkspaceBadge(text, variant));
        void AddCount(AppLangResourceKind text, int count) => Add(BadgeVariant.Warning, AppLangResources.Format(text, count));
    }

    /// <summary>Workspaces on other devices are listed for orientation; only that device can remove their files.</summary>
    private static AwInspectWorkspaceItem CreateRemoteInspectItem(Project project, ProjectWorkspace workspace)
    {
        var badges = new List<AwInspectWorkspaceBadge>();
        if (workspace.Device?.Missing == true)
        {
            badges.Add(new(AppLangResources.Get(AppLangResourceKind.WorkspaceInspectBadgeRemoteMissing), BadgeVariant.Danger));
        }
        else if (workspace.SyncState == WorkspaceSyncState.Merged)
        {
            badges.Add(new(AppLangResources.Get(AppLangResourceKind.WorkspaceInspectBadgeMerged), BadgeVariant.Success));
        }
        else if (workspace.SyncState == WorkspaceSyncState.Fetched)
        {
            badges.Add(new(AppLangResources.Get(AppLangResourceKind.WorkspaceInspectBadgeFetched), BadgeVariant.Success));
        }
        else
        {
            badges.Add(new(AppLangResources.Get(AppLangResourceKind.WorkspaceInspectBadgePendingFetch), BadgeVariant.Warning));
        }

        var idle = DateTimeOffset.UtcNow - (workspace.LastActivityAt ?? workspace.CreatedAt);
        return new AwInspectWorkspaceItem(
            WorkspaceId: workspace.Id,
            ProjectName: project.Name,
            BranchName: workspace.DisplayName,
            FolderPath: workspace.Path,
            LastActivityText: FormatLastActivity(Math.Max(0, (int)idle.TotalDays)),
            Badges: badges,
            TaskKey: workspace.Task?.Key,
            DeviceName: workspace.Device?.HostName ?? AppLangResources.Get(AppLangResourceKind.WorkspaceInspectFilterRemote),
            IsPinned: workspace.IsPinned,
            CanSelect: false,
            CanOpenFolder: false);
    }

    private static string FormatLastActivity(int inactiveDays) => inactiveDays <= 0
        ? AppLangResources.Get(AppLangResourceKind.WorkspaceInspectLastActivityToday)
        : AppLangResources.Format(AppLangResourceKind.WorkspaceInspectLastActivityDays, inactiveDays);

    private async Task<AwInspectWorkspacesOutcome> RemoveInspectedWorkspacesAsync(
        WorkspaceCleanupService cleanup,
        IReadOnlyList<AwInspectWorkspaceSelection> selections,
        CancellationToken cancellationToken)
    {
        var targets = new List<WorkspaceCleanupSelection>(selections.Count);
        foreach (var selection in selections)
        {
            if (FindInspectedWorkspace(selection.WorkspaceId) is { } found)
            {
                targets.Add(new WorkspaceCleanupSelection(found.Project, found.Workspace, selection.AllowForceRemoval));
            }
        }

        var summary = await cleanup.CleanSelectedAsync(targets, cancellationToken).ConfigureAwait(false);
        var kept = summary.Results
            .Where(static r => !r.Removed)
            .Select(static r => $"{r.Workspace.DisplayName}: {r.Error ?? AppLangResources.Get(AppLangResourceKind.WorkspaceInspectKeptProtected)}")
            .ToList();
        return new AwInspectWorkspacesOutcome(FormatCleanupSummary(summary), kept.Count > 0 ? string.Join('\n', kept) : null);
    }

    private (Project Project, ProjectWorkspace Workspace)? FindInspectedWorkspace(string workspaceId)
    {
        foreach (var project in _projects.Projects)
        {
            if (_projects.FindWorkspace(project, workspaceId) is { } workspace)
            {
                return (project, workspace);
            }
        }

        return null;
    }

    private void OnWorkspaceCleanupCompleted(object? sender, WorkspaceCleanupRunSummary summary)
    {
        if (summary.RemovedCount == 0)
        {
            return;
        }

        RunOnUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            SyncFromProjectService();
            RefreshQuickJumpSources();
            NotifyStateChanged();
            if (summary.IsAutomatic)
            {
                NoticeRaised?.Invoke(this, AppLangResources.Format(AppLangResourceKind.WorkspaceCleanupAutoToast, summary.RemovedCount));
            }
        });
    }

    private void DisposeWorkspaceCleanup()
    {
        if (_workspaceCleanup is { } cleanup)
        {
            cleanup.RunCompleted -= OnWorkspaceCleanupCompleted;
            cleanup.Dispose();
            _workspaceCleanup = null;
        }
    }

    private sealed class WorkspaceCleanupHost(AwWorkbenchRuntime runtime, PathComparer paths) : IWorkspaceCleanupHost
    {
        public Task<T> InvokeAsync<T>(Func<T> read) =>
            runtime._platformServices.Dispatcher.InvokeAsync(() => Task.FromResult(read()));

        public Task<WorkspaceUsage> InspectUsageAsync(Project project, ProjectWorkspace workspace) =>
            runtime._platformServices.Dispatcher.InvokeAsync(async () =>
            {
                var open = 0;
                var running = 0;
                var unsaved = false;
                foreach (var item in project.Items.Where(i => BelongsTo(i, workspace)).ToList())
                {
                    open++;
                    var tab = runtime.TabRegistry.Find(item.Id);
                    unsaved |= tab is not null && await tab.HasUnsavedChangesAsync().ConfigureAwait(true);
                    if (item.Kind is ProjectItemKind.Agent or ProjectItemKind.Terminal
                        && await IsRunningAsync(item, tab).ConfigureAwait(true))
                    {
                        running++;
                    }
                }

                return new WorkspaceUsage(open, running, unsaved);
            });

        public async Task PrepareRemovalAsync(Project project, ProjectWorkspace workspace, CancellationToken cancellationToken)
        {
            if (runtime.EffectiveSandboxManager is { } sandboxes
                && (workspace.Sandbox is not null || project.Sandbox is { Enabled: true, WorktreeMode: SandboxWorktreeMode.PerWorktree }))
            {
                await sandboxes.DestroyWorkspaceSandboxAsync(project, workspace, cancellationToken).ConfigureAwait(false);
            }
        }

        public async Task ForgetWorkspaceAsync(Project project, ProjectWorkspace workspace)
        {
            _ = await runtime._platformServices.Dispatcher.InvokeAsync(async () =>
            {
                await runtime.CloseProjectItemsAsync(project, i => BelongsTo(i, workspace)).ConfigureAwait(true);
                runtime._projects.RemoveWorkspace(project, workspace.Id);
                return true;
            }).ConfigureAwait(false);
            await runtime._projects.FlushAsync().ConfigureAwait(false);
        }

        private bool BelongsTo(ProjectItem item, ProjectWorkspace workspace) =>
            string.Equals(item.WorkspaceId, workspace.Id, StringComparison.Ordinal)
            || (item.Kind == ProjectItemKind.File && IsInside(item.FilePath, workspace.Path))
            || (item.Kind is ProjectItemKind.Agent or ProjectItemKind.Terminal
                && string.IsNullOrEmpty(item.WorkspaceId)
                && IsInside(item.WorkingDirectory, workspace.Path));

        // Git reports the resolved location of a worktree (on macOS /var and /tmp are links), so resolve both sides.
        private bool IsInside(string? path, string? root) =>
            !string.IsNullOrWhiteSpace(path)
            && !string.IsNullOrWhiteSpace(root)
            && paths.IsUnderOrEqual(RealPath.Resolve(root), RealPath.Resolve(path));

        private async Task<bool> IsRunningAsync(ProjectItem item, Workspace.IAwTabContent? tab)
        {
            if (runtime.ActivityService?.Of(item.Id) is ItemActivity.Working or ItemActivity.Waiting)
            {
                return true;
            }

            if (runtime.TerminalSessionRegistry?.Find(item.Id) is { } session)
            {
                return session.IsRunning;
            }

            // A tab that was never opened in this run has an unknown state, which has to protect the workspace.
            return tab is null || await tab.HasRunningChildAsync().ConfigureAwait(true);
        }
    }
}
