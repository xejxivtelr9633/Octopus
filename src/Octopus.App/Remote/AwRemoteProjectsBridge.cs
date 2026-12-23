using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.Common.Icons;
using Octopus.App.Explorer;
using Octopus.App.Files.Live;
using Octopus.App.Platform;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Terminals;
using Octopus.Git;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;
using Octopus.Runtime.Remote;
using Octopus.Terminal;

namespace Octopus.App.Remote;

/// <summary>
/// Live bridge for remote client mode over <see cref="RemoteClientRuntime"/>:
/// connects to paired remote desktops and Octopus Cloud hosts, mirrors their project lists and items into
/// <see cref="IProjectService"/>, populates the remote Explorer file tree, attaches
/// <see cref="AwRemoteFileWatchBridge"/> for debounced remote FS change pushes, and hosts live
/// <see cref="AwRemoteAgentGuiTabView"/> sessions streaming <see cref="RemoteHostClient.AcpUpdated"/> deltas.
/// </summary>
public sealed class AwRemoteProjectsBridge : IDisposable
{
    private readonly RemoteClientRuntime _clientRuntime;
    private readonly IProjectService _projects;
    private readonly AwExplorerPanelState _explorerState;
    private readonly AwRemoteFileWatchBridge? _fileWatchBridge;
    private readonly AwUiDispatcher? _dispatcher;
    private readonly IAgentCatalog? _agentCatalog;
    private readonly IItemActivityService? _activityService;

    private readonly ConcurrentDictionary<string, AttachedHostClient> _attachedHosts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RemoteGitService> _remoteGitServices = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string HostId, string ItemId), RemoteAgentSessionEntry> _remoteSessions = new();
    private readonly Dictionary<string, string?> _customTitles = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _disposeCts = new();
    private long _remoteExplorerGeneration;
    private bool _applying;
    private bool _disposed;

    public AwRemoteProjectsBridge(
        RemoteClientRuntime clientRuntime,
        IProjectService projects,
        AwExplorerPanelState explorerState,
        AwRemoteFileWatchBridge? fileWatchBridge = null,
        AwUiDispatcher? dispatcher = null,
        IAgentCatalog? agentCatalog = null,
        IItemActivityService? activityService = null)
    {
        _clientRuntime = clientRuntime ?? throw new ArgumentNullException(nameof(clientRuntime));
        _projects = projects ?? throw new ArgumentNullException(nameof(projects));
        _explorerState = explorerState ?? throw new ArgumentNullException(nameof(explorerState));
        _fileWatchBridge = fileWatchBridge;
        _dispatcher = dispatcher;
        _agentCatalog = agentCatalog;
        _activityService = activityService;
        _projects.Changed += OnProjectsChanged;
    }

    /// <summary>Raised whenever remote host projects, files, or session connection states change.</summary>
    public event EventHandler? Changed;

    /// <summary>
    /// Connects to <paramref name="hostId"/> (using cloud auto-trust when <paramref name="isCloud"/> is true),
    /// attaches <see cref="AwRemoteFileWatchBridge"/>, syncs the host's projects and items, and refreshes the
    /// remote Explorer tree if an active project lives on <paramref name="hostId"/>.
    /// </summary>
    public async Task<bool> ConnectAndSyncDeviceAsync(
        string hostId,
        bool isCloud = false,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId))
        {
            return false;
        }

        var normalizedHostId = hostId.Trim();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
        var ct = linked.Token;

        try
        {
            var client = await EnsureConnectedClientAsync(normalizedHostId, isCloud, ct).ConfigureAwait(false);
            if (client is null)
            {
                return false;
            }

            EnsureClientAttached(normalizedHostId, client);
            await ImportHostProjectsCoreAsync(normalizedHostId, client, ct).ConfigureAwait(false);

            var current = _projects.Current;
            if (current is not null
                && string.Equals(current.RemoteHost, normalizedHostId, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(current.Path))
            {
                await RefreshRemoteExplorerAsync(normalizedHostId, current.Path, ct).ConfigureAwait(false);
            }

            NotifyChanged();
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Fetches the remote host's projects and groups and reconciles them into <see cref="IProjectService"/>.</summary>
    public async Task<RemoteHostSyncResult?> ImportHostProjectsAsync(
        string hostId,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId))
        {
            return null;
        }

        var normalizedHostId = hostId.Trim();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
        var ct = linked.Token;

        var client = await EnsureConnectedClientAsync(
            normalizedHostId,
            isCloud: _clientRuntime.IsCloudHost(normalizedHostId),
            ct).ConfigureAwait(false);
        if (client is null)
        {
            return null;
        }

        EnsureClientAttached(normalizedHostId, client);
        var result = await ImportHostProjectsCoreAsync(normalizedHostId, client, ct).ConfigureAwait(false);
        NotifyChanged();
        return result;
    }

    /// <summary>Lists directory entries on a connected remote host.</summary>
    public async Task<IReadOnlyList<FileEntryMessage>> ListFilesAsync(
        string hostId,
        string remotePath,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId) || string.IsNullOrWhiteSpace(remotePath))
        {
            return [];
        }

        var normalizedHostId = hostId.Trim();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
        var ct = linked.Token;

        var client = await EnsureConnectedClientAsync(
            normalizedHostId,
            isCloud: _clientRuntime.IsCloudHost(normalizedHostId),
            ct).ConfigureAwait(false);
        if (client is null)
        {
            return [];
        }

        EnsureClientAttached(normalizedHostId, client);
        return await client.ListFolderAsync(remotePath, ct).ConfigureAwait(false);
    }

    /// <summary>Returns a cached <see cref="RemoteGitService"/> executing Git commands on <paramref name="hostId"/>.</summary>
    public IGitService GetGitService(string hostId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostId);
        var normalized = hostId.Trim();
        return _remoteGitServices.GetOrAdd(normalized, id => new RemoteGitService(_clientRuntime, id));
    }

    /// <summary>Reads raw bytes of a file on <paramref name="hostId"/>.</summary>
    public async Task<byte[]?> ReadFileBytesAsync(
        string hostId,
        string remotePath,
        long maxBytes = 20 * 1024 * 1024,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId) || string.IsNullOrWhiteSpace(remotePath))
        {
            return null;
        }

        var normalizedHostId = hostId.Trim();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
        var ct = linked.Token;

        var client = await EnsureConnectedClientAsync(
            normalizedHostId,
            isCloud: _clientRuntime.IsCloudHost(normalizedHostId),
            ct).ConfigureAwait(false);
        if (client is null)
        {
            return null;
        }

        EnsureClientAttached(normalizedHostId, client);
        return await client.ReadFileAsync(remotePath, maxBytes, ct).ConfigureAwait(false);
    }

    /// <summary>Reads UTF-8 text of a file on <paramref name="hostId"/>.</summary>
    public async Task<string?> ReadFileTextAsync(
        string hostId,
        string remotePath,
        long maxBytes = 4 * 1024 * 1024,
        CancellationToken cancellationToken = default)
    {
        var bytes = await ReadFileBytesAsync(hostId, remotePath, maxBytes, cancellationToken).ConfigureAwait(false);
        return bytes is null ? null : Encoding.UTF8.GetString(bytes);
    }

    /// <summary>Writes UTF-8 text to a file on <paramref name="hostId"/>.</summary>
    public async Task WriteFileTextAsync(
        string hostId,
        string remotePath,
        string content,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId) || string.IsNullOrWhiteSpace(remotePath))
        {
            throw new IOException("Remote host or file path is empty.");
        }

        var normalizedHostId = hostId.Trim();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
        var ct = linked.Token;

        var client = await EnsureConnectedClientAsync(
            normalizedHostId,
            isCloud: _clientRuntime.IsCloudHost(normalizedHostId),
            ct).ConfigureAwait(false)
            ?? throw new IOException(_clientRuntime.ErrorOf(normalizedHostId) ?? $"Remote host '{normalizedHostId}' is offline.");

        EnsureClientAttached(normalizedHostId, client);
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content ?? string.Empty);
        await client.WriteFileAsync(remotePath, bytes, ct).ConfigureAwait(false);
    }

    /// <summary>Creates an empty file on <paramref name="hostId"/>.</summary>
    public async Task CreateFileAsync(
        string hostId,
        string remotePath,
        CancellationToken cancellationToken = default)
    {
        var client = await RequireConnectedClientAsync(hostId, cancellationToken).ConfigureAwait(false);
        await client.CreateFileAsync(remotePath, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Creates a directory on <paramref name="hostId"/>.</summary>
    public async Task CreateDirectoryAsync(
        string hostId,
        string remotePath,
        CancellationToken cancellationToken = default)
    {
        var client = await RequireConnectedClientAsync(hostId, cancellationToken).ConfigureAwait(false);
        await client.CreateDirectoryAsync(remotePath, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Renames a file or directory on <paramref name="hostId"/>.</summary>
    public async Task RenamePathAsync(
        string hostId,
        string oldPath,
        string newPath,
        CancellationToken cancellationToken = default)
    {
        var client = await RequireConnectedClientAsync(hostId, cancellationToken).ConfigureAwait(false);
        await client.RenameAsync(oldPath, newPath, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes a file or directory on <paramref name="hostId"/>.</summary>
    public async Task DeletePathAsync(
        string hostId,
        string remotePath,
        bool isDirectory,
        CancellationToken cancellationToken = default)
    {
        var client = await RequireConnectedClientAsync(hostId, cancellationToken).ConfigureAwait(false);
        await client.DeleteAsync(remotePath, isDirectory, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Creates a project on <paramref name="hostId"/> and mirrors its host-assigned ID into <see cref="IProjectService"/>.</summary>
    public async Task<Project?> CreateRemoteProjectAsync(
        string hostId,
        string remotePath,
        string? name = null,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId) || string.IsNullOrWhiteSpace(remotePath))
        {
            return null;
        }

        var normalizedHostId = hostId.Trim();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
        var ct = linked.Token;

        var client = await RequireConnectedClientAsync(normalizedHostId, ct).ConfigureAwait(false);
        var created = await client.CreateProjectAsync(remotePath.Trim(), string.IsNullOrWhiteSpace(name) ? null : name.Trim(), createFolder: false, ct)
            .ConfigureAwait(false);

        Project? mirrored = null;
        await RunOnUiAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            _applying = true;
            try
            {
                var displayName = string.IsNullOrWhiteSpace(created.Name) ? ExtractRemoteName(created.Path) : created.Name;
                mirrored = _projects.AddRemoteProject(normalizedHostId, created.Id, created.Path, displayName);
            }
            finally
            {
                _applying = false;
            }
        }, ct).ConfigureAwait(false);

        NotifyChanged();
        return mirrored;
    }

    private async Task<RemoteHostClient> RequireConnectedClientAsync(string hostId, CancellationToken cancellationToken)
    {
        var normalizedHostId = hostId.Trim();
        var client = await EnsureConnectedClientAsync(
            normalizedHostId,
            isCloud: _clientRuntime.IsCloudHost(normalizedHostId),
            cancellationToken).ConfigureAwait(false)
            ?? throw new IOException(_clientRuntime.ErrorOf(normalizedHostId) ?? $"Remote host '{normalizedHostId}' is offline.");
        EnsureClientAttached(normalizedHostId, client);
        return client;
    }

    /// <summary>Refreshes the Explorer panel's root file tree and Git repositories from a remote host directory and starts FS watch pushes.</summary>
    public async Task RefreshRemoteExplorerAsync(
        string hostId,
        string remotePath,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId) || string.IsNullOrWhiteSpace(remotePath))
        {
            return;
        }

        var normalizedHostId = hostId.Trim();
        var refreshGen = Interlocked.Increment(ref _remoteExplorerGeneration);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
        var ct = linked.Token;

        await RunOnUiAsync(() =>
        {
            if (_disposed || Volatile.Read(ref _remoteExplorerGeneration) != refreshGen)
            {
                return;
            }

            using (_explorerState.BeginBatchUpdate())
            {
                _explorerState.ProjectPath = remotePath;
                _explorerState.ProjectName = _projects.Current?.Name ?? ExtractRemoteName(remotePath);
                _explorerState.WorkspaceBranchBanner = null;
                _explorerState.RootFiles.Clear();
                _explorerState.NameSearchResults = [];
                _explorerState.GitRepositories.Clear();
                _explorerState.SearchResults.Clear();
                _explorerState.SearchError = null;
                _explorerState.IsSearchTruncated = false;
                _explorerState.Sessions.Agents.Clear();
                _explorerState.Sessions.QuietAgents.Clear();
                _explorerState.Sessions.SelectedAgentId = null;
                _explorerState.Sessions.IsLoading = false;
                if (_explorerState.Subagent.HasTarget)
                {
                    _explorerState.Subagent.Clear();
                    _explorerState.RestoreTabAfterSubagentClose();
                }

                _explorerState.IsLoadingFiles = true;
                _explorerState.IsLoadingGit = true;
            }
        }, ct).ConfigureAwait(false);

        try
        {
            var client = await EnsureConnectedClientAsync(
                normalizedHostId,
                isCloud: _clientRuntime.IsCloudHost(normalizedHostId),
                ct).ConfigureAwait(false);
            if (client is null || Volatile.Read(ref _remoteExplorerGeneration) != refreshGen)
            {
                return;
            }

            EnsureClientAttached(normalizedHostId, client);
            var entriesTask = client.ListFolderAsync(remotePath, ct);
            var gitTask = LoadRemoteGitRepositoriesAsync(normalizedHostId, remotePath, ct);
            await Task.WhenAll(entriesTask, gitTask).ConfigureAwait(false);

            if (_disposed || Volatile.Read(ref _remoteExplorerGeneration) != refreshGen)
            {
                return;
            }

            var entries = await entriesTask.ConfigureAwait(false);
            var (groups, statusByRemotePath) = await gitTask.ConfigureAwait(false);
            var nodes = BuildRemoteTreeNodes(entries, remotePath, depth: 0, statusByRemotePath);

            await RunOnUiAsync(() =>
            {
                if (_disposed || Volatile.Read(ref _remoteExplorerGeneration) != refreshGen)
                {
                    return;
                }

                using (_explorerState.BeginBatchUpdate())
                {
                    _explorerState.GitRepositories.Clear();
                    foreach (var group in groups)
                    {
                        _explorerState.GitRepositories.Add(group);
                    }

                    _explorerState.WorkspaceBranchBanner = groups.FirstOrDefault()?.Branch;
                    _explorerState.RootFiles.Clear();
                    foreach (var node in nodes)
                    {
                        _explorerState.RootFiles.Add(node);
                    }
                }
            }, ct).ConfigureAwait(false);

            try
            {
                await client.WatchFolderAsync(remotePath, ct).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Older hosts or restricted paths may decline watch requests; manual refresh still works.
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
        finally
        {
            await RunOnUiAsync(() =>
            {
                if (!_disposed && Volatile.Read(ref _remoteExplorerGeneration) == refreshGen)
                {
                    _explorerState.IsLoadingFiles = false;
                    _explorerState.IsLoadingGit = false;
                }
            }, CancellationToken.None).ConfigureAwait(false);
            NotifyChanged();
        }
    }

    private async Task<(List<AwGitRepositoryGroup> Groups, Dictionary<string, string> StatusByPath)> LoadRemoteGitRepositoriesAsync(
        string hostId,
        string remotePath,
        CancellationToken cancellationToken)
    {
        var groups = new List<AwGitRepositoryGroup>();
        var statusByPath = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var git = GetGitService(hostId);
            var repoRoot = await git.FindRepositoryRootAsync(remotePath, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(repoRoot))
            {
                return (groups, statusByPath);
            }

            var statusTask = git.GetStatusAsync(repoRoot, cancellationToken);
            var commitsTask = git.GetLogAsync(repoRoot, count: 10, cancellationToken);
            var stashTask = git.GetStashCountAsync(repoRoot, cancellationToken);
            await Task.WhenAll(statusTask, commitsTask, stashTask).ConfigureAwait(false);

            var status = await statusTask.ConfigureAwait(false);
            var commits = await commitsTask.ConfigureAwait(false);
            var stashCount = await stashTask.ConfigureAwait(false);
            var conflictedPaths = status?.Changes
                .Where(static c => c.Kind == GitChangeKind.Conflicted)
                .Select(static c => c.Path)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var opState = await git.GetOperationStateAsync(repoRoot, conflictedPaths, cancellationToken).ConfigureAwait(false);

            var repoName = ExtractRemoteName(repoRoot);
            var group = new AwGitRepositoryGroup(
                repoId: $"{hostId}:{repoRoot}",
                displayName: string.IsNullOrWhiteSpace(repoName) ? repoRoot : repoName,
                rootPath: repoRoot,
                branch: status?.Branch ?? "HEAD")
            {
                Ahead = status?.Ahead ?? 0,
                Behind = status?.Behind ?? 0,
                StashCount = stashCount,
                OperationState = opState.Kind == GitOperationKind.None ? null : opState.Kind.ToString(),
                OperationDetail = opState.TargetRef,
                CanLoadMoreCommits = commits.Count >= 10,
            };

            if (status is not null)
            {
                var normalizedRepoRoot = NormalizeRemotePath(repoRoot);
                foreach (var change in status.Changes)
                {
                    if (change.IsStaged)
                    {
                        group.StagedChanges.Add(change);
                    }
                    else
                    {
                        group.UnstagedChanges.Add(change);
                    }

                    var changeFullPath = !string.IsNullOrWhiteSpace(change.FullPath)
                        ? NormalizeRemotePath(change.FullPath)
                        : $"{normalizedRepoRoot}/{change.Path.TrimStart('/')}";
                    statusByPath[changeFullPath] = RemoteGitChangeLetter(change.Kind);
                }
            }

            foreach (var commit in commits)
            {
                group.RecentCommits.Add(commit);
            }

            groups.Add(group);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Non-Git remote folder or transient RPC error: leave Git repositories empty rather than leaking stale local state.
        }

        return (groups, statusByPath);
    }

    private static string NormalizeRemotePath(string path) =>
        path.Replace('\\', '/').TrimEnd('/');

    private static string RemoteGitChangeLetter(GitChangeKind kind) => kind switch
    {
        GitChangeKind.Added => "A",
        GitChangeKind.Untracked => "U",
        GitChangeKind.Deleted => "D",
        GitChangeKind.Renamed => "R",
        GitChangeKind.Conflicted => "!",
        _ => "M",
    };

    /// <summary>Lazily expands a remote directory node in <see cref="AwExplorerPanelState"/>.</summary>
    public async Task ExpandRemoteDirectoryAsync(
        string hostId,
        AwFileTreeNode node,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (_disposed || !node.IsDirectory || string.IsNullOrWhiteSpace(hostId))
        {
            return;
        }

        await RunOnUiAsync(() => node.IsLoadingChildren = true, cancellationToken).ConfigureAwait(false);
        try
        {
            var entries = await ListFilesAsync(hostId, node.FullPath, cancellationToken).ConfigureAwait(false);
            var rootPath = _explorerState.ProjectPath ?? string.Empty;
            var children = BuildRemoteTreeNodes(entries, rootPath, node.Depth + 1);

            await RunOnUiAsync(() =>
            {
                node.Children.Clear();
                foreach (var child in children)
                {
                    node.Children.Add(child);
                }

                node.HasUnloadedChildren = false;
                node.IsExpanded = true;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
        finally
        {
            await RunOnUiAsync(() => node.IsLoadingChildren = false, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Creates a terminal or agent item on <see cref="Project.RemoteHost"/> via <see cref="RemoteHostClient.CreateItemAsync"/>,
    /// mirrors the created host item into <see cref="IProjectService"/> with the host-assigned ID, and returns it.
    /// </summary>
    public async Task<ProjectItem?> CreateItemAsync(
        Project project,
        string? agentId = null,
        AgentLaunchOptions? launch = null,
        string? workspaceId = null,
        string? title = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (_disposed || string.IsNullOrWhiteSpace(project.RemoteHost))
        {
            return null;
        }

        var hostId = project.RemoteHost.Trim();
        var isCloud = _clientRuntime.IsCloudHost(hostId);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
        var ct = linked.Token;

        var client = await EnsureConnectedClientAsync(hostId, isCloud, ct).ConfigureAwait(false)
            ?? throw new IOException(_clientRuntime.ErrorOf(hostId) ?? $"Remote host '{hostId}' is offline.");

        EnsureClientAttached(hostId, client);

        var remoteProjectId = project.RemoteId?.Trim();
        if (string.IsNullOrWhiteSpace(remoteProjectId))
        {
            await ImportHostProjectsCoreAsync(hostId, client, ct).ConfigureAwait(false);
            remoteProjectId = project.RemoteId?.Trim();
        }

        if (string.IsNullOrWhiteSpace(remoteProjectId))
        {
            throw new InvalidOperationException($"Remote project '{project.Name}' is missing its host project id.");
        }

        var normalizedAgentId = string.IsNullOrWhiteSpace(agentId) ? null : agentId.Trim();
        string? requestedSurface = null;
        string? hostBackendRef = null;
        if (normalizedAgentId is not null)
        {
            if (launch?.Surface == AgentSurface.Gui && client.SupportsAcpGui)
            {
                requestedSurface = ItemSurfaces.Gui;
            }
            else if (launch?.Surface == AgentSurface.Terminal)
            {
                requestedSurface = ItemSurfaces.Terminal;
            }
            else if (launch?.Surface is null && client.SupportsAcpGui)
            {
                var remoteAgent = _clientRuntime.AgentsOf(hostId)
                    .FirstOrDefault(a => string.Equals(a.Id, normalizedAgentId, StringComparison.OrdinalIgnoreCase));
                if (remoteAgent is { SupportsAcp: true, DefaultSurface: ItemSurfaces.Gui })
                {
                    requestedSurface = ItemSurfaces.Gui;
                }
            }

            var effectiveRef = launch?.BackendRef;
            if (string.IsNullOrWhiteSpace(effectiveRef)
                && project.AgentBackends is not null
                && project.AgentBackends.TryGetValue(normalizedAgentId, out var projectRef))
            {
                effectiveRef = projectRef;
            }

            if (!AgentBackendRefs.TryParseTunnel(effectiveRef, out _))
            {
                hostBackendRef = HostProviderSettingsHelper.NormalizeHostBackendRef(effectiveRef);
            }
        }

        var created = await client.CreateItemAsync(new CreateItemMessage
        {
            ProjectId = remoteProjectId,
            WorkspaceId = string.IsNullOrWhiteSpace(workspaceId) ? null : workspaceId.Trim(),
            Kind = normalizedAgentId is null ? ItemKinds.Terminal : ItemKinds.Agent,
            AgentId = normalizedAgentId,
            Title = string.IsNullOrWhiteSpace(title) ? null : title.Trim(),
            Model = launch?.Model,
            Effort = launch?.Effort,
            Permission = launch?.Permission,
            Prompt = launch?.Prompt,
            Surface = requestedSurface,
            BackendRef = hostBackendRef,
        }, ct).ConfigureAwait(false);

        ProjectItem? mirrored = null;
        await RunOnUiAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            _applying = true;
            try
            {
                mirrored = project.Items.FirstOrDefault(i => string.Equals(i.Id, created.Id, StringComparison.Ordinal));
                if (mirrored is null)
                {
                    mirrored = CreateMirroredItem(hostId, created);
                    _projects.AddItem(project, mirrored, activate: true);
                }
                else
                {
                    UpdateMirroredItem(mirrored, created, hostId);
                    _projects.ActivateItem(mirrored.Id);
                }

                _customTitles[mirrored.Id] = mirrored.CustomTitle;
                _activityService?.ReportRemote(created.Id, MapRemoteActivity(created.Activity));
            }
            finally
            {
                _applying = false;
            }
        }, ct).ConfigureAwait(false);

        NotifyChanged();
        return mirrored;
    }

    /// <summary>
    /// Creates an <see cref="ITerminalConnectionFactory"/> for a remote item that attaches to the live
    /// <see cref="RemoteHostClient"/> on each start and triggers background reconnect when the host is offline.
    /// </summary>
    public ITerminalConnectionFactory CreateRemoteTerminalFactory(Project project, ProjectItem item)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(item);

        var hostId = project.RemoteHost?.Trim() ?? string.Empty;
        return new HostTerminalFactory(this, hostId, item.Id);
    }

    /// <summary>
    /// Creates a live <see cref="AwRemoteAgentGuiTabView"/> tab content handle for an agent session hosted on
    /// <see cref="Project.RemoteHost"/> and attaches to the host's ACP conversation stream.
    /// </summary>
    public IAwTabContent CreateRemoteAgentTabContent(
        Project project,
        ProjectItem item,
        Action? onSwitchToHostDevice = null,
        Action<string>? onCopyMessageText = null,
        Action<string>? onLinkClicked = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(item);

        var hostId = ExecutionTargets.For(project, item).HostId?.Trim() ?? string.Empty;
        var peer = string.IsNullOrWhiteSpace(hostId) ? null : _clientRuntime.Hosts.Find(hostId);
        var isCloud = _clientRuntime.IsCloudHost(hostId);
        var requestedAgentId = string.IsNullOrWhiteSpace(item.AgentId) ? "claude" : item.AgentId.Trim();
        var definition = _agentCatalog?.Find(requestedAgentId);

        var remoteState = new AwRemoteAgentGuiTabState
        {
            IsCloudHost = isCloud,
            HostName = !string.IsNullOrWhiteSpace(peer?.Name) ? peer.Name : hostId,
            HostConnectionDetail = isCloud ? "Octopus Cloud" : "Paired Remote Host",
            LifecycleState = AwRemoteLifecycleState.Connecting,
        };

        var initialAgentId = definition?.Id ?? requestedAgentId;
        var initialAgentName = definition?.Name ?? item.DisplayTitle;
        remoteState.Session.AgentId = initialAgentId;
        remoteState.Session.AgentName = initialAgentName;
        remoteState.Session.AcpProtocolBadgeText = "ACP";
        remoteState.Session.WorkingDirectory = !string.IsNullOrWhiteSpace(item.WorkingDirectory)
            ? item.WorkingDirectory
            : project.Path;
        remoteState.Session.LocalPathActionsEnabled = false;
        remoteState.Session.Composer.AgentId = initialAgentId;
        remoteState.Session.Composer.AgentName = initialAgentName;
        remoteState.Session.Composer.EnginePicker.SelectedEngineId = initialAgentId;
        remoteState.Session.Composer.EnginePicker.IsLoadingModels = true;
        remoteState.Session.Composer.ShowEffortSelector = false;
        remoteState.Session.Composer.ShowFastToggle = false;
        remoteState.Session.Composer.ShowThinkingToggle = false;
        remoteState.Session.Composer.SetSelectedModel(string.Empty, initialAgentName, initialAgentId, suppressTransportSync: true);

        var sessionKey = (hostId, item.Id);
        var sessionEntry = new RemoteAgentSessionEntry(hostId, item.Id, remoteState);
        sessionEntry.ComposerHandler = (_, e) => HandleRemoteComposerPropertyChanged(sessionEntry, e);
        remoteState.Session.Composer.PropertyChanged += sessionEntry.ComposerHandler;
        _remoteSessions[sessionKey] = sessionEntry;

        PopulateRemoteHostCatalogInPicker(sessionEntry);

        _ = AttachRemoteConversationAsync(sessionEntry, reconnect: false);

        AwRemoteAgentGuiTabView CreateRemoteView() => new()
        {
            State = remoteState,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
            OnSwitchToHostDevice = onSwitchToHostDevice,
            OnCopyMessageText = onCopyMessageText,
            OnLinkClicked = onLinkClicked,
            OnReconnect = () => { _ = AttachRemoteConversationAsync(sessionEntry, reconnect: true); },
            OnReload = () => { _ = AttachRemoteConversationAsync(sessionEntry, reconnect: false); },
            OnSend = payload => { _ = SendRemotePromptAsync(hostId, item.Id, payload, remoteState); },
            OnEnqueue = payload => { _ = SendRemotePromptAsync(hostId, item.Id, payload, remoteState); },
            OnStop = () => { _ = CancelRemoteTurnAsync(hostId, item.Id); },
            OnRefreshModels = () => { _ = RefreshRemoteModelsAsync(sessionEntry); },
            OnEngineTabSelected = engineId => PreviewRemoteEngineInPicker(sessionEntry, engineId),
            OnSwitchAgent = (engineId, modelId) => { _ = SwitchRemoteAgentAsync(sessionEntry, engineId, modelId); },
        };

        var view = CreateRemoteView();
        return new AwTabContentHandle(
            item.Id,
            ProjectItemKind.Agent,
            view,
            hasRunningChild: () => Task.FromResult(remoteState.Session.IsBusy),
            onRelease: async () =>
            {
                if (sessionEntry.ComposerHandler is { } handler)
                {
                    remoteState.Session.Composer.PropertyChanged -= handler;
                    sessionEntry.ComposerHandler = null;
                }

                _remoteSessions.TryRemove(sessionKey, out _);
                if (!string.IsNullOrWhiteSpace(hostId) && GetConnectedClient(hostId) is { } activeClient)
                {
                    try
                    {
                        await activeClient.DetachConversationAsync(item.Id, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                    }
                }
            },
            viewFactory: CreateRemoteView,
            onHostVisibleChanged: visible => remoteState.Session.SetHostVisible(visible),
            onFocus: () => remoteState.Session.Composer.RequestFocus());
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _projects.Changed -= OnProjectsChanged;
        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            _disposeCts.Dispose();
        }

        foreach (var attached in _attachedHosts.Values)
        {
            attached.Dispose();
        }

        _attachedHosts.Clear();
        _remoteSessions.Clear();
    }

    private RemoteHostClient? GetConnectedClient(string hostId) => _clientRuntime.ClientOf(hostId);

    private async Task<RemoteHostClient?> EnsureConnectedClientAsync(
        string hostId,
        bool isCloud,
        CancellationToken cancellationToken)
    {
        if (GetConnectedClient(hostId) is { } existing)
        {
            return existing;
        }

        return isCloud
            ? await _clientRuntime.ConnectCloudAsync(hostId, cancellationToken).ConfigureAwait(false)
            : await _clientRuntime.ConnectAsync(hostId).ConfigureAwait(false);
    }

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        // An item that left the project still names its workspace, so a session in a local project's worktree on another
        // computer is found here too.
        if (_disposed || _applying || e.Project is not { } project
            || (e.Item is { } changed ? ExecutionTargets.For(project, changed).HostId : project.RemoteHost) is not { Length: > 0 } rawHostId)
        {
            return;
        }

        var hostId = rawHostId.Trim();
        switch (e.Kind)
        {
            case ProjectChangeKind.Items when e.Item is { } removed && IsRemoteSessionItem(removed) && !project.Items.Contains(removed):
                _customTitles.Remove(removed.Id);
                _ = ForwardToHostAsync(hostId, client => client.RemoveItemAsync(removed.Id, _disposeCts.Token));
                break;

            case ProjectChangeKind.ItemTitle when e.Item is { } renamed && IsRemoteSessionItem(renamed):
                var custom = string.IsNullOrWhiteSpace(renamed.CustomTitle) ? null : renamed.CustomTitle;
                if (_customTitles.TryGetValue(renamed.Id, out var sent) && string.Equals(sent, custom, StringComparison.Ordinal))
                {
                    break;
                }

                _customTitles[renamed.Id] = custom;
                _ = ForwardToHostAsync(hostId, client => client.RenameItemAsync(renamed.Id, custom, _disposeCts.Token));
                break;
        }
    }

    private async Task ForwardToHostAsync(string hostId, Func<RemoteHostClient, Task> action)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId))
        {
            return;
        }

        try
        {
            var client = await EnsureConnectedClientAsync(
                hostId,
                isCloud: _clientRuntime.IsCloudHost(hostId),
                _disposeCts.Token).ConfigureAwait(false);
            if (client is null)
            {
                return;
            }

            await action(client).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private static bool IsRemoteSessionItem(ProjectItem item) =>
        item.Kind is ProjectItemKind.Terminal or ProjectItemKind.Agent;

    private static ProjectItem CreateMirroredItem(string hostId, ItemMessage rm)
    {
        var kind = string.Equals(rm.Kind, ItemKinds.Agent, StringComparison.OrdinalIgnoreCase)
            ? ProjectItemKind.Agent
            : ProjectItemKind.Terminal;
        var surface = string.Equals(rm.Surface, ItemSurfaces.Gui, StringComparison.OrdinalIgnoreCase)
            ? AgentSurface.Gui
            : AgentSurface.Terminal;

        return new ProjectItem
        {
            Id = rm.Id,
            Kind = kind,
            Title = string.IsNullOrWhiteSpace(rm.Title) ? (rm.AgentId ?? rm.Id) : rm.Title,
            AgentId = rm.AgentId,
            Surface = kind == ProjectItemKind.Agent ? surface : null,
            WorkspaceId = rm.WorkspaceId,
            ParentItemId = rm.ParentItemId,
            Launch = kind == ProjectItemKind.Agent && !string.IsNullOrWhiteSpace(rm.Model)
                ? new AgentLaunchOptions { Model = rm.Model }
                : null,
            CollabOriginDevice = rm.OriginDevice,
            CollabOriginDeviceId = rm.OriginDeviceId,
            CollabOriginSession = rm.OriginSession,
            CollabOriginSessionId = rm.OriginSessionId,
            RemoteHostId = hostId,
        };
    }

    private static ProjectWorkspace CreateMirroredWorkspace(WorkspaceMessage ws) => new()
    {
        Id = ws.Id,
        Name = ws.Name,
        Branch = ws.Branch,
        Path = ws.Path,
        BaseRef = ws.BaseRef,
        IsDelegated = ws.IsDelegated,
        OriginDeviceId = ws.OriginDeviceId,
        OriginDeviceName = ws.OriginDevice,
        OriginSessionTitle = ws.OriginSession,
        SyncState = WorkspaceSyncStates.Parse(ws.SyncState),
        FetchedLocalBranch = ws.FetchedLocalBranch,
        OriginFetchedHeadSha = ws.OriginFetchedHeadSha,
        CreatedAt = ws.CreatedAt ?? DateTimeOffset.UtcNow,
        Task = string.IsNullOrWhiteSpace(ws.TaskKind) && string.IsNullOrWhiteSpace(ws.TaskTitle) && string.IsNullOrWhiteSpace(ws.TaskUrl)
            ? null
            : new WorkspaceTaskLink
            {
                Kind = ws.TaskKind switch
                {
                    "issue" => WorkspaceTaskKind.GitHubIssue,
                    "pr" => WorkspaceTaskKind.GitHubPr,
                    "url" => WorkspaceTaskKind.Url,
                    _ => WorkspaceTaskKind.Note,
                },
                Key = ws.TaskKey ?? "",
                Title = ws.TaskTitle ?? "",
                Url = ws.TaskUrl,
            },
    };

    private static bool UpdateMirroredItem(ProjectItem existing, ItemMessage rm, string hostId)
    {
        var changed = false;
        var nextTitle = string.IsNullOrWhiteSpace(rm.Title) ? (rm.AgentId ?? rm.Id) : rm.Title;
        if (!string.Equals(existing.Title, nextTitle, StringComparison.Ordinal))
        {
            existing.Title = nextTitle;
            changed = true;
        }

        if (!string.Equals(existing.AgentId, rm.AgentId, StringComparison.Ordinal))
        {
            existing.AgentId = rm.AgentId;
            changed = true;
        }

        if (existing.Kind == ProjectItemKind.Agent)
        {
            var nextSurface = string.Equals(rm.Surface, ItemSurfaces.Gui, StringComparison.OrdinalIgnoreCase)
                ? AgentSurface.Gui
                : AgentSurface.Terminal;
            if (existing.Surface != nextSurface)
            {
                existing.Surface = nextSurface;
                changed = true;
            }
        }

        if (!string.Equals(existing.WorkspaceId, rm.WorkspaceId, StringComparison.Ordinal))
        {
            existing.WorkspaceId = rm.WorkspaceId;
            changed = true;
        }

        if (!string.Equals(existing.ParentItemId, rm.ParentItemId, StringComparison.Ordinal))
        {
            existing.ParentItemId = rm.ParentItemId;
            changed = true;
        }

        // A host that does not send the model or the origin keeps what is already known here.
        if (existing.Kind == ProjectItemKind.Agent
            && !string.IsNullOrWhiteSpace(rm.Model)
            && !string.Equals(existing.Launch?.Model, rm.Model, StringComparison.Ordinal))
        {
            existing.Launch ??= new AgentLaunchOptions();
            existing.Launch.Model = rm.Model;
            changed = true;
        }

        if (rm.OriginDevice is not null
            && (!string.Equals(existing.CollabOriginDevice, rm.OriginDevice, StringComparison.Ordinal)
                || !string.Equals(existing.CollabOriginDeviceId, rm.OriginDeviceId, StringComparison.Ordinal)
                || !string.Equals(existing.CollabOriginSession, rm.OriginSession, StringComparison.Ordinal)
                || !string.Equals(existing.CollabOriginSessionId, rm.OriginSessionId, StringComparison.Ordinal)))
        {
            existing.CollabOriginDevice = rm.OriginDevice;
            existing.CollabOriginDeviceId = rm.OriginDeviceId;
            existing.CollabOriginSession = rm.OriginSession;
            existing.CollabOriginSessionId = rm.OriginSessionId;
            changed = true;
        }

        if (!string.Equals(existing.RemoteHostId, hostId, StringComparison.Ordinal))
        {
            existing.RemoteHostId = hostId;
            changed = true;
        }

        return changed;
    }

    private void EnsureClientAttached(string hostId, RemoteHostClient client)
    {
        if (_attachedHosts.TryGetValue(hostId, out var existing))
        {
            if (ReferenceEquals(existing.Client, client))
            {
                return;
            }

            if (_attachedHosts.TryRemove(hostId, out var stale))
            {
                stale.Dispose();
            }
        }

        IDisposable? watchAttachment = null;
        if (_fileWatchBridge is not null)
        {
            try
            {
                watchAttachment = _fileWatchBridge.AttachClient(client, hostId);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        Action workspaceChangedHandler = () =>
        {
            if (!_disposed)
            {
                _ = Task.Run(() => ImportHostProjectsAsync(hostId, _disposeCts.Token), CancellationToken.None);
            }
        };

        Action<AcpUpdateMessage> acpUpdatedHandler = update =>
        {
            if (_disposed || update is null || string.IsNullOrWhiteSpace(update.ItemId))
            {
                return;
            }

            if (_remoteSessions.TryGetValue((hostId, update.ItemId), out var entry))
            {
                RunOnUi(() => ApplyAcpUpdate(entry, update));
            }
        };

        Action<ItemMessage> itemChangedHandler = item =>
        {
            if (_disposed || item is null || string.IsNullOrWhiteSpace(item.Id))
            {
                return;
            }

            RunOnUi(() => ApplyRemoteItemChanged(hostId, item));
        };

        Action agentCatalogChangedHandler = () =>
        {
            if (!_disposed)
            {
                _ = Task.Run(() => RefreshHostCatalogForOpenSessionsAsync(hostId, rescan: false), CancellationToken.None);
            }
        };

        client.WorkspaceChanged += workspaceChangedHandler;
        client.AcpUpdated += acpUpdatedHandler;
        client.ItemChanged += itemChangedHandler;
        client.AgentCatalogChanged += agentCatalogChangedHandler;

        var attached = new AttachedHostClient(
            client,
            watchAttachment,
            workspaceChangedHandler,
            acpUpdatedHandler,
            itemChangedHandler,
            agentCatalogChangedHandler);
        if (!_attachedHosts.TryAdd(hostId, attached))
        {
            attached.Dispose();
        }
    }

    private void ApplyRemoteItemChanged(string hostId, ItemMessage item)
    {
        if (_disposed)
        {
            return;
        }

        _activityService?.ReportRemote(item.Id, MapRemoteActivity(item.Activity));
        if (FindClaimingProject(hostId, item.WorkspaceId) is { } claiming)
        {
            UpdateClaimedItem(claiming, item);
            return;
        }

        var mirrorProject = _projects.Projects.FirstOrDefault(p =>
            string.Equals(p.RemoteHost, hostId, StringComparison.Ordinal)
            && string.Equals(p.RemoteId, item.ProjectId, StringComparison.Ordinal));
        if (mirrorProject is null)
        {
            return;
        }

        var existing = mirrorProject.Items.FirstOrDefault(i => string.Equals(i.Id, item.Id, StringComparison.Ordinal));
        if (existing is null)
        {
            return;
        }

        _applying = true;
        try
        {
            if (UpdateMirroredItem(existing, item, hostId))
            {
                _projects.NotifyRemoteItemMetadataChanged(mirrorProject, existing);
                NotifyChanged();
            }
        }
        finally
        {
            _applying = false;
        }
    }

    private async Task<RemoteHostSyncResult> ImportHostProjectsCoreAsync(
        string hostId,
        RemoteHostClient client,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<ProjectMessage> remoteProjects;
        IReadOnlyList<ProjectGroupMessage>? remoteGroups = null;

        try
        {
            var payload = await client.ListProjectsWithGroupsAsync(cancellationToken).ConfigureAwait(false);
            remoteProjects = payload.Projects ?? [];
            remoteGroups = payload.Groups;
        }
        catch (Exception)
        {
            remoteProjects = await client.ListProjectsAsync(cancellationToken).ConfigureAwait(false);
        }

        var projectSnapshots = new List<RemoteProjectSnapshot>(remoteProjects.Count);
        foreach (var rp in remoteProjects)
        {
            if (string.IsNullOrWhiteSpace(rp.Id))
            {
                continue;
            }

            var workspaces = rp.Workspaces?
                // A worktree that host has on yet another computer is only meant for the phone app.
                .Where(ws => string.IsNullOrWhiteSpace(ws.DeviceHostId) && FindClaimingProject(hostId, ws.Id) is null)
                .Select(CreateMirroredWorkspace)
                .ToList();

            var sortMode = string.Equals(rp.ItemSortMode, "manual", StringComparison.OrdinalIgnoreCase)
                ? ProjectItemSortMode.Manual
                : ProjectItemSortMode.Auto;

            projectSnapshots.Add(new RemoteProjectSnapshot(
                RemoteId: rp.Id,
                Path: rp.Path,
                Name: string.IsNullOrWhiteSpace(rp.Name) ? ExtractRemoteName(rp.Path) : rp.Name,
                Color: rp.Color,
                Icon: rp.Icon,
                RemoteImage: rp.Image,
                CachedImage: null,
                RemoteGroupId: rp.GroupId,
                Workspaces: workspaces,
                ItemSortMode: sortMode,
                PinnedItemIds: rp.PinnedItemIds,
                ManualItemOrder: rp.ManualItemOrder));
        }

        IReadOnlyList<RemoteProjectGroupSnapshot>? groupSnapshots = remoteGroups?
            .Where(static g => !string.IsNullOrWhiteSpace(g.Id))
            .Select(static g => new RemoteProjectGroupSnapshot(g.Id, g.Name, g.Color, g.MergeWorkspaces))
            .ToList();

        var syncResult = new RemoteHostSyncResult(0, 0, 0, new Dictionary<string, Project>(StringComparer.Ordinal));
        await RunOnUiAsync(() =>
        {
            if (!_disposed)
            {
                _applying = true;
                try
                {
                    syncResult = _projects.SyncRemoteHost(hostId, projectSnapshots, groupSnapshots);
                }
                finally
                {
                    _applying = false;
                }
            }
        }, cancellationToken).ConfigureAwait(false);

        foreach (var (remoteProjectId, localMirror) in syncResult.ProjectsByRemoteId)
        {
            if (_disposed)
            {
                break;
            }

            try
            {
                var remoteItems = await client.ListItemsAsync(remoteProjectId, cancellationToken).ConfigureAwait(false);
                await RunOnUiAsync(() =>
                {
                    if (_disposed)
                    {
                        return;
                    }

                    SyncMirroredItems(hostId, localMirror, remoteItems);
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        return syncResult;
    }

    /// <summary>The project of this computer that has the host's workspace as one of its own, or null.</summary>
    private Project? FindClaimingProject(string hostId, string? remoteWorkspaceId) => string.IsNullOrWhiteSpace(remoteWorkspaceId)
        ? null
        : _projects.Projects.FirstOrDefault(p =>
            ProjectLocation.IsOnThisComputer(p) && ExecutionTargets.FindDeviceWorkspace(p, hostId, remoteWorkspaceId) is not null);

    private void UpdateClaimedItem(Project project, ItemMessage rm)
    {
        var item = project.Items.FirstOrDefault(i => string.Equals(i.Id, rm.Id, StringComparison.Ordinal));
        if (item is null || string.IsNullOrWhiteSpace(rm.Title) || string.Equals(item.Title, rm.Title, StringComparison.Ordinal))
        {
            return;
        }

        item.Title = rm.Title;
        _projects.NotifyRemoteItemMetadataChanged(project, item);
        NotifyChanged();
    }

    private void SyncMirroredItems(string hostId, Project mirrorProject, IReadOnlyList<ItemMessage> remoteItems)
    {
        _applying = true;
        try
        {
            var existingById = mirrorProject.Items
                .ToDictionary(static i => i.Id, StringComparer.Ordinal);
            var remoteOrder = new List<string>(remoteItems.Count);
            var knownIds = new HashSet<string>(StringComparer.Ordinal);

            foreach (var rm in remoteItems)
            {
                if (string.IsNullOrWhiteSpace(rm.Id))
                {
                    continue;
                }

                if (FindClaimingProject(hostId, rm.WorkspaceId) is { } claiming)
                {
                    // Already listed under the local project that delegated it; a second row would share its id.
                    UpdateClaimedItem(claiming, rm);
                    _activityService?.ReportRemote(rm.Id, MapRemoteActivity(rm.Activity));
                    continue;
                }

                remoteOrder.Add(rm.Id);
                knownIds.Add(rm.Id);

                if (!existingById.TryGetValue(rm.Id, out var existing))
                {
                    var item = CreateMirroredItem(hostId, rm);
                    _projects.AddItem(mirrorProject, item, activate: false);
                    _customTitles[item.Id] = item.CustomTitle;
                }
                else if (UpdateMirroredItem(existing, rm, hostId))
                {
                    _projects.NotifyRemoteItemMetadataChanged(mirrorProject, existing);
                }

                _activityService?.ReportRemote(rm.Id, MapRemoteActivity(rm.Activity));
            }

            // Remove stale session items (e.g. closed on the host or legacy client-only IDs) that no longer exist remotely.
            var staleIds = mirrorProject.Items
                .Where(i => IsRemoteSessionItem(i) && !knownIds.Contains(i.Id))
                .Select(static i => i.Id)
                .ToList();
            foreach (var staleId in staleIds)
            {
                _customTitles.Remove(staleId);
                _projects.RemoveItem(staleId);
            }

            _projects.ReconcileRemoteItemOrder(mirrorProject, remoteOrder);
            _projects.ReconcileRememberedRemoteState(mirrorProject, knownIds);
        }
        finally
        {
            _applying = false;
        }
    }

    private async Task AttachRemoteConversationAsync(
        RemoteAgentSessionEntry sessionEntry,
        bool reconnect)
    {
        var hostId = sessionEntry.HostId;
        var itemId = sessionEntry.ItemId;
        var remoteState = sessionEntry.State;
        if (_disposed || string.IsNullOrWhiteSpace(hostId) || string.IsNullOrWhiteSpace(itemId))
        {
            return;
        }

        RunOnUi(() =>
        {
            remoteState.LifecycleState = AwRemoteLifecycleState.Connecting;
            remoteState.ErrorBanner = null;
            remoteState.Session.ErrorBanner = null;
            if (!sessionEntry.HasLiveModels)
            {
                remoteState.Session.Composer.EnginePicker.IsLoadingModels = true;
            }
        });

        try
        {
            var ct = _disposeCts.Token;
            var client = await EnsureConnectedClientAsync(
                hostId,
                isCloud: _clientRuntime.IsCloudHost(hostId),
                ct).ConfigureAwait(false);
            if (client is null)
            {
                RunOnUi(() =>
                {
                    remoteState.LifecycleState = AwRemoteLifecycleState.Offline;
                    remoteState.Session.Composer.EnginePicker.IsLoadingModels = false;
                });
                return;
            }

            EnsureClientAttached(hostId, client);
            if (_clientRuntime.AgentsOf(hostId).Count == 0)
            {
                _ = Task.Run(() => RefreshHostCatalogForOpenSessionsAsync(hostId, rescan: false), CancellationToken.None);
            }

            var snapshot = await client.AttachConversationAsync(itemId, tunnelProvider: null, reconnect, ct).ConfigureAwait(false);

            RunOnUi(() =>
            {
                if (_disposed)
                {
                    return;
                }

                ApplyAcpSnapshot(sessionEntry, snapshot);
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            RunOnUi(() =>
            {
                if (_disposed)
                {
                    return;
                }

                remoteState.LifecycleState = AwRemoteLifecycleState.Offline;
                remoteState.Session.Composer.EnginePicker.IsLoadingModels = false;
                remoteState.ErrorBanner = ex.Message;
                remoteState.Session.ErrorBanner = ex.Message;
            });
        }
    }

    private async Task RefreshRemoteModelsAsync(RemoteAgentSessionEntry sessionEntry)
    {
        if (_disposed)
        {
            return;
        }

        RunOnUi(() => sessionEntry.State.Session.Composer.EnginePicker.IsRefreshing = true);
        try
        {
            await RefreshHostCatalogForOpenSessionsAsync(sessionEntry.HostId, rescan: true).ConfigureAwait(false);
            await AttachRemoteConversationAsync(sessionEntry, reconnect: false).ConfigureAwait(false);
        }
        finally
        {
            RunOnUi(() =>
            {
                if (!_disposed)
                {
                    sessionEntry.State.Session.Composer.EnginePicker.IsRefreshing = false;
                }
            });
        }
    }

    private async Task RefreshHostCatalogForOpenSessionsAsync(string hostId, bool rescan)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId))
        {
            return;
        }

        try
        {
            var agents = await _clientRuntime.RefreshAgentsAsync(hostId, rescan, cancellationToken: _disposeCts.Token).ConfigureAwait(false);
            if (_disposed || agents.Count == 0)
            {
                return;
            }

            RunOnUi(() =>
            {
                if (_disposed)
                {
                    return;
                }

                foreach (var entry in _remoteSessions.Values)
                {
                    if (string.Equals(entry.HostId, hostId, StringComparison.Ordinal))
                    {
                        PopulateRemoteHostCatalogInPicker(entry, agents);
                    }
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
    }

    private void PopulateRemoteHostCatalogInPicker(
        RemoteAgentSessionEntry sessionEntry,
        IReadOnlyList<AgentMessage>? explicitAgents = null)
    {
        var agents = explicitAgents ?? _clientRuntime.AgentsOf(sessionEntry.HostId);
        var session = sessionEntry.State.Session;
        var picker = session.Composer.EnginePicker;
        var activeAgentId = session.AgentId;
        var activeAgentName = session.AgentName;

        var acpAgents = agents
            .Where(static a => !string.IsNullOrWhiteSpace(a.Id) && a.SupportsAcp)
            .ToList();

        picker.Engines.Clear();
        var seenEngineIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var agent in acpAgents)
        {
            if (!seenEngineIds.Add(agent.Id))
            {
                continue;
            }

            var isRunning = string.Equals(agent.Id, activeAgentId, StringComparison.OrdinalIgnoreCase);
            picker.Engines.Add(new AwEngineTabItem(
                Id: agent.Id,
                Name: string.IsNullOrWhiteSpace(agent.Name) ? agent.Id : agent.Name,
                AgentId: agent.Id,
                IsRunning: isRunning));
        }

        if (!string.IsNullOrWhiteSpace(activeAgentId) && seenEngineIds.Add(activeAgentId))
        {
            picker.Engines.Insert(0, new AwEngineTabItem(
                Id: activeAgentId,
                Name: string.IsNullOrWhiteSpace(activeAgentName) ? activeAgentId : activeAgentName,
                AgentId: activeAgentId,
                IsRunning: true));
        }

        if (string.IsNullOrWhiteSpace(picker.SelectedEngineId) && !string.IsNullOrWhiteSpace(activeAgentId))
        {
            picker.SelectedEngineId = activeAgentId;
        }

        // Populate catalog models for non-active agents, and as fallback for the active agent before live ACP models arrive.
        foreach (var agent in acpAgents)
        {
            var isActive = string.Equals(agent.Id, activeAgentId, StringComparison.OrdinalIgnoreCase);
            if (isActive && sessionEntry.HasLiveModels)
            {
                continue;
            }

            if (agent.Models.Count == 0)
            {
                continue;
            }

            var currentId = isActive
                ? (!string.IsNullOrWhiteSpace(session.Composer.SelectedModelId) ? session.Composer.SelectedModelId : agent.DefaultModel)
                : agent.DefaultModel;
            ReplaceEngineModels(
                sessionEntry,
                agent.Id,
                agent.Models.Select(static m => (
                    m.Id,
                    string.IsNullOrWhiteSpace(m.Label) ? m.Id : m.Label,
                    (string?)null,
                    (string?)null)),
                currentId,
                updateComposerSelection: isActive);
        }
    }

    private void PreviewRemoteEngineInPicker(RemoteAgentSessionEntry sessionEntry, string engineId)
    {
        if (string.IsNullOrWhiteSpace(engineId))
        {
            return;
        }

        var session = sessionEntry.State.Session;
        var picker = session.Composer.EnginePicker;
        picker.SelectedEngineId = engineId;

        var isSameAsRunning = string.Equals(engineId, session.AgentId, StringComparison.OrdinalIgnoreCase);
        var engineName = picker.Engines.FirstOrDefault(e => string.Equals(e.Id, engineId, StringComparison.OrdinalIgnoreCase))?.Name
            ?? _agentCatalog?.Find(engineId)?.Name
            ?? engineId;
        picker.ShowPreviewHeader = !isSameAsRunning;
        picker.PreviewAgentName = isSameAsRunning ? string.Empty : engineName;
        picker.ShowCarryContext = !isSameAsRunning;
    }

    private async Task SwitchRemoteAgentAsync(RemoteAgentSessionEntry sessionEntry, string targetAgentId, string? targetModelId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(targetAgentId))
        {
            return;
        }

        try
        {
            var ct = _disposeCts.Token;
            var client = await EnsureConnectedClientAsync(
                sessionEntry.HostId,
                isCloud: _clientRuntime.IsCloudHost(sessionEntry.HostId),
                ct).ConfigureAwait(false);
            if (client is null)
            {
                return;
            }

            var carryContext = sessionEntry.State.Session.Composer.EnginePicker.CarryContextOnSwitch;
            await client.SwitchConversationAgentAsync(
                sessionEntry.ItemId,
                targetAgentId,
                carryContext: carryContext,
                action: AcpSwitchAgentActions.Switch,
                cancellationToken: ct,
                targetModelId: string.IsNullOrWhiteSpace(targetModelId) ? null : targetModelId).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            RunOnUi(() =>
            {
                if (!_disposed)
                {
                    sessionEntry.State.ErrorBanner = ex.Message;
                    sessionEntry.State.Session.ErrorBanner = ex.Message;
                }
            });
        }
    }

    private void HandleRemoteComposerPropertyChanged(RemoteAgentSessionEntry sessionEntry, PropertyChangedEventArgs e)
    {
        if (_disposed || sessionEntry.SyncingComposer)
        {
            return;
        }

        var composer = sessionEntry.State.Session.Composer;
        if (composer.IsSuppressingModelTransportSync)
        {
            return;
        }

        switch (e.PropertyName)
        {
            case nameof(AwComposerState.SelectedModelId) when !string.IsNullOrWhiteSpace(composer.SelectedModelId):
                _ = SendRemoteOptionAsync(sessionEntry, AcpOptionKinds.Model, composer.SelectedModelId);
                break;

            case nameof(AwComposerState.SelectedPermissionId) when !string.IsNullOrWhiteSpace(composer.SelectedPermissionId):
                _ = SendRemoteOptionAsync(sessionEntry, AcpOptionKinds.Permission, MapToCorePermission(composer.SelectedPermissionId));
                break;

            case nameof(AwComposerState.SelectedModeId) when !string.IsNullOrWhiteSpace(composer.SelectedModeId):
                _ = SendRemoteOptionAsync(sessionEntry, AcpOptionKinds.Mode, composer.SelectedModeId);
                break;

            case nameof(AwComposerState.SelectedEffortIndex):
                if (composer.SelectedEffortIndex >= 0 && composer.SelectedEffortIndex < sessionEntry.EffortOptionIds.Count)
                {
                    _ = SendRemoteOptionAsync(sessionEntry, AcpOptionKinds.Effort, sessionEntry.EffortOptionIds[composer.SelectedEffortIndex]);
                }

                break;

            case nameof(AwComposerState.FastMode):
                _ = SendRemoteOptionAsync(sessionEntry, AcpOptionKinds.Fast, composer.FastMode ? "true" : "false");
                break;

            case nameof(AwComposerState.ThinkingEnabled):
                _ = SendRemoteOptionAsync(sessionEntry, AcpOptionKinds.Thinking, composer.ThinkingEnabled ? "true" : "false");
                break;
        }
    }

    private async Task SendRemoteOptionAsync(
        RemoteAgentSessionEntry sessionEntry,
        string kind,
        string value,
        string? configId = null)
    {
        if (_disposed || string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        try
        {
            var ct = _disposeCts.Token;
            var client = await EnsureConnectedClientAsync(
                sessionEntry.HostId,
                isCloud: _clientRuntime.IsCloudHost(sessionEntry.HostId),
                ct).ConfigureAwait(false);
            if (client is null)
            {
                return;
            }

            await client.SetConversationOptionAsync(sessionEntry.ItemId, kind, value, configId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
    }

    private async Task SendRemotePromptAsync(
        string hostId,
        string itemId,
        AwComposerSendPayload payload,
        AwRemoteAgentGuiTabState remoteState)
    {
        if (_disposed || payload is null || string.IsNullOrWhiteSpace(payload.Text))
        {
            return;
        }

        try
        {
            var ct = _disposeCts.Token;
            var client = await EnsureConnectedClientAsync(
                hostId,
                isCloud: _clientRuntime.IsCloudHost(hostId),
                ct).ConfigureAwait(false);
            if (client is null)
            {
                RunOnUi(() => remoteState.LifecycleState = AwRemoteLifecycleState.Offline);
                return;
            }

            EnsureClientAttached(hostId, client);
            var attachmentPaths = payload.Attachments
                .Select(static a => a.FullPath)
                .OfType<string>()
                .Where(static p => !string.IsNullOrWhiteSpace(p))
                .ToList();
            await client.SendPromptAsync(
                itemId,
                payload.Text,
                attachmentPaths.Count > 0 ? attachmentPaths : null,
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            RunOnUi(() =>
            {
                if (!_disposed)
                {
                    remoteState.ErrorBanner = ex.Message;
                    remoteState.Session.ErrorBanner = ex.Message;
                }
            });
        }
    }

    private async Task CancelRemoteTurnAsync(string hostId, string itemId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId) || string.IsNullOrWhiteSpace(itemId))
        {
            return;
        }

        if (GetConnectedClient(hostId) is not { } client)
        {
            return;
        }

        try
        {
            await client.CancelTurnAsync(itemId, _disposeCts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private void ApplyAcpSnapshot(RemoteAgentSessionEntry sessionEntry, AcpSnapshotMessage snapshot)
    {
        var remoteState = sessionEntry.State;
        var session = remoteState.Session;
        remoteState.LifecycleState = AwRemoteLifecycleState.Connected;

        var agentChanged = false;
        if (!string.IsNullOrWhiteSpace(snapshot.AgentId)
            && !string.Equals(session.AgentId, snapshot.AgentId, StringComparison.OrdinalIgnoreCase))
        {
            session.AgentId = snapshot.AgentId;
            session.Composer.AgentId = snapshot.AgentId;
            sessionEntry.HasLiveModels = false;
            agentChanged = true;
        }

        if (!string.IsNullOrWhiteSpace(snapshot.AgentName))
        {
            session.AgentName = snapshot.AgentName;
            session.Composer.AgentName = snapshot.AgentName;
        }

        ApplyAcpStateString(remoteState, snapshot.ItemId, snapshot.State, snapshot.StatusDetail, snapshot.ErrorText);

        // One commit for the whole history: the timeline then jumps straight to the bottom instead of
        // laying out rows on the way there, which is most of the cost of opening a long remote session.
        session.BeginMessageBatch();
        try
        {
            session.Messages.Clear();
            foreach (var entry in snapshot.Entries)
            {
                session.Messages.Add(CreateTimelineMessage(entry, session));
            }
        }
        finally
        {
            session.EndMessageBatch();
        }

        ApplyRemoteQueuedPrompts(session, snapshot.QueuedPrompts);
        ApplyRemoteTasks(session, snapshot.Tasks);
        if (snapshot.Telemetry is not null)
        {
            ApplyRemoteTelemetry(session, snapshot.Telemetry);
        }

        if (agentChanged || session.Composer.EnginePicker.Engines.Count == 0)
        {
            PopulateRemoteHostCatalogInPicker(sessionEntry);
        }

        if (snapshot.Composer is not null)
        {
            ApplyRemoteComposer(sessionEntry, snapshot.Composer);
        }

        var isConnecting = string.Equals(snapshot.State, AcpStates.Connecting, StringComparison.OrdinalIgnoreCase);
        session.Composer.EnginePicker.IsLoadingModels = isConnecting && !sessionEntry.HasLiveModels;
    }

    private void ApplyAcpUpdate(RemoteAgentSessionEntry sessionEntry, AcpUpdateMessage update)
    {
        var session = sessionEntry.State.Session;
        sessionEntry.State.LifecycleState = AwRemoteLifecycleState.Connected;

        var agentChanged = false;
        if (!string.IsNullOrWhiteSpace(update.AgentId)
            && !string.Equals(session.AgentId, update.AgentId, StringComparison.OrdinalIgnoreCase))
        {
            session.AgentId = update.AgentId;
            session.Composer.AgentId = update.AgentId;
            sessionEntry.HasLiveModels = false;
            agentChanged = true;
        }

        if (!string.IsNullOrWhiteSpace(update.AgentName))
        {
            session.AgentName = update.AgentName;
            session.Composer.AgentName = update.AgentName;
        }

        if (update.State is not null || update.StatusDetail is not null || update.ErrorText is not null)
        {
            ApplyAcpStateString(sessionEntry.State, update.ItemId, update.State, update.StatusDetail, update.ErrorText);
        }

        if (update.Removed is { Count: > 0 })
        {
            var removedSet = new HashSet<string>(update.Removed, StringComparer.Ordinal);
            for (var i = session.Messages.Count - 1; i >= 0; i--)
            {
                if (removedSet.Contains(session.Messages[i].Id))
                {
                    session.Messages.RemoveAt(i);
                }
            }
        }

        if (update.Upserts is { Count: > 0 })
        {
            foreach (var upsert in update.Upserts)
            {
                UpsertTimelineMessage(session, upsert);
            }
        }

        if (update.BlockDeltas is { Count: > 0 })
        {
            foreach (var delta in update.BlockDeltas)
            {
                ApplyBlockDelta(session, delta);
            }
        }

        if (update.QueuedPrompts is not null)
        {
            ApplyRemoteQueuedPrompts(session, update.QueuedPrompts);
        }

        if (update.Tasks is not null)
        {
            ApplyRemoteTasks(session, update.Tasks);
        }

        if (update.Telemetry is not null)
        {
            ApplyRemoteTelemetry(session, update.Telemetry);
        }

        if (agentChanged)
        {
            PopulateRemoteHostCatalogInPicker(sessionEntry);
        }

        if (update.Composer is not null)
        {
            ApplyRemoteComposer(sessionEntry, update.Composer);
        }

        if (update.State is not null
            && !string.Equals(update.State, AcpStates.Connecting, StringComparison.OrdinalIgnoreCase))
        {
            session.Composer.EnginePicker.IsLoadingModels = false;
        }
    }

    private void ApplyRemoteComposer(RemoteAgentSessionEntry sessionEntry, AcpComposerMessage composer)
    {
        var session = sessionEntry.State.Session;
        var uiComposer = session.Composer;
        var picker = uiComposer.EnginePicker;

        sessionEntry.SyncingComposer = true;
        try
        {
            var activeAgentId = session.AgentId;
            if (!string.IsNullOrWhiteSpace(activeAgentId)
                && !picker.Engines.Any(e => string.Equals(e.Id, activeAgentId, StringComparison.OrdinalIgnoreCase)))
            {
                picker.Engines.Insert(0, new AwEngineTabItem(
                    Id: activeAgentId,
                    Name: string.IsNullOrWhiteSpace(session.AgentName) ? activeAgentId : session.AgentName,
                    AgentId: activeAgentId,
                    IsRunning: true));
            }

            if (composer.Models is { Count: > 0 })
            {
                sessionEntry.HasLiveModels = true;
                ReplaceEngineModels(
                    sessionEntry,
                    activeAgentId,
                    composer.Models.Select(static m => (
                        m.Id,
                        string.IsNullOrWhiteSpace(m.Label) ? m.Id : m.Label,
                        m.Detail,
                        m.Meta)),
                    composer.Model ?? uiComposer.SelectedModelId,
                    updateComposerSelection: true);
                picker.IsLoadingModels = false;
            }
            else if (!string.IsNullOrWhiteSpace(composer.Model))
            {
                var matched = picker.Models.FirstOrDefault(m =>
                    string.Equals(m.EngineId, activeAgentId, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(m.Id, composer.Model, StringComparison.OrdinalIgnoreCase));
                var label = matched?.Label ?? composer.Model;
                var iconKey = matched?.ModelIconKey ?? ModelIcons.KeyFor(composer.Model) ?? activeAgentId;
                uiComposer.SetSelectedModel(composer.Model, label, iconKey, suppressTransportSync: true);
                picker.SelectModel(composer.Model, activeAgentId);
            }

            if (!string.IsNullOrWhiteSpace(composer.Permission))
            {
                uiComposer.SelectPermission(MapFromCorePermission(composer.Permission));
            }

            uiComposer.ShowPermissionSelector = composer.Permissions is null || composer.Permissions.Count > 0;

            uiComposer.ModeChoices.Clear();
            if (composer.Modes is { Count: > 1 })
            {
                foreach (var mode in composer.Modes)
                {
                    var label = string.IsNullOrWhiteSpace(mode.Label) ? mode.Id : mode.Label;
                    var isSelected = string.Equals(mode.Id, composer.Mode, StringComparison.OrdinalIgnoreCase);
                    uiComposer.ModeChoices.Add(new AwChoiceItem(
                        Id: mode.Id,
                        Label: label,
                        Description: mode.Detail,
                        IsSelected: isSelected));
                    if (isSelected)
                    {
                        uiComposer.SelectedModeId = mode.Id;
                        uiComposer.SelectedModeLabel = label;
                    }
                }

                uiComposer.ShowModeSelector = true;
            }
            else
            {
                uiComposer.ShowModeSelector = false;
            }

            sessionEntry.EffortOptionIds.Clear();
            uiComposer.EffortLabels.Clear();
            picker.EffortLabels.Clear();
            if (composer.Efforts is { Count: > 0 })
            {
                var selectedIdx = 0;
                for (var i = 0; i < composer.Efforts.Count; i++)
                {
                    var effort = composer.Efforts[i];
                    var label = string.IsNullOrWhiteSpace(effort.Label) ? effort.Id : effort.Label;
                    sessionEntry.EffortOptionIds.Add(effort.Id);
                    uiComposer.EffortLabels.Add(label);
                    picker.EffortLabels.Add(label);
                    if (!string.IsNullOrWhiteSpace(composer.Effort)
                        && string.Equals(effort.Id, composer.Effort, StringComparison.OrdinalIgnoreCase))
                    {
                        selectedIdx = i;
                    }
                }

                uiComposer.SelectedEffortIndex = selectedIdx;
                picker.EffortIndex = selectedIdx;
                uiComposer.ShowEffortSelector = true;
            }
            else
            {
                uiComposer.ShowEffortSelector = false;
            }

            var showFast = composer.ShowFastToggle == true;
            var isFast = composer.FastMode == true;
            uiComposer.ShowFastToggle = showFast;
            picker.SupportsFastMode = showFast;
            uiComposer.FastMode = isFast;
            picker.FastMode = isFast;

            var showThinking = composer.ShowThinkingToggle == true;
            var isThinking = composer.ThinkingEnabled ?? true;
            uiComposer.ShowThinkingToggle = showThinking;
            picker.SupportsThinkingToggle = showThinking;
            uiComposer.ThinkingEnabled = isThinking;
            picker.ThinkingEnabled = isThinking;

            if (composer.CustomOptions is not null)
            {
                uiComposer.CustomConfigOptions.Clear();
                foreach (var opt in composer.CustomOptions)
                {
                    if (string.IsNullOrWhiteSpace(opt.Id))
                    {
                        continue;
                    }

                    var item = new AwCustomConfigOption
                    {
                        Id = opt.Id,
                        Name = string.IsNullOrWhiteSpace(opt.Name) ? opt.Id : opt.Name,
                        Description = opt.Description,
                        IsBoolean = opt.IsBoolean,
                        BoolValue = opt.BoolValue,
                        SelectedChoiceId = opt.SelectedValue ?? string.Empty,
                    };
                    if (opt.Choices is { Count: > 0 })
                    {
                        foreach (var choice in opt.Choices)
                        {
                            item.Choices.Add(new AwChoiceItem(
                                Id: choice.Id,
                                Label: string.IsNullOrWhiteSpace(choice.Label) ? choice.Id : choice.Label,
                                Description: choice.Detail,
                                IsSelected: string.Equals(choice.Id, opt.SelectedValue, StringComparison.Ordinal)));
                        }
                    }

                    uiComposer.CustomConfigOptions.Add(item);
                }
            }

            if (composer.Commands is not null)
            {
                var allItems = uiComposer.MentionPicker.AllItems;
                for (var i = allItems.Count - 1; i >= 0; i--)
                {
                    if (allItems[i].Category == AwMentionCategory.Commands)
                    {
                        allItems.RemoveAt(i);
                    }
                }

                foreach (var cmd in composer.Commands)
                {
                    if (string.IsNullOrWhiteSpace(cmd.Name))
                    {
                        continue;
                    }

                    var name = cmd.Name.TrimStart('/');
                    allItems.Add(new AwMentionRow(
                        Id: "cmd:" + name,
                        Title: "/" + name,
                        InsertText: "/" + name + " ",
                        Category: AwMentionCategory.Commands,
                        Subtitle: cmd.Description));
                }

                uiComposer.MentionPicker.NotifySlashCommandsChanged();
            }

            uiComposer.PromptSuggestion = string.IsNullOrWhiteSpace(composer.PromptSuggestion)
                ? null
                : composer.PromptSuggestion;
        }
        finally
        {
            sessionEntry.SyncingComposer = false;
        }
    }

    private static void ReplaceEngineModels(
        RemoteAgentSessionEntry sessionEntry,
        string engineId,
        IEnumerable<(string Id, string Label, string? Description, string? Meta)> items,
        string? currentModelId,
        bool updateComposerSelection)
    {
        if (string.IsNullOrWhiteSpace(engineId))
        {
            return;
        }

        var session = sessionEntry.State.Session;
        var uiComposer = session.Composer;
        var picker = uiComposer.EnginePicker;

        var pinnedIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = picker.Models.Count - 1; i >= 0; i--)
        {
            var existing = picker.Models[i];
            if (string.Equals(existing.EngineId, engineId, StringComparison.OrdinalIgnoreCase))
            {
                if (existing.IsPinned)
                {
                    pinnedIds.Add(existing.Id);
                }

                picker.Models.RemoveAt(i);
            }
        }

        var insertIndex = string.Equals(engineId, session.AgentId, StringComparison.OrdinalIgnoreCase)
            ? 0
            : picker.Models.Count;
        AwEngineModelItem? matched = null;
        var insertedCount = 0;
        foreach (var (id, label, description, meta) in items)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            var selected = !string.IsNullOrWhiteSpace(currentModelId)
                && string.Equals(id, currentModelId, StringComparison.OrdinalIgnoreCase);
            var iconKey = ModelIcons.KeyFor(id) ?? ModelIcons.KeyFor(label) ?? engineId;
            var modelItem = new AwEngineModelItem(
                Id: id,
                EngineId: engineId,
                Label: string.IsNullOrWhiteSpace(label) ? id : label,
                Description: description,
                Meta: meta,
                ModelIconKey: iconKey,
                IsPinned: pinnedIds.Contains(id),
                IsSelected: selected);
            picker.Models.Insert(insertIndex++, modelItem);
            insertedCount++;
            if (selected)
            {
                matched = modelItem;
            }
        }

        if (matched is null && insertedCount > 0)
        {
            var firstIndex = insertIndex - insertedCount;
            matched = picker.Models[firstIndex];
            picker.Models[firstIndex] = matched with { IsSelected = true };
        }

        if (updateComposerSelection && matched is not null)
        {
            uiComposer.SetSelectedModel(matched.Id, matched.Label, matched.ModelIconKey ?? engineId, suppressTransportSync: true);
            picker.SelectedEngineId = engineId;
            picker.SelectModel(matched.Id, engineId);
            picker.PreviewEffortModelLabel = matched.Label;
            picker.PreviewEffortModelIconKey = matched.ModelIconKey ?? engineId;
            uiComposer.ShowModelSelector = true;
        }
    }

    private static void ApplyRemoteQueuedPrompts(AwAgentGuiTabState session, IReadOnlyList<AcpQueuedPromptMessage>? prompts)
    {
        session.QueuedPrompts.QueuedPrompts.Clear();
        if (prompts is { Count: > 0 })
        {
            foreach (var q in prompts)
            {
                var preview = q.Text ?? string.Empty;
                session.QueuedPrompts.QueuedPrompts.Add(new AwQueuedPromptItem(
                    Id: q.Id,
                    PreviewText: preview,
                    FullTooltip: preview,
                    AttachmentCount: q.Attachments?.Count ?? 0));
            }
        }

        session.Composer.HasQueuedPrompts = session.QueuedPrompts.QueuedPrompts.Count > 0;
    }

    private static void ApplyRemoteTasks(AwAgentGuiTabState session, IReadOnlyList<AcpWorkflowTaskMessage>? tasks)
    {
        session.ActivityTray.WorkflowTasks.Clear();
        if (tasks is { Count: > 0 })
        {
            foreach (var task in tasks)
            {
                session.ActivityTray.WorkflowTasks.Add(new AwWorkflowTaskItem(
                    Id: task.Id,
                    DisplayId: task.Id,
                    DisplayTitle: task.Title,
                    Status: task.Status,
                    ActiveForm: task.ActiveForm,
                    Owner: task.Owner));
            }
        }

        session.ActivityTray.NotifyDerivedChanged();
    }

    private static void ApplyRemoteTelemetry(AwAgentGuiTabState session, AcpTelemetryMessage telemetry)
    {
        if (telemetry.ContextSize is > 0 && telemetry.ContextUsed is >= 0)
        {
            var percent = Math.Clamp((double)telemetry.ContextUsed.Value / telemetry.ContextSize.Value * 100.0, 0.0, 100.0);
            session.Composer.ContextUsagePercent = percent;
            session.Composer.ContextUsageText = string.Create(
                CultureInfo.InvariantCulture,
                $"{telemetry.ContextUsed.Value / 1000.0:0.#}k / {telemetry.ContextSize.Value / 1000.0:0.#}k");
        }

        if (telemetry.CurrentTps is > 0)
        {
            session.Composer.TelemetrySpeedText = string.Create(
                CultureInfo.InvariantCulture,
                $"{telemetry.CurrentTps.Value:0.#} tok/s");
        }
    }

    private static string MapFromCorePermission(string permission) => permission.Trim().ToLowerInvariant() switch
    {
        "acceptedits" or "accept_edits" or "auto_edit" => "acceptEdits",
        "plan" => "plan",
        "auto" => "auto",
        "dontask" or "dont_ask" => "dontAsk",
        "full" or "full_access" or "bypasspermissions" => "bypassPermissions",
        _ => "default",
    };

    private static string MapToCorePermission(string permission) => permission.Trim().ToLowerInvariant() switch
    {
        "acceptedits" or "accept_edits" or "auto_edit" => PermissionModes.AcceptEdits,
        "plan" => PermissionModes.Plan,
        "auto" => PermissionModes.Auto,
        "dontask" or "dont_ask" => PermissionModes.DontAsk,
        "full" or "full_access" or "bypasspermissions" => PermissionModes.Full,
        _ => PermissionModes.Default,
    };

    private void ApplyAcpStateString(
        AwRemoteAgentGuiTabState remoteState,
        string itemId,
        string? acpState,
        string? statusDetail,
        string? errorText)
    {
        var session = remoteState.Session;
        if (acpState is not null)
        {
            var isBusy = string.Equals(acpState, AcpStates.Working, StringComparison.OrdinalIgnoreCase)
                || string.Equals(acpState, AcpStates.Connecting, StringComparison.OrdinalIgnoreCase);
            session.IsBusy = isBusy;

            if (_activityService is not null)
            {
                var mapped = string.Equals(acpState, AcpStates.Working, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(acpState, AcpStates.Connecting, StringComparison.OrdinalIgnoreCase)
                    ? ItemActivity.Working
                    : string.Equals(acpState, AcpStates.Waiting, StringComparison.OrdinalIgnoreCase)
                        ? ItemActivity.Waiting
                        : string.Equals(acpState, AcpStates.Error, StringComparison.OrdinalIgnoreCase)
                            ? ItemActivity.Error
                            : ItemActivity.Idle;
                _activityService.ReportRemote(itemId, mapped);
            }
        }

        if (statusDetail is not null)
        {
            session.StatusText = statusDetail;
        }

        if (errorText is not null)
        {
            var normalizedError = string.IsNullOrWhiteSpace(errorText) ? null : errorText;
            remoteState.ErrorBanner = normalizedError;
            session.ErrorBanner = normalizedError;
        }
    }

    private static void UpsertTimelineMessage(AwAgentGuiTabState session, AcpEntryMessage entry)
    {
        var existingIndex = -1;
        for (var i = 0; i < session.Messages.Count; i++)
        {
            if (string.Equals(session.Messages[i].Id, entry.Id, StringComparison.Ordinal))
            {
                existingIndex = i;
                break;
            }
        }

        var mapped = CreateTimelineMessage(entry, session);
        if (existingIndex >= 0)
        {
            session.Messages[existingIndex] = mapped;
            return;
        }

        if (!string.IsNullOrWhiteSpace(entry.AfterId))
        {
            for (var i = 0; i < session.Messages.Count; i++)
            {
                if (string.Equals(session.Messages[i].Id, entry.AfterId, StringComparison.Ordinal))
                {
                    session.Messages.Insert(i + 1, mapped);
                    return;
                }
            }
        }

        session.Messages.Add(mapped);
    }

    private static void ApplyBlockDelta(AwAgentGuiTabState session, AcpBlockDeltaMessage delta)
    {
        if (string.IsNullOrWhiteSpace(delta.EntryId) || string.IsNullOrEmpty(delta.AppendText))
        {
            return;
        }

        var target = session.Messages.FirstOrDefault(m => string.Equals(m.Id, delta.EntryId, StringComparison.Ordinal));
        if (target is null)
        {
            target = new AwTimelineMessageItem
            {
                Id = delta.EntryId,
                Kind = AwTimelineItemKind.Assistant,
                AgentId = session.AgentId,
                AuthorName = session.AgentName,
                IsStreaming = delta.IsStreaming ?? true,
            };
            session.Messages.Add(target);
        }

        if (string.Equals(delta.Kind, AcpBlockKinds.Thought, StringComparison.OrdinalIgnoreCase))
        {
            target.ThinkingText += delta.AppendText;
        }
        else
        {
            target.MarkdownText += delta.AppendText;
            target.Text += delta.AppendText;
        }

        if (delta.IsStreaming is { } streaming)
        {
            target.IsStreaming = streaming;
        }
    }

    private static AwTimelineMessageItem CreateTimelineMessage(AcpEntryMessage entry, AwAgentGuiTabState session)
    {
        var kind = entry.Kind switch
        {
            AcpEntryKinds.User => AwTimelineItemKind.User,
            AcpEntryKinds.Permission or AcpEntryKinds.Question => AwTimelineItemKind.Approval,
            AcpEntryKinds.AgentSwitch => AwTimelineItemKind.System,
            _ => !string.IsNullOrWhiteSpace(entry.ErrorText) ? AwTimelineItemKind.Error : AwTimelineItemKind.Assistant,
        };

        var markdown = BuildEntryMarkdown(entry);
        var thinking = BuildEntryThinking(entry);
        return new AwTimelineMessageItem
        {
            Id = string.IsNullOrWhiteSpace(entry.Id) ? Guid.NewGuid().ToString("N")[..8] : entry.Id,
            Kind = kind,
            AgentId = entry.AgentId ?? session.AgentId,
            AuthorName = kind == AwTimelineItemKind.User ? "You" : (entry.AgentName ?? session.AgentName),
            Text = entry.Text ?? markdown,
            MarkdownText = markdown,
            ThinkingText = thinking,
            IsStreaming = entry.IsStreaming,
            LiveStatusText = entry.Duration ?? string.Empty,
        };
    }

    private static string BuildEntryMarkdown(AcpEntryMessage entry)
    {
        if (entry.Blocks is { Count: > 0 })
        {
            var sb = new StringBuilder();
            foreach (var block in entry.Blocks)
            {
                if (string.Equals(block.Kind, AcpBlockKinds.Markdown, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrEmpty(block.Text))
                {
                    if (sb.Length > 0)
                    {
                        sb.Append("\n\n");
                    }

                    sb.Append(block.Text);
                }
            }

            if (sb.Length > 0)
            {
                return sb.ToString();
            }
        }

        if (!string.IsNullOrWhiteSpace(entry.Text))
        {
            return entry.Text;
        }

        return entry.ErrorText ?? string.Empty;
    }

    private static string BuildEntryThinking(AcpEntryMessage entry)
    {
        if (entry.Blocks is { Count: > 0 })
        {
            var sb = new StringBuilder();
            foreach (var block in entry.Blocks)
            {
                if (string.Equals(block.Kind, AcpBlockKinds.Thought, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrEmpty(block.Text))
                {
                    if (sb.Length > 0)
                    {
                        sb.Append('\n');
                    }

                    sb.Append(block.Text);
                }
            }

            if (sb.Length > 0)
            {
                return sb.ToString();
            }
        }

        return entry.Thought ?? string.Empty;
    }

    private static List<AwFileTreeNode> BuildRemoteTreeNodes(
        IReadOnlyList<FileEntryMessage> entries,
        string rootPath,
        int depth,
        Dictionary<string, string>? statusByRemotePath = null)
    {
        var normalizedRoot = rootPath.TrimEnd('/', '\\');
        var sorted = entries
            .OrderByDescending(static e => e.IsDirectory)
            .ThenBy(static e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var nodes = new List<AwFileTreeNode>(sorted.Count);
        foreach (var entry in sorted)
        {
            var fullPath = string.IsNullOrWhiteSpace(entry.Path)
                ? (string.IsNullOrWhiteSpace(normalizedRoot) ? entry.Name : $"{normalizedRoot}/{entry.Name}")
                : entry.Path;
            var relativePath = fullPath.StartsWith(normalizedRoot + "/", StringComparison.Ordinal)
                ? fullPath[(normalizedRoot.Length + 1)..]
                : entry.Name;
            string? gitStatusLetter = null;
            statusByRemotePath?.TryGetValue(NormalizeRemotePath(fullPath), out gitStatusLetter);

            var node = new AwFileTreeNode(
                fullPath: fullPath,
                name: entry.Name,
                relativePath: relativePath,
                isDirectory: entry.IsDirectory,
                depth: depth,
                gitStatusLetter: gitStatusLetter)
            {
                HasUnloadedChildren = entry.IsDirectory,
            };
            nodes.Add(node);
        }

        return nodes;
    }

    private static ItemActivity MapRemoteActivity(string? activity)
    {
        if (string.Equals(activity, ItemActivities.Working, StringComparison.OrdinalIgnoreCase))
        {
            return ItemActivity.Working;
        }

        if (string.Equals(activity, ItemActivities.Waiting, StringComparison.OrdinalIgnoreCase))
        {
            return ItemActivity.Waiting;
        }

        if (string.Equals(activity, ItemActivities.Error, StringComparison.OrdinalIgnoreCase))
        {
            return ItemActivity.Error;
        }

        return ItemActivity.Idle;
    }

    private static string ExtractRemoteName(string remotePath)
    {
        var trimmed = remotePath.TrimEnd('/', '\\');
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return remotePath;
        }

        var idx = trimmed.LastIndexOfAny(['/', '\\']);
        return idx >= 0 && idx + 1 < trimmed.Length ? trimmed[(idx + 1)..] : trimmed;
    }

    private void RunOnUi(Action action)
    {
        if (_dispatcher is null || _dispatcher.CheckAccess())
        {
            action();
            return;
        }

        _dispatcher.Post(action);
    }

    private Task RunOnUiAsync(Action action, CancellationToken cancellationToken)
    {
        if (_dispatcher is null || _dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        return _dispatcher.InvokeAsync(action, cancellationToken);
    }

    private void NotifyChanged() => Changed?.Invoke(this, EventArgs.Empty);

    private sealed class RemoteAgentSessionEntry(string hostId, string itemId, AwRemoteAgentGuiTabState state)
    {
        public string HostId { get; } = hostId;

        public string ItemId { get; } = itemId;

        public AwRemoteAgentGuiTabState State { get; } = state;

        public bool SyncingComposer { get; set; }

        public bool HasLiveModels { get; set; }

        public List<string> EffortOptionIds { get; } = [];

        public PropertyChangedEventHandler? ComposerHandler { get; set; }
    }

    private sealed class HostTerminalFactory(
        AwRemoteProjectsBridge owner,
        string hostId,
        string itemId) : ITerminalConnectionFactory
    {
        private RemoteHostClient? _client;
        private ITerminalConnectionFactory? _inner;

        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows)
        {
            if (owner.GetConnectedClient(hostId) is not { } client)
            {
                _ = ReconnectInBackgroundAsync();
                var hostName = owner._clientRuntime.HostName(hostId);
                var why = owner._clientRuntime.ErrorOf(hostId) ?? "Not connected to the host.";
                return new UnavailableRemoteTerminalConnection($"{hostName}: {why}");
            }

            if (!ReferenceEquals(client, _client))
            {
                (_client, _inner) = (client, client.OpenTerminal(itemId, supportsClipboardWrite: true));
            }

            return _inner!.Start(spec, columns, rows);
        }

        private async Task ReconnectInBackgroundAsync()
        {
            if (owner._disposed || string.IsNullOrWhiteSpace(hostId))
            {
                return;
            }

            try
            {
                var isCloud = owner._clientRuntime.IsCloudHost(hostId);
                await owner.EnsureConnectedClientAsync(hostId, isCloud, owner._disposeCts.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or Octopus.Remote.Security.HandshakeException)
            {
            }
        }
    }

    private sealed class UnavailableRemoteTerminalConnection(string message) : ITerminalConnection
    {
        private readonly TaskCompletionSource<TerminalExit> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ProcessId => 0;

        public Task<TerminalExit> Exited => _exit.Task;

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return Encoding.UTF8.GetBytes("\u001b[31m" + message + "\u001b[0m\r\n");
            await Task.CompletedTask.ConfigureAwait(false);
            _exit.TrySetResult(new TerminalExit(null, null));
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight) => ValueTask.CompletedTask;

        public ValueTask SignalAsync(TerminalSignal signal) => ValueTask.CompletedTask;

        public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>(null);

        public ValueTask DisposeAsync()
        {
            _exit.TrySetResult(new TerminalExit(null, null));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class AttachedHostClient(
        RemoteHostClient client,
        IDisposable? watchAttachment,
        Action workspaceChangedHandler,
        Action<AcpUpdateMessage> acpUpdatedHandler,
        Action<ItemMessage> itemChangedHandler,
        Action agentCatalogChangedHandler) : IDisposable
    {
        public RemoteHostClient Client { get; } = client;

        public void Dispose()
        {
            Client.WorkspaceChanged -= workspaceChangedHandler;
            Client.AcpUpdated -= acpUpdatedHandler;
            Client.ItemChanged -= itemChangedHandler;
            Client.AgentCatalogChanged -= agentCatalogChangedHandler;
            watchAttachment?.Dispose();
        }
    }
}
