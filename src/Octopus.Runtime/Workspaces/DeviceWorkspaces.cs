using Octopus.App.Remote;
using Octopus.Core.Projects;
using Octopus.Git;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Runtime;

namespace Octopus.App.Services.Workspaces;

/// <summary>A branch workspace made on another computer, or why it could not be made.</summary>
public sealed record DeviceWorkspaceCreation(ProjectWorkspace? Workspace, string? Error = null);

/// <summary>What the other computer says about a branch workspace; <see cref="Ahead"/> is -1 when unknown.</summary>
public sealed record DeviceWorkspaceStatus(
    bool Reachable,
    bool Exists,
    int ChangedFiles,
    int RunningItems,
    int Ahead,
    string? Error = null,
    string? HeadSha = null,
    string? Branch = null);

/// <summary>The commits of a branch workspace on another computer, brought into a local branch.</summary>
public sealed record DeviceFetchResult(
    bool Succeeded,
    string? LocalBranch = null,
    string? HeadSha = null,
    string? DiffStat = null,
    bool Committed = false,
    int LeftUncommitted = 0,
    string? Error = null);

/// <summary>The outcome of removing a branch workspace on another computer.</summary>
public sealed record DeviceWorkspaceRemoval(
    bool Removed,
    bool Kept = false,
    bool BranchDeleted = false,
    DeviceWorkspaceStatus? Status = null,
    string? Error = null);

/// <summary>Branch workspaces of local projects whose git worktree is on another computer running Octopus.</summary>
public interface IDeviceWorkspaces
{
    /// <summary>
    /// Makes branch <paramref name="branch"/> in a new worktree on <paramref name="hostId"/>, from the commit checked out
    /// in <paramref name="baseDirectory"/> here, and records it in <paramref name="project"/>.
    /// </summary>
    Task<DeviceWorkspaceCreation> CreateDelegatedAsync(
        Project project,
        string hostId,
        string branch,
        string baseDirectory,
        string? originSession,
        string? originSessionId,
        CancellationToken cancellationToken);

    Task<DeviceWorkspaceStatus> GetStatusAsync(ProjectWorkspace workspace, CancellationToken cancellationToken);

    /// <summary>Brings the commits into <c>octopus/device/&lt;device&gt;/&lt;branch&gt;</c> here. Never merges.</summary>
    Task<DeviceFetchResult> FetchBackAsync(Project project, ProjectWorkspace workspace, bool commitDirty, CancellationToken cancellationToken);

    /// <summary>Removes the worktree there and, once it is gone, the record and its sessions here.</summary>
    Task<DeviceWorkspaceRemoval> RemoveAsync(
        Project project, ProjectWorkspace workspace, bool force, bool deleteBranch, bool forceDeleteBranch, CancellationToken cancellationToken);

    /// <summary>Drops only the record here; the other computer is not asked.</summary>
    Task ForgetAsync(Project project, ProjectWorkspace workspace);
}

/// <summary>
/// The real <see cref="IDeviceWorkspaces"/>. The device gets the repository once (a project it already has, a clone, or a
/// bundle sent from here) and afterwards only the commits it lacks, so nothing has to be pushed to the origin first.
/// </summary>
public sealed class DeviceWorkspaces(IProjectService projects, RemoteClientRuntime runtime, IGitService git) : IDeviceWorkspaces
{
    private const int MaxKnownCommits = 2000;

    public async Task<DeviceWorkspaceCreation> CreateDelegatedAsync(
        Project project,
        string hostId,
        string branch,
        string baseDirectory,
        string? originSession,
        string? originSessionId,
        CancellationToken cancellationToken)
    {
        var hostName = runtime.HostName(hostId);
        try
        {
            var baseCommit = await git.GetHeadHashAsync(baseDirectory, cancellationToken).ConfigureAwait(false);
            var repoRoot = await git.FindRepositoryRootAsync(project.Path, cancellationToken).ConfigureAwait(false);
            if (repoRoot is null || string.IsNullOrEmpty(baseCommit))
            {
                return new DeviceWorkspaceCreation(null, $"No commit is checked out in {baseDirectory}.");
            }

            var client = await ConnectAsync(hostId, cancellationToken).ConfigureAwait(false);
            if (!client.SupportsWorkspacesV2) return new DeviceWorkspaceCreation(null, OutdatedText(hostName));

            var remote = await EnsureRepositoryAsync(project, hostId, client, repoRoot, cancellationToken).ConfigureAwait(false);
            await SendMissingCommitsAsync(client, remote.Id, repoRoot, baseCommit, cancellationToken).ConfigureAwait(false);
            var created = await client.CreateWorkspaceAsync(
                new CreateWorkspaceMessage
                {
                    ProjectId = remote.Id,
                    CreateBranch = true,
                    BranchName = branch,
                    BaseRef = baseCommit,
                    BaseCommit = baseCommit,
                    OriginDevice = runtime.LocalDeviceName,
                    OriginDeviceId = runtime.LocalDeviceId,
                    OriginSession = originSession,
                    OriginSessionId = originSessionId,
                    IsDelegated = true,
                },
                cancellationToken).ConfigureAwait(false);

            var now = DateTimeOffset.UtcNow;
            var workspace = new ProjectWorkspace
            {
                Name = created.Name.Length > 0 ? created.Name : branch,
                Branch = created.Branch.Length > 0 ? created.Branch : branch,
                BaseRef = baseCommit,
                Path = created.Path,
                IsDelegated = true,
                InitialHead = baseCommit,
                OriginDeviceId = runtime.LocalDeviceId,
                OriginDeviceName = runtime.LocalDeviceName,
                OriginSessionId = originSessionId,
                OriginSessionTitle = originSession,
                SyncState = WorkspaceSyncState.Active,
                CreatedAt = now,
                LastActivityAt = now,
                Device = new WorkspaceDeviceBinding
                {
                    HostId = hostId,
                    HostName = hostName,
                    IsCloud = runtime.IsCloudHost(hostId),
                    RemoteProjectId = remote.Id,
                    RemoteWorkspaceId = created.Id,
                },
            };
            return new DeviceWorkspaceCreation(
                await HostDispatcher.InvokeAsync(() => projects.AddWorkspace(project, workspace)).ConfigureAwait(false));
        }
        catch (Exception e) when (IsDeviceFailure(e))
        {
            return new DeviceWorkspaceCreation(null, e.Message);
        }
    }

    public async Task<DeviceWorkspaceStatus> GetStatusAsync(ProjectWorkspace workspace, CancellationToken cancellationToken)
    {
        if (workspace.Device is not { } device) return new DeviceWorkspaceStatus(false, false, 0, 0, -1, "Not a workspace of another computer.");
        try
        {
            var client = await ConnectAsync(device.HostId, cancellationToken).ConfigureAwait(false);
            if (!client.SupportsWorkspacesV2) return new DeviceWorkspaceStatus(false, true, 0, 0, -1, OutdatedText(HostNameOf(device)));
            return ToStatus(await client.GetWorkspaceStatusAsync(device.RemoteProjectId, device.RemoteWorkspaceId, cancellationToken).ConfigureAwait(false));
        }
        catch (RemoteException e) when (e.Code == RemoteMethods.NotFound)
        {
            return new DeviceWorkspaceStatus(true, false, 0, 0, -1);
        }
        catch (Exception e) when (IsDeviceFailure(e))
        {
            return new DeviceWorkspaceStatus(false, true, 0, 0, -1, e.Message);
        }
    }

    public async Task<DeviceFetchResult> FetchBackAsync(
        Project project, ProjectWorkspace workspace, bool commitDirty, CancellationToken cancellationToken)
    {
        if (workspace.Device is not { } device) return new DeviceFetchResult(false, Error: "Not a workspace of another computer.");
        var hostName = HostNameOf(device);
        try
        {
            var repoRoot = await git.FindRepositoryRootAsync(project.Path, cancellationToken).ConfigureAwait(false);
            if (repoRoot is null) return new DeviceFetchResult(false, Error: "The project is not inside a git repository.");
            var client = await ConnectAsync(device.HostId, cancellationToken).ConfigureAwait(false);
            if (!client.SupportsWorkspacesV2) return new DeviceFetchResult(false, Error: OutdatedText(hostName));

            var known = (await git.GetRefTipsAsync(repoRoot, cancellationToken).ConfigureAwait(false))
                .Select(static t => t.Sha).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxKnownCommits).ToList();
            var export = await client.ExportWorkspaceAsync(
                new WorkspaceExportRequestMessage
                {
                    ProjectId = device.RemoteProjectId,
                    WorkspaceId = device.RemoteWorkspaceId,
                    CommitDirty = commitDirty,
                    CommitMessage = $"WIP: {workspace.DisplayName} on {hostName}",
                    Known = known,
                },
                cancellationToken).ConfigureAwait(false);

            var localBranch = LocalBranchFor(hostName, export.Branch);
            var stored = await StoreExportAsync(client, repoRoot, export, "refs/heads/" + localBranch, cancellationToken).ConfigureAwait(false);
            if (!stored.Succeeded) return new DeviceFetchResult(false, Error: stored.Error ?? "git could not store the fetched commits.");

            await HostDispatcher.InvokeAsync(
                () =>
                {
                    workspace.SyncState = WorkspaceSyncState.Fetched;
                    workspace.FetchedLocalBranch = localBranch;
                    workspace.FetchedHeadSha = export.HeadSha;
                    projects.UpdateWorkspace(project, workspace);
                },
                cancellationToken).ConfigureAwait(false);
            try
            {
                await client.MarkWorkspaceFetchedAsync(device.RemoteProjectId, device.RemoteWorkspaceId, export.HeadSha, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (IsDeviceFailure(e))
            {
                // Only tells the device its cleanup may go ahead. The commits are here; without the mark it keeps the worktree longer.
            }

            return new DeviceFetchResult(true, localBranch, export.HeadSha, export.DiffStat, export.Committed, export.ChangedFiles);
        }
        catch (Exception e) when (IsDeviceFailure(e))
        {
            return new DeviceFetchResult(false, Error: e.Message);
        }
    }

    public async Task<DeviceWorkspaceRemoval> RemoveAsync(
        Project project, ProjectWorkspace workspace, bool force, bool deleteBranch, bool forceDeleteBranch, CancellationToken cancellationToken)
    {
        if (workspace.Device is not { } device) return new DeviceWorkspaceRemoval(false, Error: "Not a workspace of another computer.");
        RemoveWorkspaceResultMessage result;
        try
        {
            var client = await ConnectAsync(device.HostId, cancellationToken).ConfigureAwait(false);
            if (!client.SupportsWorkspacesV2) return new DeviceWorkspaceRemoval(false, Error: OutdatedText(HostNameOf(device)));
            result = await client.RemoveWorkspaceAsync(
                new RemoveWorkspaceMessage
                {
                    ProjectId = device.RemoteProjectId,
                    WorkspaceId = device.RemoteWorkspaceId,
                    Force = force,
                    DeleteBranch = deleteBranch,
                    ForceDeleteBranch = forceDeleteBranch,
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (RemoteException e) when (e.Code == RemoteMethods.NotFound)
        {
            // Already gone there: only the record here is left.
            await ForgetAsync(project, workspace).ConfigureAwait(false);
            return new DeviceWorkspaceRemoval(true);
        }
        catch (Exception e) when (IsDeviceFailure(e))
        {
            return new DeviceWorkspaceRemoval(false, Error: e.Message);
        }

        var status = result.Status is { } s ? ToStatus(s) : null;
        if (!result.Removed) return new DeviceWorkspaceRemoval(false, Kept: true, Status: status);
        await ForgetAsync(project, workspace).ConfigureAwait(false);
        return new DeviceWorkspaceRemoval(true, BranchDeleted: result.BranchDeleted, Status: status);
    }

    public Task ForgetAsync(Project project, ProjectWorkspace workspace) => HostDispatcher.InvokeAsync(() =>
    {
        foreach (var itemId in project.Items.Where(i => i.WorkspaceId == workspace.Id).Select(static i => i.Id).ToList())
        {
            projects.RemoveItem(itemId);
        }
        projects.RemoveWorkspace(project, workspace.Id);
    });

    /// <summary>The local branch the work of a device is fetched into.</summary>
    internal static string LocalBranchFor(string hostName, string remoteBranch)
    {
        var chars = hostName.Trim().ToLowerInvariant().Select(static c => char.IsLetterOrDigit(c) ? c : '-').ToArray();
        var slug = string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return $"octopus/device/{(slug.Length == 0 ? "device" : slug)}/{remoteBranch}";
    }

    private static async Task<GitCommandResult> StoreBundleAsync(
        IGitService git, RemoteHostClient client, string repoRoot, string uploadId, string localRef, CancellationToken cancellationToken)
    {
        var bundle = NewBundlePath();
        try
        {
            await using (var file = new FileStream(bundle, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await client.DownloadBundleAsync(uploadId, file, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            return await git.FetchBundleRefAsync(repoRoot, bundle, "HEAD", localRef, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            TryDelete(bundle);
        }
    }

    private Task<GitCommandResult> StoreExportAsync(
        RemoteHostClient client, string repoRoot, WorkspaceExportMessage export, string localRef, CancellationToken cancellationToken) =>
        export.UploadId is { Length: > 0 } uploadId
            ? StoreBundleAsync(git, client, repoRoot, uploadId, localRef, cancellationToken)
            // Every commit is here already: the branch only has to point at the device's head.
            : git.UpdateRefAsync(repoRoot, localRef, export.HeadSha, cancellationToken);

    /// <summary>
    /// The project on the device that holds the same repository: the remembered one, else one with the same origin, else a
    /// clone made with the device's own credentials, else a copy sent from here.
    /// </summary>
    private async Task<ProjectMessage> EnsureRepositoryAsync(
        Project project, string hostId, RemoteHostClient client, string repoRoot, CancellationToken cancellationToken)
    {
        var hostProjects = await client.ListProjectsAsync(cancellationToken).ConfigureAwait(false);
        var bound = await HostDispatcher.InvokeAsync(() => projects.FindDeviceRepo(project, hostId)).ConfigureAwait(false);
        if (bound is not null && hostProjects.FirstOrDefault(p => p.Id == bound.RemoteProjectId) is { } remembered) return remembered;

        var originUrl = RepoIdentity.ReadOriginUrl(repoRoot);
        if (RepoIdentity.Normalize(originUrl) is { } key)
        {
            // A project at the repository's root wins over one in a subfolder of it.
            var match = hostProjects.Where(p => string.Equals(p.RepoKey, key, StringComparison.Ordinal)).MinBy(static p => p.Path.Length);
            if (match is not null) return await BindAsync(match, "origin").ConfigureAwait(false);
            try
            {
                var cloned = await client.CloneRepositoryAsync(new RepoCloneMessage { Url = originUrl!, Name = project.Name }, cancellationToken).ConfigureAwait(false);
                return await BindAsync(cloned, "cloned").ConfigureAwait(false);
            }
            catch (RemoteException e) when (e.Code == RemoteMethods.GitFailed)
            {
                // The device cannot reach the origin or has no credentials for it: send the repository from here instead.
            }
        }

        var bundle = await WriteBundleAsync(repoRoot, ["--branches", "--tags"], [], cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The repository has no commits to send.");
        try
        {
            var upload = await client.UploadBundleAsync(bundle, cancellationToken: cancellationToken).ConfigureAwait(false);
            var seeded = await client.ImportBundleAsync(
                new RepoImportBundleMessage { UploadId = upload, CloneAs = project.Name, OriginUrl = originUrl }, cancellationToken).ConfigureAwait(false);
            var made = seeded.Project ?? throw new RemoteException(RemoteProtocol.InternalError, "The device did not say which project it made.");
            return await BindAsync(made, "seeded").ConfigureAwait(false);
        }
        finally
        {
            TryDelete(bundle);
        }

        async Task<ProjectMessage> BindAsync(ProjectMessage remote, string matchedBy)
        {
            await HostDispatcher.InvokeAsync(
                () => projects.SetDeviceRepo(project, new DeviceRepoBinding
                {
                    HostId = hostId,
                    RemoteProjectId = remote.Id,
                    RemotePath = remote.Path,
                    MatchedBy = matchedBy,
                }),
                cancellationToken).ConfigureAwait(false);
            return remote;
        }
    }

    private async Task SendMissingCommitsAsync(
        RemoteHostClient client, string remoteProjectId, string repoRoot, string commit, CancellationToken cancellationToken)
    {
        var deviceTips = await client.GetRepositoryRefsAsync(remoteProjectId, cancellationToken).ConfigureAwait(false);
        if (deviceTips.Any(t => string.Equals(t.Sha, commit, StringComparison.OrdinalIgnoreCase))) return;

        // Only tips this repository knows can bound the bundle; the rest are the device's own work.
        var known = new List<string>();
        foreach (var sha in deviceTips.Select(static t => t.Sha).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxKnownCommits))
        {
            if (await git.HasCommitAsync(repoRoot, sha, cancellationToken).ConfigureAwait(false)) known.Add(sha);
        }

        // git bundle takes refs, not commits: a temporary ref carries this one.
        var carrier = GitService.OutgoingRefPrefix + Guid.NewGuid().ToString("N");
        var made = await git.UpdateRefAsync(repoRoot, carrier, commit, cancellationToken).ConfigureAwait(false);
        if (!made.Succeeded) throw new InvalidOperationException(made.Error ?? "git update-ref failed.");
        string? bundle;
        try
        {
            bundle = await WriteBundleAsync(repoRoot, [carrier], known, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _ = await git.DeleteRefAsync(repoRoot, carrier, CancellationToken.None).ConfigureAwait(false);
        }

        if (bundle is null) return;
        try
        {
            var upload = await client.UploadBundleAsync(bundle, cancellationToken: cancellationToken).ConfigureAwait(false);
            _ = await client.ImportBundleAsync(new RepoImportBundleMessage { ProjectId = remoteProjectId, UploadId = upload }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            TryDelete(bundle);
        }
    }

    /// <summary>A bundle in the temporary folder, or null when there is nothing to send.</summary>
    private async Task<string?> WriteBundleAsync(
        string repoRoot, IReadOnlyList<string> refs, IReadOnlyList<string> exclude, CancellationToken cancellationToken)
    {
        var path = NewBundlePath();
        var result = await git.CreateBundleAsync(repoRoot, path, refs, exclude, cancellationToken).ConfigureAwait(false);
        if (result is { Succeeded: true, Written: true }) return path;
        TryDelete(path);
        return result.Succeeded ? null : throw new InvalidOperationException(result.Error ?? "git bundle create failed.");
    }

    private Task<RemoteHostClient> ConnectAsync(string hostId, CancellationToken cancellationToken) =>
        runtime.ClientOf(hostId) is { } live
            ? Task.FromResult(live)
            : runtime.Hosts.Find(hostId) is not null
                ? runtime.ConnectAsync(hostId).WaitAsync(cancellationToken)
                : runtime.ConnectCloudAsync(hostId, cancellationToken);

    private string HostNameOf(WorkspaceDeviceBinding device) =>
        string.IsNullOrWhiteSpace(device.HostName) ? runtime.HostName(device.HostId) : device.HostName;

    private static DeviceWorkspaceStatus ToStatus(WorkspaceStatusMessage status) =>
        new(true, status.Exists, status.ChangedFiles, status.RunningItems, status.Ahead, HeadSha: status.HeadSha, Branch: status.Branch);

    private static string OutdatedText(string hostName) => $"Octopus on \"{hostName}\" is too old for branch workspaces. Update it first.";

    private static bool IsDeviceFailure(Exception e) => e is IOException or RemoteException or ObjectDisposedException
        or InvalidOperationException or InvalidDataException or UnauthorizedAccessException or TimeoutException or HandshakeException;

    private static string NewBundlePath() => Path.Combine(Path.GetTempPath(), "octopus-bundle-" + Guid.NewGuid().ToString("N") + ".bundle");

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The system empties its temporary folder.
        }
    }
}
