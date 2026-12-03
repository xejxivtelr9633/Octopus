using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.Bots;
using Octopus.App.Collab;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Services.Workspaces;
using Octopus.App.Settings.Remote;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Remote.Client;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Octopus.Storage;
using Octopus.Terminal;
using Octopus.Terminal.Avalonia;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Paired-endpoint tests for the authenticated cross-host structured report producer: fresh and reused host GUIs,
/// open progress and final settlement, exact delivery/owner/opaque-reference preservation, local ownership isolation,
/// and modern/legacy compatibility. Only ACP providers are faked; pairing, transport, host workspace, headless GUI,
/// loopback HTTP MCP, and both collaboration ledgers are production code.
/// </summary>
public sealed class CollabRemoteProducerTests
{
    private sealed class HostSide : IAsyncDisposable
    {
        public DeviceIdentity Identity { get; } = DeviceIdentity.Create();
        public ProjectService Projects { get; }
        public TerminalSessionRegistry Sessions { get; } = new();
        public TabContentRegistry Tabs { get; }
        public HostWorkspace Workspace { get; }
        public RemoteHostService Service { get; }

        public HostSide(ProjectService projects, ICollabCoordinator hostCollab, HelloMessage? hello = null, string name = "Typed host",
            IWorkspaceManager? workspaces = null, IBotService? bots = null)
        {
            Projects = projects;
            Tabs = new TabContentRegistry(
                AppHost.Get<IItemLaunchService>(),
                AppHost.Get<ITerminalConnectionFactory>(),
                AppHost.Get<ISettingsStore>(),
                AppHost.Get<Octopus.Git.IGitService>(),
                AppHost.Get<Octopus.FileSystem.IFileTreeService>(),
                AppHost.Get<IDialogService>(),
                new CollabOverrideProvider(AppHost.Services, hostCollab),
                Sessions);
            Workspace = new HostWorkspace(
                Projects,
                AppHost.Get<IItemLaunchService>(),
                AppHost.Get<ITerminalConnectionFactory>(),
                Sessions,
                Tabs,
                AppHost.Get<IItemActivityService>(),
                AppHost.Get<IAgentCatalog>(),
                AppHost.Get<IAgentScanner>(),
                AppHost.Get<ISettingsStore>(),
                AppHost.Get<IShellResolver>(),
                AppHost.Get<Octopus.FileSystem.IFileTreeService>(),
                AppHost.Get<Octopus.Git.IGitService>(),
                AppHost.Get<PathComparer>(), workspaces, bots: bots, groupDeviceCollab: hostCollab as CollabCoordinator);
            Service = new RemoteHostService(
                Identity,
                () => new DeviceDescription(name, DeviceKind.Desktop),
                new PairedPeerStore(null),
                Workspace,
                hello ?? RemoteHostRuntime.Hello);
        }

        public Task<IMessageTransport> Dial(Uri address, CancellationToken cancellationToken)
        {
            var (device, host) = InMemoryTransport.CreatePair();
            _ = Service.ServeAsync(host);
            return Task.FromResult<IMessageTransport>(device);
        }

        public async ValueTask DisposeAsync()
        {
            await Service.DisposeAsync();
            Workspace.Dispose();
            await Tabs.ReleaseAllAsync();
            await Sessions.CloseAllAsync();
            Identity.Dispose();
        }
    }

    private sealed class TestPaths(string dataDirectory) : IAppPaths
    {
        public string DataDirectory { get; } = dataDirectory;
        public string CacheDirectory { get; } = dataDirectory;
    }

    /// <summary>Routes host GUI tabs to the host's own collaboration bus, matching a separate host process.</summary>
    private sealed class CollabOverrideProvider(IServiceProvider inner, ICollabCoordinator collab)
        : IServiceProvider, IServiceProviderIsService
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(ICollabCoordinator) ? collab : inner.GetService(serviceType);

        public bool IsService(Type serviceType) =>
            serviceType == typeof(ICollabCoordinator) || (inner as IServiceProviderIsService)?.IsService(serviceType) == true;
    }

    private sealed class PairedOriginPeer : IAsyncDisposable
    {
        public DeviceIdentity Identity { get; } = DeviceIdentity.Create();
        public ProjectService Projects { get; }
        public CollabCoordinator Coordinator { get; }
        public RemoteHostClient Client { get; }
        public Project HomeProject { get; }
        public Project RemoteProject { get; }
        public ProjectItem Caller { get; }

        private PairedOriginPeer(
            ProjectService projects,
            CollabCoordinator coordinator,
            RemoteHostClient client,
            Project homeProject,
            Project remoteProject,
            ProjectItem caller)
        {
            Projects = projects;
            Coordinator = coordinator;
            Client = client;
            HomeProject = homeProject;
            RemoteProject = remoteProject;
            Caller = caller;
        }

        public static async Task<PairedOriginPeer> CreateAndPairAsync(
            HostSide host,
            string deviceName,
            string callerTitle,
            Project hostProject,
            string hostName,
            CancellationToken ct)
        {
            var identity = DeviceIdentity.Create();
            var hostId = host.Identity.Id;
            host.Service.OpenPairing(TimeSpan.FromMinutes(5));
            var (connDevice, connHost) = InMemoryTransport.CreatePair();
            _ = host.Service.ServeAsync(connHost);
            var connectTask = RemoteHostClient.ConnectAsync(
                connDevice,
                identity,
                new DeviceDescription(deviceName, DeviceKind.Desktop),
                PeerExpectation.AnyForPairing,
                RemoteHostRuntime.Hello,
                new ConnectOptions { RequestPairing = true },
                ct);
            await Until(() => host.Service.PairingRequests.Count >= 1, $"host sees pairing request from {deviceName}");
            host.Service.PairingRequests[^1].Allow();
            var client = await Wait(connectTask);
            host.Service.ClosePairing();

            var projects = new ProjectService(new InMemoryProjectStore(), AppHost.Get<PathComparer>());
            var home = projects.AddProject(Directory.CreateTempSubdirectory("octopus-peer-origin-").FullName);
            var caller = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = callerTitle, Surface = AgentSurface.Gui };
            projects.AddItem(home, caller);
            projects.SetCurrent(home.Id);

            var remoteProject = projects.AddRemoteProject(hostId, hostProject.Id, hostProject.Path, hostProject.Name);
            foreach (var item in hostProject.Items)
            {
                projects.AddItem(remoteProject, new ProjectItem
                {
                    Id = item.Id,
                    Kind = item.Kind,
                    AgentId = item.AgentId,
                    Title = item.Title,
                    Surface = item.Surface,
                    CollabOriginDevice = item.CollabOriginDevice,
                    CollabOriginSession = item.CollabOriginSession,
                }, activate: false);
            }

            var paths = new TestPaths(Directory.CreateTempSubdirectory("octopus-peer-state-").FullName);
            var coordinator = new CollabCoordinator(
                projects,
                AppHost.Get<IAgentCatalog>(),
                AppHost.Get<IAgentScanner>(),
                AppHost.Get<ISettingsStore>(),
                new CollabMcpServer(),
                remoteHostsFactory: () => new SingleClientRemoteHosts(hostId, hostName, client),
                store: new CollabStateStore(paths));

            return new PairedOriginPeer(projects, coordinator, client, home, remoteProject, caller);
        }

        public async ValueTask DisposeAsync()
        {
            Coordinator.Dispose();
            await Client.DisposeAsync();
            Identity.Dispose();
        }
    }

    private sealed class SingleClientRemoteHosts(string hostId, string hostName, RemoteHostClient client) : ICollabRemoteHosts
    {
        private readonly ICollabRemoteHost _adapter = new ClientAdapter(client);

        public Task<ICollabRemoteHost> ConnectAsync(string id, CancellationToken ct) =>
            string.Equals(id, hostId, StringComparison.Ordinal)
                ? Task.FromResult(_adapter)
                : throw new InvalidOperationException($"Unknown host '{id}'.");

        public string HostName(string id) => hostName;
        public void RequestSync(string id) { }

        private sealed class ClientAdapter : ICollabRemoteHost
        {
            private readonly RemoteHostClient _client;

            public ClientAdapter(RemoteHostClient client)
            {
                _client = client;
                _client.AcpUpdated += update => AcpUpdated?.Invoke(update);
            }

            public bool SupportsAcpGui => _client.SupportsAcpGui;
            public bool SupportsScopedCancel => _client.SupportsAcpCollabCancel;
            public bool SupportsCollabRemote => _client.SupportsCollabRemote;
            public bool SupportsCollabStopReasons => _client.SupportsCollabStopReasons;
            public Task Completion => _client.Completion;
            public event Action<AcpUpdateMessage>? AcpUpdated;
            public Task<ItemMessage> CreateItemAsync(CreateItemMessage request, CancellationToken ct) => _client.CreateItemAsync(request, ct);
            public Task<AcpSnapshotMessage> AttachConversationAsync(string itemId, CancellationToken ct) => _client.AttachConversationAsync(itemId, ct);
            public Task DetachConversationAsync(string itemId, CancellationToken ct) => _client.DetachConversationAsync(itemId, ct);
            public Task SendPromptAsync(string itemId, string text, CancellationToken ct) => _client.SendPromptAsync(itemId, text, null, ct);
            public Task SendPromptAsync(string itemId, string text, string? collabDeliveryId, CancellationToken ct) =>
                _client.SendPromptAsync(itemId, text, attachments: null, mentions: null, immediate: false, collabDeliveryId, ct);
            public Task CancelTurnAsync(string itemId, CancellationToken ct) => _client.CancelTurnAsync(itemId, ct);
            public Task CancelTurnAsync(string itemId, string? collabThreadId, string? collabTaskId, string? collabDeliveryId, CancellationToken ct) =>
                _client.CancelTurnAsync(itemId, collabThreadId, collabTaskId, collabDeliveryId, ct);
            public Task RespondAsync(AcpRespondMessage answer, CancellationToken ct) => _client.RespondAsync(answer, ct);
        }
    }

    private sealed record ReportAction(
        string Outcome,
        string Summary,
        string Message,
        string[]? Artifacts = null,
        string[]? ModifiedFiles = null,
        string? ExplicitDeliveryId = null,
        bool OmitDeliveryId = false);

    private sealed record TurnScript(
        ReportAction[]? Actions = null,
        string? DisplayText = null);

    private sealed class HostMcpClient
    {
        public string Endpoint { get; }
        public HttpClient Http { get; }

        public HostMcpClient(string endpoint, HttpClient http)
        {
            Endpoint = endpoint;
            Http = http;
        }

        public async Task<JsonObject> ReplyThreadAsync(
            string token,
            string threadId,
            string message,
            string outcome,
            string summary,
            string[]? artifacts,
            string[]? modifiedFiles,
            string? deliveryId,
            bool omitDeliveryId,
            CancellationToken ct)
        {
            var arguments = new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = message,
                ["outcome"] = outcome,
                ["summary"] = summary,
            };
            if (!omitDeliveryId && deliveryId is not null) arguments["delivery_id"] = deliveryId;
            if (artifacts is not null) arguments["artifacts"] = new JsonArray([.. artifacts.Select(a => (JsonNode)JsonValue.Create(a))]);
            if (modifiedFiles is not null) arguments["modified_files"] = new JsonArray([.. modifiedFiles.Select(f => (JsonNode)JsonValue.Create(f))]);
            return await CallToolAsync(token, "reply_thread", arguments, ct);
        }

        public async Task<JsonObject> CallToolAsync(string token, string tool, JsonObject arguments, CancellationToken ct)
        {
            var body = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = arguments },
            };
            using var req = new HttpRequestMessage(HttpMethod.Post, Endpoint)
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var res = await Http.SendAsync(req, ct);
            res.EnsureSuccessStatusCode();
            return JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))!.AsObject();
        }
    }

    private static async Task<T> Wait<T>(Task<T> task, int milliseconds = 12000)
    {
        var end = Environment.TickCount64 + milliseconds;
        while (!task.IsCompleted && Environment.TickCount64 < end)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Assert.True(task.IsCompleted, "The operation did not finish in time.");
        return await task;
    }

    private static async Task Wait(Task task, int milliseconds = 12000) =>
        await Wait(task.ContinueWith(t => { t.GetAwaiter().GetResult(); return true; }), milliseconds);

    private static async Task Until(Func<bool> done, string what, int milliseconds = 12000)
    {
        var end = Environment.TickCount64 + milliseconds;
        while (!done() && Environment.TickCount64 < end)
        {
            Frames.Pump();
            await Task.Delay(5);
        }
        Assert.True(done(), what);
    }

    private static JsonObject Body(JsonObject result) =>
        JsonNode.Parse(result["content"]![0]!["text"]!.GetValue<string>())!.AsObject();

    private static JsonObject McpBody(JsonObject rpcResponse) =>
        JsonNode.Parse(rpcResponse["result"]!["content"]![0]!["text"]!.GetValue<string>())!.AsObject();

    private static bool McpIsError(JsonObject rpcResponse) =>
        rpcResponse["result"]!["isError"]?.GetValue<bool>() == true;

    private static async Task<string> PairDefaultRuntimeAsync(HostSide host)
    {
        var runtime = AppHost.Get<RemoteClientRuntime>();
        runtime.Dial = host.Dial;
        using var page = ActivatorUtilities.CreateInstance<RemoteHostsSettingsViewModel>(AppHost.Services);
        host.Service.OpenPairing(TimeSpan.FromMinutes(5));
        page.Target = "192.168.1.10";
        page.PairCommand.Execute(null);
        await Until(() => host.Service.PairingRequests.Count == 1 && page.HasSas, "both sides show pairing SAS");
        host.Service.PairingRequests[0].Allow();
        await Wait(page.Pairing);
        host.Service.ClosePairing();
        return host.Identity.Id;
    }

    [AvaloniaTheory, FreshApp]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Paired_observer_mentions_a_device_on_a_bot_owner_and_the_worker_reports_to_that_bot(bool groupMember)
    {
        var ct = TestContext.Current.CancellationToken;
        var projects = Assert.IsType<ProjectService>(AppHost.Get<IProjectService>());
        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var settings = AppHost.Get<ISettingsStore>();
        var source = projects.AddProject(Directory.CreateTempSubdirectory("octopus-device-source-").FullName);
        CollabDeviceDelegationTests.InitRepository(source.Path);
        var workerProjects = new ProjectService(new InMemoryProjectStore(), AppHost.Get<PathComparer>());
        var workerRepo = workerProjects.AddProject(Directory.CreateTempSubdirectory("octopus-device-worker-").FullName);
        CollabDeviceDelegationTests.InitRepository(workerRepo.Path);
        var workerRoot = Directory.CreateTempSubdirectory("octopus-device-trees-").FullName;
        var workspaces = ActivatorUtilities.CreateInstance<WorkspaceManager>(AppHost.Services, workerProjects, new WorkspaceRootOptions(workerRoot));
        using var workerCollab = new CollabCoordinator(workerProjects, AppHost.Get<IAgentCatalog>(), AppHost.Get<IAgentScanner>(),
            settings, new CollabMcpServer(), store: new CollabStateStore(new TestPaths(workerRoot)));
        await using var worker = new HostSide(workerProjects, workerCollab, name: "Worker", workspaces: workspaces);
        var deviceId = await PairDefaultRuntimeAsync(worker);
        await Wait(runtime.ConnectAsync(deviceId));
        await Until(() => runtime.AgentsOf(deviceId).Any(a => a.Id == "codex"), "the owner has the worker's agent catalog");
        settings.Update(s => s.Agents.Collab.Devices[deviceId] = new CollabDeviceOptions { Mentionable = true });
        projects.SetDeviceRepo(source, new DeviceRepoBinding { HostId = deviceId, RemoteProjectId = workerRepo.Id, RemotePath = workerRepo.Path, MatchedBy = "manual" });

        var bots = AppHost.Get<IBotService>();
        var bot = bots.CreateBot(new NewBotRequest("Delegating Bot", "claude", "#2f9e63", "blank", null, WorkingDirectory: source.Path));
        var chatId = groupMember ? bots.CreateChat(bot.Id, "claude", "Remote group member")!.Id : bot.HomeChatId!;
        var chat = bots.FindItem(chatId)!;
        const string groupRequest = "Review this source checkout on the paired worker.";
        var operation = new BotGroupMemberPromptMessage
        {
            BotId = bot.Id,
            ChatId = chat.Id,
            GroupId = "engineering",
            ThreadId = "review",
            OperationId = "review-turn",
            ReceiptKey = new string('A', 64),
            Text = groupRequest,
        };
        var releaseWorker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.Surface = AgentSurface.Gui;
        var prompts = new ConcurrentQueue<string>();
        var launch = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        Assert.True(coordinator.Server.Start());
        AppHost.Get<FakeAcpSessionFactory>().ConfigureNext = session => session.PromptHandler = async (agent, prompt, _, token) =>
        {
            prompts.Enqueue(prompt);
            if (prompt.Contains("<device-agent ", StringComparison.Ordinal) || prompt.Contains(groupRequest, StringComparison.Ordinal))
            {
                try
                {
                    var mcp = Assert.Single(agent.Callbacks.McpServers, config => config.Name == CollabMcpServer.ServerName);
                    var authorization = AuthenticationHeaderValue.Parse(mcp.Headers["Authorization"]);
                    var receipt = await new HostMcpClient(mcp.Url!, http).CallToolAsync(authorization.Parameter!, "delegate_task", new JsonObject
                    {
                        ["device"] = deviceId,
                        ["target"] = "codex",
                        ["goal"] = "Review this source checkout.",
                    }, token);
                    launch.TrySetResult(receipt);
                }
                catch (Exception error)
                {
                    launch.TrySetException(error);
                    throw;
                }
            }
            else if (CollabEnvelope.TryExtractCorrelation(prompt) is { ExpectsReply: true })
            {
                if (groupMember) await releaseWorker.Task.WaitAsync(token);
                agent.Emit(new AcpTextDeltaEvent("assistant", "Result from worker checkout", null));
            }
            return new AcpPromptResult { StopReason = "end_turn" };
        };
        await using var owner = new HostSide(projects, coordinator, name: "Bot owner", bots: bots);
        await using var observer = await PairedOriginPeer.CreateAndPairAsync(owner, "Observer", "Observer session", source, "Bot owner", ct);
        try
        {
            await Wait(observer.Client.OpenBotChatAsync(bot.Id, chat.Id, ct));
            await Wait(observer.Client.AttachConversationAsync(chat.Id, ct));
            var ownerVm = Assert.IsType<AgentGuiTabViewModel>(owner.Tabs.GetOrCreate(bots.GetBackingProject(bot), chat).DataContext);
            await Until(() => ownerVm.State == AgentGuiState.Ready, "the Bot GUI has connected to the fake agent on its owner");
            if (groupMember)
            {
                Assert.True(observer.Client.SupportsBotGroupDeviceTasks);
                await Wait(observer.Client.PromptBotGroupMemberAsync(operation, ct));
            }
            else
            {
                var targets = await Wait(observer.Client.ListMentionTargetsAsync(chat.Id, "codex", ct));
                var device = Assert.Single(targets.Targets, t => t.Kind == CollabMentionKinds.DeviceAgent);
                Assert.Equal(CollabMentionKinds.DeviceAgentTarget(deviceId, "codex"), device.TargetId);
                var label = "@" + device.Name;
                await Wait(observer.Client.SendPromptAsync(chat.Id, label + " review this branch", null,
                    [new AcpMentionMessage { Kind = device.Kind, TargetId = device.TargetId, AgentId = device.AgentId, Text = label }], ct));
                await Until(() => prompts.Any(p => p.Contains($"device_id=\"{deviceId}\"", StringComparison.Ordinal)), "the owner formats the device token for its Bot agent");
            }

            var receipt = await Wait(launch.Task);
            Assert.False(McpIsError(receipt), receipt["result"]?["content"]?[0]?["text"]?.GetValue<string>());
            var delegated = McpBody(receipt);
            var taskId = delegated["task_id"]!.GetValue<string>();
            var childId = delegated["session_id"]!.GetValue<string>();
            var workspace = Assert.Single(workerRepo.Workspaces);
            Assert.Equal(workspace.Id, workerProjects.FindItem(childId)!.WorkspaceId);
            Assert.Equal(workspace.Branch, delegated["worktree_branch"]!.GetValue<string>());
            Assert.Equal(await AppHost.Get<Octopus.Git.IGitService>().GetHeadHashAsync(source.Path, ct),
                await AppHost.Get<Octopus.Git.IGitService>().GetHeadHashAsync(workspace.Path, ct));
            if (groupMember)
            {
                await Until(() => ownerVm.State == AgentGuiState.Ready, "the group member ends its turn while the worker is still busy");
                var running = Assert.Single((await Wait(observer.Client.ReadBotGroupMemberReportsAsync(operation, ct))).Tasks);
                Assert.Equal(taskId, running.TaskId);
                Assert.Equal("running", running.Status);
                releaseWorker.TrySetResult();
            }
            await Until(() => coordinator.GetTasksForItem(chat.Id).Any(t => t.TaskId == taskId && t.Status == CollabTaskStatus.Completed),
                "the worker's ACP response completes the Bot's task on its owner");
            if (groupMember)
            {
                var completed = Assert.Single((await Wait(observer.Client.ReadBotGroupMemberReportsAsync(operation, ct))).Tasks);
                Assert.Equal(taskId, completed.TaskId);
                Assert.Equal("completed", completed.Status);
                Assert.Contains("Result from worker checkout", completed.Summary, StringComparison.Ordinal);
                operation.ThreadId = "elsewhere";
                Assert.Empty((await Wait(observer.Client.ReadBotGroupMemberReportsAsync(operation, ct))).Tasks);
            }
            Assert.Empty(observer.Coordinator.GetTasksForItem(observer.Caller.Id));
            Assert.Equal(chat.Id, projects.FindItem(childId)!.ParentItemId);
            Assert.Contains(coordinator.FindThread(delegated["thread_id"]!.GetValue<string>())!.Messages,
                m => m.Text.Contains("Result from worker checkout", StringComparison.Ordinal));
        }
        finally
        {
            releaseWorker.TrySetResult();
            await Wait(runtime.DisconnectAllAsync());
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Fresh_remote_gui_reports_open_progress_final_blocked_and_plain_text_end_to_end()
    {
        var ct = TestContext.Current.CancellationToken;
        AppHost.Get<ISettingsStore>().Current.Agents.Collab.MaxNegotiationHops = 16;

        var scripts = new ConcurrentQueue<TurnScript>();
        var receipts = new ConcurrentQueue<JsonObject>();
        var firstTurnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hostReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        HostMcpClient? mcp = null;
        string? hostItemToken = null;
        ICollabSessionBridge? hostBridge = null;

        var fakes = AppHost.Get<FakeAcpSessionFactory>();
        fakes.ConfigureNext = session =>
        {
            session.PromptHandler = async (s, prompt, _, token) =>
            {
                if (CollabEnvelope.TryExtractCorrelation(prompt) is not { ExpectsReply: true } correlation)
                {
                    return new AcpPromptResult { StopReason = "end_turn" };
                }
                firstTurnStarted.TrySetResult();
                await hostReady.Task.WaitAsync(token);
                if (!scripts.TryDequeue(out var script))
                {
                    return new AcpPromptResult { StopReason = "end_turn" };
                }
                if (script.DisplayText is { Length: > 0 } text)
                {
                    s.Emit(new AcpTextDeltaEvent("assistant", text, null));
                }
                if (script.Actions is { Length: > 0 } actions)
                {
                    var activeDelivery = hostBridge?.ActiveTurnDeliveryId;
                    foreach (var action in actions)
                    {
                        var deliveryToSend = action.OmitDeliveryId ? null : (action.ExplicitDeliveryId ?? activeDelivery);
                        var reply = await mcp!.ReplyThreadAsync(
                            hostItemToken!,
                            correlation.ThreadId!,
                            action.Message,
                            action.Outcome,
                            action.Summary,
                            action.Artifacts,
                            action.ModifiedFiles,
                            deliveryToSend,
                            action.OmitDeliveryId,
                            ct);
                        receipts.Enqueue(reply);
                    }
                }
                return new AcpPromptResult { StopReason = "end_turn" };
            };
        };

        var hostProjects = new ProjectService(new InMemoryProjectStore(), AppHost.Get<PathComparer>());
        var hostPaths = new TestPaths(Directory.CreateTempSubdirectory("octopus-prod-host-").FullName);
        using var hostCoordinator = new CollabCoordinator(
            hostProjects,
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            store: new CollabStateStore(hostPaths));
        Assert.True(hostCoordinator.Server.Start());
        await using var host = new HostSide(hostProjects, hostCoordinator);
        var hostId = await PairDefaultRuntimeAsync(host);

        var projects = AppHost.Get<IProjectService>();
        var home = projects.AddProject(Directory.CreateTempSubdirectory("octopus-prod-origin-").FullName);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Origin lead", Surface = AgentSurface.Gui };
        projects.AddItem(home, parent);
        projects.SetCurrent(home.Id);
        var remote = await Wait(AppHost.Get<RemoteProjects>().AddAsync(hostId, Directory.CreateTempSubdirectory("octopus-prod-remote-").FullName, "Host app"));
        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();

        // Turn 1: wrong delivery refused first, then open progress needs_input with exact opaque refs.
        scripts.Enqueue(new TurnScript(Actions:
        [
            new ReportAction("needs_input", "Wrong delivery.", "Should fail.", ExplicitDeliveryId: "dlv_wrong_turn"),
            new ReportAction("needs_input", "Which target DB?", "Need DB choice.",
                Artifacts: [" opaque://host-artifact-1 ", "../notes/q1.md"],
                ModifiedFiles: [" src/Schema.cs "]),
        ]));

        var delegated = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = "claude",
            ["goal"] = "Migrate the schema on host",
            ["project_id"] = remote.Id,
            ["remote_guarantees"] = new JsonArray("reply_correlation", "stop_reasons"),
        }, ct));
        var childId = delegated["session_id"]!.GetValue<string>();
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var firstDelivery = delegated["delivery_id"]!.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(firstDelivery));

        var hostItem = host.Projects.FindItem(childId)!;
        var hostProject = host.Projects.FindProjectOf(childId)!;
        var hostVm = Assert.IsType<AgentGuiTabViewModel>(host.Tabs.GetOrCreate(hostProject, hostItem).DataContext);
        await Wait(firstTurnStarted.Task, 8000);

        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        mcp = new HostMcpClient(hostCoordinator.Server.EndpointUrl!, http);
        hostItemToken = hostCoordinator.Server.IssueToken(childId);
        hostBridge = hostVm;
        hostReady.SetResult();

        await Until(() => receipts.Count >= 2, "turn 1 wrong and needs_input receipts arrive");
        Assert.True(receipts.TryDequeue(out var wrongReply));
        Assert.True(McpIsError(wrongReply!));
        Assert.Contains("delivery_id", wrongReply["result"]!["content"]![0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);

        Assert.True(receipts.TryDequeue(out var needsInputReply));
        Assert.False(McpIsError(needsInputReply!));
        var needsInputReceipt = McpBody(needsInputReply);
        Assert.Equal(true, needsInputReceipt["recorded"]?.GetValue<bool>());
        Assert.Equal("awaiting_mirror", needsInputReceipt["delivery"]?.GetValue<string>());
        Assert.Equal("accepted", needsInputReceipt["local_publication"]?.GetValue<string>());
        Assert.Equal(false, needsInputReceipt["wakeup_delivered"]?.GetValue<bool>());
        Assert.Null(needsInputReceipt["delivered_to"]);
        Assert.Equal(firstDelivery, needsInputReceipt["delivery_id"]?.GetValue<string>());
        var hostCaller = "remote:" + hostItem.CollabOriginDevice + ":" + hostItem.CollabOriginSession;
        Assert.Equal(hostCaller, needsInputReceipt["recipient_session_id"]?.GetValue<string>());

        await Until(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId).Outcome == CollabResults.NeedsInput,
            "origin receives open needs_input progress");
        var progress1 = coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId);
        Assert.Equal(CollabTaskStatus.Running, progress1.Status);
        Assert.Equal(CollabExitReasons.NeedsInput, progress1.ExitReason);
        Assert.Equal("Which target DB?", progress1.ResultSummary);
        Assert.Equal(firstDelivery, progress1.DeliveryId);
        Assert.Equal(firstDelivery, progress1.ResultDeliveryId);
        Assert.Equal([" opaque://host-artifact-1 ", "../notes/q1.md"], progress1.Artifacts);
        Assert.Equal([" src/Schema.cs "], progress1.ModifiedFiles);
        var originThreadMsg1 = coordinator.FindThread(threadId)!.Messages.Last();
        Assert.Equal(CollabResults.NeedsInput, originThreadMsg1.Outcome);
        Assert.Equal(firstDelivery, originThreadMsg1.DeliveryId);
        Assert.Equal([" opaque://host-artifact-1 ", "../notes/q1.md"], originThreadMsg1.Artifacts);

        var originProgressEvent = Body(await coordinator.CallToolAsync(parent.Id, "await_events", new JsonObject
        {
            ["ids"] = new JsonArray(taskId, threadId),
            ["timeout_seconds"] = 0,
        }, ct));
        var progressTaskJson = originProgressEvent["tasks"]![0]!.AsObject();
        Assert.Equal("running", progressTaskJson["status"]?.GetValue<string>());
        Assert.Equal("needs_input", progressTaskJson["outcome"]?.GetValue<string>());
        Assert.Equal(firstDelivery, progressTaskJson["result_delivery_id"]?.GetValue<string>());
        Assert.Equal(" opaque://host-artifact-1 ", progressTaskJson["artifacts"]![0]!.GetValue<string>());
        Assert.Equal(" src/Schema.cs ", progressTaskJson["modified_files"]![0]!.GetValue<string>());

        // Turn 2: open progress continue via follow-up send_message (omitted delivery_id binds to active turn).
        scripts.Enqueue(new TurnScript(Actions:
        [
            new ReportAction("continue", "Applying SQLite migration.", "Halfway done.",
                Artifacts: ["opaque://progress-2"], ModifiedFiles: ["src/Db.cs"], OmitDeliveryId: true),
        ]));
        var follow1 = Body(await coordinator.CallToolAsync(parent.Id, "send_message",
            new JsonObject { ["target_session_id"] = childId, ["thread_id"] = threadId, ["message"] = "Use SQLite." }, ct));
        Assert.Null(follow1["isError"]);
        await Until(() => !receipts.IsEmpty, "turn 2 continue receipt arrives");
        Assert.True(receipts.TryDequeue(out var continueReply));
        Assert.False(McpIsError(continueReply!));
        var secondDelivery = McpBody(continueReply)["delivery_id"]!.GetValue<string>();
        Assert.NotEqual(firstDelivery, secondDelivery);

        await Until(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId).Outcome == CollabResults.Continue,
            "origin receives open continue progress");
        var progress2 = coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId);
        Assert.Equal(CollabTaskStatus.Running, progress2.Status);
        Assert.Equal("Applying SQLite migration.", progress2.ResultSummary);
        Assert.Equal(secondDelivery, progress2.ResultDeliveryId);
        Assert.Equal(["opaque://progress-2"], progress2.Artifacts);
        Assert.Equal(["src/Db.cs"], progress2.ModifiedFiles);

        // Turn 3: same-turn progress -> final agreed, plus duplicate final rejected.
        scripts.Enqueue(new TurnScript(Actions:
        [
            new ReportAction("continue", "Verifying tests.", "Running checks.", Artifacts: ["opaque://verify-3"]),
            new ReportAction("agreed", "Migration complete.", "All checks green.",
                Artifacts: ["opaque://final-3"], ModifiedFiles: ["src/Db.cs", "tests/DbTests.cs"]),
            new ReportAction("agreed", "Duplicate final.", "Should be refused."),
        ]));
        var follow2 = Body(await coordinator.CallToolAsync(parent.Id, "send_message",
            new JsonObject { ["target_session_id"] = childId, ["thread_id"] = threadId, ["message"] = "Finish and report." }, ct));
        Assert.Null(follow2["isError"]);
        await Until(() => receipts.Count >= 3, "turn 3 progress, final, and rejected duplicate receipts arrive");
        Assert.True(receipts.TryDequeue(out var turn3Prog));
        Assert.False(McpIsError(turn3Prog!));
        Assert.True(receipts.TryDequeue(out var turn3Final));
        Assert.False(McpIsError(turn3Final!));
        var thirdDelivery = McpBody(turn3Final)["delivery_id"]!.GetValue<string>();
        Assert.True(receipts.TryDequeue(out var turn3Dup));
        Assert.True(McpIsError(turn3Dup!));

        await Until(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId).Status == CollabTaskStatus.Completed,
            "origin task settles to Completed from agreed report");
        var settled = coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId);
        Assert.Equal(CollabResults.Agreed, settled.Outcome);
        Assert.Equal(CollabExitReasons.Agreed, settled.ExitReason);
        Assert.Equal("Migration complete.", settled.ResultSummary);
        Assert.Equal(firstDelivery, settled.DeliveryId);
        Assert.Equal(thirdDelivery, settled.ResultDeliveryId);
        Assert.Equal(["opaque://final-3"], settled.Artifacts);
        Assert.Equal(["src/Db.cs", "tests/DbTests.cs"], settled.ModifiedFiles);

        var originFinalEvent = Body(await coordinator.CallToolAsync(parent.Id, "await_events", new JsonObject
        {
            ["ids"] = new JsonArray(taskId, threadId),
            ["timeout_seconds"] = 0,
        }, ct));
        var finalTaskJson = originFinalEvent["tasks"]![0]!.AsObject();
        Assert.Equal("completed", finalTaskJson["status"]?.GetValue<string>());
        Assert.Equal("agreed", finalTaskJson["outcome"]?.GetValue<string>());
        Assert.Equal(thirdDelivery, finalTaskJson["result_delivery_id"]?.GetValue<string>());
        Assert.Equal("opaque://final-3", finalTaskJson["structured_result"]!["artifacts"]![0]!.GetValue<string>());

        var hostTask = hostCoordinator.GetTasksForItem(hostCaller).Single();
        Assert.Equal(CollabTaskStatus.Completed, hostTask.Status);
        Assert.Equal(CollabResults.Agreed, hostTask.Outcome);
        Assert.Equal(thirdDelivery, hostTask.ResultDeliveryId);

        // Turn 4: follow-up on completed task reopens it, then explicit blocked settles Failed with opaque refs.
        scripts.Enqueue(new TurnScript(Actions:
        [
            new ReportAction("blocked", "Missing signing key.", "Cannot sign release.",
                Artifacts: ["opaque://blocked-4"], ModifiedFiles: ["release/manifest.json"]),
        ]));
        var follow3 = Body(await coordinator.CallToolAsync(parent.Id, "send_message",
            new JsonObject { ["target_session_id"] = childId, ["thread_id"] = threadId, ["message"] = "Sign the build." }, ct));
        Assert.Null(follow3["isError"]);
        await Until(() => !receipts.IsEmpty, "turn 4 blocked receipt arrives");
        Assert.True(receipts.TryDequeue(out var blockedReply));
        Assert.False(McpIsError(blockedReply!));
        var fourthDelivery = McpBody(blockedReply)["delivery_id"]!.GetValue<string>();

        await Until(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId).Status == CollabTaskStatus.Failed,
            "origin task settles Failed from blocked report");
        var blockedTask = coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId);
        Assert.Equal(CollabResults.Blocked, blockedTask.Outcome);
        Assert.Equal(CollabExitReasons.Blocked, blockedTask.ExitReason);
        Assert.Equal("Missing signing key.", blockedTask.ResultSummary);
        Assert.Equal(fourthDelivery, blockedTask.ResultDeliveryId);
        Assert.Equal(["opaque://blocked-4"], blockedTask.Artifacts);
        Assert.Equal(["release/manifest.json"], blockedTask.ModifiedFiles);

        // Plain display-text-only turn (no reply_thread) on a second fresh remote GUI stays untyped with no invented refs.
        fakes.ConfigureNext = session =>
        {
            session.PromptHandler = (s, _, _, _) =>
            {
                s.Emit(new AcpTextDeltaEvent("assistant", "plain host answer", null));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
        };
        var plainDelegated = Body(await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = "claude",
            ["goal"] = "Answer in plain text",
            ["project_id"] = remote.Id,
        }, ct));
        var plainTaskId = plainDelegated["task_id"]!.GetValue<string>();
        var plainDelivery = plainDelegated["delivery_id"]!.GetValue<string>();
        await Until(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == plainTaskId).Status == CollabTaskStatus.Completed,
            "plain text remote GUI completes");
        var plainTask = coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == plainTaskId);
        Assert.Null(plainTask.Outcome);
        Assert.Equal(CollabExitReasons.Agreed, plainTask.ExitReason);
        Assert.Equal(plainDelivery, plainTask.ResultDeliveryId);
        Assert.Empty(plainTask.Artifacts);
        Assert.Empty(plainTask.ModifiedFiles);
    }

    [AvaloniaFact, FreshApp]
    public async Task Reused_host_gui_reports_attribute_authenticated_peer_and_preserve_local_ownership()
    {
        var ct = TestContext.Current.CancellationToken;
        AppHost.Get<ISettingsStore>().Current.Agents.Collab.MaxNegotiationHops = 16;

        var scripts = new ConcurrentQueue<TurnScript>();
        var receipts = new ConcurrentQueue<JsonObject>();
        HostMcpClient? mcp = null;
        string? sharedToken = null;
        ICollabSessionBridge? sharedBridge = null;

        var fakes = AppHost.Get<FakeAcpSessionFactory>();
        fakes.ConfigureNext = session =>
        {
            session.PromptHandler = async (_, prompt, _, _) =>
            {
                if (CollabEnvelope.TryExtractCorrelation(prompt) is not { ExpectsReply: true } correlation)
                {
                    return new AcpPromptResult { StopReason = "end_turn" };
                }
                if (!scripts.TryDequeue(out var script))
                {
                    return new AcpPromptResult { StopReason = "end_turn" };
                }
                if (script.Actions is { Length: > 0 } actions)
                {
                    var activeDelivery = sharedBridge?.ActiveTurnDeliveryId;
                    foreach (var action in actions)
                    {
                        var reply = await mcp!.ReplyThreadAsync(
                            sharedToken!,
                            correlation.ThreadId!,
                            action.Message,
                            action.Outcome,
                            action.Summary,
                            action.Artifacts,
                            action.ModifiedFiles,
                            action.OmitDeliveryId ? null : (action.ExplicitDeliveryId ?? activeDelivery),
                            action.OmitDeliveryId,
                            ct);
                        receipts.Enqueue(reply);
                    }
                }
                return new AcpPromptResult { StopReason = "end_turn" };
            };
        };

        // Host with a locally created GUI (no CollabOriginDevice) and a local parent.
        var hostProjects = new ProjectService(new InMemoryProjectStore(), AppHost.Get<PathComparer>());
        var hostProject = hostProjects.AddProject(Directory.CreateTempSubdirectory("octopus-reuse-host-proj-").FullName);
        var localParent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Local boss", Surface = AgentSurface.Gui };
        var sharedGui = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Shared host worker", Surface = AgentSurface.Gui };
        hostProjects.AddItem(hostProject, localParent);
        hostProjects.AddItem(hostProject, sharedGui);

        var hostPaths = new TestPaths(Directory.CreateTempSubdirectory("octopus-reuse-host-state-").FullName);
        using var hostCoordinator = new CollabCoordinator(
            hostProjects,
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            store: new CollabStateStore(hostPaths));
        Assert.True(hostCoordinator.Server.Start());
        await using var host = new HostSide(hostProjects, hostCoordinator, name: "Shared Host");

        // Start the shared host GUI tab so it is connected and ready to be reused.
        var sharedVm = Assert.IsType<AgentGuiTabViewModel>(host.Tabs.GetOrCreate(hostProject, sharedGui).DataContext);
        sharedVm.EnsureStarted();
        await Until(() => sharedVm.State == AgentGuiState.Ready, "shared host GUI connects");

        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        mcp = new HostMcpClient(hostCoordinator.Server.EndpointUrl!, http);
        sharedToken = hostCoordinator.Server.IssueToken(sharedGui.Id);
        sharedBridge = sharedVm;

        // 1. Local delegation on the host GUI stays locally owned (no synthetic remote: task).
        scripts.Enqueue(new TurnScript(Actions:
        [
            new ReportAction("agreed", "Local work done.", "Finished locally.", Artifacts: ["opaque://local-1"]),
        ]));
        var localDelegated = Body(await hostCoordinator.CallToolAsync(localParent.Id, "delegate_task", new JsonObject
        {
            ["target"] = sharedGui.Id,
            ["goal"] = "Do local job",
        }, ct));
        var localTaskId = localDelegated["task_id"]!.GetValue<string>();
        await Until(() => !receipts.IsEmpty, "local reply recorded");
        Assert.True(receipts.TryDequeue(out var localReply));
        Assert.False(McpIsError(localReply!));
        var localReceipt = McpBody(localReply);
        Assert.NotEqual("awaiting_mirror", localReceipt["delivery"]?.GetValue<string>());
        Assert.Equal(localParent.Id, localReceipt["recipient_session_id"]?.GetValue<string>());
        var localTask = hostCoordinator.GetTasksForItem(localParent.Id).Single(t => t.TaskId == localTaskId);
        Assert.Equal(CollabTaskStatus.Completed, localTask.Status);
        Assert.Equal(["opaque://local-1"], localTask.Artifacts);

        // 2. Two independently paired origins (Origin A and Origin B) reuse the same host GUI.
        await using var peerA = await PairedOriginPeer.CreateAndPairAsync(host, "Peer A", "Lead A", hostProject, "Shared Host", ct);
        await using var peerB = await PairedOriginPeer.CreateAndPairAsync(host, "Peer B", "Reviewer B", hostProject, "Shared Host", ct);

        // Origin A reuses the locally created GUI: open progress needs_input -> final agreed.
        scripts.Enqueue(new TurnScript(Actions:
        [
            new ReportAction("needs_input", "A needs clarification.", "Which branch?", Artifacts: ["opaque://peerA-1"]),
        ]));
        var degA = Body(await peerA.Coordinator.CallToolAsync(peerA.Caller.Id, "delegate_task", new JsonObject
        {
            ["target"] = sharedGui.Id,
            ["goal"] = "Review for Peer A",
        }, ct));
        Assert.True(degA["reused_existing_session"]?.GetValue<bool>());
        var taskA = degA["task_id"]!.GetValue<string>();
        var threadA = degA["thread_id"]!.GetValue<string>();
        var dlvA1 = degA["delivery_id"]!.GetValue<string>();

        await Until(() => !receipts.IsEmpty, "Peer A progress receipt");
        Assert.True(receipts.TryDequeue(out var replyA1));
        Assert.False(McpIsError(replyA1!));
        var bodyA1 = McpBody(replyA1);
        Assert.Equal("awaiting_mirror", bodyA1["delivery"]?.GetValue<string>());
        Assert.Equal("accepted", bodyA1["local_publication"]?.GetValue<string>());
        Assert.Equal("remote:Peer A:Claude Code · Lead A", bodyA1["recipient_session_id"]?.GetValue<string>());
        await Until(() => peerA.Coordinator.GetTasksForItem(peerA.Caller.Id).Single(t => t.TaskId == taskA).Outcome == CollabResults.NeedsInput,
            "Peer A sees open needs_input progress");

        scripts.Enqueue(new TurnScript(Actions:
        [
            new ReportAction("agreed", "Peer A complete.", "Done for A.", Artifacts: ["opaque://peerA-final"], ModifiedFiles: ["src/A.cs"]),
        ]));
        var followA = Body(await peerA.Coordinator.CallToolAsync(peerA.Caller.Id, "send_message",
            new JsonObject { ["target_session_id"] = sharedGui.Id, ["thread_id"] = threadA, ["message"] = "Use main." }, ct));
        Assert.Null(followA["isError"]);
        await Until(() => !receipts.IsEmpty, "Peer A final receipt");
        Assert.True(receipts.TryDequeue(out var replyA2));
        Assert.False(McpIsError(replyA2!));
        var dlvA2 = McpBody(replyA2)["delivery_id"]!.GetValue<string>();

        await Until(() => peerA.Coordinator.GetTasksForItem(peerA.Caller.Id).Single(t => t.TaskId == taskA).Status == CollabTaskStatus.Completed,
            "Peer A task settles");
        var settledA = peerA.Coordinator.GetTasksForItem(peerA.Caller.Id).Single(t => t.TaskId == taskA);
        Assert.Equal(dlvA1, settledA.DeliveryId);
        Assert.Equal(dlvA2, settledA.ResultDeliveryId);
        Assert.Equal(["opaque://peerA-final"], settledA.Artifacts);
        Assert.Equal(["src/A.cs"], settledA.ModifiedFiles);

        // Origin B reuses the same GUI (even after marking a prior CollabOriginDevice from Peer A) -> attributed to Peer B.
        sharedGui.CollabOriginDevice = "Peer A";
        sharedGui.CollabOriginSession = "Claude Code · Lead A";
        scripts.Enqueue(new TurnScript(Actions:
        [
            new ReportAction("agreed", "Peer B complete.", "Done for B.", Artifacts: ["opaque://peerB-final"], ModifiedFiles: ["src/B.cs"]),
        ]));
        var degB = Body(await peerB.Coordinator.CallToolAsync(peerB.Caller.Id, "delegate_task", new JsonObject
        {
            ["target"] = sharedGui.Id,
            ["goal"] = "Review for Peer B",
        }, ct));
        var taskB = degB["task_id"]!.GetValue<string>();
        var threadB = degB["thread_id"]!.GetValue<string>();
        var dlvB = degB["delivery_id"]!.GetValue<string>();

        await Until(() => !receipts.IsEmpty, "Peer B final receipt");
        Assert.True(receipts.TryDequeue(out var replyB));
        Assert.False(McpIsError(replyB!));
        var bodyB = McpBody(replyB);
        Assert.Equal("awaiting_mirror", bodyB["delivery"]?.GetValue<string>());
        Assert.Equal("accepted", bodyB["local_publication"]?.GetValue<string>());
        Assert.Equal("remote:Peer B:Claude Code · Reviewer B", bodyB["recipient_session_id"]?.GetValue<string>());

        await Until(() => peerB.Coordinator.GetTasksForItem(peerB.Caller.Id).Single(t => t.TaskId == taskB).Status == CollabTaskStatus.Completed,
            "Peer B task settles");
        var settledB = peerB.Coordinator.GetTasksForItem(peerB.Caller.Id).Single(t => t.TaskId == taskB);
        Assert.Equal(dlvB, settledB.DeliveryId);
        Assert.Equal(dlvB, settledB.ResultDeliveryId);
        Assert.Equal(["opaque://peerB-final"], settledB.Artifacts);
        Assert.Equal(["src/B.cs"], settledB.ModifiedFiles);

        // Origin A cannot read Origin B's task or thread via await_events.
        var peerAReadOfB = Body(await peerA.Coordinator.CallToolAsync(peerA.Caller.Id, "await_events", new JsonObject
        {
            ["ids"] = new JsonArray(taskB, threadB),
            ["timeout_seconds"] = 0,
        }, ct));
        var unknown = peerAReadOfB["unknown_ids"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Contains(taskB, unknown);
        Assert.Contains(threadB, unknown);

        // 3. After the host turn closes, publishing to it returns TurnClosed without overwriting its final result,
        //    and a conversational reply after close returns delivery=failed + local_publication=not_published.
        await Until(() => !sharedVm.IsTurnActive, "shared host GUI turn is closed");
        var closedPub = ((ICollabSessionBridge)sharedVm).ReportStructuredResult(
            new CollabTurnRef(threadB, null, dlvB),
            new AcpStructuredResultMessage { Outcome = CollabResults.Blocked, Summary = "Must not overwrite", DeliveryId = dlvB });
        Assert.Equal(CollabReportPublication.TurnClosed, closedPub);
        var closedTurn = sharedVm.Timeline.OfType<AssistantTurnItem>().Last(t => t.CollabCorrelation?.DeliveryId == dlvB);
        Assert.Equal(CollabResults.Agreed, closedTurn.StructuredResult?.Outcome);
        var lateResult = await hostCoordinator.CallToolAsync(sharedGui.Id, "reply_thread", new JsonObject
        {
            ["thread_id"] = threadB,
            ["message"] = "Too late conversational note",
        }, ct);
        Assert.Null(lateResult["isError"]);
        var lateBody = Body(lateResult);
        Assert.Equal("failed", lateBody["delivery"]?.GetValue<string>());
        Assert.Equal("not_published", lateBody["local_publication"]?.GetValue<string>());
        Assert.Equal("mirror_not_published", lateBody["delivery_error"]?.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Shared_origin_thread_reports_attribute_the_active_contributor_on_reused_host_gui()
    {
        var ct = TestContext.Current.CancellationToken;
        AppHost.Get<ISettingsStore>().Current.Agents.Collab.MaxNegotiationHops = 16;

        var scripts = new ConcurrentQueue<TurnScript>();
        var receipts = new ConcurrentQueue<JsonObject>();
        HostMcpClient? mcp = null;
        string? sharedToken = null;
        ICollabSessionBridge? sharedBridge = null;

        var fakes = AppHost.Get<FakeAcpSessionFactory>();
        fakes.ConfigureNext = session =>
        {
            session.PromptHandler = async (_, prompt, _, _) =>
            {
                if (CollabEnvelope.TryExtractCorrelation(prompt) is not { ExpectsReply: true } correlation)
                {
                    return new AcpPromptResult { StopReason = "end_turn" };
                }
                if (!scripts.TryDequeue(out var script))
                {
                    return new AcpPromptResult { StopReason = "end_turn" };
                }
                if (script.Actions is { Length: > 0 } actions)
                {
                    var activeDelivery = sharedBridge?.ActiveTurnDeliveryId;
                    foreach (var action in actions)
                    {
                        var reply = await mcp!.ReplyThreadAsync(
                            sharedToken!,
                            correlation.ThreadId!,
                            action.Message,
                            action.Outcome,
                            action.Summary,
                            action.Artifacts,
                            action.ModifiedFiles,
                            action.OmitDeliveryId ? null : (action.ExplicitDeliveryId ?? activeDelivery),
                            action.OmitDeliveryId,
                            ct);
                        receipts.Enqueue(reply);
                    }
                }
                return new AcpPromptResult { StopReason = "end_turn" };
            };
        };

        var hostProjects = new ProjectService(new InMemoryProjectStore(), AppHost.Get<PathComparer>());
        var hostProject = hostProjects.AddProject(Directory.CreateTempSubdirectory("octopus-shared-host-proj-").FullName);
        var sharedGui = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Shared host worker", Surface = AgentSurface.Gui };
        hostProjects.AddItem(hostProject, sharedGui);

        var hostPaths = new TestPaths(Directory.CreateTempSubdirectory("octopus-shared-host-state-").FullName);
        using var hostCoordinator = new CollabCoordinator(
            hostProjects,
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            store: new CollabStateStore(hostPaths));
        Assert.True(hostCoordinator.Server.Start());
        await using var host = new HostSide(hostProjects, hostCoordinator, name: "Shared Host");

        var sharedVm = Assert.IsType<AgentGuiTabViewModel>(host.Tabs.GetOrCreate(hostProject, sharedGui).DataContext);
        sharedVm.EnsureStarted();
        await Until(() => sharedVm.State == AgentGuiState.Ready, "shared host GUI connects");

        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        mcp = new HostMcpClient(hostCoordinator.Server.EndpointUrl!, http);
        sharedToken = hostCoordinator.Server.IssueToken(sharedGui.Id);
        sharedBridge = sharedVm;

        await using var peer = await PairedOriginPeer.CreateAndPairAsync(host, "Origin Peer", "Lead A", hostProject, "Shared Host", ct);
        var owner = peer.Caller;
        var contributor = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Contributor B", Surface = AgentSurface.Gui };
        peer.Projects.AddItem(peer.HomeProject, contributor, activate: false);
        var ownerCaller = "remote:Origin Peer:Claude Code · Lead A";
        var contributorCaller = "remote:Origin Peer:Claude Code · Contributor B";

        scripts.Enqueue(new TurnScript(Actions:
        [
            new ReportAction("needs_input", "A needs clarification.", "Which branch?",
                Artifacts: ["opaque://owner-progress"], ModifiedFiles: ["src/Owner.cs"]),
        ]));
        var delegated = Body(await peer.Coordinator.CallToolAsync(owner.Id, "delegate_task", new JsonObject
        {
            ["target"] = sharedGui.Id,
            ["goal"] = "Review for the owner",
        }, ct));
        Assert.True(delegated["reused_existing_session"]?.GetValue<bool>());
        var ownerTaskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var ownerDelivery = delegated["delivery_id"]!.GetValue<string>();

        await Until(() => !receipts.IsEmpty, "owner progress receipt");
        Assert.True(receipts.TryDequeue(out var ownerReply));
        Assert.False(McpIsError(ownerReply!));
        var ownerReceipt = McpBody(ownerReply);
        Assert.Equal(ownerDelivery, ownerReceipt["delivery_id"]?.GetValue<string>());
        Assert.Equal(ownerCaller, ownerReceipt["recipient_session_id"]?.GetValue<string>());
        await Until(() => peer.Coordinator.GetTasksForItem(owner.Id).Single(t => t.TaskId == ownerTaskId).Outcome == CollabResults.NeedsInput,
            "origin mirrors owner needs_input progress");

        var ownerHostTask = hostCoordinator.GetTasksForItem(ownerCaller).Single();
        Assert.Equal(CollabTaskStatus.Running, ownerHostTask.Status);
        Assert.Equal(CollabResults.NeedsInput, ownerHostTask.Outcome);
        Assert.Equal(ownerDelivery, ownerHostTask.DeliveryId);
        Assert.Equal(ownerDelivery, ownerHostTask.ResultDeliveryId);
        Assert.Equal("A needs clarification.", ownerHostTask.ResultSummary);
        Assert.Equal(["opaque://owner-progress"], ownerHostTask.Artifacts);
        Assert.Equal(["src/Owner.cs"], ownerHostTask.ModifiedFiles);

        scripts.Enqueue(new TurnScript(Actions:
        [
            new ReportAction("continue", "B explicit progress.", "Contributor checkpoint.",
                Artifacts: ["opaque://contributor-explicit"], ModifiedFiles: ["src/Contributor.cs"]),
        ]));
        var contributorSend = Body(await peer.Coordinator.CallToolAsync(contributor.Id, "send_message", new JsonObject
        {
            ["target_session_id"] = sharedGui.Id,
            ["thread_id"] = threadId,
            ["message"] = "Review the contributor path too",
            ["expect_reply"] = true,
        }, ct));
        Assert.Null(contributorSend["isError"]);

        await Until(() => !receipts.IsEmpty, "contributor explicit progress receipt");
        Assert.True(receipts.TryDequeue(out var contributorExplicitReply));
        Assert.False(McpIsError(contributorExplicitReply!));
        var explicitReceipt = McpBody(contributorExplicitReply);
        var explicitContributorDelivery = explicitReceipt["delivery_id"]!.GetValue<string>();
        Assert.NotEqual(ownerDelivery, explicitContributorDelivery);
        Assert.Equal(contributorCaller, explicitReceipt["recipient_session_id"]?.GetValue<string>());
        Assert.Equal("awaiting_mirror", explicitReceipt["delivery"]?.GetValue<string>());
        Assert.Equal("accepted", explicitReceipt["local_publication"]?.GetValue<string>());
        await Until(() => peer.Coordinator.FindThread(threadId)!.Messages.Any(m => m.DeliveryId == explicitContributorDelivery),
            "origin mirrors contributor explicit progress");

        var ownerAfterExplicit = hostCoordinator.GetTasksForItem(ownerCaller).Single();
        Assert.Equal(CollabTaskStatus.Running, ownerAfterExplicit.Status);
        Assert.Equal(CollabResults.NeedsInput, ownerAfterExplicit.Outcome);
        Assert.Equal(ownerDelivery, ownerAfterExplicit.DeliveryId);
        Assert.Equal(ownerDelivery, ownerAfterExplicit.ResultDeliveryId);
        Assert.Equal("A needs clarification.", ownerAfterExplicit.ResultSummary);
        Assert.Equal(["opaque://owner-progress"], ownerAfterExplicit.Artifacts);
        Assert.Equal(["src/Owner.cs"], ownerAfterExplicit.ModifiedFiles);

        var contributorHostTask = hostCoordinator.GetTasksForItem(contributorCaller).Single();
        Assert.NotEqual(ownerAfterExplicit.TaskId, contributorHostTask.TaskId);
        Assert.Equal(sharedGui.Id, contributorHostTask.TargetItemId);
        Assert.Equal(threadId, contributorHostTask.ThreadId);
        Assert.Equal(CollabTaskStatus.Running, contributorHostTask.Status);
        Assert.Equal(CollabResults.Continue, contributorHostTask.Outcome);
        Assert.Equal(explicitContributorDelivery, contributorHostTask.DeliveryId);
        Assert.Equal(explicitContributorDelivery, contributorHostTask.ResultDeliveryId);
        Assert.Equal("B explicit progress.", contributorHostTask.ResultSummary);
        Assert.Equal(["opaque://contributor-explicit"], contributorHostTask.Artifacts);
        Assert.Equal(["src/Contributor.cs"], contributorHostTask.ModifiedFiles);
        Assert.Contains(contributorCaller, hostCoordinator.FindThread(threadId)!.ParticipantItemIds);

        scripts.Enqueue(new TurnScript(Actions:
        [
            new ReportAction("continue", "B inferred progress.", "Contributor follow-up checkpoint.",
                Artifacts: ["opaque://contributor-inferred"], OmitDeliveryId: true),
        ]));
        var contributorFollowup = Body(await peer.Coordinator.CallToolAsync(contributor.Id, "send_message", new JsonObject
        {
            ["target_session_id"] = sharedGui.Id,
            ["thread_id"] = threadId,
            ["message"] = "Continue the contributor path",
            ["expect_reply"] = true,
        }, ct));
        Assert.Null(contributorFollowup["isError"]);

        await Until(() => !receipts.IsEmpty, "contributor inferred progress receipt");
        Assert.True(receipts.TryDequeue(out var contributorInferredReply));
        Assert.False(McpIsError(contributorInferredReply!));
        var inferredReceipt = McpBody(contributorInferredReply);
        var inferredContributorDelivery = inferredReceipt["delivery_id"]!.GetValue<string>();
        Assert.NotEqual(ownerDelivery, inferredContributorDelivery);
        Assert.NotEqual(explicitContributorDelivery, inferredContributorDelivery);
        Assert.Equal(contributorCaller, inferredReceipt["recipient_session_id"]?.GetValue<string>());
        Assert.Equal("awaiting_mirror", inferredReceipt["delivery"]?.GetValue<string>());
        Assert.Equal("accepted", inferredReceipt["local_publication"]?.GetValue<string>());
        await Until(() => peer.Coordinator.FindThread(threadId)!.Messages.Any(m => m.DeliveryId == inferredContributorDelivery),
            "origin mirrors contributor inferred progress");

        var ownerAfterInferred = hostCoordinator.GetTasksForItem(ownerCaller).Single();
        Assert.Equal(CollabTaskStatus.Running, ownerAfterInferred.Status);
        Assert.Equal(CollabResults.NeedsInput, ownerAfterInferred.Outcome);
        Assert.Equal(ownerDelivery, ownerAfterInferred.DeliveryId);
        Assert.Equal(ownerDelivery, ownerAfterInferred.ResultDeliveryId);
        Assert.Equal("A needs clarification.", ownerAfterInferred.ResultSummary);
        Assert.Equal(["opaque://owner-progress"], ownerAfterInferred.Artifacts);
        Assert.Equal(["src/Owner.cs"], ownerAfterInferred.ModifiedFiles);

        var contributorAfterInferred = hostCoordinator.GetTasksForItem(contributorCaller).Single();
        Assert.Equal(contributorHostTask.TaskId, contributorAfterInferred.TaskId);
        Assert.Equal(CollabTaskStatus.Running, contributorAfterInferred.Status);
        Assert.Equal(CollabResults.Continue, contributorAfterInferred.Outcome);
        Assert.Equal(explicitContributorDelivery, contributorAfterInferred.DeliveryId);
        Assert.Equal(inferredContributorDelivery, contributorAfterInferred.ResultDeliveryId);
        Assert.Equal("B inferred progress.", contributorAfterInferred.ResultSummary);
        Assert.Equal(["opaque://contributor-inferred"], contributorAfterInferred.Artifacts);
    }

    [AvaloniaFact, FreshApp]
    public async Task Legacy_host_and_legacy_prompt_keep_compatibility_without_forging_typed_reports()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Legacy host hello (omits collab.remote and collab.stopReasons): required guarantee refused; best-effort works.
        var baseHello = RemoteHostRuntime.Hello;
        var legacyHello = new HelloMessage
        {
            Protocol = baseHello.Protocol,
            MinProtocol = baseHello.MinProtocol,
            AppVersion = baseHello.AppVersion,
            Capabilities = [.. baseHello.Capabilities.Where(c => c is not (RemoteMethods.CapabilityCollabRemote or RemoteMethods.CapabilityCollabStopReasons))],
        };

        var fakes = AppHost.Get<FakeAcpSessionFactory>();
        fakes.ConfigureNext = session =>
        {
            session.PromptHandler = (s, _, _, _) =>
            {
                s.Emit(new AcpTextDeltaEvent("assistant", "legacy host text reply", null));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
        };

        var legacyProjects = new ProjectService(new InMemoryProjectStore(), AppHost.Get<PathComparer>());
        var legacyProj = legacyProjects.AddProject(Directory.CreateTempSubdirectory("octopus-legacy-host-proj-").FullName);
        var legacyPaths = new TestPaths(Directory.CreateTempSubdirectory("octopus-legacy-host-state-").FullName);
        using var legacyCoordinator = new CollabCoordinator(
            legacyProjects,
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            store: new CollabStateStore(legacyPaths));
        await using var legacyHost = new HostSide(legacyProjects, legacyCoordinator, hello: legacyHello, name: "Legacy Host");
        await using var origin = await PairedOriginPeer.CreateAndPairAsync(legacyHost, "Modern Origin", "Lead", legacyProj, "Legacy Host", ct);

        Assert.False(origin.Client.SupportsCollabRemote);
        Assert.False(origin.Client.SupportsCollabStopReasons);

        var refused = await origin.Coordinator.CallToolAsync(origin.Caller.Id, "delegate_task", new JsonObject
        {
            ["target"] = "claude",
            ["goal"] = "Need correlation",
            ["project_id"] = origin.RemoteProject.Id,
            ["remote_guarantees"] = new JsonArray("reply_correlation"),
        }, ct);
        Assert.True(refused["isError"]?.GetValue<bool>());

        var bestEffort = Body(await origin.Coordinator.CallToolAsync(origin.Caller.Id, "delegate_task", new JsonObject
        {
            ["target"] = "claude",
            ["goal"] = "Best effort on legacy host",
            ["project_id"] = origin.RemoteProject.Id,
        }, ct));
        var legacyTaskId = bestEffort["task_id"]!.GetValue<string>();
        await Until(() => origin.Coordinator.GetTasksForItem(origin.Caller.Id).Single(t => t.TaskId == legacyTaskId).Status == CollabTaskStatus.Completed,
            "best-effort legacy host delegation completes from display text");
        var legacyTask = origin.Coordinator.GetTasksForItem(origin.Caller.Id).Single(t => t.TaskId == legacyTaskId);
        Assert.Null(legacyTask.Outcome);
        Assert.Equal("legacy host text reply", legacyTask.ResultSummary);
        Assert.Empty(legacyTask.Artifacts);

        // 2. Modern host receiving a legacy prompt with NO CollabDeliveryId: parses envelope correlation, refuses unattributed
        //    typed report rather than forging one, and completes cleanly with display text.
        var unattributedReplyError = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        HostMcpClient? modernMcp = null;
        string? modernToken = null;
        fakes.ConfigureNext = session =>
        {
            session.PromptHandler = async (s, prompt, _, _) =>
            {
                var corr = CollabEnvelope.TryExtractCorrelation(prompt);
                if (corr is { ExpectsReply: true, ThreadId: { Length: > 0 } tid })
                {
                    var reply = await modernMcp!.ReplyThreadAsync(
                        modernToken!, tid, "Attempted typed report without delivery", "agreed", "Should fail",
                        null, null, deliveryId: null, omitDeliveryId: true, ct);
                    unattributedReplyError.TrySetResult(McpIsError(reply));
                    s.Emit(new AcpTextDeltaEvent("assistant", "legacy prompt plain text", null));
                }
                return new AcpPromptResult { StopReason = "end_turn" };
            };
        };

        var modernProjects = new ProjectService(new InMemoryProjectStore(), AppHost.Get<PathComparer>());
        var modernProj = modernProjects.AddProject(Directory.CreateTempSubdirectory("octopus-modern-host-proj-").FullName);
        var modernGui = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Modern worker", Surface = AgentSurface.Gui };
        modernProjects.AddItem(modernProj, modernGui);
        var modernPaths = new TestPaths(Directory.CreateTempSubdirectory("octopus-modern-host-state-").FullName);
        using var modernCoordinator = new CollabCoordinator(
            modernProjects,
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            store: new CollabStateStore(modernPaths));
        Assert.True(modernCoordinator.Server.Start());
        await using var modernHost = new HostSide(modernProjects, modernCoordinator, name: "Modern Host");
        var modernVm = Assert.IsType<AgentGuiTabViewModel>(modernHost.Tabs.GetOrCreate(modernProj, modernGui).DataContext);
        modernVm.EnsureStarted();
        await Until(() => modernVm.State == AgentGuiState.Ready, "modern host GUI connects");

        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        modernMcp = new HostMcpClient(modernCoordinator.Server.EndpointUrl!, http);
        modernToken = modernCoordinator.Server.IssueToken(modernGui.Id);

        await using var legacySender = await PairedOriginPeer.CreateAndPairAsync(modernHost, "Old Peer", "Old Lead", modernProj, "Modern Host", ct);
        var envelope = CollabEnvelope.Message("t_legacy_1", "Claude Code · Old Lead", 1, 6, "Do work.", expectReply: true, toRemote: true);
        // Legacy overload omits CollabDeliveryId.
        await Wait(legacySender.Client.SendPromptAsync(modernGui.Id, envelope, attachments: null, ct));
        Assert.True(await Wait(unattributedReplyError.Task, 8000), "unattributed typed report without delivery_id is refused");
        await Until(() => modernVm.Timeline.OfType<AssistantTurnItem>().Any(t => !t.IsStreaming && t.MarkdownText.Contains("legacy prompt plain text", StringComparison.Ordinal)),
            "legacy prompt still finishes with display text");
        var finishedLegacyTurn = modernVm.Timeline.OfType<AssistantTurnItem>().Last();
        Assert.Equal("t_legacy_1", finishedLegacyTurn.CollabCorrelation?.ThreadId);
        Assert.Null(finishedLegacyTurn.CollabCorrelation?.DeliveryId);
        Assert.Null(finishedLegacyTurn.StructuredResult);
    }
}
