using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.App.Collab;
using Octopus.App.Collab.Ledger;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Acceptance regressions for batch lifecycle aborts, concurrent durable batch writes, and malformed public batch arguments.
/// These tests use the real coordinator, real temporary file-backed ledger stores, and the public MCP HTTP endpoint.
/// </summary>
public sealed class CollabBatchAcceptanceTests
{
    private sealed class RecordingBridge(string itemId, string agentId, string title, string cwd) : ICollabSessionBridge
    {
        private readonly object _gate = new();
        private readonly List<string> _prompts = [];

        public string ItemId => itemId;
        public string AgentId => agentId;
        public string DisplayTitle => title;
        public string WorkingDirectory => cwd;
        public bool IsBusy { get; set; }
        public bool IsConnected { get; set; } = true;
        public string? CurrentStatusDetail { get; set; }

        public Task<bool> DeliverCollabPromptAsync(CollabDeliveryRequest request, CancellationToken cancellationToken = default)
        {
            lock (_gate) _prompts.Add(request.PromptText);
            return Task.FromResult(true);
        }

        public Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default) =>
            DeliverCollabPromptAsync(new CollabDeliveryRequest(promptText, threadId, taskId), cancellationToken);

        public int CancelQueuedCollabPrompts(string? threadId = null, string? taskId = null) => 0;
        public string ReadRecentSummary(int maxTurns = 5) => "summary";

        public List<string> Prompts()
        {
            lock (_gate) return [.. _prompts];
        }
    }

    private sealed class TempPaths(string root) : IAppPaths, IDisposable
    {
        private string _dataDirectory = Path.Combine(root, "data");
        private int _blockNext;
        private int _reads;

        public bool ThrowFromBarrier { get; set; }
        public ManualResetEventSlim BlockEntered { get; } = new(false);
        public ManualResetEventSlim BlockRelease { get; } = new(false);

        public string DataDirectory
        {
            get
            {
                var read = Interlocked.Increment(ref _reads);
                if (Interlocked.CompareExchange(ref _blockNext, 0, read) == read)
                {
                    BlockEntered.Set();
                    BlockRelease.Wait(TimeSpan.FromSeconds(15));
                    if (ThrowFromBarrier) throw new IOException("injected store failure");
                }
                return _dataDirectory;
            }
            set => _dataDirectory = value;
        }

        public string CacheDirectory => Path.Combine(root, "cache");

        public void BlockNextSave()
        {
            BlockEntered.Reset();
            BlockRelease.Reset();
            Interlocked.Exchange(ref _reads, 0);
            Interlocked.Exchange(ref _blockNext, 1);
        }

        public void Dispose()
        {
            BlockRelease.Set();
            BlockEntered.Dispose();
            BlockRelease.Dispose();
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    private sealed class Fixture : IDisposable
    {
        private static readonly HttpClient Http = new(new SocketsHttpHandler { UseProxy = false });

        public Fixture(int workerCount)
        {
            var dir = Directory.CreateTempSubdirectory("octopus-batch-acceptance-project-").FullName;
            var projects = AppHost.Get<IProjectService>();
            Project = projects.AddProject(dir);
            Parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Parent", Surface = AgentSurface.Gui };
            projects.AddItem(Project, Parent);
            ParentBridge = new RecordingBridge(Parent.Id, "claude", Parent.Title, dir);
            Workers = new ProjectItem[workerCount];
            WorkerBridges = new RecordingBridge[workerCount];
            for (var i = 0; i < workerCount; i++)
            {
                Workers[i] = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = $"Worker {i + 1}", Surface = AgentSurface.Gui };
                projects.AddItem(Project, Workers[i], activate: false);
                WorkerBridges[i] = new RecordingBridge(Workers[i].Id, "codex", Workers[i].Title, dir);
            }

            Paths = new TempPaths(Directory.CreateTempSubdirectory("octopus-batch-acceptance-store-").FullName);
            Store = new CollabStateStore(Paths);
            C = new CollabCoordinator(
                projects,
                AppHost.Get<IAgentCatalog>(),
                AppHost.Get<IAgentScanner>(),
                AppHost.Get<ISettingsStore>(),
                new CollabMcpServer(),
                store: Store);
            Assert.True(C.Server.Start());
            C.RegisterGuiSession(ParentBridge);
            foreach (var bridge in WorkerBridges) C.RegisterGuiSession(bridge);
        }

        public Project Project { get; }
        public ProjectItem Parent { get; }
        public RecordingBridge ParentBridge { get; }
        public ProjectItem[] Workers { get; }
        public RecordingBridge[] WorkerBridges { get; }
        public TempPaths Paths { get; }
        public CollabStateStore Store { get; }
        public CollabCoordinator C { get; }

        public async Task<JsonObject> Call(string actor, string tool, JsonObject args, CancellationToken ct)
        {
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

        public async Task<JsonObject> OpenBatch(CancellationToken ct, string? key = null)
        {
            var args = new JsonObject
            {
                ["title"] = "Acceptance batch",
                ["join_policy"] = "all",
                ["wake_policy"] = "idle_only",
            };
            if (key is not null) args["idempotency_key"] = key;
            var result = await Call(Parent.Id, "batch_open", args, ct);
            AssertNoError(result);
            return result;
        }

        public async Task<JsonObject> Delegate(ProjectItem worker, string goal, string? batchId, CancellationToken ct)
        {
            var args = new JsonObject
            {
                ["target"] = worker.Id,
                ["goal"] = goal,
            };
            if (batchId is not null) args["batch_id"] = batchId;
            var result = await Call(Parent.Id, "delegate_task", args, ct);
            AssertNoError(result);
            return result;
        }

        public async Task<JsonObject> Report(ProjectItem worker, string threadId, string message, CancellationToken ct)
        {
            var result = await Call(worker.Id, "reply_thread", new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = message,
                ["status"] = "agreed",
            }, ct);
            AssertNoError(result);
            return result;
        }

        public List<CollabBatchRecord> ReadBatches()
        {
            using var ledger = new CollabLedger(Store);
            ledger.Restore();
            return [.. ledger.Batches.Values];
        }

        public void Dispose()
        {
            C.Dispose();
            Paths.Dispose();
        }
    }

    private static void AssertNoError(JsonObject result)
    {
        Assert.False(result.ContainsKey("error"), result["error"]?.GetValue<string>());
    }

    private static void AssertToolError(JsonObject result)
    {
        Assert.True(result.ContainsKey("error"), result.ToJsonString());
    }

    private static string Error(JsonObject result) => result["error"]!.GetValue<string>();

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) throw new TimeoutException("Condition was not met in time.");
            await Task.Delay(20, ct);
        }
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("session")]
    [InlineData("turn")]
    public async Task A_non_final_batch_member_lifecycle_abort_sends_no_individual_owner_wake(string mode)
    {
        var ct = TestContext.Current.CancellationToken;
        using var f = new Fixture(2);
        var batch = await f.OpenBatch(ct);
        var batchId = batch["batch_id"]!.GetValue<string>();
        var first = await f.Delegate(f.Workers[0], "Abort first.", batchId, ct);
        await f.Delegate(f.Workers[1], "Keep running.", batchId, ct);
        await f.Call(f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct);
        Assert.Empty(f.ParentBridge.Prompts());

        if (mode == "session")
        {
            f.C.NotifySessionAborted(f.Workers[0].Id, "The worker process exited before it answered.", failed: true);
        }
        else
        {
            f.C.NotifyTurnAborted(f.Workers[0].Id, "The user stopped the worker turn.", failed: false);
        }

        Assert.Equal(mode == "session" ? CollabTaskStatus.Failed : CollabTaskStatus.Cancelled,
            f.C.GetTasksForItem(f.Parent.Id).Single(t => t.TaskId == first["task_id"]!.GetValue<string>()).Status);
        await Task.Delay(300, ct);
        Assert.Empty(f.ParentBridge.Prompts());
    }

    [AvaloniaFact, FreshApp]
    public async Task The_final_batch_member_lifecycle_abort_sends_only_the_single_aggregate_wake()
    {
        var ct = TestContext.Current.CancellationToken;
        using var f = new Fixture(2);
        var batch = await f.OpenBatch(ct);
        var batchId = batch["batch_id"]!.GetValue<string>();
        var first = await f.Delegate(f.Workers[0], "Finish first.", batchId, ct);
        var second = await f.Delegate(f.Workers[1], "Abort last.", batchId, ct);
        await f.Call(f.Parent.Id, "batch_seal", new JsonObject { ["batch_id"] = batchId }, ct);

        await f.Report(f.Workers[0], first["thread_id"]!.GetValue<string>(), "First is done.", ct);
        Assert.Empty(f.ParentBridge.Prompts());
        f.C.NotifyTurnAborted(f.Workers[1].Id, "The final worker turn was stopped.", failed: false);

        await WaitUntilAsync(() => f.ParentBridge.Prompts().Any(p => p.Contains("[Octopus Collab Batch", StringComparison.Ordinal)), ct);
        await Task.Delay(300, ct);
        var prompts = f.ParentBridge.Prompts();
        var prompt = Assert.Single(prompts);
        Assert.Contains("[Octopus Collab Batch", prompt, StringComparison.Ordinal);
        Assert.Contains(batchId, prompt, StringComparison.Ordinal);
        Assert.Contains("First is done.", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("[Octopus Collab Reply", prompt, StringComparison.Ordinal);
        Assert.Equal(CollabTaskStatus.Cancelled,
            f.C.GetTasksForItem(f.Parent.Id).Single(t => t.TaskId == second["task_id"]!.GetValue<string>()).Status);
    }

    [AvaloniaFact, FreshApp]
    public async Task An_ordinary_non_batch_abort_still_sends_its_normal_owner_wake()
    {
        var ct = TestContext.Current.CancellationToken;
        using var f = new Fixture(1);
        var task = await f.Delegate(f.Workers[0], "Plain abort control.", batchId: null, ct);

        f.C.NotifyTurnAborted(f.Workers[0].Id, "The user stopped the plain worker turn.", failed: false);

        await WaitUntilAsync(() => f.ParentBridge.Prompts().Count != 0, ct);
        var prompt = Assert.Single(f.ParentBridge.Prompts());
        Assert.Contains("[Octopus Collab Reply", prompt, StringComparison.Ordinal);
        Assert.Contains("The user stopped the plain worker turn.", prompt, StringComparison.Ordinal);
        Assert.Equal(CollabTaskStatus.Cancelled,
            f.C.GetTasksForItem(f.Parent.Id).Single(t => t.TaskId == task["task_id"]!.GetValue<string>()).Status);
    }

    [AvaloniaFact, FreshApp]
    public async Task Concurrent_same_key_batch_open_never_acknowledges_before_the_first_durable_write()
    {
        var ct = TestContext.Current.CancellationToken;
        using var f = new Fixture(0);
        f.Paths.ThrowFromBarrier = true;
        f.Paths.BlockNextSave();
        var args = new JsonObject
        {
            ["title"] = "Concurrent open",
            ["join_policy"] = "all",
            ["wake_policy"] = "idle_only",
            ["idempotency_key"] = "open-race",
        };

        var first = f.Call(f.Parent.Id, "batch_open", args, ct);
        Assert.True(f.Paths.BlockEntered.Wait(TimeSpan.FromSeconds(5)), "first batch_open did not reach the controlled save");
        var second = f.Call(f.Parent.Id, "batch_open", args, ct);
        await Task.Delay(200, ct);
        var secondCompletedBeforeFirstSave = second.IsCompleted;
        f.Paths.BlockRelease.Set();
        var results = await Task.WhenAll(first, second);

        Assert.False(secondCompletedBeforeFirstSave, "the overlapping open acknowledged before the first durable write finished");
        AssertToolError(results[0]);
        Assert.Contains("Could not save the batch", Error(results[0]), StringComparison.Ordinal);
        AssertNoError(results[1]);
        Assert.False(results[1]["deduplicated"]!.GetValue<bool>());
        var durable = Assert.Single(f.ReadBatches());
        Assert.Equal(results[1]["batch_id"]!.GetValue<string>(), durable.BatchId);
        Assert.Equal("open-race", durable.OpenKey);
    }

    [AvaloniaFact, FreshApp]
    public async Task Concurrent_same_key_batch_seal_never_acknowledges_before_the_first_durable_write()
    {
        var ct = TestContext.Current.CancellationToken;
        using var f = new Fixture(1);
        var opened = await f.OpenBatch(ct);
        var batchId = opened["batch_id"]!.GetValue<string>();
        await f.Delegate(f.Workers[0], "Seal race work.", batchId, ct);

        f.Paths.ThrowFromBarrier = true;
        f.Paths.BlockNextSave();
        var args = new JsonObject { ["batch_id"] = batchId, ["idempotency_key"] = "seal-race" };
        var first = f.Call(f.Parent.Id, "batch_seal", args, ct);
        Assert.True(f.Paths.BlockEntered.Wait(TimeSpan.FromSeconds(5)), "first batch_seal did not reach the controlled save");
        var second = f.Call(f.Parent.Id, "batch_seal", args, ct);
        await Task.Delay(200, ct);
        var secondCompletedBeforeFirstSave = second.IsCompleted;
        f.Paths.BlockRelease.Set();
        var results = await Task.WhenAll(first, second);

        Assert.False(secondCompletedBeforeFirstSave, "the overlapping seal acknowledged before the first durable write finished");
        AssertToolError(results[0]);
        Assert.Contains("Could not save the seal", Error(results[0]), StringComparison.Ordinal);
        AssertNoError(results[1]);
        Assert.Equal("sealed", results[1]["state"]!.GetValue<string>());
        Assert.False(results[1]["deduplicated"]!.GetValue<bool>());
        var durable = Assert.Single(f.ReadBatches());
        Assert.Equal(CollabBatchState.Sealed, durable.State);
        Assert.Equal("seal-race", durable.SealKey);
    }

    [AvaloniaFact, FreshApp]
    public async Task Concurrent_identical_batch_member_attachment_never_deduplicates_a_rolled_back_attach()
    {
        var ct = TestContext.Current.CancellationToken;
        using var f = new Fixture(0);
        var seedArgs = new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Same spawned batch work.",
            ["surface"] = "gui",
        };
        var seed = await f.Call(f.Parent.Id, "delegate_task", seedArgs, ct);
        AssertNoError(seed);
        var opened = await f.OpenBatch(ct);
        var batchId = opened["batch_id"]!.GetValue<string>();

        f.Paths.ThrowFromBarrier = true;
        f.Paths.BlockNextSave();
        var args = new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Same spawned batch work.",
            ["surface"] = "gui",
            ["batch_id"] = batchId,
        };
        var first = f.Call(f.Parent.Id, "delegate_task", args, ct);
        Assert.True(f.Paths.BlockEntered.Wait(TimeSpan.FromSeconds(5)), "first delegate_task did not reach the controlled save");
        var second = f.Call(f.Parent.Id, "delegate_task", args, ct);
        await Task.Delay(500, ct);
        f.Paths.BlockRelease.Set();
        var results = await Task.WhenAll(first, second);

        AssertToolError(results[0]);
        Assert.Contains("Could not save the membership", Error(results[0]), StringComparison.Ordinal);
        AssertNoError(results[1]);
        Assert.True(results[1]["deduplicated"]!.GetValue<bool>());
        Assert.Equal(seed["task_id"]!.GetValue<string>(), results[1]["task_id"]!.GetValue<string>());

        // The retried attach is truthful only when the surviving in-memory batch really has the member;
        // a phantom durable member left by the rolled-back first write cannot satisfy this public seal.
        var sealedResult = await f.Call(f.Parent.Id, "batch_seal", new JsonObject
        {
            ["batch_id"] = batchId,
            ["expected_count"] = 1,
        }, ct);
        AssertNoError(sealedResult);
        Assert.Equal("sealed", sealedResult["state"]!.GetValue<string>());
        var durable = Assert.Single(f.ReadBatches());
        var member = Assert.Single(durable.Members);
        Assert.Equal(seed["task_id"]!.GetValue<string>(), member.TaskId);
    }

    [AvaloniaFact, FreshApp]
    public async Task Malformed_non_string_batch_arguments_are_rejected_before_side_effects()
    {
        var ct = TestContext.Current.CancellationToken;
        using var f = new Fixture(1);

        foreach (var args in new[]
        {
            new JsonObject { ["join_policy"] = 7 },
            new JsonObject { ["wake_policy"] = new JsonObject() },
            new JsonObject { ["idempotency_key"] = 42 },
            new JsonObject { ["milestone_count"] = 1.5 },
            new JsonObject { ["milestone_ratio"] = "0.5" },
            new JsonObject { ["milestone_tasks"] = "task_1" },
            new JsonObject { ["milestone_tasks"] = new JsonArray("task_1", "") },
            new JsonObject { ["milestone_tasks"] = new JsonArray("task_1", 7) },
            new JsonObject { ["milestone_stage"] = new JsonObject() },
        })
        {
            var malformedOpen = await f.Call(f.Parent.Id, "batch_open", args, ct);
            AssertToolError(malformedOpen);
        }
        Assert.Empty(f.ReadBatches());

        var malformedDelegate = await f.Call(f.Parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = f.Workers[0].Id,
            ["goal"] = "This must not become an unbatched delegation.",
            ["batch_id"] = 99,
        }, ct);
        AssertToolError(malformedDelegate);
        Assert.Contains("batch_id", Error(malformedDelegate), StringComparison.Ordinal);
        var malformedStage = await f.Call(f.Parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = f.Workers[0].Id,
            ["goal"] = "This must not become an unbatched delegation either.",
            ["stage"] = 99,
        }, ct);
        AssertToolError(malformedStage);
        Assert.Contains("stage", Error(malformedStage), StringComparison.Ordinal);
        Assert.Empty(f.C.GetTasksForItem(f.Parent.Id));
        Assert.Empty(f.WorkerBridges[0].Prompts());

        var opened = await f.OpenBatch(ct, key: "valid-open");
        var batchId = opened["batch_id"]!.GetValue<string>();
        await f.Delegate(f.Workers[0], "Valid member.", batchId, ct);

        var objectBatchId = await f.Call(f.Parent.Id, "batch_seal", new JsonObject
        {
            ["batch_id"] = new JsonObject(),
        }, ct);
        AssertToolError(objectBatchId);
        var numericKey = await f.Call(f.Parent.Id, "batch_seal", new JsonObject
        {
            ["batch_id"] = batchId,
            ["idempotency_key"] = 17,
        }, ct);
        AssertToolError(numericKey);
        Assert.Contains("idempotency_key", Error(numericKey), StringComparison.Ordinal);

        var durable = Assert.Single(f.ReadBatches());
        Assert.Equal(batchId, durable.BatchId);
        Assert.Equal(CollabBatchState.Open, durable.State);
        Assert.Null(durable.SealKey);
        Assert.Single(f.WorkerBridges[0].Prompts());
    }

    [AvaloniaFact, FreshApp]
    public async Task Explicit_null_optional_milestone_and_stage_arguments_are_omitted()
    {
        var ct = TestContext.Current.CancellationToken;
        using var f = new Fixture(1);

        var countBatch = await f.Call(f.Parent.Id, "batch_open", new JsonObject
        {
            ["join_policy"] = "milestone",
            ["milestone_count"] = 1,
            ["milestone_ratio"] = null,
            ["milestone_tasks"] = null,
            ["milestone_stage"] = null,
        }, ct);
        AssertNoError(countBatch);
        var namedBatch = await f.Call(f.Parent.Id, "batch_open", new JsonObject
        {
            ["join_policy"] = "milestone",
            ["milestone_count"] = null,
            ["milestone_ratio"] = null,
            ["milestone_tasks"] = new JsonArray(f.Workers[0].Id),
            ["milestone_stage"] = null,
        }, ct);
        AssertNoError(namedBatch);

        var batchId = countBatch["batch_id"]!.GetValue<string>();
        var delegated = await f.Call(f.Parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = f.Workers[0].Id,
            ["goal"] = "Null stage is the same as an omitted stage.",
            ["batch_id"] = batchId,
            ["stage"] = null,
        }, ct);
        AssertNoError(delegated);

        var batches = f.ReadBatches();
        Assert.Equal(2, batches.Count);
        var byCount = Assert.Single(batches, b => b.BatchId == batchId);
        Assert.Equal(1, byCount.MilestoneCount);
        Assert.Null(byCount.MilestoneRatio);
        Assert.Empty(byCount.MilestoneTasks);
        Assert.Null(byCount.MilestoneStage);
        var member = Assert.Single(byCount.Members);
        Assert.Null(member.Stage);

        var byName = Assert.Single(batches, b => b.BatchId == namedBatch["batch_id"]!.GetValue<string>());
        Assert.Null(byName.MilestoneCount);
        Assert.Null(byName.MilestoneRatio);
        Assert.Equal(f.Workers[0].Id, Assert.Single(byName.MilestoneTasks));
        Assert.Null(byName.MilestoneStage);
    }
}
