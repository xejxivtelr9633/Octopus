using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.App.Collab;
using Octopus.App.Collab.Ledger;
using Octopus.App.Composition;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Remote.Protocol;
using Xunit;

namespace Octopus.App.Tests;

public class CollabRemoteReviewTests
{
    private sealed class TestPaths(string root) : Octopus.Platform.IAppPaths
    {
        public string DataDirectory { get; } = root;
        public string CacheDirectory { get; } = root;
    }

    [Fact]
    public void ACP_v1_downgrade_keeps_stop_and_collaboration_metadata()
    {
        var entry = new AcpEntryMessage
        {
            Id = "a1",
            Kind = AcpEntryKinds.Assistant,
            Text = "done",
            StopReason = "cancelled",
            StopKind = AcpStopKinds.ManualStop,
            Collab = new AcpCollabCorrelationMessage { ThreadId = "t1", DeliveryId = "dlv1", ExpectsReply = true },
            StructuredResult = new AcpStructuredResultMessage { Outcome = "blocked", Summary = "nope", DeliveryId = "dlv1" },
            Blocks = [new AcpBlockMessage { Id = "b1", Kind = AcpBlockKinds.Markdown, Text = "done" }],
        };
        var downgraded = Octopus.Remote.Host.HostConnection.StripBlocksForV1(entry);
        Assert.Null(downgraded.Blocks);
        Assert.Equal(AcpStopKinds.ManualStop, downgraded.StopKind);
        Assert.Equal("dlv1", downgraded.Collab?.DeliveryId);
        Assert.Equal("blocked", downgraded.StructuredResult?.Outcome);
    }

    [Fact]
    public void Ledger_round_trips_structured_task_fields()
    {
        var paths = new TestPaths(Directory.CreateTempSubdirectory("octopus-pr86-ledger-").FullName);
        var store = new CollabStateStore(paths);
        var task = new CollabTaskRecord
        {
            TaskId = "task-1",
            CallerItemId = "caller",
            TargetItemId = "target",
            TargetAgentId = "claude",
            Title = "Round trip",
            Goal = "Persist fields.",
            Isolation = CollabIsolationMode.Shared,
            Status = CollabTaskStatus.Completed,
            LatestActivity = "Completed",
            ResultSummary = "Done.",
            Outcome = CollabResults.Agreed,
            ExitReason = CollabExitReasons.Agreed,
            Artifacts = [" opaque://a ", "../b"],
            ModifiedFiles = [" src/A.cs "],
        };
        using (var ledger = new CollabLedger(store))
        {
            ledger.Add(task);
            ledger.SchedulePersist();
            ledger.Flush();
        }

        using var restored = new CollabLedger(store);
        restored.Restore();
        var read = restored.Tasks[task.TaskId];
        Assert.Equal(CollabResults.Agreed, read.Outcome);
        Assert.Equal(CollabExitReasons.Agreed, read.ExitReason);
        Assert.Equal(task.Artifacts, read.Artifacts);
        Assert.Equal(task.ModifiedFiles, read.ModifiedFiles);
    }

    [AvaloniaFact, FreshApp]
    public async Task Remote_guarantees_are_refused_for_a_local_target()
    {
        var ct = TestContext.Current.CancellationToken;
        var dir = Directory.CreateTempSubdirectory("octopus-pr86-local-guarantee-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Lead", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);
        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        var response = await coordinator.CallToolAsync(parent.Id, "delegate_task", new JsonObject
        {
            ["target"] = "codex",
            ["goal"] = "Local job.",
            ["remote_guarantees"] = new JsonArray("reply_correlation"),
        }, ct);
        Assert.True(response["isError"]?.GetValue<bool>());
        Assert.Contains("only to a delegate running on another computer",
            response["content"]![0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(coordinator.GetTasksForItem(parent.Id));
    }

    [Fact]
    public void Block_deltas_are_not_used_when_metadata_changes_in_the_same_tick()
    {
        static AcpEntryMessage Entry(string text, string? stopKind = null, AcpStructuredResultMessage? result = null) => new()
        {
            Id = "a1",
            Kind = AcpEntryKinds.Assistant,
            IsStreaming = true,
            Blocks =
            [
                new AcpBlockMessage { Id = "b1", Kind = AcpBlockKinds.Markdown, Text = text, IsStreaming = true },
            ],
            StopKind = stopKind,
            StructuredResult = result,
        };

        var previous = Entry("a");
        Assert.NotNull(HostConversations.TryComputeBlockDeltas(previous, Entry("ab")));
        Assert.Null(HostConversations.TryComputeBlockDeltas(previous, Entry("ab", stopKind: AcpStopKinds.ManualStop)));
        Assert.Null(HostConversations.TryComputeBlockDeltas(previous, Entry("ab",
            result: new AcpStructuredResultMessage { Outcome = "agreed", Summary = "done" })));
    }
}
