using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;
using Octopus.Terminal.Avalonia;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Synthetic batch receipt crash-window probes and outcome controls.</summary>
public sealed class CollabBatchReviewProbeTests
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
        public bool ThrowOnWake { get; set; }
        public bool RejectOnWake { get; set; }
        public List<string> DeliveredPrompts { get; } = [];

        public Task<bool> DeliverCollabPromptAsync(CollabDeliveryRequest request, CancellationToken cancellationToken = default)
        {
            if (ThrowOnWake) throw new IOException("fixture bridge failed");
            if (RejectOnWake) return Task.FromResult(false);
            lock (DeliveredPrompts) DeliveredPrompts.Add(request.PromptText);
            return Task.FromResult(true);
        }

        public Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default) =>
            DeliverCollabPromptAsync(new CollabDeliveryRequest(promptText, threadId, taskId), cancellationToken);

        public int CancelQueuedCollabPrompts(string? threadId = null, string? taskId = null) => 0;
        public string ReadRecentSummary(int maxTurns = 5) => "summary";
    }

    private sealed class TempPaths(string root) : IAppPaths, IDisposable
    {
        public string DataDirectory { get; set; } = Path.Combine(root, "data");
        public string CacheDirectory => Path.Combine(root, "cache");
        public void Dispose()
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    private sealed class Fixture : IDisposable
    {
        private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false });

        public Fixture()
        {
            var dir = Directory.CreateTempSubdirectory("octopus-batch-probe-project-").FullName;
            var projects = AppHost.Get<IProjectService>();
            Project = projects.AddProject(dir);
            Parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Parent", Surface = AgentSurface.Gui };
            Worker = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Worker", Surface = AgentSurface.Gui };
            projects.AddItem(Project, Parent);
            projects.AddItem(Project, Worker, activate: false);
            ParentBridge = new FakeBridge(Parent.Id, "claude", Parent.Title, dir);
            WorkerBridge = new FakeBridge(Worker.Id, "codex", Worker.Title, dir);
            Paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-batch-probe-store-").FullName);
            Store = new CollabStateStore(Paths);
            C = Start();
        }

        public Project Project { get; }
        public ProjectItem Parent { get; }
        public ProjectItem Worker { get; }
        public FakeBridge ParentBridge { get; }
        public FakeBridge WorkerBridge { get; }
        public TempPaths Paths { get; }
        public CollabStateStore Store { get; }
        public CollabCoordinator C { get; private set; }

        private CollabCoordinator Start()
        {
            var c = new CollabCoordinator(
                AppHost.Get<IProjectService>(),
                AppHost.Get<IAgentCatalog>(),
                AppHost.Get<IAgentScanner>(),
                AppHost.Get<ISettingsStore>(),
                new CollabMcpServer(),
                activity: AppHost.Get<IItemActivityService>(),
                terminalSessions: AppHost.Get<TerminalSessionRegistry>(),
                store: Store);
            c.RegisterGuiSession(ParentBridge);
            c.RegisterGuiSession(WorkerBridge);
            Assert.True(c.Server.Start());
            return c;
        }

        public void Restart()
        {
            C.Dispose();
            C = Start();
        }

        public async Task<JsonObject> Call(string actor, string tool, JsonObject args)
        {
            var ct = TestContext.Current.CancellationToken;
            using var req = new HttpRequestMessage(HttpMethod.Post, C.Server.EndpointUrl);
            req.Headers.Authorization = new("Bearer", C.Server.IssueToken(actor));
            req.Content = new StringContent(
                new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = 1,
                    ["method"] = "tools/call",
                    ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = args.DeepClone() },
                }.ToJsonString(),
                Encoding.UTF8,
                "application/json");
            using var res = await Http.SendAsync(req, ct);
            res.EnsureSuccessStatusCode();
            var envelope = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))!.AsObject();
            var toolResult = envelope["result"]!.AsObject();
            if (toolResult["isError"]?.GetValue<bool>() == true)
            {
                return new JsonObject { ["error"] = toolResult["content"]![0]!["text"]!.GetValue<string>() };
            }
            return JsonNode.Parse(toolResult["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
        }

        public Task<JsonObject> Report(string thread, string key, string delivery) =>
            Call(Worker.Id, "reply_thread", new JsonObject
            {
                ["thread_id"] = thread,
                ["message"] = "Final batch answer.",
                ["status"] = "agreed",
                ["outcome"] = "agreed",
                ["delivery_id"] = delivery,
                ["idempotency_key"] = key,
            });

        public void Dispose()
        {
            C.Dispose();
            Paths.Dispose();
        }
    }

    private static string Str(JsonObject obj, string key) => obj[key]!.GetValue<string>();

    private static async Task<(string BatchId, string ThreadId, string DeliveryId)> OpenBatchWithOneMember(
        Fixture f,
        string ownerId,
        bool seal)
    {
        var opened = await f.Call(ownerId, "batch_open", new JsonObject
        {
            ["title"] = "probe",
            ["join_policy"] = "all",
            ["wake_policy"] = "idle_only",
        });
        var batchId = Str(opened, "batch_id");
        var delegated = await f.Call(ownerId, "delegate_task", new JsonObject
        {
            ["target"] = f.Worker.Id,
            ["goal"] = "finish",
            ["batch_id"] = batchId,
        });
        var threadId = Str(delegated, "thread_id");
        var deliveryId = Str(delegated, "delivery_id");
        if (seal)
        {
            var sealedResult = await f.Call(ownerId, "batch_seal", new JsonObject { ["batch_id"] = batchId });
            Assert.True(sealedResult.ContainsKey("state"), sealedResult.ToJsonString());
        }
        return (batchId, threadId, deliveryId);
    }

    private static ProjectItem AddTerminalParent(Project project)
    {
        var parent = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "CLI Parent",
            Surface = AgentSurface.Terminal,
        };
        AppHost.Get<IProjectService>().AddItem(project, parent, activate: false);
        return parent;
    }

    private static FakeTerminalConnection StartTerminal(Project project, ProjectItem parent)
    {
        var factory = AppHost.Get<FakeTerminalConnectionFactory>();
        AppHost.Get<TerminalSessionRegistry>().GetOrStart(
            parent.Id,
            AppHost.Get<IItemLaunchService>().Plan(project, parent),
            factory,
            new TKCode.Terminal.Core.TerminalSize(80, 24, 0, 0),
            TerminalPalettes.Dark,
            TKCode.Terminal.Core.ColorScheme.Dark,
            1000,
            out _);
        return factory.Connections[^1];
    }

    [AvaloniaFact, FreshApp]
    public async Task Probe_batch_aggregate_throw_replay_state_after_live_retry_and_restart()
    {
        using var f = new Fixture();
        var (batchId, threadId, deliveryId) = await OpenBatchWithOneMember(f, f.Parent.Id, seal: true);

        f.ParentBridge.ThrowOnWake = true;
        var first = await f.Report(threadId, "aggregate-throw", deliveryId);
        Assert.True(first.ContainsKey("error"), first.ToJsonString());

        var storedAfterThrow = JsonNode.Parse(File.ReadAllText(f.Store.FilePath))!.AsObject();
        var durableReport = Assert.Single(
            storedAfterThrow["inbox"]!.AsArray(),
            node => node!["kind"]!.GetValue<string>() == "report");
        Assert.Equal("ambiguous", durableReport!["state"]!.GetValue<string>());
        var storedBatch = Assert.Single(
            storedAfterThrow["batches"]!.AsArray(),
            node => node!["batch_id"]!.GetValue<string>() == batchId);
        Assert.True(storedBatch!["triggered"]!.GetValue<bool>());

        var liveRetry = await f.Report(threadId, "aggregate-throw", deliveryId);
        f.Restart();
        var storedAfterRestart = JsonNode.Parse(File.ReadAllText(f.Store.FilePath))!.AsObject();
        var restoredReport = Assert.Single(
            storedAfterRestart["inbox"]!.AsArray(),
            node => node!["event_id"]!.GetValue<string>() == durableReport["event_id"]!.GetValue<string>());
        Assert.Equal("ambiguous", restoredReport!["state"]!.GetValue<string>());
        var restartRetry = await f.Report(threadId, "aggregate-throw", deliveryId);
        var actual = $"live={Str(liveRetry, "delivery")};restart={Str(restartRetry, "delivery")}";
        Assert.Equal("live=ambiguous;restart=ambiguous", actual);
        Assert.Contains("outcome is unconfirmed", Str(liveRetry, "note"), StringComparison.Ordinal);
        Assert.Contains("outcome is unconfirmed", Str(restartRetry, "note"), StringComparison.Ordinal);
        Assert.DoesNotContain("no wakeup was ever dispatched", Str(liveRetry, "note"), StringComparison.Ordinal);
        Assert.DoesNotContain("no wakeup was ever dispatched", Str(restartRetry, "note"), StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task Probe_batch_seal_expected_count_explicit_null_is_optional()
    {
        using var f = new Fixture();
        var (batchId, _, _) = await OpenBatchWithOneMember(f, f.Parent.Id, seal: false);
        var malformed = await f.Call(f.Parent.Id, "batch_seal", new JsonObject
        {
            ["batch_id"] = batchId,
            ["expected_count"] = 1.5,
        });
        Assert.True(malformed.ContainsKey("error"), malformed.ToJsonString());
        var sealedResult = await f.Call(f.Parent.Id, "batch_seal", new JsonObject
        {
            ["batch_id"] = batchId,
            ["expected_count"] = null,
        });
        Assert.True(sealedResult.ContainsKey("state"), sealedResult.ToJsonString());
    }

    [AvaloniaFact, FreshApp]
    public async Task Probe_confirmed_failed_aggregate_replay_stays_failed_after_live_retry_and_restart()
    {
        using var f = new Fixture();
        var (_, threadId, deliveryId) = await OpenBatchWithOneMember(f, f.Parent.Id, seal: true);
        f.ParentBridge.RejectOnWake = true;

        var first = await f.Report(threadId, "aggregate-rejected", deliveryId);
        Assert.Equal("failed", Str(first, "delivery"));
        var liveRetry = await f.Report(threadId, "aggregate-rejected", deliveryId);
        f.Restart();
        var restartRetry = await f.Report(threadId, "aggregate-rejected", deliveryId);

        Assert.Equal("live=failed;restart=failed", $"live={Str(liveRetry, "delivery")};restart={Str(restartRetry, "delivery")}");
        Assert.Empty(f.ParentBridge.DeliveredPrompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task Probe_confirmed_delivered_aggregate_replay_stays_delivered_after_live_retry_and_restart()
    {
        using var f = new Fixture();
        var (_, threadId, deliveryId) = await OpenBatchWithOneMember(f, f.Parent.Id, seal: true);

        var first = await f.Report(threadId, "aggregate-delivered", deliveryId);
        Assert.Equal("delivered", Str(first, "delivery"));
        Assert.Single(f.ParentBridge.DeliveredPrompts);
        var liveRetry = await f.Report(threadId, "aggregate-delivered", deliveryId);
        f.Restart();
        var restartRetry = await f.Report(threadId, "aggregate-delivered", deliveryId);

        Assert.Equal("live=delivered;restart=delivered", $"live={Str(liveRetry, "delivery")};restart={Str(restartRetry, "delivery")}");
        Assert.Single(f.ParentBridge.DeliveredPrompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task Probe_nontriggering_batch_report_replay_stays_batched_pending_seal_after_live_retry_and_restart()
    {
        using var f = new Fixture();
        var (_, threadId, deliveryId) = await OpenBatchWithOneMember(f, f.Parent.Id, seal: false);

        var first = await f.Report(threadId, "batch-still-open", deliveryId);
        Assert.Equal("batched_pending_seal", Str(first, "delivery"));
        var liveRetry = await f.Report(threadId, "batch-still-open", deliveryId);
        f.Restart();
        var restartRetry = await f.Report(threadId, "batch-still-open", deliveryId);

        Assert.Equal(
            "live=batched_pending_seal;restart=batched_pending_seal",
            $"live={Str(liveRetry, "delivery")};restart={Str(restartRetry, "delivery")}");
        Assert.Empty(f.ParentBridge.DeliveredPrompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task Probe_deferred_aggregate_replay_stays_queued_for_idle_after_live_retry_and_restart()
    {
        using var f = new Fixture();
        var terminalParent = AddTerminalParent(f.Project);
        _ = StartTerminal(f.Project, terminalParent);
        AppHost.Get<IItemActivityService>().ReportStatus(terminalParent.Id, ItemActivity.Working);
        var (_, threadId, deliveryId) = await OpenBatchWithOneMember(f, terminalParent.Id, seal: true);

        var first = await f.Report(threadId, "aggregate-deferred", deliveryId);
        Assert.Equal("queued_for_idle", Str(first, "delivery"));
        var liveRetry = await f.Report(threadId, "aggregate-deferred", deliveryId);
        f.Restart();
        var restartRetry = await f.Report(threadId, "aggregate-deferred", deliveryId);

        Assert.Equal(
            "live=queued_for_idle;restart=queued_for_idle",
            $"live={Str(liveRetry, "delivery")};restart={Str(restartRetry, "delivery")}");
    }
}
