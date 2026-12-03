using System.Diagnostics;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.App.Bots;
using Octopus.App.Collab;
using Octopus.App.Collab.Tools;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Remote.Protocol;
using Octopus.Storage;
using Octopus.Terminal.Avalonia;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>@ another computer's agent and delegate_task(device=…) (design/27 §7).</summary>
public class CollabDeviceDelegationTests
{
    private sealed class TestPaths(string root) : Octopus.Platform.IAppPaths
    {
        public string DataDirectory { get; } = root;
        public string CacheDirectory { get; } = root;
    }

    internal sealed class FakeDeviceHost : ICollabRemoteHost
    {
        public List<CreateItemMessage> Created { get; } = [];
        public bool SupportsAcpGui => true;
        public Task Completion { get; } = new TaskCompletionSource().Task;
        public event Action<AcpUpdateMessage>? AcpUpdated { add { } remove { } }

        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request, CancellationToken ct)
        {
            Created.Add(request);
            return Task.FromResult(new ItemMessage { Id = "host-item-1", Kind = ItemKinds.Agent, AgentId = request.AgentId, Title = request.Title ?? "", Surface = ItemSurfaces.Gui });
        }

        public Task<AcpSnapshotMessage> AttachConversationAsync(string itemId, CancellationToken ct) => Task.FromResult(new AcpSnapshotMessage());
        public Task DetachConversationAsync(string itemId, CancellationToken ct) => Task.CompletedTask;
        public Task SendPromptAsync(string itemId, string text, CancellationToken ct) => Task.CompletedTask;
        public Task CancelTurnAsync(string itemId, CancellationToken ct) => Task.CompletedTask;
        public Task CancelTurnAsync(string itemId, string? collabThreadId, string? collabTaskId, string? collabDeliveryId, CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(AcpRespondMessage answer, CancellationToken ct) => Task.CompletedTask;
    }

    internal sealed class FakeDevices(FakeDeviceHost host, bool online) : ICollabRemoteHosts
    {
        public List<(string Branch, string BaseDirectory)> Prepared { get; } = [];

        public Task<ICollabRemoteHost> ConnectAsync(string hostId, CancellationToken ct) => Task.FromResult<ICollabRemoteHost>(host);
        public string HostName(string hostId) => "Mini";
        public void RequestSync(string hostId) { }

        public IReadOnlyList<CollabDeviceInfo> ListDevices() =>
            [new CollabDeviceInfo("host-1", "Mini", online, [new CollabDeviceAgentInfo("codex", "Codex", true), new CollabDeviceAgentInfo("claude", "Claude Code", false)])];

        public Task<CollabDeviceWorkspace> PrepareDeviceWorkspaceAsync(Project project, string hostId, string agentId, string branch, string baseDirectory, CancellationToken ct)
        {
            Prepared.Add((branch, baseDirectory));
            var workspace = new ProjectWorkspace
            {
                Name = branch,
                Branch = branch,
                Path = "/Users/mini/.octopus/workspaces/app/" + branch.Replace('/', '-'),
                InitialHead = "abcdef1234567890",
                Device = new WorkspaceDeviceBinding { HostId = hostId, HostName = "Mini", RemoteProjectId = "rp-1", RemoteWorkspaceId = "rw-1" },
            };
            project.Workspaces.Add(workspace);
            return Task.FromResult(new CollabDeviceWorkspace(workspace, "abcdef1234567890", null, null));
        }
    }

    internal static JsonObject Body(JsonObject result) => JsonNode.Parse((string)result["content"]![0]!["text"]!)!.AsObject();

    internal static (CollabCoordinator Coordinator, IProjectService Projects, Project Project, ProjectItem Caller) Setup(ICollabRemoteHosts devices)
    {
        var projects = new ProjectService(new InMemoryProjectStore(), AppHost.Get<PathComparer>());
        var project = projects.AddProject(Directory.CreateTempSubdirectory("octopus-device-collab-").FullName);
        var caller = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Lead", Surface = AgentSurface.Gui };
        projects.AddItem(project, caller);
        projects.SetCurrent(project.Id);
        var coordinator = new CollabCoordinator(
            projects,
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            terminalSessions: AppHost.Get<TerminalSessionRegistry>(),
            botService: () => AppHost.Get<IBotService>(),
            remoteHostsFactory: () => devices,
            git: AppHost.Get<Octopus.Git.IGitService>(),
            paths: AppHost.Get<PathComparer>(),
            store: new CollabStateStore(new TestPaths(Directory.CreateTempSubdirectory("octopus-device-collab-state-").FullName)));
        return (coordinator, projects, project, caller);
    }

    internal static void SetMentionable(bool on) => AppHost.Get<ISettingsStore>().Update(s =>
    {
        s.Agents.Collab.Enabled = true;
        s.Agents.Collab.Devices ??= [];
        if (on) s.Agents.Collab.Devices["host-1"] = new CollabDeviceOptions { Mentionable = true };
        else s.Agents.Collab.Devices.Remove("host-1");
    });

    [AvaloniaFact, FreshApp]
    public async Task A_device_is_offered_only_when_its_switch_is_on()
    {
        var ct = TestContext.Current.CancellationToken;
        var (coordinator, _, _, caller) = Setup(new FakeDevices(new FakeDeviceHost(), online: true));
        using var _ = coordinator;
        try
        {
            SetMentionable(false);
            Assert.Empty(coordinator.ListDevices());
            Assert.Null(Body(await coordinator.CallToolAsync(caller.Id, "list_peers", new JsonObject(), ct))["devices"]);
            var refused = await coordinator.CallToolAsync(caller.Id, "delegate_task", new JsonObject
            {
                ["target"] = "codex",
                ["goal"] = "Fix it.",
                ["device"] = "host-1",
            }, ct);
            Assert.True(refused["isError"]?.GetValue<bool>());

            SetMentionable(true);
            var device = Assert.Single(coordinator.ListDevices());
            Assert.Equal("host-1", device.DeviceId);
            var listed = Body(await coordinator.CallToolAsync(caller.Id, "list_peers", new JsonObject(), ct))["devices"]!.AsArray();
            Assert.Equal("host-1", listed[0]!["device_id"]!.GetValue<string>());
            Assert.Equal(2, listed[0]!["agents"]!.AsArray().Count);

            // The mention tells the caller exactly how to delegate.
            var block = coordinator.FormatMentionContextBlock(caller.Id,
                [new CollabMentionReference(CollabMentionKinds.DeviceAgent, CollabMentionKinds.DeviceAgentTarget("host-1", "codex"), "@Mini/Codex", "codex")]);
            Assert.Contains("<device-agent", block, StringComparison.Ordinal);
            Assert.Contains("device_id=\"host-1\"", block, StringComparison.Ordinal);
            Assert.Contains("delegate_task(target=<agent>, device=<device_id>", block, StringComparison.Ordinal);
        }
        finally
        {
            SetMentionable(false);
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Delegating_to_a_device_starts_its_agent_in_a_new_branch_workspace_there()
    {
        var ct = TestContext.Current.CancellationToken;
        var host = new FakeDeviceHost();
        var devices = new FakeDevices(host, online: true);
        var (coordinator, projects, project, caller) = Setup(devices);
        using var _ = coordinator;
        try
        {
            SetMentionable(true);
            var unknown = await coordinator.CallToolAsync(caller.Id, "delegate_task", new JsonObject
            {
                ["target"] = "gemini",
                ["goal"] = "Fix it.",
                ["device"] = "host-1",
            }, ct);
            Assert.True(unknown["isError"]?.GetValue<bool>());
            var readOnly = await coordinator.CallToolAsync(caller.Id, "delegate_task", new JsonObject
            {
                ["target"] = "codex",
                ["goal"] = "Fix it.",
                ["device"] = "host-1",
                ["isolation"] = "read_only",
            }, ct);
            Assert.True(readOnly["isError"]?.GetValue<bool>());
            Assert.Empty(devices.Prepared);

            var result = Body(await coordinator.CallToolAsync(caller.Id, "delegate_task", new JsonObject
            {
                ["target"] = "codex",
                ["goal"] = "Fix the flaky test.",
                ["device"] = "host-1",
            }, ct));

            var (branch, baseDirectory) = Assert.Single(devices.Prepared);
            Assert.StartsWith("collab/codex-", branch, StringComparison.Ordinal);
            Assert.Equal(project.Path, baseDirectory);
            var request = Assert.Single(host.Created);
            Assert.Equal("rp-1", request.ProjectId);
            Assert.Equal("rw-1", request.WorkspaceId);
            Assert.Equal("codex", request.AgentId);
            Assert.Contains(branch, request.Prompt, StringComparison.Ordinal);

            Assert.Equal("worktree", result["isolation"]!.GetValue<string>());
            Assert.Equal(branch, result["worktree_branch"]!.GetValue<string>());
            Assert.Equal("host-1", result["device_id"]!.GetValue<string>());

            var mirror = projects.FindItem("host-item-1");
            Assert.NotNull(mirror);
            Assert.Equal(caller.Id, mirror.ParentItemId);
            var workspace = project.Workspaces.Single(w => w.IsOnOtherDevice());
            Assert.Equal(workspace.Id, mirror.WorkspaceId);
            var task = Assert.Single(coordinator.GetTasksForItem(caller.Id));
            Assert.Equal(CollabIsolationMode.Worktree, task.Isolation);
            Assert.Equal(branch, task.WorktreeBranch);
            Assert.Null(task.WorktreePath);
        }
        finally
        {
            SetMentionable(false);
        }
    }

    [AvaloniaTheory, FreshApp]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Owner_bot_chat_can_delegate_with_its_git_directory_or_an_explicit_local_project(bool home)
    {
        var ct = TestContext.Current.CancellationToken;
        var host = new FakeDeviceHost();
        var devices = new FakeDevices(host, online: true);
        var (coordinator, projects, source, _) = Setup(devices);
        using var lifetime = coordinator;
        InitRepository(source.Path);
        var elsewhere = Directory.CreateTempSubdirectory("octopus-bot-caller-").FullName;
        var current = projects.AddProject(elsewhere);
        var ssh = projects.AddProject(source.Path, sshHost: "other-machine", activate: false);
        var nested = Directory.CreateDirectory(Path.Combine(source.Path, "component")).FullName;
        var bots = AppHost.Get<IBotService>();
        var bot = bots.CreateBot(new NewBotRequest("Device caller", "claude", "#2f9e63", "blank", null, WorkingDirectory: home ? elsewhere : nested));
        var chatId = home ? bot.HomeChatId! : bots.CreateChat(bot.Id, "claude", "Private chat")!.Id;
        var item = Assert.IsType<ProjectItem>(bots.FindItem(chatId));
        item.Surface = AgentSurface.Gui;
        var tab = AppHost.Get<ITabContentRegistry>().GetOrCreate(bots.GetBackingProject(bot), item);
        var bridge = Assert.IsAssignableFrom<ICollabSessionBridge>(tab.DataContext);
        Assert.Same(item, bridge.LocalBotItem);
        Assert.Null(projects.FindItem(item.Id));
        coordinator.RegisterGuiSession(bridge);
        try
        {
            SetMentionable(false);
            var request = new JsonObject { ["target"] = "codex", ["device"] = "host-1", ["goal"] = "Review the code." };
            Assert.True((await coordinator.CallToolAsync(chatId, "delegate_task", request, ct))["isError"]?.GetValue<bool>());
            Assert.Null(Body(await coordinator.CallToolAsync(chatId, "list_peers", new JsonObject(), ct))["local_projects"]);
            SetMentionable(true);
            var available = Body(await coordinator.CallToolAsync(chatId, "list_peers", new JsonObject(), ct));
            Assert.Equal(source.Id, Assert.Single(available["local_projects"]!.AsArray())!["project_id"]!.GetValue<string>());

            if (home)
            {
                var missing = await coordinator.CallToolAsync(chatId, "delegate_task", request, ct);
                Assert.True(missing["isError"]?.GetValue<bool>());
                Assert.Contains(source.Id, missing["content"]![0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
                request["project_id"] = ssh.Id;
                Assert.True((await coordinator.CallToolAsync(chatId, "delegate_task", request, ct))["isError"]?.GetValue<bool>());
                Assert.Empty(devices.Prepared);
                request["project_id"] = source.Id;
            }

            var response = Body(await coordinator.CallToolAsync(chatId, "delegate_task", request, ct));
            Assert.Equal("running", response["status"]!.GetValue<string>());
            Assert.Equal(home ? source.Path : nested, Assert.Single(devices.Prepared).BaseDirectory);
            Assert.Equal("rw-1", Assert.Single(host.Created).WorkspaceId);
            var child = Assert.Single(coordinator.GetSpawnedChildren(chatId));
            Assert.Equal(chatId, child.ParentItemId);
            Assert.Equal(source.Id, projects.FindProjectOf(child.Id)!.Id);
            Assert.Equal(current.Id, projects.Current!.Id);
            Assert.Equal(chatId, Assert.Single(coordinator.GetTasksForItem(chatId)).CallerItemId);
        }
        finally
        {
            SetMentionable(false);
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Terminal_bot_home_uses_the_running_cli_directory_and_honors_the_terminal_bridge_switch()
    {
        var ct = TestContext.Current.CancellationToken;
        var devices = new FakeDevices(new FakeDeviceHost(), online: true);
        var (coordinator, _, project, _) = Setup(devices);
        using var lifetime = coordinator;
        InitRepository(project.Path);
        var bots = AppHost.Get<IBotService>();
        var bot = bots.CreateBot(new NewBotRequest("Terminal lead", "codex", "#2f9e63", "blank", null));
        var item = Assert.IsType<ProjectItem>(bots.FindItem(bot.HomeChatId!));
        item.Surface = AgentSurface.Terminal;
        var terminals = AppHost.Get<TerminalSessionRegistry>();
        var settings = AppHost.Get<ISettingsStore>();
        var saved = settings.Current.Agents.Collab.EnableTerminalBridge;
        var terminal = terminals.GetOrStart(item.Id, new Octopus.Core.Terminals.LaunchSpec("codex", [], project.Path, new Dictionary<string, string>()),
            AppHost.Get<FakeTerminalConnectionFactory>(), new TKCode.Terminal.Core.TerminalSize(80, 24, 0, 0),
            TerminalPalettes.Dark, TKCode.Terminal.Core.ColorScheme.Dark, 1000, out _);
        try
        {
            SetMentionable(true);
            Assert.True(terminal.IsRunning);
            var request = new JsonObject { ["target"] = "codex", ["device"] = "host-1", ["goal"] = "Review this commit." };
            settings.Update(s => s.Agents.Collab.EnableTerminalBridge = false);
            Assert.True((await coordinator.CallToolAsync(item.Id, "delegate_task", request, ct))["isError"]?.GetValue<bool>());
            Assert.Empty(devices.Prepared);

            settings.Update(s => s.Agents.Collab.EnableTerminalBridge = true);
            Assert.Equal("running", Body(await coordinator.CallToolAsync(item.Id, "delegate_task", request, ct))["status"]!.GetValue<string>());
            Assert.Equal(project.Path, Assert.Single(devices.Prepared).BaseDirectory);
            Assert.Equal(item.Id, Assert.Single(coordinator.GetSpawnedChildren(item.Id)).ParentItemId);
        }
        finally
        {
            await terminals.CloseAsync(item.Id, terminal);
            settings.Update(s => s.Agents.Collab.EnableTerminalBridge = saved);
            SetMentionable(false);
        }
    }

    internal static void InitRepository(string path)
    {
        foreach (var arguments in new[] { "init -q", "-c user.name=Octopus -c user.email=tests@octopus.local -c commit.gpgSign=false commit -q --allow-empty -m initial" })
        {
            using var process = Process.Start(new ProcessStartInfo("git", arguments) { WorkingDirectory = path, UseShellExecute = false, CreateNoWindow = true })!;
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        }
    }
}
