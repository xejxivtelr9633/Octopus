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

public sealed class CollabBatchOverlapReceiptTests
{
    private sealed class FakeBridge(string itemId, string agentId, string title, string cwd) : ICollabSessionBridge
    {
        private int _wakeAttempts;

        public string ItemId => itemId;
        public string AgentId => agentId;
        public string DisplayTitle => title;
        public string WorkingDirectory => cwd;
        public bool IsBusy { get; set; }
        public bool IsConnected { get; set; } = true;
        public string? CurrentStatusDetail { get; set; }
        public int WakeAttempts => _wakeAttempts;
        public int DelayMilliseconds { get; set; }
        public ManualResetEventSlim WakeAccepted { get; } = new(false);
        public List<string> DeliveredPrompts { get; } = [];

        public async Task<bool> DeliverCollabPromptAsync(CollabDeliveryRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _wakeAttempts);
            if (DelayMilliseconds > 0) await Task.Delay(DelayMilliseconds, cancellationToken);
            lock (DeliveredPrompts) DeliveredPrompts.Add(request.PromptText);
            WakeAccepted.Set();
            return true;
        }

        public Task<bool> DeliverCollabPromptAsync(
            string promptText,
            string? threadId = null,
            string? taskId = null,
            CancellationToken cancellationToken = default) =>
            DeliverCollabPromptAsync(new CollabDeliveryRequest(promptText, threadId, taskId), cancellationToken);

        public int CancelQueuedCollabPrompts(string? threadId = null, string? taskId = null) => 0;
        public string ReadRecentSummary(int maxTurns = 5) => "summary";

        public List<string> Prompts()
        {
            lock (DeliveredPrompts) return [.. DeliveredPrompts];
        }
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
            var dir = Directory.CreateTempSubdirectory("octopus-batch-overlap-project-").FullName;
            var projects = AppHost.Get<IProjectService>();
            Project = projects.AddProject(dir);
            Parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Parent", Surface = AgentSurface.Gui };
            WorkerA = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Worker A", Surface = AgentSurface.Gui };
            WorkerB = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Worker B", Surface = AgentSurface.Gui };
            projects.AddItem(Project, Parent);
            projects.AddItem(Project, WorkerA, activate: false);
            projects.AddItem(Project, WorkerB, activate: false);
            ParentBridge = new FakeBridge(Parent.Id, "claude", Parent.Title, dir) { DelayMilliseconds = 30 };
            WorkerABridge = new FakeBridge(WorkerA.Id, "codex", WorkerA.Title, dir);
            WorkerBBridge = new FakeBridge(WorkerB.Id, "codex", WorkerB.Title, dir);
            Paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-batch-overlap-store-").FullName);
            Store = new CollabStateStore(Paths);
            C = Start();
        }

        public Project Project { get; }
        public ProjectItem Parent { get; }
        public ProjectItem WorkerA { get; }
        public ProjectItem WorkerB { get; }
        public FakeBridge ParentBridge { get; }
        public FakeBridge WorkerABridge { get; }
        public FakeBridge WorkerBBridge { get; }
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
            c.RegisterGuiSession(WorkerABridge);
            c.RegisterGuiSession(WorkerBBridge);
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

        public Task<JsonObject> Report(ProjectItem worker, string thread, string key, string delivery) =>
            Call(worker.Id, "reply_thread", new JsonObject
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

    private static string Delivery(JsonObject result) =>
        result.TryGetPropertyValue("delivery", out var node) && node is not null ? node.GetValue<string>() : "error:" + Str(result, "error");

    private static string Note(JsonObject result) =>
        result.TryGetPropertyValue("note", out var node) && node is not null ? node.GetValue<string>() : "";

    [AvaloniaFact, FreshApp]
    public async Task Overlapping_final_batch_reports_do_not_false_fail_the_non_dispatching_report()
    {
        using var f = new Fixture();
        var opened = await f.Call(f.Parent.Id, "batch_open", new JsonObject
        {
            ["title"] = "controlled-overlap",
            ["join_policy"] = "all",
            ["wake_policy"] = "idle_only",
        });
        var batchId = Str(opened, "batch_id");
        var delegatedA = await f.Call(f.Parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = f.WorkerA.Id,
            ["goal"] = "finish controlled A",
            ["batch_id"] = batchId,
        });
        var delegatedB = await f.Call(f.Parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = f.WorkerB.Id,
            ["goal"] = "finish controlled B",
            ["batch_id"] = batchId,
        });
        var sealedResult = await f.Call(f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId });
        Assert.True(sealedResult.ContainsKey("state"), sealedResult.ToJsonString());

        var sync = new object();
        var firstReachedPostProjection = new ManualResetEventSlim(false);
        var secondReachedPostProjection = new ManualResetEventSlim(false);
        var releaseFirst = new ManualResetEventSlim(false);
        var armed = false;
        string? firstWorker = null;

        void HoldFirstReportAtPostProjection(string? changedItemId)
        {
            if (!armed || (changedItemId != f.WorkerA.Id && changedItemId != f.WorkerB.Id)) return;
            var shouldHold = false;
            lock (sync)
            {
                if (firstWorker is null)
                {
                    firstWorker = changedItemId;
                    shouldHold = true;
                    firstReachedPostProjection.Set();
                }
                else if (changedItemId != firstWorker)
                {
                    secondReachedPostProjection.Set();
                }
            }
            if (shouldHold)
            {
                releaseFirst.Wait(TimeSpan.FromSeconds(10));
            }
        }

        f.C.Changed += HoldFirstReportAtPostProjection;
        JsonObject[] results;
        var wakeAttemptsBefore = f.ParentBridge.WakeAttempts;
        try
        {
            armed = true;
            var reportA = f.Report(f.WorkerA, Str(delegatedA, "thread_id"), "controlled-a", Str(delegatedA, "delivery_id"));
            var reportB = f.Report(f.WorkerB, Str(delegatedB, "thread_id"), "controlled-b", Str(delegatedB, "delivery_id"));

            Assert.True(firstReachedPostProjection.Wait(TimeSpan.FromSeconds(10)), "the first report did not reach the post-projection hook");
            Assert.True(secondReachedPostProjection.Wait(TimeSpan.FromSeconds(10)), "the second report did not reach the post-projection hook");
            Assert.True(f.ParentBridge.WakeAccepted.Wait(TimeSpan.FromSeconds(10)), "the second report did not trigger the aggregate wake");
            releaseFirst.Set();
            results = await Task.WhenAll(reportA, reportB);
        }
        finally
        {
            releaseFirst.Set();
            f.C.Changed -= HoldFirstReportAtPostProjection;
        }

        var firstIndex = firstWorker == f.WorkerA.Id ? 0 : 1;
        var secondIndex = 1 - firstIndex;
        var first = results[firstIndex];
        var second = results[secondIndex];
        var firstDelivery = Delivery(first);
        var secondDelivery = Delivery(second);
        var wakeDelta = f.ParentBridge.WakeAttempts - wakeAttemptsBefore;
        var firstWorkerItem = firstIndex == 0 ? f.WorkerA : f.WorkerB;
        var firstDelegated = firstIndex == 0 ? delegatedA : delegatedB;
        var firstKey = firstIndex == 0 ? "controlled-a" : "controlled-b";
        var liveReplay = await f.Report(firstWorkerItem, Str(firstDelegated, "thread_id"), firstKey, Str(firstDelegated, "delivery_id"));
        f.Restart();
        var restartReplay = await f.Report(firstWorkerItem, Str(firstDelegated, "thread_id"), firstKey, Str(firstDelegated, "delivery_id"));
        var liveReplayDelivery = Delivery(liveReplay);
        var restartReplayDelivery = Delivery(restartReplay);
        var wakeAttemptsAfterReplays = f.ParentBridge.WakeAttempts;
        var observed = $"first={firstDelivery};second={secondDelivery};live={liveReplayDelivery};restart={restartReplayDelivery}"
            + $";wakeDelta={wakeDelta};attempts={wakeAttemptsAfterReplays}";
        var firstNote = Note(first);
        var liveNote = Note(liveReplay);
        var restartNote = Note(restartReplay);

        Assert.Equal(1, wakeDelta);
        Assert.True(secondDelivery == "delivered", observed + "; second=" + second.ToJsonString());
        Assert.True(firstDelivery == "skipped", observed + "; first=" + first.ToJsonString());
        Assert.True(liveReplayDelivery == "skipped", observed + "; liveReplay=" + liveReplay.ToJsonString());
        Assert.True(restartReplayDelivery == "skipped", observed + "; restartReplay=" + restartReplay.ToJsonString());
        Assert.Equal(1, wakeAttemptsAfterReplays);
        Assert.False(first["wakeup_delivered"]!.GetValue<bool>());
        Assert.Null(first["delivered_to"]);
        Assert.True(liveReplay["deduplicated"]!.GetValue<bool>());
        Assert.False(liveReplay["wakeup_delivered"]!.GetValue<bool>());
        Assert.Null(liveReplay["delivered_to"]);
        Assert.True(restartReplay["deduplicated"]!.GetValue<bool>());
        Assert.False(restartReplay["wakeup_delivered"]!.GetValue<bool>());
        Assert.Null(restartReplay["delivered_to"]);
        Assert.Contains("already been triggered", firstNote, StringComparison.Ordinal);
        Assert.Contains("did not dispatch", firstNote, StringComparison.Ordinal);
        Assert.DoesNotContain("could not be delivered", firstNote, StringComparison.Ordinal);
        Assert.DoesNotContain("wakeup was in flight when the app stopped", firstNote, StringComparison.Ordinal);
        Assert.DoesNotContain("no wakeup was ever dispatched", firstNote, StringComparison.Ordinal);
        Assert.DoesNotContain("wakeup was in flight when the app stopped", liveNote, StringComparison.Ordinal);
        Assert.DoesNotContain("no wakeup was ever dispatched", liveNote, StringComparison.Ordinal);
        Assert.DoesNotContain("wakeup was in flight when the app stopped", restartNote, StringComparison.Ordinal);
        Assert.DoesNotContain("no wakeup was ever dispatched", restartNote, StringComparison.Ordinal);
        var prompt = Assert.Single(f.ParentBridge.Prompts());
        Assert.Contains("2/2 tasks settled", prompt, StringComparison.Ordinal);
        Assert.Contains("Worker A", prompt, StringComparison.Ordinal);
        Assert.Contains("Worker B", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("batch_settlement_wake_not_delivered", first.ToJsonString(), StringComparison.Ordinal);
    }
}
