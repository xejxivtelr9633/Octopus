using System.Text.Json.Nodes;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.Collab;
using Octopus.App.Common;
using Octopus.App.Services;
using Octopus.App.Services.Workspaces;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Git;
using Octopus.Platform;
using Octopus.Platform.Unix;
using Octopus.Remote.Protocol;
using Octopus.Runtime;
using Octopus.Runtime.Headless;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary><c>delegate_task</c> with isolation and on other computers, and the tools that look after the worktrees it makes.</summary>
public sealed class CollabDelegationTests : IDisposable
{
    private const string HostId = "host-studio";

    private readonly TempAppPaths _paths = new();
    private readonly InMemoryTestSettingsStore _settings = new();
    private readonly FakeSessionHost _sessions = new();
    private readonly FakeDevices _devices = new();
    private readonly FakeDeviceWorkspaces _deviceWorkspaces;
    private readonly ProjectService _projects;
    private readonly HeadlessCollabHandler _handler;
    private readonly GitService _gitService;
    private readonly string? _git;
    private readonly string _repo;
    private readonly Project _project;
    private readonly ProjectItem _lead;

    public CollabDelegationTests()
    {
        _settings.Update(static s => s.Agents.Collab.Enabled = true);
        _repo = Path.Combine(_paths.Root, "repo");
        Directory.CreateDirectory(_repo);
        var locator = new UnixExecutableLocator();
        _git = locator.FindAll("git", Environment.GetEnvironmentVariable("PATH")).FirstOrDefault();
        _gitService = new GitService(new ProcessRunner(), locator, new PathEnvironment());
        _projects = new ProjectService(new JsonProjectStore(_paths), new PathComparer(!OperatingSystem.IsLinux()), _settings);
        _project = _projects.AddProject(_repo, "repo");
        _lead = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Lead", Surface = AgentSurface.Gui };
        _projects.AddItem(_project, _lead);
        _deviceWorkspaces = new FakeDeviceWorkspaces(_projects);
        _handler = new HeadlessCollabHandler(
            _projects, new AgentCatalog(_paths), new FakeAgentScanner(), _settings, () => _sessions,
            git: _gitService, paths: _paths, devices: _devices, deviceWorkspaces: _deviceWorkspaces);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _handler.Dispose();
        _paths.Dispose();
    }

    [Fact]
    public async Task Worktree_isolation_gives_the_delegate_its_own_branch_and_folder()
    {
        InitRepository();

        var result = await CallAsync("delegate_task", new() { ["target"] = "codex", ["goal"] = "Refactor", ["isolation"] = "worktree" });

        var workspace = Assert.Single(_project.Workspaces);
        var item = _projects.FindItem(Text(result, "item_id"))!;
        Assert.Equal("codex", item.AgentId);
        Assert.Equal("worktree", item.CollabIsolation);
        Assert.Equal(workspace.Id, item.WorkspaceId);
        Assert.Equal(_lead.Id, item.ParentItemId);
        Assert.True(workspace.IsDelegated);
        Assert.StartsWith("collab/codex-", workspace.Branch, StringComparison.Ordinal);
        Assert.StartsWith(_paths.DataDirectory, workspace.Path, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(workspace.Path, "README.md")));
        Assert.Equal(Git(_repo, "rev-parse", "HEAD"), workspace.InitialHead);
        Assert.Contains(workspace.Branch, _sessions.PromptOf(item.Id), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Worktree_asked_for_outside_git_is_an_error_but_as_the_default_falls_back_to_shared()
    {
        var error = await CallAsync("delegate_task", new() { ["prompt"] = "Refactor", ["isolation"] = "worktree" }, expectError: true);
        Assert.Contains("worktree", Text(error, "error"), StringComparison.Ordinal);
        Assert.Single(_project.Items);

        _settings.Update(static s => s.Agents.Collab.DefaultIsolation = CollabIsolationMode.Worktree);
        var result = await CallAsync("delegate_task", new() { ["prompt"] = "Refactor" });
        Assert.Equal("shared", Text(result, "isolation"));
        Assert.NotNull(result["note"]);
        Assert.Empty(_project.Workspaces);
    }

    [Fact]
    public async Task Read_only_isolation_starts_the_delegate_in_plan_mode()
    {
        var result = await CallAsync("delegate_task", new() { ["prompt"] = "Audit", ["isolation"] = "read_only" });

        var item = _projects.FindItem(Text(result, "item_id"))!;
        Assert.Equal(PermissionModes.Plan, item.Launch?.Permission);
        Assert.Equal("read_only", item.CollabIsolation);
        Assert.False(result["isolation_enforced"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Worktree_of_a_delegate_that_never_started_is_taken_back()
    {
        InitRepository();
        _sessions.AcceptsPrompts = false;

        _ = await CallAsync("delegate_task", new() { ["prompt"] = "Refactor", ["isolation"] = "worktree" }, expectError: true);

        Assert.Empty(_project.Workspaces);
        Assert.Equal([_lead], _project.Items);
        Assert.Equal("", Git(_repo, "branch", "--list", "collab/*"));
        Assert.Single(Git(_repo, "worktree", "list").Split('\n'));
    }

    [Fact]
    public async Task Local_worktree_is_kept_while_it_has_uncommitted_files_and_removed_with_force()
    {
        InitRepository();
        var delegated = await CallAsync("delegate_task", new() { ["prompt"] = "Refactor", ["isolation"] = "worktree" });
        var workspace = Assert.Single(_project.Workspaces);
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "new.txt"), "x", Ct);
        var taskId = Text(delegated, "task_id");

        var status = await CallAsync("workspace_status", new() { ["task_id"] = taskId });
        Assert.Equal(1, status["changed_files"]!.GetValue<int>());
        var kept = await CallAsync("remove_workspace", new() { ["task_id"] = taskId });
        Assert.False(kept["removed"]!.GetValue<bool>());
        Assert.Equal("uncommitted_changes", Text(kept, "reason"));
        Assert.True(Directory.Exists(workspace.Path));

        var removed = await CallAsync("remove_workspace", new() { ["task_id"] = taskId, ["force"] = true, ["delete_branch"] = true });
        Assert.True(removed["removed"]!.GetValue<bool>());
        Assert.False(Directory.Exists(workspace.Path));
        Assert.Empty(_project.Workspaces);
        Assert.Equal([_lead], _project.Items);
    }

    [Fact]
    public async Task Only_the_session_that_delegated_may_touch_the_worktree()
    {
        InitRepository();
        var delegated = await CallAsync("delegate_task", new() { ["prompt"] = "Refactor", ["isolation"] = "worktree" });
        var outsider = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Other", Surface = AgentSurface.Gui };
        _projects.AddItem(_project, outsider);

        foreach (var caller in new[] { outsider.Id, Text(delegated, "item_id") })
        {
            _ = await CallAsync(
                "remove_workspace",
                new() { ["workspace_id"] = Text(delegated, "workspace_id"), ["force"] = true },
                expectError: true,
                caller: caller);
        }
        Assert.Single(_project.Workspaces);
    }

    [Fact]
    public async Task Device_must_be_allowed_by_the_user_before_anything_runs_there()
    {
        var error = await CallAsync("delegate_task", new() { ["prompt"] = "Build", ["device"] = HostId }, expectError: true);
        Assert.Contains("allow", Text(error, "error"), StringComparison.Ordinal);
        Assert.Empty((await CallAsync("list_peers", []))["devices"]!.AsArray());

        AllowDevice();
        _settings.Update(static s => s.Agents.Collab.AllowRemoteHosts = false);
        _ = await CallAsync("delegate_task", new() { ["prompt"] = "Build", ["device"] = HostId }, expectError: true);
        Assert.Empty(_devices.Connection.Created);
        Assert.Single(_project.Items);
    }

    [Fact]
    public async Task Device_delegation_runs_there_and_its_answer_reaches_the_caller()
    {
        AllowDevice();

        var result = await CallAsync("delegate_task", new() { ["target"] = "codex", ["device"] = "studio", ["goal"] = "Build it" });

        var request = Assert.Single(_devices.Connection.Created);
        Assert.Equal("remote-project", request.ProjectId);
        Assert.Equal("remote-ws", request.WorkspaceId);
        Assert.Equal(ItemSurfaces.Gui, request.Surface);
        Assert.Equal(PermissionModes.Full, request.Permission);
        Assert.Equal(_lead.Id, request.OriginSessionId);
        Assert.Contains("Build it", request.Prompt, StringComparison.Ordinal);
        var item = _projects.FindItem("remote-item")!;
        Assert.Equal(_lead.Id, item.ParentItemId);
        Assert.Equal("worktree", item.CollabIsolation);
        Assert.Equal(HostId, ExecutionTargets.For(_project, item).HostId);
        Assert.False(_sessions.HasSession("remote-item"));

        _devices.Connection.Finish("All green.");
        var reply = await ReplyAsync(Text(result, "thread_id"));

        Assert.Equal("agreed", Text(reply, "outcome"));
        Assert.Contains("All green.", Text(reply, "summary"), StringComparison.Ordinal);
        Assert.Contains("octopus/device/studio/", Text(reply, "summary"), StringComparison.Ordinal);
        Assert.Equal(1, _deviceWorkspaces.Fetches);
        Assert.Equal(ItemActivity.Idle, _devices.Activity["remote-item"]);
    }

    [Fact]
    public async Task Device_delegation_without_auto_fetch_leaves_the_work_there()
    {
        AllowDevice();
        var result = await CallAsync("delegate_task", new() { ["prompt"] = "Build", ["device"] = HostId, ["auto_fetch"] = false });

        _devices.Connection.Finish("Done.");
        _ = await ReplyAsync(Text(result, "thread_id"));

        Assert.Equal(0, _deviceWorkspaces.Fetches);
    }

    [Fact]
    public async Task Device_that_cannot_start_the_agent_leaves_no_session_or_workspace_behind()
    {
        AllowDevice();
        _devices.Connection.CreateError = new RemoteException(RemoteMethods.NotAllowed, "no GUI");

        var error = await CallAsync("delegate_task", new() { ["prompt"] = "Build", ["device"] = HostId }, expectError: true);

        Assert.Contains("no GUI", Text(error, "error"), StringComparison.Ordinal);
        Assert.Empty(_project.Workspaces);
        Assert.Equal([_lead], _project.Items);
    }

    [Theory]
    [InlineData("isolation", "shared")]
    [InlineData("isolation", "read_only")]
    [InlineData("permission", "root")]
    [InlineData("agent_id", "gemini")]
    public async Task Device_delegation_refuses_what_it_cannot_honour(string key, string value)
    {
        AllowDevice();
        _ = await CallAsync("delegate_task", new() { ["prompt"] = "Build", ["device"] = HostId, [key] = value }, expectError: true);
        Assert.Empty(_devices.Connection.Created);
        Assert.Empty(_project.Workspaces);
    }

    [Fact]
    public async Task Follow_up_message_and_reading_go_to_the_device_and_never_start_a_local_agent()
    {
        AllowDevice();
        var first = await CallAsync("delegate_task", new() { ["prompt"] = "Build", ["device"] = HostId });
        _devices.Connection.Finish("Done.");
        _ = await ReplyAsync(Text(first, "thread_id"));

        var sent = await CallAsync("send_message", new() { ["item_id"] = "remote-item", ["message"] = "Now test it" });
        Assert.Contains("Now test it", Assert.Single(_devices.Connection.Prompts), StringComparison.Ordinal);
        _devices.Connection.Finish("Tests pass.");
        var reply = await ReplyAsync(Text(sent, "thread_id"));
        var read = await CallAsync("read_session", new() { ["item_id"] = "remote-item" });

        Assert.Contains("Tests pass.", Text(reply, "summary"), StringComparison.Ordinal);
        Assert.DoesNotContain("Done.", Text(reply, "summary"), StringComparison.Ordinal);
        Assert.Contains("Tests pass.", Text(read, "summary"), StringComparison.Ordinal);
        Assert.False(_sessions.HasSession("remote-item"));
    }

    [Fact]
    public async Task Cancelling_stops_the_turn_on_the_device_without_reporting_an_answer()
    {
        AllowDevice();
        var result = await CallAsync("delegate_task", new() { ["prompt"] = "Build", ["device"] = HostId });

        _ = await CallAsync("cancel_task", new() { ["task_id"] = Text(result, "task_id") });

        Assert.Equal(["remote-item"], _devices.Connection.Cancelled);
        Assert.Equal(ItemActivity.Idle, _devices.Activity["remote-item"]);
    }

    [Fact]
    public async Task Turn_waiting_for_the_user_is_announced_once_and_then_answered()
    {
        var connection = _devices.Connection;
        var waits = 0;
        connection.Snapshot.State = AcpStates.Waiting;
        var run = new CollabDeviceTurn(_devices, HostId, "remote-item", new HashSet<string>(), () => Interlocked.Increment(ref waits)).RunAsync(Ct);
        await WaitUntilAsync(() => Volatile.Read(ref waits) == 1);

        connection.Push(new AcpUpdateMessage { ItemId = "remote-item", Sequence = 1, StatusDetail = "still waiting" });
        connection.Push(new AcpUpdateMessage
        {
            ItemId = "remote-item",
            Sequence = 2,
            State = AcpStates.Ready,
            Upserts = [new AcpEntryMessage { Id = "a", Kind = AcpEntryKinds.Assistant, Text = "Approved and done." }],
        });

        Assert.Equal("Approved and done.", (await run.WaitAsync(TimeSpan.FromSeconds(5), Ct)).Answer);
        Assert.Equal(1, waits);
    }

    [Fact]
    public async Task Turn_is_picked_up_again_after_the_connection_was_lost()
    {
        var lost = _devices.Connection;
        lost.Snapshot.State = AcpStates.Working;
        var run = new CollabDeviceTurn(_devices, HostId, "remote-item", new HashSet<string>()).RunAsync(Ct);
        await WaitUntilAsync(() => _devices.Activity.GetValueOrDefault("remote-item") == ItemActivity.Working);

        _devices.Connection = new FakeConnection();
        _devices.Connection.Finish("Finished while you were away.");
        lost.Close();

        Assert.Equal("Finished while you were away.", (await run.WaitAsync(TimeSpan.FromSeconds(10), Ct)).Answer);
    }

    [Fact]
    public async Task Turn_of_a_session_closed_on_the_device_ends_with_an_error()
    {
        _devices.Connection.AttachError = new RemoteException(RemoteMethods.NotFound, "Item not found");

        var result = await new CollabDeviceTurn(_devices, HostId, "remote-item", new HashSet<string>()).RunAsync(Ct);

        Assert.Null(result.Answer);
        Assert.Contains("closed", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_session_of_another_computer_is_never_launched_here()
    {
        var workspace = _projects.AddWorkspace(_project, FakeDeviceWorkspaces.NewWorkspace(_repo));
        var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", WorkspaceId = workspace.Id, WorkingDirectory = _repo };

        Assert.False(AgentLaunchPaths.TryValidateWorkingDirectory(_project, item, out _, out var error));
        Assert.Contains("Studio", error, StringComparison.Ordinal);
    }

    private void AllowDevice() =>
        _settings.Update(static s => s.Agents.Collab.Devices[HostId] = new CollabDeviceOptions { Mentionable = true });

    private void InitRepository()
    {
        Assert.SkipWhen(_git is null, "git is not installed");
        Git(_repo, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(_repo, "README.md"), "hello\n");
        Git(_repo, "add", ".");
        Git(_repo, "commit", "-q", "-m", "initial");
    }

    private string Git(string directory, params string[] args)
    {
        string[] settings =
        [
            "-C", directory, "-c", "commit.gpgsign=false", "-c", "core.hooksPath=/dev/null",
            "-c", "user.name=Tester", "-c", "user.email=t@example.com",
        ];
        var result = new ProcessRunner().RunAsync(_git!, [.. settings, .. args], cancellationToken: Ct).GetAwaiter().GetResult();
        Assert.True(result.Succeeded, result.StandardError);
        return result.StandardOutput.Trim();
    }

    private async Task<JsonObject> CallAsync(string tool, JsonObject args, bool expectError = false, string? caller = null)
    {
        var result = await _handler.CallToolAsync(caller ?? _lead.Id, tool, args, Ct);
        Assert.Equal(expectError, result["isError"]?.GetValue<bool>() ?? false);
        var text = result["content"]?[0]?["text"]?.GetValue<string>();
        // Errors are plain sentences for the agent.
        return expectError ? new JsonObject { ["error"] = text } : Assert.IsType<JsonObject>(JsonNode.Parse(text!));
    }

    private async Task<JsonObject> ReplyAsync(string threadId)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var events = (await CallAsync("await_events", new() { ["timeout_seconds"] = 1, ["after_seq"] = 0 }))["events"]!.AsArray();
            if (events.OfType<JsonObject>().LastOrDefault(e => Text(e, "kind") == "reply_thread" && Text(e, "thread_id") == threadId) is { } reply)
            {
                return reply;
            }
        }
        throw new TimeoutException("No answer arrived.");
    }

    private static string Text(JsonObject json, string key) => json[key]?.GetValue<string>() ?? "";

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(10, Ct);
        Assert.True(condition());
    }

    private sealed class PathEnvironment : ILoginEnvironment
    {
        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(
                new Dictionary<string, string> { ["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? "" });
    }

    private sealed class FakeDevices : ICollabDevices
    {
        public FakeConnection Connection { get; set; } = new();

        public System.Collections.Concurrent.ConcurrentDictionary<string, ItemActivity> Activity { get; } = new();

        public string LocalDeviceName => "Laptop";

        public string? LocalDeviceId => "laptop";

        public IReadOnlyList<CollabDevice> ListDevices() =>
            [new(HostId, "Studio", true, [new("claude", "Claude Code", true), new("codex", "Codex", false)])];

        public string HostName(string hostId) => "Studio";

        public Task<ICollabDeviceConnection> ConnectAsync(string hostId, CancellationToken cancellationToken) =>
            Task.FromResult<ICollabDeviceConnection>(Connection);

        public void ReportActivity(string itemId, ItemActivity activity) => Activity[itemId] = activity;
    }

    private sealed class FakeConnection : ICollabDeviceConnection
    {
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Lock _gate = new();
        private long _sequence;

        public AcpSnapshotMessage Snapshot { get; } = new() { ItemId = "remote-item", State = AcpStates.Ready };

        public List<CreateItemMessage> Created { get; } = [];

        public List<string> Prompts { get; } = [];

        public List<string> Cancelled { get; } = [];

        public Exception? CreateError { get; set; }

        public Exception? AttachError { get; set; }

        public bool SupportsGuiSessions => true;

        public Task Completion => _completion.Task;

        public event Action<AcpUpdateMessage>? Updated;

        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request, CancellationToken cancellationToken)
        {
            if (CreateError is not null) return Task.FromException<ItemMessage>(CreateError);
            Created.Add(request);
            return Task.FromResult(new ItemMessage { Id = "remote-item", ProjectId = request.ProjectId, AgentId = request.AgentId });
        }

        public Task<AcpSnapshotMessage> AttachAsync(string itemId, CancellationToken cancellationToken)
        {
            if (AttachError is not null) return Task.FromException<AcpSnapshotMessage>(AttachError);
            lock (_gate)
            {
                return Task.FromResult(new AcpSnapshotMessage
                {
                    ItemId = itemId,
                    State = Snapshot.State,
                    Sequence = _sequence,
                    Entries = [.. Snapshot.Entries],
                });
            }
        }

        public Task PromptAsync(string itemId, string text, CancellationToken cancellationToken)
        {
            Prompts.Add(text);
            return Task.CompletedTask;
        }

        public Task CancelTurnAsync(string itemId, CancellationToken cancellationToken)
        {
            Cancelled.Add(itemId);
            return Task.CompletedTask;
        }

        public void Finish(string answer)
        {
            var entry = new AcpEntryMessage { Id = Guid.NewGuid().ToString("N"), Kind = AcpEntryKinds.Assistant, Text = answer };
            AcpUpdateMessage update;
            lock (_gate)
            {
                Snapshot.Entries.Add(entry);
                Snapshot.State = AcpStates.Ready;
                update = new AcpUpdateMessage { ItemId = "remote-item", Sequence = ++_sequence, State = AcpStates.Ready, Upserts = [entry] };
            }
            Updated?.Invoke(update);
        }

        public void Push(AcpUpdateMessage update) => Updated?.Invoke(update);

        public void Close() => _completion.TrySetResult();
    }

    private sealed class FakeDeviceWorkspaces(ProjectService projects) : IDeviceWorkspaces
    {
        public int Fetches { get; private set; }

        public static ProjectWorkspace NewWorkspace(string path) => new()
        {
            Name = "collab/task",
            Branch = "collab/task",
            Path = path,
            IsDelegated = true,
            InitialHead = "base",
            Device = new WorkspaceDeviceBinding
            {
                HostId = HostId,
                HostName = "Studio",
                RemoteProjectId = "remote-project",
                RemoteWorkspaceId = "remote-ws",
            },
        };

        public Task<DeviceWorkspaceCreation> CreateDelegatedAsync(
            Project project,
            string hostId,
            string branch,
            string baseDirectory,
            string? originSession,
            string? originSessionId,
            CancellationToken cancellationToken) =>
            Task.FromResult(new DeviceWorkspaceCreation(projects.AddWorkspace(project, NewWorkspace("/srv/worktrees/task"))));

        public Task<DeviceWorkspaceStatus> GetStatusAsync(ProjectWorkspace workspace, CancellationToken cancellationToken) =>
            Task.FromResult(new DeviceWorkspaceStatus(true, true, 0, 0, -1, HeadSha: workspace.InitialHead));

        public Task<DeviceFetchResult> FetchBackAsync(
            Project project, ProjectWorkspace workspace, bool commitDirty, CancellationToken cancellationToken)
        {
            Fetches++;
            return Task.FromResult(new DeviceFetchResult(true, "octopus/device/studio/collab/task", "abc"));
        }

        public async Task<DeviceWorkspaceRemoval> RemoveAsync(
            Project project, ProjectWorkspace workspace, bool force, bool deleteBranch, bool forceDeleteBranch, CancellationToken cancellationToken)
        {
            await ForgetAsync(project, workspace);
            return new DeviceWorkspaceRemoval(true);
        }

        public Task ForgetAsync(Project project, ProjectWorkspace workspace)
        {
            projects.RemoveWorkspace(project, workspace.Id);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeAgentScanner : IAgentScanner
    {
        public AgentScanResult Current { get; } = new();

        public bool IsScanning => false;

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);

        public AgentInstallation? Find(string agentId) => null;
    }

    private sealed class FakeSessionHost : IRuntimeSessionHost
    {
        private readonly Dictionary<string, FakeBridge> _bridges = new(StringComparer.Ordinal);

        public bool AcceptsPrompts { get; set; } = true;

        public bool HasSession(string itemId) => _bridges.ContainsKey(itemId);

        public string PromptOf(string itemId) => _bridges[itemId].Prompt;

        public Func<Task>? CaptureForRelease(string itemId) => null;

        public ICollabSessionBridge? GetOrCreateCollabBridge(Project project, ProjectItem item)
        {
            if (!_bridges.TryGetValue(item.Id, out var bridge)) _bridges[item.Id] = bridge = new FakeBridge(item, AcceptsPrompts);
            return bridge;
        }

        public ICollabSessionBridge? FindCollabBridge(string itemId) => _bridges.GetValueOrDefault(itemId);
    }

    private sealed class FakeBridge(ProjectItem item, bool accepts) : ICollabSessionBridge
    {
        public string Prompt { get; private set; } = "";
        public string ItemId => item.Id;
        public string AgentId => item.AgentId ?? "";
        public string DisplayTitle => item.DisplayTitle;
        public string WorkingDirectory => item.WorkingDirectory ?? "";
        public bool IsBusy => false;
        public bool IsConnected => true;
        public string? CurrentStatusDetail => null;

        public Task<bool> DeliverCollabPromptAsync(
            string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default)
        {
            Prompt = promptText;
            return Task.FromResult(accepts);
        }

        public string ReadRecentSummary(int maxTurns = 5) => "";
    }
}
