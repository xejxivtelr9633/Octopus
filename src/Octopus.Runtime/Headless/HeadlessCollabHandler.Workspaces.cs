using System.Text.Json.Nodes;
using Octopus.App.Services.Workspaces;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Git;
using Octopus.Platform;

namespace Octopus.Runtime.Headless;

/// <summary>Isolation of delegated tasks: the git worktrees they work in, here and on other computers, and the tools that look after them.</summary>
public sealed partial class HeadlessCollabHandler
{
    private readonly IGitService? _git;
    private readonly IAppPaths? _paths;
    private readonly IDeviceWorkspaces? _deviceWorkspaces;

    private static string NewId(string prefix) => $"{prefix}_{Guid.NewGuid():N}"[..16];

    private static string IsolationKey(CollabIsolationMode isolation) => isolation switch
    {
        CollabIsolationMode.Worktree => "worktree",
        CollabIsolationMode.ReadOnly => "read_only",
        _ => "shared",
    };

    /// <summary>Null when nothing was asked for; false when the value is not one we know.</summary>
    private static bool TryParseIsolation(string? value, out CollabIsolationMode? isolation)
    {
        isolation = value?.ToLowerInvariant() switch
        {
            "shared" => CollabIsolationMode.Shared,
            "worktree" => CollabIsolationMode.Worktree,
            "read_only" or "readonly" or "read-only" or "plan" => CollabIsolationMode.ReadOnly,
            _ => null,
        };
        return value is null || isolation is not null;
    }

    private static string DescribeIsolation(CollabIsolationMode isolation, ProjectWorkspace? worktree) => isolation switch
    {
        CollabIsolationMode.Worktree when worktree is not null =>
            $"\n\n(You work in your own git worktree {worktree.Path} on branch {worktree.Branch}. Commit your work on that branch; nothing is merged automatically.)",
        CollabIsolationMode.ReadOnly => "\n\n(This task is read-only: inspect and report, do not change any file.)",
        _ => "",
    };

    private static string BranchFor(string agentId) => $"collab/{agentId.ToLowerInvariant()}-{Guid.NewGuid().ToString("N")[..6]}";

    /// <summary>The folder whose checked-out commit a delegate's worktree starts from.</summary>
    private static string BaseDirectoryOf(Project project, ProjectItem? caller) =>
        ExecutionTargets.FindWorkspace(project, caller?.WorkspaceId)?.Path is { Length: > 0 } workspacePath ? workspacePath
            : !string.IsNullOrWhiteSpace(caller?.WorkingDirectory) ? caller.WorkingDirectory
            : project.Path;

    private async Task<(ProjectWorkspace? Workspace, string? Error)> CreateLocalWorktreeAsync(
        Project project, ProjectItem? caller, string agentId, CancellationToken ct)
    {
        if (_git is null || _paths is null) return (null, "git is not available here");
        if (!ProjectLocation.IsOnThisComputer(project)) return (null, "the project is on another computer");

        var repoRoot = await _git.FindRepositoryRootAsync(project.Path, ct).ConfigureAwait(false);
        if (repoRoot is null) return (null, "the project is not inside a git repository");
        var head = await _git.GetHeadHashAsync(BaseDirectoryOf(project, caller), ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(head)) return (null, "the repository has no commit yet");

        var root = !string.IsNullOrWhiteSpace(_settings.Current.Workspaces.RootDirectory)
            && WorkspacePaths.TryResolveRootDirectory(_settings.Current.Workspaces.RootDirectory, null, out var custom)
                ? custom
                : Path.Combine(_paths.DataDirectory, "workspaces");
        var branch = BranchFor(agentId);
        try
        {
            var path = WorkspacePaths.BuildWorkspacePath(project.Name, project.Path, branch, rootDirectory: root);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var added = await _git.AddWorktreeAsync(repoRoot, path, branch, baseRef: head, createBranch: true, isRemote: false, cancellationToken: ct).ConfigureAwait(false);
            if (!added.Succeeded) return (null, added.Error ?? "git worktree add failed");
            var workspace = new ProjectWorkspace
            {
                Name = branch,
                Branch = branch,
                BaseRef = head,
                Path = path,
                InitialHead = head,
                IsDelegated = true,
            };
            await HostDispatcher.InvokeAsync(() => workspace = _projects.AddWorkspace(project, workspace), CancellationToken.None).ConfigureAwait(false);
            return (workspace, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return (null, e.Message);
        }
    }

    /// <summary>Takes back a worktree whose session never got its task. Git keeps it if there are files in it after all.</summary>
    private async Task DiscardUnusedWorktreeAsync(Project project, ProjectItem item, ProjectWorkspace worktree)
    {
        await ReleaseSessionAsync(item.Id).ConfigureAwait(false);
        var repoRoot = await _git!.FindRepositoryRootAsync(project.Path, CancellationToken.None).ConfigureAwait(false) ?? project.Path;
        var removed = await _git.RemoveWorktreeAsync(repoRoot, worktree.Path, force: false, CancellationToken.None).ConfigureAwait(false);
        if (!removed.Succeeded) return;
        _ = await _git.DeleteBranchAsync(repoRoot, worktree.Branch, force: false, CancellationToken.None).ConfigureAwait(false);
        await DropWorkspaceAsync(project, worktree.Id, [item.Id]).ConfigureAwait(false);
    }

    private Task DropWorkspaceAsync(Project project, string workspaceId, IReadOnlyList<string> itemIds) => HostDispatcher.InvokeAsync(
        () =>
        {
            foreach (var itemId in itemIds) _projects.RemoveItem(itemId);
            _projects.RemoveWorkspace(project, workspaceId);
        },
        CancellationToken.None);

    private async Task ReleaseSessionAsync(string itemId)
    {
        if (_sessions()?.CaptureForRelease(itemId) is { } release) await release().ConfigureAwait(false);
    }

    /* ==================== workspace_status / fetch_workspace / remove_workspace ==================== */

    /// <summary>
    /// The worktree the caller asks about. Only the session that delegated it (or one further up) may look after it, and
    /// never the one that is working in it.
    /// </summary>
    private (Project Project, ProjectWorkspace Workspace, string? TaskId)? FindDelegatedWorkspace(string callerItemId, JsonObject? args, out string error)
    {
        var workspaceId = Str(args, "workspace_id");
        var taskId = Str(args, "task_id");
        error = "Pass the task_id or workspace_id that delegate_task returned.";
        if (workspaceId is null && taskId is null) return null;

        error = "No worktree of a task you delegated matches.";
        if (_projects.FindProjectOf(callerItemId) is not { } project) return null;
        var ownsByTask = false;
        lock (_gate)
        {
            var task = taskId is not null
                ? _tasks.GetValueOrDefault(taskId)
                : _tasks.Values.FirstOrDefault(t => t.WorkspaceId == workspaceId);
            if (task is not null && task.CallerItemId == callerItemId && (workspaceId is null || task.WorkspaceId == workspaceId))
            {
                ownsByTask = true;
                workspaceId = task.WorkspaceId;
                taskId = task.TaskId;
            }
        }

        if (workspaceId is null || _projects.FindWorkspace(project, workspaceId) is not { IsDelegated: true } workspace) return null;
        if (_projects.FindItem(callerItemId)?.WorkspaceId == workspace.Id) return null;
        var owns = ownsByTask
            || workspace.OriginSessionId == callerItemId
            || project.Items.Any(i => i.WorkspaceId == workspace.Id && IsAncestor(project, callerItemId, i));
        return owns ? (project, workspace, taskId) : null;
    }

    private static bool IsAncestor(Project project, string ancestorId, ProjectItem item)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var parent = item.ParentItemId; parent is not null && seen.Add(parent);
            parent = project.Items.FirstOrDefault(i => i.Id == parent)?.ParentItemId)
        {
            if (parent == ancestorId) return true;
        }
        return false;
    }

    private async Task<DeviceWorkspaceStatus> StatusOfAsync(Project project, ProjectWorkspace workspace, CancellationToken ct)
    {
        if (workspace.IsOnOtherDevice())
        {
            return _deviceWorkspaces is null
                ? new DeviceWorkspaceStatus(false, true, 0, 0, -1, "Other computers are not available here.")
                : await _deviceWorkspaces.GetStatusAsync(workspace, ct).ConfigureAwait(false);
        }

        var running = project.Items.Count(i => i.WorkspaceId == workspace.Id && _sessions()?.FindCollabBridge(i.Id)?.IsBusy == true);
        if (!Directory.Exists(workspace.Path) || _git is null) return new DeviceWorkspaceStatus(true, false, 0, running, -1);
        var status = await _git.GetStatusAsync(workspace.Path, ct).ConfigureAwait(false);
        if (status is null) return new DeviceWorkspaceStatus(false, true, 0, running, -1, "git could not read the worktree.");
        return new DeviceWorkspaceStatus(
            true,
            true,
            status.Changes.Select(static c => c.Path).Distinct(StringComparer.Ordinal).Count(),
            running,
            status.Upstream is { Length: > 0 } ? status.Ahead : -1,
            HeadSha: await _git.GetHeadHashAsync(workspace.Path, ct).ConfigureAwait(false),
            Branch: status.Branch);
    }

    /// <summary>True when everything committed in the worktree can also be reached from this computer's repository.</summary>
    private async Task<bool> IsHeadHereAsync(Project project, ProjectWorkspace workspace, string? headSha, CancellationToken ct)
    {
        if (!workspace.IsOnOtherDevice() || string.Equals(headSha, workspace.InitialHead, StringComparison.OrdinalIgnoreCase)) return true;
        if (string.IsNullOrEmpty(headSha) || _git is null
            || await _git.FindRepositoryRootAsync(project.Path, ct).ConfigureAwait(false) is not { } repoRoot)
        {
            return false;
        }

        var tips = await _git.GetRefTipsAsync(repoRoot, ct).ConfigureAwait(false);
        return tips.Any(t => string.Equals(t.Sha, headSha, StringComparison.OrdinalIgnoreCase));
    }

    private static JsonObject DescribeWorkspace(ProjectWorkspace workspace, string? taskId)
    {
        var result = new JsonObject { ["workspace_id"] = workspace.Id };
        if (taskId is not null) result["task_id"] = taskId;
        result["location"] = workspace.IsOnOtherDevice() ? "device" : "local";
        if (workspace.Device is { } device)
        {
            result["device_id"] = device.HostId;
            result["host"] = device.HostName;
        }
        result["branch"] = workspace.Branch;
        result["working_directory"] = workspace.Path;
        result["base_commit"] = workspace.InitialHead;
        return result;
    }

    private async Task<JsonObject> HandleWorkspaceStatusAsync(string callerItemId, JsonObject? args, CancellationToken ct)
    {
        if (FindDelegatedWorkspace(callerItemId, args, out var error) is not var (project, workspace, taskId)) return Error(error);
        var status = await StatusOfAsync(project, workspace, ct).ConfigureAwait(false);
        var result = DescribeWorkspace(workspace, taskId);
        result["reachable"] = status.Reachable;
        result["exists"] = status.Exists;
        result["running_items"] = status.RunningItems;
        if (status.Reachable && status.Exists)
        {
            result["head_sha"] = status.HeadSha;
            result["changed_files"] = status.ChangedFiles;
            result["is_head_fetched_locally"] = await IsHeadHereAsync(project, workspace, status.HeadSha, ct).ConfigureAwait(false);
        }
        if (status.Ahead >= 0) result["ahead"] = status.Ahead;
        if (workspace.FetchedLocalBranch is { } fetched) result["local_branch"] = fetched;
        if (status.Error is not null) result["error"] = status.Error;
        return Ok(result);
    }

    private async Task<JsonObject> HandleFetchWorkspaceAsync(string callerItemId, JsonObject? args, CancellationToken ct)
    {
        if (FindDelegatedWorkspace(callerItemId, args, out var error) is not var (project, workspace, taskId)) return Error(error);
        var result = DescribeWorkspace(workspace, taskId);
        if (!workspace.IsOnOtherDevice())
        {
            result["fetched"] = true;
            result["local_branch"] = workspace.Branch;
            result["note"] = "The branch is already on this computer.";
            return Ok(result);
        }

        if (_deviceWorkspaces is null) return Error("Other computers are not available here.");
        var fetched = await _deviceWorkspaces.FetchBackAsync(project, workspace, Flag(args, "commit_dirty") ?? false, ct).ConfigureAwait(false);
        if (!fetched.Succeeded) return Error($"Could not fetch the work: {fetched.Error}");
        result["fetched"] = true;
        result["local_branch"] = fetched.LocalBranch;
        result["head_sha"] = fetched.HeadSha;
        result["diff_stat"] = fetched.DiffStat;
        result["committed_dirty"] = fetched.Committed;
        result["left_uncommitted"] = fetched.LeftUncommitted;
        result["note"] = fetched.LeftUncommitted > 0
            ? "Uncommitted files stayed on the other computer; pass commit_dirty=true to include them. Nothing was merged."
            : "Nothing was merged into your branch.";
        return Ok(result);
    }

    private async Task<JsonObject> HandleRemoveWorkspaceAsync(string callerItemId, JsonObject? args, CancellationToken ct)
    {
        if (FindDelegatedWorkspace(callerItemId, args, out var error) is not var (project, workspace, taskId)) return Error(error);
        var force = Flag(args, "force") ?? false;
        var deleteBranch = Flag(args, "delete_branch") ?? false;
        var status = await StatusOfAsync(project, workspace, ct).ConfigureAwait(false);
        if (!status.Reachable) return Error($"The worktree cannot be checked right now, so it was kept: {status.Error}");

        var isHeadHere = !status.Exists || await IsHeadHereAsync(project, workspace, status.HeadSha, ct).ConfigureAwait(false);
        var keep = force || !status.Exists ? null
            : status.RunningItems > 0 ? "running_sessions"
            : status.ChangedFiles > 0 ? "uncommitted_changes"
            : !isHeadHere ? "unfetched_commits"
            : null;
        var result = DescribeWorkspace(workspace, taskId);
        if (keep is not null)
        {
            result["removed"] = false;
            result["reason"] = keep;
            result["changed_files"] = status.ChangedFiles;
            result["running_items"] = status.RunningItems;
            result["head_sha"] = status.HeadSha;
            return Ok(result);
        }

        if (workspace.IsOnOtherDevice())
        {
            // Its branch is merged here, never there, so git on the device would always call it unmerged.
            var removal = await _deviceWorkspaces!.RemoveAsync(
                project, workspace, force, deleteBranch, forceDeleteBranch: deleteBranch && (force || isHeadHere), ct).ConfigureAwait(false);
            if (!removal.Removed) return Error(removal.Error ?? "The other computer kept the worktree because it is in use or has uncommitted files.");
            result["branch_deleted"] = removal.BranchDeleted;
        }
        else
        {
            var itemIds = project.Items.Where(i => i.WorkspaceId == workspace.Id).Select(static i => i.Id).ToList();
            foreach (var itemId in itemIds) await ReleaseSessionAsync(itemId).ConfigureAwait(false);
            var repoRoot = await _git!.FindRepositoryRootAsync(project.Path, ct).ConfigureAwait(false) ?? project.Path;
            if (status.Exists)
            {
                var removed = await _git.RemoveWorktreeAsync(repoRoot, workspace.Path, force, ct).ConfigureAwait(false);
                if (!removed.Succeeded) return Error($"git kept the worktree: {removed.Error}");
            }

            // Without force git refuses to delete a branch that is not merged.
            result["branch_deleted"] = deleteBranch
                && (await _git.DeleteBranchAsync(repoRoot, workspace.Branch, force, ct).ConfigureAwait(false)).Succeeded;
            await DropWorkspaceAsync(project, workspace.Id, itemIds).ConfigureAwait(false);
        }

        result["removed"] = true;
        return Ok(result);
    }

    private static bool? Flag(JsonObject? args, string key) =>
        args?[key] is not JsonValue value ? null
        : value.TryGetValue<bool>(out var flag) ? flag
        : value.TryGetValue<string>(out var text) && bool.TryParse(text, out var parsed) ? parsed
        : null;
}
