using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CollabKeyedConversationPublicMcpTests
{
    private sealed class FakeBridge(string itemId, string agentId, string title, string cwd) : ICollabSessionBridge
    {
        public string ItemId => itemId;
        public string AgentId => agentId;
        public string DisplayTitle => title;
        public string WorkingDirectory => cwd;
        public bool IsBusy { get; set; }
        public bool IsConnected { get; set; } = true;
        public string? CurrentStatusDetail { get; set; }
        public bool TracksActiveDelivery { get; set; } = true;
        public string? ActiveTurnDeliveryId { get; set; }
        public List<string> DeliveredPrompts { get; } = [];

        public Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default)
        {
            lock (DeliveredPrompts) DeliveredPrompts.Add(promptText);
            return Task.FromResult(true);
        }

        public int CancelQueuedCollabPrompts(string? threadId = null, string? taskId = null) => 0;
        public string ReadRecentSummary(int maxTurns = 5) => "Recent summary from fake GUI bridge.";
    }

    private sealed class PairFixture(
        ProjectItem parent,
        ProjectItem worker,
        FakeBridge parentBridge,
        FakeBridge workerBridge,
        string parentToken,
        string workerToken)
    {
        public ProjectItem Parent => parent;
        public ProjectItem Worker => worker;
        public FakeBridge ParentBridge => parentBridge;
        public FakeBridge WorkerBridge => workerBridge;
        public string ParentToken => parentToken;
        public string WorkerToken => workerToken;
    }

    private sealed class PublicMcpClient(string endpointUrl) : IDisposable
    {
        private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false });
        private int _nextId;

        public async Task<JsonObject> InitializeAsync(string token, CancellationToken ct) =>
            await PostAsync(token, new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = ++_nextId,
                ["method"] = "initialize",
                ["params"] = new JsonObject
                {
                    ["protocolVersion"] = CollabMcpServer.ProtocolVersion,
                    ["capabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject { ["name"] = "public-mcp-regression", ["version"] = "1.0" },
                },
            }, ct).ConfigureAwait(false);

        public Task<JsonObject> CallToolAsync(string token, string toolName, JsonObject arguments, CancellationToken ct) =>
            PostAsync(token, new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = ++_nextId,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = toolName,
                    ["arguments"] = arguments,
                },
            }, ct);

        private async Task<JsonObject> PostAsync(string token, JsonObject payload, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpointUrl)
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return JsonNode.Parse(body)!.AsObject();
        }

        public void Dispose() => _http.Dispose();
    }

    private static PairFixture CreatePair(CollabCoordinator coordinator, string dir, string title)
    {
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = title + " parent", Surface = AgentSurface.Gui };
        var worker = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = title + " worker", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);
        projects.AddItem(project, worker, activate: false);
        var parentBridge = new FakeBridge(parent.Id, "claude", parent.Title, dir);
        var workerBridge = new FakeBridge(worker.Id, "codex", worker.Title, dir);
        coordinator.RegisterGuiSession(parentBridge);
        coordinator.RegisterGuiSession(workerBridge);
        return new PairFixture(
            parent,
            worker,
            parentBridge,
            workerBridge,
            coordinator.Server.IssueToken(parent.Id),
            coordinator.Server.IssueToken(worker.Id));
    }

    private static JsonObject ToolBody(JsonObject rpc)
    {
        var result = rpc["result"]!.AsObject();
        var text = result["content"]![0]!["text"]!.GetValue<string>();
        Assert.True(result["isError"]?.GetValue<bool>() != true, text);
        return JsonNode.Parse(text)!.AsObject();
    }

    private static async Task<JsonObject> DelegateOverMcpAsync(
        PublicMcpClient mcp,
        PairFixture pair,
        string goal,
        CancellationToken ct)
    {
        var rpc = await mcp.CallToolAsync(
            pair.ParentToken,
            "delegate_task",
            new JsonObject { ["target"] = pair.Worker.Id, ["goal"] = goal },
            ct).ConfigureAwait(false);
        return ToolBody(rpc);
    }

    private static async Task<string> OpenFollowUpThreadOverMcpAsync(
        PublicMcpClient mcp,
        PairFixture pair,
        string message,
        CancellationToken ct)
    {
        var rpc = await mcp.CallToolAsync(
            pair.ParentToken,
            "send_message",
            new JsonObject { ["target_session_id"] = pair.Worker.Id, ["message"] = message },
            ct).ConfigureAwait(false);
        return ToolBody(rpc)["thread_id"]!.GetValue<string>();
    }

    private static JsonObject ConversationArgs(string threadId, string message, string? idempotencyKey = null)
    {
        var args = new JsonObject
        {
            ["thread_id"] = threadId,
            ["message"] = message,
        };
        if (idempotencyKey is not null) args["idempotency_key"] = idempotencyKey;
        return args;
    }

    private static async Task<JsonObject> ReplyOverMcpAsync(
        PublicMcpClient mcp,
        PairFixture pair,
        string threadId,
        string message,
        string? idempotencyKey,
        CancellationToken ct)
    {
        var rpc = await mcp.CallToolAsync(
            pair.WorkerToken,
            "reply_thread",
            ConversationArgs(threadId, message, idempotencyKey),
            ct).ConfigureAwait(false);
        return ToolBody(rpc);
    }

    private static (CollabTaskStatus Status, string? Outcome, string? ResultDeliveryId, string? ResultSummary, string? LatestActivity) TaskSnapshot(
        CollabCoordinator coordinator,
        string parentItemId,
        string taskId)
    {
        var task = coordinator.GetTasksForItem(parentItemId).Single(t => t.TaskId == taskId);
        return (task.Status, task.Outcome, task.ResultDeliveryId, task.ResultSummary, task.LatestActivity);
    }

    private static void AssertSameConversationReceipt(JsonObject unkeyed, JsonObject keyed)
    {
        foreach (var field in new[] { "status", "delivery", "delivery_id", "outcome", "summary", "exit_reason" })
        {
            Assert.Equal(unkeyed[field]?.GetValue<string>(), keyed[field]?.GetValue<string>());
        }
        Assert.True(keyed["recorded"]!.GetValue<bool>());
        Assert.False(keyed["deduplicated"]!.GetValue<bool>());
        Assert.StartsWith("evt_", keyed["event_id"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task Public_mcp_keyed_conversation_during_active_delivery_does_not_mutate_delivery_or_task()
    {
        var ct = TestContext.Current.CancellationToken;
        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        Assert.True(coordinator.Server.Start());
        using var mcp = new PublicMcpClient(coordinator.Server.EndpointUrl!);

        var unkeyedPair = CreatePair(coordinator, Directory.CreateTempSubdirectory("octopus-mcp-unkeyed-active-").FullName, "unkeyed");
        var keyedPair = CreatePair(coordinator, Directory.CreateTempSubdirectory("octopus-mcp-keyed-active-").FullName, "keyed");
        await mcp.InitializeAsync(unkeyedPair.ParentToken, ct);

        var unkeyedDelegation = await DelegateOverMcpAsync(mcp, unkeyedPair, "Inspect the active-turn case.", ct);
        var keyedDelegation = await DelegateOverMcpAsync(mcp, keyedPair, "Inspect the active-turn case.", ct);
        var unkeyedThreadId = unkeyedDelegation["thread_id"]!.GetValue<string>();
        var keyedThreadId = keyedDelegation["thread_id"]!.GetValue<string>();
        var unkeyedTaskId = unkeyedDelegation["task_id"]!.GetValue<string>();
        var keyedTaskId = keyedDelegation["task_id"]!.GetValue<string>();
        unkeyedPair.WorkerBridge.ActiveTurnDeliveryId = unkeyedDelegation["delivery_id"]!.GetValue<string>();
        keyedPair.WorkerBridge.ActiveTurnDeliveryId = keyedDelegation["delivery_id"]!.GetValue<string>();
        var unkeyedTaskBefore = TaskSnapshot(coordinator, unkeyedPair.Parent.Id, unkeyedTaskId);
        var keyedTaskBefore = TaskSnapshot(coordinator, keyedPair.Parent.Id, keyedTaskId);

        const string message = "Conversational note only; not a report.";
        var unkeyed = await ReplyOverMcpAsync(mcp, unkeyedPair, unkeyedThreadId, message, idempotencyKey: null, ct);
        var keyed = await ReplyOverMcpAsync(mcp, keyedPair, keyedThreadId, message, "conversation-active-1", ct);

        AssertSameConversationReceipt(unkeyed, keyed);
        Assert.Null(unkeyed["delivery_id"]);
        Assert.Null(keyed["delivery_id"]);
        Assert.Equal(unkeyedTaskBefore, TaskSnapshot(coordinator, unkeyedPair.Parent.Id, unkeyedTaskId));
        Assert.Equal(keyedTaskBefore, TaskSnapshot(coordinator, keyedPair.Parent.Id, keyedTaskId));

        var inboxRpc = await mcp.CallToolAsync(
            keyedPair.ParentToken,
            "await_events",
            new JsonObject { ["after_seq"] = 0 },
            ct).ConfigureAwait(false);
        var inbox = ToolBody(inboxRpc);
        var exposed = Assert.Single(
            inbox["events"]!.AsArray(),
            e => e!["event_id"]!.GetValue<string>() == keyed["event_id"]!.GetValue<string>());
        Assert.False(exposed!["payload"]!.AsObject().ContainsKey("pure_conversation"));

        var messagesBeforeReplay = coordinator.FindThread(keyedThreadId)!.Messages.Count;
        var wakesBeforeReplay = keyedPair.ParentBridge.DeliveredPrompts.Count;
        var replay = await ReplyOverMcpAsync(mcp, keyedPair, keyedThreadId, message, "conversation-active-1", ct);

        Assert.True(replay["deduplicated"]!.GetValue<bool>());
        Assert.Equal(keyed["event_id"]!.GetValue<string>(), replay["event_id"]!.GetValue<string>());
        Assert.Equal(keyed["seq"]!.GetValue<long>(), replay["seq"]!.GetValue<long>());
        Assert.Null(replay["delivery_id"]);
        Assert.Equal(messagesBeforeReplay, coordinator.FindThread(keyedThreadId)!.Messages.Count);
        Assert.Equal(wakesBeforeReplay, keyedPair.ParentBridge.DeliveredPrompts.Count);
        Assert.Equal(keyedTaskBefore, TaskSnapshot(coordinator, keyedPair.Parent.Id, keyedTaskId));
    }

    [AvaloniaTheory, FreshApp]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Public_mcp_keyed_conversation_follow_up_without_active_delivery_is_not_refused(bool tracksActiveDelivery)
    {
        var ct = TestContext.Current.CancellationToken;
        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        Assert.True(coordinator.Server.Start());
        using var mcp = new PublicMcpClient(coordinator.Server.EndpointUrl!);

        var unkeyedPair = CreatePair(coordinator, Directory.CreateTempSubdirectory("octopus-mcp-unkeyed-followup-").FullName, "unkeyed");
        var keyedPair = CreatePair(coordinator, Directory.CreateTempSubdirectory("octopus-mcp-keyed-followup-").FullName, "keyed");
        unkeyedPair.WorkerBridge.TracksActiveDelivery = tracksActiveDelivery;
        keyedPair.WorkerBridge.TracksActiveDelivery = tracksActiveDelivery;
        await mcp.InitializeAsync(unkeyedPair.ParentToken, ct);
        var unkeyedThreadId = await OpenFollowUpThreadOverMcpAsync(mcp, unkeyedPair, "Can you look at this thread?", ct);
        var keyedThreadId = await OpenFollowUpThreadOverMcpAsync(mcp, keyedPair, "Can you look at this thread?", ct);

        const string message = "A normal conversational follow-up.";
        var unkeyed = await ReplyOverMcpAsync(mcp, unkeyedPair, unkeyedThreadId, message, idempotencyKey: null, ct);
        var keyed = await ReplyOverMcpAsync(mcp, keyedPair, keyedThreadId, message, "conversation-followup-1", ct);

        AssertSameConversationReceipt(unkeyed, keyed);
        Assert.Null(unkeyed["delivery_id"]);
        Assert.Null(keyed["delivery_id"]);
        Assert.Empty(coordinator.GetTasksForItem(keyedPair.Parent.Id));

        var messagesBeforeReplay = coordinator.FindThread(keyedThreadId)!.Messages.Count;
        var wakesBeforeReplay = keyedPair.ParentBridge.DeliveredPrompts.Count;
        var replay = await ReplyOverMcpAsync(mcp, keyedPair, keyedThreadId, message, "conversation-followup-1", ct);

        Assert.True(replay["deduplicated"]!.GetValue<bool>());
        Assert.Equal(keyed["event_id"]!.GetValue<string>(), replay["event_id"]!.GetValue<string>());
        Assert.Equal(keyed["seq"]!.GetValue<long>(), replay["seq"]!.GetValue<long>());
        Assert.Null(replay["delivery_id"]);
        Assert.Equal(messagesBeforeReplay, coordinator.FindThread(keyedThreadId)!.Messages.Count);
        Assert.Equal(wakesBeforeReplay, keyedPair.ParentBridge.DeliveredPrompts.Count);
    }
}
