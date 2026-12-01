using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.App.AgentGui;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Xunit;

namespace Octopus.App.Tests;

public sealed class GuiWorkerRestoreStatusTests
{
    private static JsonObject Body(JsonObject toolResult) =>
        JsonNode.Parse(toolResult["content"]![0]!["text"]!.GetValue<string>())!.AsObject();

    [AvaloniaFact]
    public async Task Restored_background_gui_worker_is_not_materialized_and_stays_idle_in_list_peers()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-restore-status-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(tempDir, "restore-status");
        var parent = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "codex",
            Title = "Parent",
            Surface = AgentSurface.Terminal,
            AcpSessionId = "parent-acp",
        };
        var worker = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "opencode",
            Title = "Completed worker",
            Surface = AgentSurface.Gui,
            AcpSessionId = "worker-acp",
            ParentItemId = parent.Id,
        };
        projects.AddItem(project, parent);
        projects.AddItem(project, worker, activate: false);
        await projects.FlushAsync();

        await projects.LoadAsync();
        var restoredProject = projects.Projects.Single(p => p.Id == project.Id);
        var restoredWorker = restoredProject.Items.Single(i => i.Title == "Completed worker");
        Assert.True(projects.WasRestored(restoredWorker.Id));

        var window = new MainWindow();
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var registry = AppHost.Get<ITabContentRegistry>();
            var factory = AppHost.Get<FakeAcpSessionFactory>();
            Assert.Null(registry.Find(restoredWorker.Id));

            var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
            var row = await ListPeerRowAsync(coordinator, restoredWorker.Id, restoredWorker.Id);
            Assert.Equal("idle", row["status"]!.GetValue<string>());
            Assert.Empty(factory.Created);
            Assert.Null(registry.Find(restoredWorker.Id));
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task Visible_restored_gui_worker_connecting_without_a_turn_is_idle_in_list_peers()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-restore-status-visible-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(tempDir, "restore-status-visible");
        var parent = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "codex",
            Title = "Parent",
            Surface = AgentSurface.Terminal,
            AcpSessionId = "parent-acp",
        };
        var worker = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "opencode",
            Title = "Visible worker",
            Surface = AgentSurface.Gui,
            AcpSessionId = "worker-acp",
            ParentItemId = parent.Id,
        };
        projects.AddItem(project, parent);
        projects.AddItem(project, worker, activate: false);
        await projects.FlushAsync();

        await projects.LoadAsync();
        var restoredProject = projects.Projects.Single(p => p.Id == project.Id);
        var restoredWorker = restoredProject.Items.Single(i => i.Title == "Visible worker");

        var window = new MainWindow();
        window.Show();
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var registry = AppHost.Get<ITabContentRegistry>();
            var factory = AppHost.Get<FakeAcpSessionFactory>();
            Assert.Null(registry.Find(restoredWorker.Id));
            Assert.Empty(factory.Created);

            var entered = new ManualResetEventSlim();
            factory.ConfigureNext = session =>
            {
                session.StartGate = startGate;
                session.StartEntered = entered;
            };
            projects.ActivateItem(restoredWorker.Id);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)), "The fake ACP session did not enter startup.");

            var view = Assert.IsType<AgentGuiTabView>(registry.Find(restoredWorker.Id));
            var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
            var bridge = (ICollabSessionBridge)vm;
            var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var row = await ListPeerRowAsync(coordinator, restoredWorker.Id, restoredWorker.Id);
                Assert.True(vm.HasStarted);
                Assert.False(bridge.HasActiveTurn);
                Assert.Empty(factory.Created.Single().SentPrompts);
                Assert.Equal("idle", row["status"]!.GetValue<string>());
                await Task.Delay(150, TestContext.Current.CancellationToken);
                Dispatcher.UIThread.RunJobs();
            }
        }
        finally
        {
            AppHost.Get<FakeAcpSessionFactory>().ConfigureNext = null;
            startGate.TrySetResult();
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact]
    public async Task Tracking_gui_status_preserves_active_work_idle_and_waiting_approval()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Directory.CreateTempSubdirectory("octopus-gui-status-control-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(tempDir, "gui-status-control");
        var parent = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "codex",
            Title = "Parent",
            Surface = AgentSurface.Terminal,
        };
        var worker = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "opencode",
            Title = "Controlled worker",
            Surface = AgentSurface.Gui,
            ParentItemId = parent.Id,
        };
        projects.AddItem(project, parent);
        projects.AddItem(project, worker, activate: false);

        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        var bridge = new StatusControlledBridge(worker.Id, worker.AgentId!, worker.Title, tempDir);
        coordinator.RegisterGuiSession(bridge);

        Assert.Equal("idle", await StatusOfAsync(coordinator, parent.Id, worker.Id, ct));

        bridge.IsBusy = true;
        bridge.HasActiveTurn = true;
        Assert.Equal("working", await StatusOfAsync(coordinator, parent.Id, worker.Id, ct));

        coordinator.ReportChildApproval(new CollabBubbledApproval(
            "approval-1",
            parent.Id,
            worker.Id,
            worker.AgentId!,
            worker.Title,
            "Run command",
            detail: null,
            warningMessage: null,
            respond: _ => { }));
        Assert.Equal("waiting_approval", await StatusOfAsync(coordinator, parent.Id, worker.Id, ct));
    }

    [AvaloniaFact]
    public async Task Non_tracking_bridge_busy_semantics_are_unchanged()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Directory.CreateTempSubdirectory("octopus-legacy-status-control-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(tempDir, "legacy-status-control");
        var parent = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "codex",
            Title = "Parent",
            Surface = AgentSurface.Terminal,
        };
        var worker = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "opencode",
            Title = "Legacy worker",
            Surface = AgentSurface.Gui,
            ParentItemId = parent.Id,
        };
        projects.AddItem(project, parent);
        projects.AddItem(project, worker, activate: false);

        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        var bridge = new StatusControlledBridge(worker.Id, worker.AgentId!, worker.Title, tempDir)
        {
            TracksActiveTurn = false,
            IsBusy = true,
            HasActiveTurn = false,
        };
        coordinator.RegisterGuiSession(bridge);

        Assert.Equal("working", await StatusOfAsync(coordinator, parent.Id, worker.Id, ct));
    }

    private static async Task<JsonObject> ListPeerRowAsync(CollabCoordinator coordinator, string callerItemId, string targetItemId)
    {
        var result = await coordinator.CallToolAsync(callerItemId, "list_peers", null, TestContext.Current.CancellationToken);
        var peers = Body(result);
        return peers["active_sessions"]!.AsArray().Single(p => p!["session_id"]!.GetValue<string>() == targetItemId)!.AsObject();
    }

    private static async Task<string> StatusOfAsync(CollabCoordinator coordinator, string callerItemId, string targetItemId, CancellationToken ct)
    {
        var result = await coordinator.CallToolAsync(callerItemId, "list_peers", null, ct);
        var peers = Body(result);
        var row = peers["active_sessions"]!.AsArray().Single(p => p!["session_id"]!.GetValue<string>() == targetItemId)!;
        return row["status"]!.GetValue<string>();
    }

    private sealed class StatusControlledBridge(string itemId, string agentId, string title, string cwd) : ICollabSessionBridge
    {
        public string ItemId => itemId;
        public string AgentId => agentId;
        public string DisplayTitle => title;
        public string WorkingDirectory => cwd;
        public bool IsBusy { get; set; }
        public bool IsConnected { get; set; } = true;
        public string? CurrentStatusDetail => null;
        public bool TracksActiveTurn { get; set; } = true;
        public bool HasActiveTurn { get; set; }

        public Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public string ReadRecentSummary(int maxTurns = 5) => "";
    }
}
