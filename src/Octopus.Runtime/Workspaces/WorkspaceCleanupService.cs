using Octopus.App.Activity;
using Octopus.App.Common;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Octopus.Git;
using Octopus.Storage;

namespace Octopus.App.Services.Workspaces;

/// <summary>What the open tabs of a workspace are doing right now.</summary>
public readonly record struct WorkspaceUsage(int OpenItemCount, int RunningItemCount, bool HasUnsavedEdits);

/// <summary>What the cleanup service needs from the app that shows the workspaces.</summary>
public interface IWorkspaceCleanupHost
{
    /// <summary>Runs <paramref name="read"/> where the project model may be read and changed.</summary>
    Task<T> InvokeAsync<T>(Func<T> read);

    Task<WorkspaceUsage> InspectUsageAsync(Project project, ProjectWorkspace workspace);

    /// <summary>Releases resources that keep the worktree directory busy, such as a sandbox bind mount.</summary>
    Task PrepareRemovalAsync(Project project, ProjectWorkspace workspace, CancellationToken cancellationToken);

    /// <summary>Closes the tabs of a workspace whose worktree is gone and drops it from the project.</summary>
    Task ForgetWorkspaceAsync(Project project, ProjectWorkspace workspace);
}

/// <summary>
/// Evaluates and executes automatic and manual git worktree cleanup. Every removal re-checks the workspace first:
/// pinned workspaces, running agents or terminals, unsaved editors, uncommitted changes and unpushed commits.
/// </summary>
public sealed class WorkspaceCleanupService : IDisposable
{
    private const WorkspaceProtectionReason AlwaysBlocked =
        WorkspaceProtectionReason.Pinned | WorkspaceProtectionReason.UnsavedEditorChanges;

    private readonly IProjectService _projects;
    private readonly IGitService _git;
    private readonly IGitHubTaskProvider? _tasks;
    private readonly ISettingsStore _settings;
    private readonly IItemActivityService? _activity;
    private readonly IWorkspaceCleanupHost _host;
    private readonly PathComparer _paths;
    private readonly WorkspaceCleanupOptions _options;
    private readonly TimeProvider _time;

    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly Lock _scheduleLock = new();
    private readonly CancellationTokenSource _life = new();
    private CancellationTokenSource _wake = new();
    private bool _started;
    private bool _disposed;
    private (bool Merged, bool Unchanged, bool Inactive, int Days, int IntervalMinutes, int GraceHours) _lastScheduleKey;

    public WorkspaceCleanupService(
        IProjectService projects,
        IGitService git,
        ISettingsStore settings,
        IWorkspaceCleanupHost host,
        PathComparer paths,
        IGitHubTaskProvider? tasks = null,
        IItemActivityService? activity = null,
        WorkspaceCleanupOptions? options = null)
    {
        _projects = projects;
        _git = git;
        _settings = settings;
        _host = host;
        _paths = paths;
        _tasks = tasks;
        _activity = activity;
        _options = options ?? new WorkspaceCleanupOptions();
        _time = _options.TimeProvider ?? TimeProvider.System;
    }

    /// <summary>Raised after every pass, on the thread that ran it.</summary>
    public event EventHandler<WorkspaceCleanupRunSummary>? RunCompleted;

    public WorkspaceCleanupRunSummary? LastRun { get; private set; }

    /// <summary>Starts activity tracking and the background cleanup schedule. Safe to call more than once.</summary>
    public void Start()
    {
        lock (_scheduleLock)
        {
            if (_started || _disposed) return;
            _started = true;
            _lastScheduleKey = ScheduleKeyOf(_settings.Current.WorkspaceCleanup);
            _projects.Changed += OnProjectsChanged;
            _activity?.Changed += OnItemActivityChanged;
            _settings.Changed += OnSettingsChanged;
            if (_options.AutoStart)
            {
                _ = Task.Run(RunScheduleLoopAsync);
            }
        }
    }

    /// <summary>Scans every local project's branch workspaces and computes cleanup reasons and protections.</summary>
    public async Task<IReadOnlyList<WorkspaceCleanupCandidate>> InspectAllAsync(bool fetchRemotes, CancellationToken cancellationToken = default)
    {
        var snapshots = await _host.InvokeAsync(() => _projects.Projects
            .Where(ProjectLocation.IsOnThisComputer)
            // A workspace on another computer is that computer's to clean up.
            .Select(static p => (Project: p, Workspaces: p.Workspaces.Where(static w => !w.IsOnOtherDevice()).ToList()))
            .Where(static t => t.Workspaces.Count > 0)
            .ToList()).ConfigureAwait(false);

        var cfg = _settings.Current.WorkspaceCleanup;
        var now = _time.GetUtcNow();
        var results = new List<WorkspaceCleanupCandidate>();
        var pullRequests = new Dictionary<string, IReadOnlyList<PullRequestMergeInfo>>(_paths);
        foreach (var (project, workspaces) in snapshots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await FindRepositoryAsync(project, cancellationToken).ConfigureAwait(false) is not { } repoRoot) continue;

            if (!pullRequests.TryGetValue(repoRoot, out var mergedPrs))
            {
                if (fetchRemotes)
                {
                    // Offline is fine: the checks below then work on the refs that are already here.
                    _ = await _git.FetchAsync(repoRoot, cancellationToken).ConfigureAwait(false);
                }

                mergedPrs = await ListMergedPullRequestsAsync(repoRoot, cancellationToken).ConfigureAwait(false);
                pullRequests[repoRoot] = mergedPrs;
            }

            foreach (var workspace in workspaces)
            {
                cancellationToken.ThrowIfCancellationRequested();
                results.Add(await EvaluateWorkspaceAsync(project, workspace, repoRoot, mergedPrs, now, cfg, cancellationToken).ConfigureAwait(false));
            }
        }

        return results;
    }

    /// <summary>Runs one pass with the enabled rules, re-checking protections right before each removal.</summary>
    public Task<WorkspaceCleanupRunSummary> RunAutoCleanupAsync(bool isAutomatic = false, CancellationToken cancellationToken = default) =>
        RunExclusiveAsync(async () =>
        {
            var cfg = _settings.Current.WorkspaceCleanup;
            if (!cfg.HasAutoRulesEnabled())
            {
                return new WorkspaceCleanupRunSummary(_time.GetUtcNow(), isAutomatic, 0, []);
            }

            var candidates = await InspectAllAsync(cfg.FetchBeforeCheck, cancellationToken).ConfigureAwait(false);
            var results = new List<WorkspaceCleanupRemovalResult>();
            foreach (var candidate in candidates.Where(static c => c.CanAutoClean))
            {
                cancellationToken.ThrowIfCancellationRequested();
                IReadOnlyList<PullRequestMergeInfo> mergedPrs = candidate.MergedPullRequest is { } pr ? [pr] : [];
                if (await RemoveCheckedAsync(
                        candidate.Project,
                        candidate.Workspace.Id,
                        _ => Task.FromResult(mergedPrs),
                        static fresh => fresh.CanAutoClean ? WorkspaceProtectionReason.None : fresh.Protections,
                        allowForce: false,
                        cancellationToken).ConfigureAwait(false) is { } result)
                {
                    results.Add(result);
                }
            }

            return new WorkspaceCleanupRunSummary(_time.GetUtcNow(), isAutomatic, candidates.Count, results);
        }, cancellationToken);

    /// <summary>
    /// Removes the workspaces selected in the inspection dialog. Work that appeared after the selection was made
    /// protects the workspace unless the user had already accepted the force warning for it.
    /// </summary>
    public Task<WorkspaceCleanupRunSummary> CleanSelectedAsync(
        IReadOnlyList<WorkspaceCleanupSelection> selections,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selections);
        return RunExclusiveAsync(async () =>
        {
            var results = new List<WorkspaceCleanupRemovalResult>(selections.Count);
            var pullRequests = new Dictionary<string, IReadOnlyList<PullRequestMergeInfo>>(_paths);
            foreach (var selection in selections)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (await RemoveCheckedAsync(
                        selection.Project,
                        selection.Workspace.Id,
                        async repoRoot =>
                        {
                            if (!pullRequests.TryGetValue(repoRoot, out var mergedPrs))
                            {
                                mergedPrs = await ListMergedPullRequestsAsync(repoRoot, cancellationToken).ConfigureAwait(false);
                                pullRequests[repoRoot] = mergedPrs;
                            }

                            return mergedPrs;
                        },
                        fresh => selection.AllowForceRemoval ? fresh.HardProtections & AlwaysBlocked : fresh.HardProtections,
                        selection.AllowForceRemoval,
                        cancellationToken).ConfigureAwait(false) is { } result)
                {
                    results.Add(result);
                }
            }

            return new WorkspaceCleanupRunSummary(_time.GetUtcNow(), IsAutomatic: false, selections.Count, results);
        }, cancellationToken);
    }

    public void Dispose()
    {
        lock (_scheduleLock)
        {
            if (_disposed) return;
            _disposed = true;
            if (_started)
            {
                _projects.Changed -= OnProjectsChanged;
                _activity?.Changed -= OnItemActivityChanged;
                _settings.Changed -= OnSettingsChanged;
            }

            _life.Cancel();
            _wake.Cancel();
            _life.Dispose();
            _wake.Dispose();
        }
    }

    private async Task<WorkspaceCleanupRunSummary> RunExclusiveAsync(
        Func<Task<WorkspaceCleanupRunSummary>> run,
        CancellationToken cancellationToken)
    {
        await _runGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        WorkspaceCleanupRunSummary summary;
        try
        {
            summary = await run().ConfigureAwait(false);
            LastRun = summary;
        }
        finally
        {
            _runGate.Release();
        }

        RunCompleted?.Invoke(this, summary);
        return summary;
    }

    /// <summary>Re-evaluates one workspace and removes it unless <paramref name="blockers"/> reports a protection. Null: it is no longer tracked.</summary>
    private async Task<WorkspaceCleanupRemovalResult?> RemoveCheckedAsync(
        Project project,
        string workspaceId,
        Func<string, Task<IReadOnlyList<PullRequestMergeInfo>>> mergedPullRequests,
        Func<WorkspaceCleanupCandidate, WorkspaceProtectionReason> blockers,
        bool allowForce,
        CancellationToken cancellationToken)
    {
        var workspace = await _host.InvokeAsync(() => _projects.FindWorkspace(project, workspaceId)).ConfigureAwait(false);
        if (workspace is null || workspace.IsOnOtherDevice()
            || await FindRepositoryAsync(project, cancellationToken).ConfigureAwait(false) is not { } repoRoot)
        {
            return null;
        }

        var cfg = _settings.Current.WorkspaceCleanup;
        var mergedPrs = await mergedPullRequests(repoRoot).ConfigureAwait(false);
        var fresh = await EvaluateWorkspaceAsync(project, workspace, repoRoot, mergedPrs, _time.GetUtcNow(), cfg, cancellationToken).ConfigureAwait(false);
        var blocked = blockers(fresh);
        if (blocked != WorkspaceProtectionReason.None)
        {
            return new WorkspaceCleanupRemovalResult(project, workspace, false, false, SkippedDueToProtection: true, blocked);
        }

        await _host.PrepareRemovalAsync(project, workspace, cancellationToken).ConfigureAwait(false);
        if (Directory.Exists(workspace.Path))
        {
            var force = allowForce && fresh.UncommittedChangeCount > 0;
            var removed = await _git.RemoveWorktreeAsync(repoRoot, workspace.Path, force, cancellationToken).ConfigureAwait(false);
            if (!removed.Succeeded)
            {
                return new WorkspaceCleanupRemovalResult(project, workspace, false, false, SkippedDueToProtection: false, Error: removed.Error);
            }
        }
        else
        {
            _ = await _git.PruneWorktreesAsync(repoRoot, cancellationToken).ConfigureAwait(false);
        }

        await _host.ForgetWorkspaceAsync(project, workspace).ConfigureAwait(false);
        var branchDeleted = fresh.IsMerged
            && cfg.DeleteMergedBranch
            && await DeleteMergedBranchAsync(repoRoot, workspace.Branch, cancellationToken).ConfigureAwait(false);
        return new WorkspaceCleanupRemovalResult(project, workspace, Removed: true, branchDeleted, SkippedDueToProtection: false);
    }

    private async Task<bool> DeleteMergedBranchAsync(string repoRoot, string? branch, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(branch)) return false;
        var worktrees = await _git.GetWorktreesAsync(repoRoot, cancellationToken).ConfigureAwait(false);
        if (worktrees.Any(w => !w.IsBare && !w.IsPrunable && string.Equals(w.Branch, branch, StringComparison.Ordinal))) return false;

        var deleted = await _git.DeleteBranchAsync(repoRoot, branch, force: false, cancellationToken).ConfigureAwait(false);
        if (!deleted.Succeeded)
        {
            // Git does not see a squash or rebase merge as merged; the evaluation has already proven that it is.
            deleted = await _git.DeleteBranchAsync(repoRoot, branch, force: true, cancellationToken).ConfigureAwait(false);
        }

        return deleted.Succeeded;
    }

    private async Task<string?> FindRepositoryAsync(Project project, CancellationToken cancellationToken) =>
        Directory.Exists(project.Path)
            ? await _git.FindRepositoryRootAsync(project.Path, cancellationToken).ConfigureAwait(false)
            : null;

    private async Task<IReadOnlyList<PullRequestMergeInfo>> ListMergedPullRequestsAsync(string repoRoot, CancellationToken cancellationToken)
    {
        if (_tasks is null) return [];
        try
        {
            return await _tasks.ListMergedPullRequestsAsync(repoRoot, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or TimeoutException)
        {
            // Without `gh` the merge state is judged from git alone.
            return [];
        }
    }

    private async Task<WorkspaceCleanupCandidate> EvaluateWorkspaceAsync(
        Project project,
        ProjectWorkspace workspace,
        string repoRoot,
        IReadOnlyList<PullRequestMergeInfo> mergedPrs,
        DateTimeOffset now,
        WorkspaceCleanupSettings cfg,
        CancellationToken cancellationToken)
    {
        var protections = WorkspaceProtectionReason.None;
        if (workspace.IsPinned)
        {
            protections |= WorkspaceProtectionReason.Pinned;
        }

        var usage = await _host.InspectUsageAsync(project, workspace).ConfigureAwait(false);
        if (usage.RunningItemCount > 0)
        {
            protections |= WorkspaceProtectionReason.RunningSession;
        }
        if (usage.HasUnsavedEdits)
        {
            protections |= WorkspaceProtectionReason.UnsavedEditorChanges;
        }

        var probe = await _git.ProbeWorkspaceCleanupAsync(repoRoot, workspace.Path, workspace.BaseRef, cancellationToken).ConfigureAwait(false);
        if (probe.StatusUnavailable)
        {
            protections |= WorkspaceProtectionReason.GitStatusUnavailable;
        }
        // A registered delegated path may now hold unrelated work (for example after a manual worktree move and a new
        // branch at the old path). Retain it unless the observed repository, linked worktree and branch still match.
        if (workspace.IsDelegated
            && !await DelegatedRegistrationMatchesAsync(repoRoot, workspace, cancellationToken).ConfigureAwait(false))
        {
            protections |= WorkspaceProtectionReason.DelegatedWorktreeIdentityMismatch;
        }
        if (probe.HasUncommittedChanges)
        {
            protections |= WorkspaceProtectionReason.UncommittedChanges;
        }

        var isDefaultBranch = !string.IsNullOrWhiteSpace(probe.DefaultBranch)
            && string.Equals(workspace.Branch, probe.DefaultBranch, StringComparison.Ordinal);

        var matchedPr = FindMergedPullRequest(workspace, mergedPrs);
        var prMergedComplete = matchedPr is not null
            && !probe.StatusUnavailable
            && !probe.HasUncommittedChanges
            && (SameCommitHash(probe.HeadHash, matchedPr.HeadRefOid) || probe.IsAncestorOfDefault || probe.IsMergedByCommitOrPatch);

        var fastForwardMerged = probe.IsAncestorOfDefault
            && !string.IsNullOrWhiteSpace(workspace.InitialHead)
            && !string.IsNullOrWhiteSpace(probe.HeadHash)
            && !SameCommitHash(probe.HeadHash, workspace.InitialHead);

        var isMerged = !isDefaultBranch
            && !probe.StatusUnavailable
            && (prMergedComplete || probe.IsMergedByCommitOrPatch || fastForwardMerged);

        // Unpushed commits protect the workspace unless all local commits are already present in a merged PR or remote default branch.
        if (probe.HasRemotes && probe.UnpushedCommitCount > 0 && !prMergedComplete && !probe.IsMergedIntoRemoteDefault)
        {
            protections |= WorkspaceProtectionReason.UnpushedCommits;
        }

        // A delegated worktree may live in a repository without a remote, where the ordinary unpushed check cannot see
        // its commits. Keep unmerged or unresolved work until the user handles it explicitly.
        if (workspace.IsDelegated
            && (string.IsNullOrWhiteSpace(probe.HeadHash)
                || string.IsNullOrWhiteSpace(probe.DefaultRef)
                || probe.CommitsAheadOfDefault > 0
                || probe.UnpushedCommitCount > 0))
        {
            protections |= WorkspaceProtectionReason.DelegatedWorkUnmerged;
        }

        var isUnchanged = !isDefaultBranch
            && !probe.StatusUnavailable
            && !probe.HasUncommittedChanges
            && probe.CommitsAheadOfDefault == 0
            && !isMerged;

        var lastActivity = await ComputeLastActivityAsync(workspace, probe.LastCommitDate, cancellationToken).ConfigureAwait(false);
        var age = now - lastActivity;
        var inactiveDays = age > TimeSpan.Zero ? (int)age.TotalDays : 0;
        var thresholdDays = Math.Clamp(cfg.InactiveDays, WorkspaceCleanupSettings.MinInactiveDays, WorkspaceCleanupSettings.MaxInactiveDays);
        var isInactive = !isDefaultBranch && age >= TimeSpan.FromDays(thresholdDays);

        if (cfg.UnchangedGraceHours > 0 && age < TimeSpan.FromHours(cfg.UnchangedGraceHours))
        {
            protections |= WorkspaceProtectionReason.GracePeriod;
        }

        var matchedReasons = WorkspaceCleanupReason.None;
        if (isMerged) matchedReasons |= WorkspaceCleanupReason.Merged;
        if (isUnchanged) matchedReasons |= WorkspaceCleanupReason.Unchanged;
        if (isInactive) matchedReasons |= WorkspaceCleanupReason.Inactive;

        var activeRuleMatches = WorkspaceCleanupReason.None;
        if (cfg.DeleteMerged && isMerged) activeRuleMatches |= WorkspaceCleanupReason.Merged;
        if (cfg.DeleteUnchanged && isUnchanged) activeRuleMatches |= WorkspaceCleanupReason.Unchanged;
        if (cfg.DeleteInactive && isInactive) activeRuleMatches |= WorkspaceCleanupReason.Inactive;

        return new WorkspaceCleanupCandidate(
            Project: project,
            Workspace: workspace,
            ShortPath: WorkspacePaths.FormatHomePath(workspace.Path),
            MatchedReasons: matchedReasons,
            ActiveRuleMatches: activeRuleMatches,
            Protections: protections,
            IsMerged: isMerged,
            IsUnchanged: isUnchanged,
            IsInactive: isInactive,
            InactiveDays: inactiveDays,
            LastActivityAt: lastActivity,
            UncommittedChangeCount: probe.UncommittedChangeCount,
            UnpushedCommitCount: protections.HasFlag(WorkspaceProtectionReason.UnpushedCommits) ? probe.UnpushedCommitCount : 0,
            OpenItemCount: usage.OpenItemCount,
            RunningItemCount: usage.RunningItemCount,
            MergedPullRequest: prMergedComplete ? matchedPr : null,
            DefaultBranch: probe.DefaultBranch);
    }

    private async Task<bool> DelegatedRegistrationMatchesAsync(
        string repoRoot,
        ProjectWorkspace workspace,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(workspace.Path)) return false;

        // Membership in this repository's linked-worktree list proves the observed repository and worktree; the
        // branch check then proves the registration still names the work submitted for this delegated path.
        var worktrees = await _git.GetWorktreesAsync(repoRoot, cancellationToken).ConfigureAwait(false);
        var match = worktrees.FirstOrDefault(w =>
            !w.IsMain && !w.IsBare && !w.IsPrunable && _paths.Equals(RealPath.Resolve(w.Path), RealPath.Resolve(workspace.Path)));
        if (match is null) return false;
        if (string.IsNullOrWhiteSpace(match.Branch) || string.IsNullOrWhiteSpace(workspace.Branch)) return false;
        return string.Equals(match.Branch, workspace.Branch, StringComparison.Ordinal);
    }

    private async Task<DateTimeOffset> ComputeLastActivityAsync(ProjectWorkspace workspace, DateTimeOffset? lastCommitDate, CancellationToken cancellationToken)
    {
        var latest = workspace.CreatedAt;
        if (workspace.LastActivityAt is { } recorded && recorded > latest)
        {
            latest = recorded;
        }
        if (lastCommitDate is { } committed && committed > latest)
        {
            latest = committed;
        }

        try
        {
            if (Directory.Exists(workspace.Path))
            {
                var dirWrite = new DateTimeOffset(Directory.GetLastWriteTimeUtc(workspace.Path), TimeSpan.Zero);
                if (dirWrite > latest) latest = dirWrite;

                var gitDirs = await _git.GetGitDirectoriesAsync(workspace.Path, cancellationToken).ConfigureAwait(false);
                if (gitDirs is not null)
                {
                    foreach (var file in new[] { "index", "HEAD" })
                    {
                        var path = Path.Combine(gitDirs.GitDirectory, file);
                        if (File.Exists(path))
                        {
                            var write = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
                            if (write > latest) latest = write;
                        }
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }

        return latest;
    }

    private static PullRequestMergeInfo? FindMergedPullRequest(ProjectWorkspace workspace, IReadOnlyList<PullRequestMergeInfo> mergedPrs)
    {
        if (mergedPrs.Count == 0) return null;

        // Prefer explicit PR task link match first (e.g. "PR #138").
        if (workspace.Task is { Kind: WorkspaceTaskKind.GitHubPr } task && TryParsePrNumber(task.Key, out var linkedNumber))
        {
            var byNumber = mergedPrs.FirstOrDefault(pr => pr.Number == linkedNumber);
            if (byNumber is not null) return byNumber;
        }

        if (string.IsNullOrWhiteSpace(workspace.Branch)) return null;
        return mergedPrs
            .Where(pr => string.Equals(pr.HeadBranch, workspace.Branch, StringComparison.Ordinal))
            .OrderByDescending(pr => pr.MergedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(pr => pr.Number)
            .FirstOrDefault();
    }

    private static bool TryParsePrNumber(string? key, out int number)
    {
        number = 0;
        if (string.IsNullOrWhiteSpace(key)) return false;
        var hash = key.LastIndexOf('#');
        var span = hash >= 0 ? key.AsSpan(hash + 1) : key.AsSpan();
        return int.TryParse(span.Trim(), out number) && number > 0;
    }

    private static bool SameCommitHash(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        var left = a.Trim();
        var right = b.Trim();
        return left.Equals(right, StringComparison.OrdinalIgnoreCase)
            || (left.Length >= 7 && right.Length >= 7
                && (left.StartsWith(right, StringComparison.OrdinalIgnoreCase) || right.StartsWith(left, StringComparison.OrdinalIgnoreCase)));
    }

    private async Task RunScheduleLoopAsync()
    {
        var token = _life.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var cfg = _settings.Current.WorkspaceCleanup;
                if (!cfg.HasAutoRulesEnabled())
                {
                    await WaitForSettingsAsync(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
                    continue;
                }

                // An initial delay after startup or after enabling a rule, then the configured interval.
                var delay = LastRun is null
                    ? _options.InitialDelay
                    : TimeSpan.FromMinutes(Math.Clamp(
                        cfg.CheckIntervalMinutes,
                        WorkspaceCleanupSettings.MinCheckIntervalMinutes,
                        WorkspaceCleanupSettings.MaxCheckIntervalMinutes));
                if (await WaitForSettingsAsync(delay, token).ConfigureAwait(false))
                {
                    // A rule or the interval changed: wait the full new delay before removing anything.
                    continue;
                }

                try
                {
                    _ = await RunAutoCleanupAsync(isAutomatic: true, token).ConfigureAwait(false);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
                {
                    // The next interval retries; nothing was removed without passing the checks.
                    LastRun ??= new WorkspaceCleanupRunSummary(_time.GetUtcNow(), IsAutomatic: true, 0, []);
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
        {
            // Disposed.
        }
    }

    /// <summary>Waits for <paramref name="delay"/>; true when the cleanup settings changed first.</summary>
    private async Task<bool> WaitForSettingsAsync(TimeSpan delay, CancellationToken lifeToken)
    {
        CancellationToken wakeToken;
        lock (_scheduleLock)
        {
            wakeToken = _wake.Token;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifeToken, wakeToken);
        try
        {
            await Task.Delay(delay, _time, linked.Token).ConfigureAwait(false);
            return false;
        }
        catch (OperationCanceledException) when (!lifeToken.IsCancellationRequested)
        {
            return true;
        }
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        var key = ScheduleKeyOf(_settings.Current.WorkspaceCleanup);
        lock (_scheduleLock)
        {
            if (_disposed || key == _lastScheduleKey) return;
            _lastScheduleKey = key;
            var previous = _wake;
            _wake = new CancellationTokenSource();
            previous.Cancel();
            previous.Dispose();
        }
    }

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        if (e.Project is { } project
            && e.Kind is ProjectChangeKind.Items or ProjectChangeKind.Active
            && e.Item?.WorkspaceId is { Length: > 0 } workspaceId)
        {
            _projects.TouchWorkspaceActivity(project, workspaceId, _time.GetUtcNow());
        }
    }

    private void OnItemActivityChanged(object? sender, string itemId)
    {
        if (_projects.FindProjectOf(itemId) is { } project
            && _projects.FindItem(itemId)?.WorkspaceId is { Length: > 0 } workspaceId)
        {
            _projects.TouchWorkspaceActivity(project, workspaceId, _time.GetUtcNow());
        }
    }

    private static (bool, bool, bool, int, int, int) ScheduleKeyOf(WorkspaceCleanupSettings cfg) =>
        (cfg.DeleteMerged, cfg.DeleteUnchanged, cfg.DeleteInactive, cfg.InactiveDays, cfg.CheckIntervalMinutes, cfg.UnchangedGraceHours);
}
