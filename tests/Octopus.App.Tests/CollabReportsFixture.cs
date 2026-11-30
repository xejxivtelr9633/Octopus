using System.Text.Json.Nodes;
using Octopus.Agents;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>A local lead/worker pair with inert GUI bridges and the public collaboration tools.</summary>
internal sealed class CollabReportsFixture : IDisposable
{
    internal sealed class RecordingBridge(string itemId, string agentId, string title, string cwd) : ICollabSessionBridge
    {
        private readonly object _gate = new();
        public string ItemId => itemId;
        public string AgentId => agentId;
        public string DisplayTitle => title;
        public string WorkingDirectory => cwd;
        public bool IsBusy { get; set; }
        public bool IsConnected { get; set; } = true;
        public string? CurrentStatusDetail { get; set; }
        public List<string> Prompts { get; } = [];
        public List<string?> Deliveries { get; } = [];

        public Task<bool> DeliverCollabPromptAsync(CollabDeliveryRequest request, CancellationToken cancellationToken = default)
        {
            lock (_gate) Deliveries.Add(request.DeliveryId);
            return DeliverCollabPromptAsync(request.PromptText, request.ThreadId, request.TaskId, cancellationToken);
        }

        public Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default)
        {
            lock (_gate) Prompts.Add(promptText);
            return Task.FromResult(true);
        }

        public string ReadRecentSummary(int maxTurns = 5) => "(fake summary)";
    }

    private CollabReportsFixture(Project project, ProjectItem parent, RecordingBridge parentBridge, ProjectItem worker,
        RecordingBridge workerBridge, CollabCoordinator coordinator, CollabStateStore store)
    {
        Project = project;
        Parent = parent;
        ParentBridge = parentBridge;
        Worker = worker;
        WorkerBridge = workerBridge;
        Coordinator = coordinator;
        Store = store;
    }

    public Project Project { get; }
    public ProjectItem Parent { get; }
    public RecordingBridge ParentBridge { get; }
    public ProjectItem Worker { get; }
    public RecordingBridge WorkerBridge { get; }
    public CollabCoordinator Coordinator { get; }
    public CollabStateStore Store { get; }

    public static async Task<CollabReportsFixture> CreateAsync(string prefix)
    {
        await Task.Yield();
        var dir = Directory.CreateTempSubdirectory(prefix).FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Lead", Surface = AgentSurface.Gui };
        var worker = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Worker", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);
        projects.AddItem(project, worker, activate: false);
        var store = AppHost.Get<CollabStateStore>();
        var coordinator = new CollabCoordinator(
            projects,
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            store: store);
        Assert.True(coordinator.Server.Start());
        var parentBridge = new RecordingBridge(parent.Id, "claude", parent.Title, dir);
        var workerBridge = new RecordingBridge(worker.Id, "codex", worker.Title, dir);
        coordinator.RegisterGuiSession(parentBridge);
        coordinator.RegisterGuiSession(workerBridge);
        return new CollabReportsFixture(project, parent, parentBridge, worker, workerBridge, coordinator, store);
    }

    public Task<JsonObject> DelegateAsync(string goal) =>
        Coordinator.CallToolAsync(
            Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = Worker.Id, ["title"] = "Task", ["goal"] = goal },
            TestContext.Current.CancellationToken);

    public (int Messages, long TaskSeq, long ThreadSeq) State(string threadId)
    {
        var thread = Coordinator.FindThread(threadId)!;
        var task = Coordinator.GetTasksForItem(Parent.Id).Single();
        return (thread.Messages.Count, task.UpdatedSeq, thread.UpdatedSeq);
    }

    public async Task<JsonObject> AwaitTaskAsync(string taskId, string threadId)
    {
        var read = Ok(await Coordinator.CallToolAsync(
            Parent.Id,
            "await_events",
            new JsonObject { ["ids"] = new JsonArray(taskId, threadId), ["timeout_seconds"] = 2 },
            TestContext.Current.CancellationToken));
        return read["tasks"]!.AsArray().Single(t => t!["task_id"]!.GetValue<string>() == taskId)!.AsObject();
    }

    public static JsonObject Body(JsonObject toolResult) =>
        JsonNode.Parse(toolResult["content"]![0]!["text"]!.GetValue<string>())!.AsObject();

    public static JsonObject Ok(JsonObject toolResult)
    {
        Assert.False(toolResult["isError"]?.GetValue<bool>() == true,
            toolResult["content"]?[0]?["text"]?.GetValue<string>());
        return Body(toolResult);
    }

    public static string Text(JsonObject error) => error["content"]![0]!["text"]!.GetValue<string>();

    public void Dispose() => Coordinator.Dispose();
}
