using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.Composition;
using Octopus.App.Explorer;
using Octopus.App.Files;
using Octopus.App.Remote;
using Octopus.App.Runtime;
using Octopus.App.Services;
using Octopus.Core.Projects;
using Octopus.Git;
using Octopus.Platform;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Security;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CloudExplorerAndGitIntegrationTests
{
    [Fact]
    public void Switching_from_local_git_project_to_cloud_clears_local_changes_and_loads_remote_git_and_files()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = CloudExplorerHarness.Create(ct);

        // Seed a local project with local Git repositories, changes, and search results.
        var localDir = Path.Combine(harness.Paths.Home, "local-repo");
        Directory.CreateDirectory(localDir);
        File.WriteAllText(Path.Combine(localDir, "LocalFile.cs"), "// local");

        var localProject = harness.Projects.AddProject(localDir, "OctopusLocal", activate: true);
        harness.Runtime.ExplorerState.ProjectPath = localDir;
        harness.Runtime.ExplorerState.ProjectName = localProject.Name;
        harness.Runtime.ExplorerState.WorkspaceBranchBanner = "local-main";
        var localGroup = new AwGitRepositoryGroup(localDir, "OctopusLocal", localDir, "local-main");
        localGroup.StagedChanges.Add(new GitChange(
            "Directory.Packages.props",
            Path.Combine(localDir, "Directory.Packages.props"),
            GitChangeKind.Modified,
            IsStaged: true));
        harness.Runtime.ExplorerState.GitRepositories.Add(localGroup);
        harness.Runtime.ExplorerState.SearchResults.Add(new AwSearchResultGroup(
            Path.Combine(localDir, "LocalFile.cs"),
            "LocalFile.cs",
            [new AwSearchResultMatch(Path.Combine(localDir, "LocalFile.cs"), "LocalFile.cs", 1, 1, "// local", 1, 5)]));

        Assert.Equal(1, harness.Runtime.ExplorerState.TotalGitChangeCount);

        // Connect and sync Octopus Cloud, then switch device via SidebarState (exact user flow in Figure 1).
        var cloudProject = harness.ConnectAndSyncProject(ct);
        harness.Runtime.SidebarState.SelectDevice(harness.HostId);

        WaitUntil(
            () => harness.Runtime.ExplorerState.GitRepositories.Count == 1
                && string.Equals(harness.Runtime.ExplorerState.GitRepositories[0].Branch, "feat/cloud-gateway", StringComparison.Ordinal)
                && harness.Runtime.ExplorerState.RootFiles.Any(static n => string.Equals(n.Name, "Gateway.cs", StringComparison.Ordinal)),
            TimeSpan.FromSeconds(5),
            ct);

        // Must NOT show any local repo/file residue.
        Assert.DoesNotContain(harness.Runtime.ExplorerState.GitRepositories, g => string.Equals(g.RootPath, localDir, StringComparison.Ordinal));
        Assert.Empty(harness.Runtime.ExplorerState.SearchResults);
        Assert.Equal("/home/octo/workspace/fastgateway", harness.Runtime.ExplorerState.ProjectPath);
        Assert.Equal("feat/cloud-gateway", harness.Runtime.ExplorerState.WorkspaceBranchBanner);
        Assert.True(harness.Runtime.ExplorerState.IsRemoteWorkspace);
        Assert.Equal("Remote · Octopus Cloud", harness.Runtime.ExplorerState.RemoteHostLabel);

        var remoteRepo = Assert.Single(harness.Runtime.ExplorerState.GitRepositories);
        Assert.Equal("/home/octo/workspace/fastgateway", remoteRepo.RootPath);
        var remoteChange = Assert.Single(remoteRepo.UnstagedChanges);
        Assert.Equal("Gateway.cs", remoteChange.Path);

        var gatewayNode = harness.Runtime.ExplorerState.RootFiles.First(static n => string.Equals(n.Name, "Gateway.cs", StringComparison.Ordinal));
        Assert.Equal("M", gatewayNode.GitStatusLetter);

        // Selecting the cloud project explicitly (passes non-null current.Path to RefreshExplorerAsync) must STILL load remote Explorer!
        WaitFor(harness.Runtime.SelectProjectAsync(cloudProject.Id, ct), TimeSpan.FromSeconds(5), ct);
        Assert.Single(harness.Runtime.ExplorerState.GitRepositories);
        Assert.Equal("feat/cloud-gateway", harness.Runtime.ExplorerState.WorkspaceBranchBanner);
        Assert.Contains(harness.Runtime.ExplorerState.RootFiles, static n => string.Equals(n.Name, "Gateway.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void Switching_to_empty_cloud_device_immediately_clears_previous_local_explorer_git_changes()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = CloudExplorerHarness.Create(ct, includeInitialProject: false);

        var localDir = Path.Combine(harness.Paths.Home, "local-repo");
        Directory.CreateDirectory(localDir);
        harness.Projects.AddProject(localDir, "OctopusLocal", activate: true);

        var localGroup = new AwGitRepositoryGroup(localDir, "OctopusLocal", localDir, "main");
        localGroup.StagedChanges.Add(new GitChange(
            "Local.cs",
            Path.Combine(localDir, "Local.cs"),
            GitChangeKind.Modified,
            IsStaged: true));
        harness.Runtime.ExplorerState.ProjectPath = localDir;
        harness.Runtime.ExplorerState.GitRepositories.Add(localGroup);
        harness.Runtime.ExplorerState.WorkspaceBranchBanner = "main";

        harness.Runtime.SidebarState.SelectDevice(harness.HostId);

        Assert.Empty(harness.Runtime.ExplorerState.GitRepositories);
        Assert.Equal(0, harness.Runtime.ExplorerState.TotalGitChangeCount);
        Assert.Null(harness.Runtime.ExplorerState.WorkspaceBranchBanner);
        Assert.Empty(harness.Runtime.ExplorerState.RootFiles);
    }

    [Fact]
    public void Remote_file_tab_reads_and_writes_via_remote_host_client_not_local_disk()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = CloudExplorerHarness.Create(ct);

        var cloudProject = harness.ConnectAndSyncProject(ct);
        harness.Projects.SetCurrent(cloudProject.Id);

        var remotePath = "/home/octo/workspace/fastgateway/Gateway.cs";
        var pane = harness.Runtime.OpenFileTab(remotePath);
        Assert.NotNull(pane);

        var fileView = Assert.IsType<AwFileTabView>(pane!.Content);
        Assert.True(fileView.State.IsRemoteFile);
        Assert.Equal(remotePath, fileView.State.Location.RemotePath);

        WaitUntil(
            () => string.Equals(fileView.State.Text, "// remote gateway content\n", StringComparison.Ordinal),
            TimeSpan.FromSeconds(5),
            ct);

        fileView.State.ApplyEditorText("// edited on cloud\n");
        var saved = WaitFor(fileView.State.SaveAsync(ct), TimeSpan.FromSeconds(5), ct);
        Assert.True(saved);
        Assert.Equal("// edited on cloud\n", harness.HostWorkspace.ReadStoredText(remotePath));
    }

    [Fact]
    public void CreateRemoteProjectAsync_calls_host_rpc_and_mirrors_host_assigned_project_id()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = CloudExplorerHarness.Create(ct);

        var created = WaitFor(
            harness.Runtime.RemoteProjectsBridge!.CreateRemoteProjectAsync(
                harness.HostId,
                "/home/octo/workspace/new-service",
                "new-service",
                ct),
            TimeSpan.FromSeconds(5),
            ct);

        Assert.NotNull(created);
        Assert.Equal("host-created-proj-99", created!.RemoteId);
        Assert.Equal(harness.HostId, created.RemoteHost);
        Assert.Equal("/home/octo/workspace/new-service", created.Path);
        Assert.Contains(harness.HostWorkspace.CreatedProjectPaths, static p => string.Equals(p, "/home/octo/workspace/new-service", StringComparison.Ordinal));
    }

    private static T WaitFor<T>(Task<T> task, TimeSpan timeout, CancellationToken ct) =>
        task.WaitAsync(timeout, ct).GetAwaiter().GetResult();

    private static void WaitFor(Task task, TimeSpan timeout, CancellationToken ct) =>
        task.WaitAsync(timeout, ct).GetAwaiter().GetResult();

    private static void WaitUntil(Func<bool> condition, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            ct.ThrowIfCancellationRequested();
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("Condition was not satisfied before the timeout elapsed.");
            }

            Thread.Sleep(15);
        }
    }

    private sealed class CloudExplorerHarness : IDisposable
    {
        private readonly DeviceIdentity _cloudHostIdentity;
        private readonly RemoteHostService _cloudHostService;
        private readonly List<Task> _serveTasks = [];

        public TempAppPaths Paths { get; }
        public IProjectService Projects { get; }
        public RemoteClientRuntime ClientRuntime { get; }
        public AwWorkbenchRuntime Runtime { get; }
        public FakeCloudExplorerHostWorkspace HostWorkspace { get; }
        public string HostId { get; }

        private CloudExplorerHarness(
            TempAppPaths paths,
            DeviceIdentity cloudHostIdentity,
            RemoteHostService cloudHostService,
            IProjectService projects,
            RemoteClientRuntime clientRuntime,
            AwWorkbenchRuntime runtime,
            FakeCloudExplorerHostWorkspace hostWorkspace,
            string hostId)
        {
            Paths = paths;
            _cloudHostIdentity = cloudHostIdentity;
            _cloudHostService = cloudHostService;
            Projects = projects;
            ClientRuntime = clientRuntime;
            Runtime = runtime;
            HostWorkspace = hostWorkspace;
            HostId = hostId;
        }

        public static CloudExplorerHarness Create(CancellationToken ct, bool includeInitialProject = true)
        {
            var paths = new TempAppPaths();
            Directory.CreateDirectory(paths.DataDirectory);
            Directory.CreateDirectory(paths.CacheDirectory);
            Directory.CreateDirectory(paths.Home);
            Directory.CreateDirectory(Path.Combine(paths.DataDirectory, "remote"));

            AwAppHost.Reset();
            AwAppHost.PlatformBackend = null;
            AwAppHost.ConfigureOverrides = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAppPaths>(paths));
                services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(paths)));
                services.Replace(ServiceDescriptor.Singleton(new UserHome(paths.Home)));
                services.Replace(ServiceDescriptor.Singleton(new AgentCustomizationService(paths.Home)));
            };

            var cloudHostIdentity = DeviceIdentity.Create();
            var hello = new HelloMessage
            {
                Protocol = RemoteProtocol.Version,
                MinProtocol = RemoteProtocol.Version,
                MaxProtocol = RemoteProtocol.LatestVersion,
                AppVersion = "2.0.0-test",
                Capabilities =
                [
                    RemoteMethods.CapabilityWorkspace,
                    RemoteMethods.CapabilityAcpGui,
                    RemoteMethods.CapabilityProjectGroups,
                ],
            };

            var hostWorkspace = new FakeCloudExplorerHostWorkspace(includeInitialProject);
            var cloudHostService = new RemoteHostService(
                cloudHostIdentity,
                () => new DeviceDescription("Octopus Cloud", DeviceKind.Cloud),
                new PairedPeerStore(Path.Combine(paths.DataDirectory, "remote", "cloud-devices.json")),
                hostWorkspace,
                hello);
            cloudHostService.OpenPairing(TimeSpan.FromMinutes(2));

            var projects = AwAppHost.Get<IProjectService>();
            var clientRuntime = AwAppHost.Get<RemoteClientRuntime>();
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            WaitFor(runtime.InitializeAsync(ct), TimeSpan.FromSeconds(10), ct);

            var harness = new CloudExplorerHarness(
                paths,
                cloudHostIdentity,
                cloudHostService,
                projects,
                clientRuntime,
                runtime,
                hostWorkspace,
                cloudHostIdentity.Id);

            clientRuntime.Dial = (_, _) =>
            {
                var (clientTransport, hostTransport) = InMemoryTransport.CreatePair();
                harness._serveTasks.Add(cloudHostService.ServeAsync(hostTransport, cancellationToken: ct));
                return Task.FromResult<IMessageTransport>(clientTransport);
            };

            var pairingLink = cloudHostService.CreatePairingLink(["ws://192.168.1.25:47600/"])!.ToString();
            WaitFor(clientRuntime.PairAsync(pairingLink, null, ct), TimeSpan.FromSeconds(10), ct);

            return harness;
        }

        public Project ConnectAndSyncProject(CancellationToken ct)
        {
            var connected = WaitFor(
                Runtime.RemoteProjectsBridge!.ConnectAndSyncDeviceAsync(HostId, isCloud: false, ct),
                TimeSpan.FromSeconds(5),
                ct);
            Assert.True(connected);

            var project = Projects.Projects.FirstOrDefault(p =>
                string.Equals(p.RemoteHost, HostId, StringComparison.Ordinal)
                && string.Equals(p.RemoteId, HostWorkspace.ProjectId, StringComparison.Ordinal));
            Assert.NotNull(project);
            return project!;
        }

        public void Dispose()
        {
            AwAppHost.Reset();
            _cloudHostService.DisposeAsync().AsTask().GetAwaiter().GetResult();
            _cloudHostIdentity.Dispose();
            Paths.Dispose();
        }
    }

    private sealed class FakeCloudExplorerHostWorkspace : IHostWorkspace
    {
        private readonly bool _includeInitialProject;
        private readonly ConcurrentDictionary<string, byte[]> _files = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, MemoryStream> _uploads = new(StringComparer.Ordinal);
        private readonly FakeRemoteGitBackend _git = new();

        public string ProjectId => "cloud-fastgateway";

        public List<string> CreatedProjectPaths { get; } = [];

        public FakeCloudExplorerHostWorkspace(bool includeInitialProject)
        {
            _includeInitialProject = includeInitialProject;
            _files["/home/octo/workspace/fastgateway/Gateway.cs"] = Encoding.UTF8.GetBytes("// remote gateway content\n");
        }

        public string? ReadStoredText(string path) =>
            _files.TryGetValue(path, out var bytes) ? Encoding.UTF8.GetString(bytes) : null;

        public HostInfoMessage Info { get; } = new()
        {
            Name = "Octopus Cloud",
            Os = "linux",
            AppVersion = "2.0.0-test",
            Home = "/home/octo",
        };

        public event Action? Changed
        {
            add { }
            remove { }
        }

        public event Action<ItemMessage>? ItemChanged
        {
            add { }
            remove { }
        }

        public Task<IReadOnlyList<ProjectMessage>> ListProjectsAsync() =>
            Task.FromResult<IReadOnlyList<ProjectMessage>>(
                _includeInitialProject
                    ?
                    [
                        new ProjectMessage
                        {
                            Id = ProjectId,
                            Name = "fastgateway",
                            Path = "/home/octo/workspace/fastgateway",
                        },
                    ]
                    : []);

        public Task<ProjectMessage> CreateProjectAsync(CreateProjectMessage request)
        {
            CreatedProjectPaths.Add(request.Path);
            return Task.FromResult(new ProjectMessage
            {
                Id = "host-created-proj-99",
                Name = string.IsNullOrWhiteSpace(request.Name) ? "new-service" : request.Name,
                Path = request.Path,
            });
        }

        public Task<IReadOnlyList<ItemMessage>> ListItemsAsync(string projectId) =>
            Task.FromResult<IReadOnlyList<ItemMessage>>([]);

        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request) => throw new NotSupportedException();
        public Task RemoveItemAsync(string itemId) => Task.CompletedTask;
        public Task RenameItemAsync(string itemId, string? title) => Task.CompletedTask;
        public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync() => Task.FromResult<IReadOnlyList<AgentMessage>>([]);
        public Task<IAcpAttachment> AttachConversationAsync(string itemId, Action<AcpUpdateMessage> updated) => throw new NotSupportedException();
        public Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink) => throw new NotSupportedException();
        public Task RestartAsync(string itemId) => Task.CompletedTask;
        public Task<string> ResolveAsync(string path) => Task.FromResult(path);

        public Task<IReadOnlyList<FileEntryMessage>> ListAsync(string directory)
        {
            if (string.Equals(directory.TrimEnd('/'), "/home/octo/workspace/fastgateway", StringComparison.Ordinal))
            {
                return Task.FromResult<IReadOnlyList<FileEntryMessage>>(
                [
                    new FileEntryMessage
                    {
                        Name = "Gateway.cs",
                        Path = "/home/octo/workspace/fastgateway/Gateway.cs",
                        IsDirectory = false,
                    },
                ]);
            }

            return Task.FromResult<IReadOnlyList<FileEntryMessage>>([]);
        }

        public Task<bool> ExistsAsync(string path) => Task.FromResult(_files.ContainsKey(path));

        public Task<(byte[] Data, long Size)> ReadAsync(string path, long offset, int length)
        {
            if (!_files.TryGetValue(path, out var data))
            {
                throw new RemoteException(RemoteMethods.NotFound, $"Not found: {path}");
            }

            var start = (int)Math.Min(offset, data.Length);
            var count = Math.Min(length, data.Length - start);
            var slice = count > 0 ? data[start..(start + count)] : [];
            return Task.FromResult((slice, (long)data.Length));
        }

        public Task WriteAsync(string path, string upload, byte[] data, bool last)
        {
            var ms = _uploads.GetOrAdd(upload, static _ => new MemoryStream());
            if (data.Length > 0)
            {
                ms.Write(data, 0, data.Length);
            }

            if (last)
            {
                _files[path] = ms.ToArray();
                _uploads.TryRemove(upload, out _);
                ms.Dispose();
            }

            return Task.CompletedTask;
        }

        public Task CreateFileAsync(string path)
        {
            _files[path] = [];
            return Task.CompletedTask;
        }

        public Task CreateDirectoryAsync(string path) => Task.CompletedTask;
        public Task RenameAsync(string path, string newPath) => Task.CompletedTask;
        public Task DeleteAsync(string path, bool isDirectory) => Task.CompletedTask;
        public Task<IDisposable> WatchAsync(string folder, Action changed) => Task.FromResult<IDisposable>(new NoopDisposable());
        public Task<BrowseFolderResultMessage> BrowseFolderAsync(BrowseFolderMessage request) => Task.FromResult(new BrowseFolderResultMessage());
        public Task<string> BrowseCreateDirectoryAsync(CreateBrowseFolderMessage request) => Task.FromResult("/home/octo");
        public Task<string> GitAsync(string method, string arguments) => RemoteGitDispatcher.CallAsync(_git, method, arguments);

        private sealed class FakeRemoteGitBackend : IGitService
        {
            public Task<string?> FindRepositoryRootAsync(string directory, CancellationToken cancellationToken = default) =>
                Task.FromResult<string?>(
                    directory.StartsWith("/home/octo/workspace/fastgateway", StringComparison.Ordinal)
                        ? "/home/octo/workspace/fastgateway"
                        : null);

            public Task<GitStatus?> GetStatusAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
                Task.FromResult<GitStatus?>(new GitStatus(
                    Branch: "feat/cloud-gateway",
                    Head: "abc1234567890",
                    Upstream: "origin/feat/cloud-gateway",
                    Ahead: 1,
                    Behind: 0,
                    Changes:
                    [
                        new GitChange(
                            "Gateway.cs",
                            "/home/octo/workspace/fastgateway/Gateway.cs",
                            GitChangeKind.Modified,
                            IsStaged: false),
                    ]));

            public Task<IReadOnlyList<GitCommit>> GetLogAsync(string repositoryRoot, int count = 50, CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlyList<GitCommit>>(
                [
                    new GitCommit("abc1234567890", "abc1234", "Cloud gateway commit", "octo", DateTimeOffset.UtcNow),
                ]);

            public Task<int> GetStashCountAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
                Task.FromResult(0);

            public Task<GitOperationState> GetOperationStateAsync(string repositoryRoot, IReadOnlyList<string>? knownConflictedPaths = null, CancellationToken cancellationToken = default) =>
                Task.FromResult(GitOperationState.Idle);

            public Task<IReadOnlyList<GitCommit>> GetLogPageAsync(string repositoryRoot, int count, int skip, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<GitCommit>>([]);
            public Task<IReadOnlyList<GitGraphCommit>> GetBranchGraphAsync(string repositoryRoot, int count = 20, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<GitGraphCommit>>([]);
            public Task<GitFileDiff?> GetFileDiffAsync(string repositoryRoot, string path, bool staged, string? originalPath = null, CancellationToken cancellationToken = default) => Task.FromResult<GitFileDiff?>(null);
            public Task<GitDirectories?> GetGitDirectoriesAsync(string directory, CancellationToken cancellationToken = default) => Task.FromResult<GitDirectories?>(null);
            public Task<GitCommandResult> StageAsync(string repositoryRoot, IReadOnlyList<string> paths, CancellationToken cancellationToken = default) => Task.FromResult(new GitCommandResult(true));
            public Task<GitCommandResult> UnstageAsync(string repositoryRoot, IReadOnlyList<string> paths, CancellationToken cancellationToken = default) => Task.FromResult(new GitCommandResult(true));
            public Task<GitCommandResult> CommitAsync(string repositoryRoot, string message, CancellationToken cancellationToken = default) => Task.FromResult(new GitCommandResult(true));
            public Task<GitCommandResult> AmendAsync(string repositoryRoot, string? message, CancellationToken cancellationToken = default) => Task.FromResult(new GitCommandResult(true));
            public Task<string?> GetLastCommitMessageAsync(string repositoryRoot, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
            public Task<GitCommandResult> DiscardAsync(string repositoryRoot, IReadOnlyList<string> paths, CancellationToken cancellationToken = default) => Task.FromResult(new GitCommandResult(true));
            public Task<GitCommandResult> DeleteUntrackedAsync(string repositoryRoot, IReadOnlyList<string> paths, CancellationToken cancellationToken = default) => Task.FromResult(new GitCommandResult(true));
            public Task<IReadOnlyList<GitBranch>> GetBranchesAsync(string repositoryRoot, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<GitBranch>>([]);
            public Task<GitCommandResult> SwitchBranchAsync(string repositoryRoot, string name, bool isRemote, CancellationToken cancellationToken = default) => Task.FromResult(new GitCommandResult(true));
            public Task<GitCommandResult> CreateBranchAsync(string repositoryRoot, string name, CancellationToken cancellationToken = default) => Task.FromResult(new GitCommandResult(true));
            public Task<GitCommandResult> DeleteBranchAsync(string repositoryRoot, string name, bool force, CancellationToken cancellationToken = default) => Task.FromResult(new GitCommandResult(true));
            public Task<bool> IsValidBranchNameAsync(string repositoryRoot, string name, CancellationToken cancellationToken = default) => Task.FromResult(true);
            public Task<GitCommandResult> FetchAsync(string repositoryRoot, CancellationToken cancellationToken = default) => Task.FromResult(new GitCommandResult(true));
            public Task<GitCommandResult> PullAsync(string repositoryRoot, CancellationToken cancellationToken = default) => Task.FromResult(new GitCommandResult(true));
            public Task<GitCommandResult> PushAsync(string repositoryRoot, CancellationToken cancellationToken = default) => Task.FromResult(new GitCommandResult(true));
            public Task<GitCommandResult> StashAsync(string repositoryRoot, string? message, CancellationToken cancellationToken = default) => Task.FromResult(new GitCommandResult(true));
            public Task<GitCommandResult> StashPopAsync(string repositoryRoot, CancellationToken cancellationToken = default) => Task.FromResult(new GitCommandResult(true));
            public Task<IReadOnlyList<GitCommitFile>> GetCommitFilesAsync(string repositoryRoot, string commit, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<GitCommitFile>>([]);
            public Task<GitFileDiff?> GetCommitFileDiffAsync(string repositoryRoot, string commit, string path, string? originalPath = null, CancellationToken cancellationToken = default) => Task.FromResult<GitFileDiff?>(null);
            public Task<IReadOnlyList<GitWorktree>> GetWorktreesAsync(string repositoryRoot, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<GitWorktree>>([]);
            public Task<GitCommandResult> AddWorktreeAsync(string repositoryRoot, string path, string branch, string? baseRef = null, bool createBranch = true, bool isRemote = false, CancellationToken cancellationToken = default) => Task.FromResult(new GitCommandResult(true));
            public Task<GitCommandResult> RemoveWorktreeAsync(string repositoryRoot, string path, bool force = false, CancellationToken cancellationToken = default) => Task.FromResult(new GitCommandResult(true));
            public Task<GitCommandResult> PruneWorktreesAsync(string repositoryRoot, CancellationToken cancellationToken = default) => Task.FromResult(new GitCommandResult(true));
            public Task<GitObjectReadResult> ReadObjectTextAsync(string repositoryRoot, string gitRef, string relativePath, int maxBytes = 2 * 1024 * 1024, CancellationToken cancellationToken = default) => Task.FromResult(new GitObjectReadResult(GitObjectReadStatus.NotFound));
            public Task<GitCommandResult> StagePatchAsync(string repositoryRoot, string unifiedPatch, CancellationToken cancellationToken = default) => Task.FromResult(new GitCommandResult(true));
            public Task<string?> GetHeadHashAsync(string repositoryRoot, CancellationToken cancellationToken = default) => Task.FromResult<string?>("abc1234567890");
            public Task<GitWorkspaceCleanupProbe> ProbeWorkspaceCleanupAsync(string repositoryRoot, string worktreePath, string? baseRef = null, CancellationToken cancellationToken = default, bool allowObjectWrites = true) =>
                Task.FromResult(new GitWorkspaceCleanupProbe(null, null, null, 0, false, false, false, false, 0, null, false, 0, StatusUnavailable: true));
        }

        private sealed class NoopDisposable : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }
}
