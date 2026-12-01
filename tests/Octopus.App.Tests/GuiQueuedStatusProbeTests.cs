using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.App.AgentGui;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Xunit;

namespace Octopus.App.Tests;

public sealed class GuiQueuedStatusProbeTests
{
    private static JsonObject Body(JsonObject toolResult) =>
        JsonNode.Parse(toolResult["content"]![0]!["text"]!.GetValue<string>())!.AsObject();

    [AvaloniaFact, FreshApp]
    public async Task Accepted_initial_delegation_still_connecting_is_reported_working_in_list_peers()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Directory.CreateTempSubdirectory("octopus-queued-status-probe-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(tempDir, "queued-status-probe");
        var parent = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Parent",
            Surface = AgentSurface.Gui,
        };
        projects.AddItem(project, parent);

        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new ManualResetEventSlim();
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.ConfigureNext = session =>
        {
            session.StartGate = startGate;
            session.StartEntered = entered;
        };

        try
        {
            var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
            var result = await coordinator.CallToolAsync(
                parent.Id,
                "delegate_task",
                new JsonObject
                {
                    ["target"] = "codex",
                    ["title"] = "Queued startup probe",
                    ["goal"] = "Do synthetic queued work",
                    ["surface"] = "gui",
                },
                ct);
            Assert.Null(result["isError"]);
            var delegated = Body(result);
            var childId = delegated["session_id"]!.GetValue<string>();
            Assert.Equal("running", delegated["status"]!.GetValue<string>());
            Dispatcher.UIThread.RunJobs();
            var registry = AppHost.Get<ITabContentRegistry>();
            var view = Assert.IsType<AgentGuiTabView>(registry.Find(childId));
            var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
            var bridge = (ICollabSessionBridge)vm;
            Assert.True(vm.HasStarted);
            Assert.Equal(AgentGuiState.Connecting, vm.State);
            Assert.True(vm.IsBusy);
            Assert.False(bridge.HasActiveTurn);
            Assert.Empty(factory.Created.SelectMany(s => s.SentPrompts));
            Assert.Equal(CollabTaskStatus.Running, coordinator.GetTasksForItem(parent.Id).Single().Status);
            Assert.Contains("Do synthetic queued work", projects.FindItem(childId)!.Launch!.Prompt);

            var peers = Body(await coordinator.CallToolAsync(parent.Id, "list_peers", null, ct));
            var row = peers["active_sessions"]!.AsArray().Single(p => p!["session_id"]!.GetValue<string>() == childId)!;
            Assert.Equal("working", row["status"]!.GetValue<string>());
        }
        finally
        {
            factory.ConfigureNext = null;
            startGate.TrySetResult();
            Dispatcher.UIThread.RunJobs();
        }
    }
}
