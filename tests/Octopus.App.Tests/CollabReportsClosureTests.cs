using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Closure regressions for the local structured reports: a contributor's exact delivery must not settle the lead's
/// task, same-caller thread-only follow-ups must still do so, and an old ledger's intact report summary is recovered
/// before restart cancellation.
/// </summary>
public sealed class CollabReportsClosureTests
{
    private static async Task<JsonObject> ReadAsync(CollabReportsFixture pair, string taskId, string threadId)
    {
        var read = CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "await_events",
            new JsonObject { ["ids"] = new JsonArray(taskId, threadId), ["timeout_seconds"] = 2 },
            TestContext.Current.CancellationToken));
        return read;
    }

    private static JsonNode TaskNode(JsonObject read, string taskId) =>
        read["tasks"]!.AsArray().Single(t => t!["task_id"]!.GetValue<string>() == taskId)!;

    private static JsonNode ThreadNode(JsonObject read, string threadId) =>
        read["threads"]!.AsArray().Single(t => t!["thread_id"]!.GetValue<string>() == threadId)!;

    private static JsonNode WithoutNew(JsonNode node)
    {
        var copy = node.DeepClone().AsObject();
        copy.Remove("new");
        return copy;
    }

    private static async Task WaitForPromptsAsync(CollabReportsFixture.RecordingBridge bridge, int count)
    {
        for (var i = 0; i < 80 && bridge.Prompts.Count < count; i++)
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Contributor_request_does_not_reopen_a_completed_lead_task()
    {
        var ct = TestContext.Current.CancellationToken;
        using var pair = await CollabReportsFixture.CreateAsync("octopus-reports-closure-completed-");
        var contributor = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Contributor", Surface = AgentSurface.Gui };
        AppHost.Get<IProjectService>().AddItem(pair.Project, contributor, activate: false);
        var contributorBridge = new CollabReportsFixture.RecordingBridge(contributor.Id, "claude", contributor.Title, pair.Project.Path);
        pair.Coordinator.RegisterGuiSession(contributorBridge);

        var delegated = CollabReportsFixture.Ok(await pair.DelegateAsync("lead assigned job"));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var creationDelivery = delegated["delivery_id"]!.GetValue<string>();

        var final = CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "lead job done",
                ["outcome"] = "agreed",
                ["summary"] = "Lead job done",
                ["delivery_id"] = creationDelivery,
            },
            ct));
        Assert.Equal(pair.Parent.Id, final["delivered_to"]!.GetValue<string>());

        var completed = TaskNode(await ReadAsync(pair, taskId, threadId), taskId);
        Assert.Equal("completed", completed["status"]!.GetValue<string>());
        Assert.Equal("Agreed & completed", completed["latest_activity"]!.GetValue<string>());
        var completedJson = WithoutNew(completed).ToJsonString();

        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = contributor.Id, ["thread_id"] = threadId, ["message"] = "join this review", ["expect_reply"] = false },
            ct));
        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            contributor.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = pair.Worker.Id, ["thread_id"] = threadId, ["message"] = "separate request from contributor" },
            ct));

        var after = await ReadAsync(pair, taskId, threadId);
        var taskAfter = TaskNode(after, taskId);
        Assert.Equal(completedJson, WithoutNew(taskAfter).ToJsonString());
        Assert.Equal(creationDelivery, taskAfter["result_delivery_id"]!.GetValue<string>());
        Assert.Equal("agreed", taskAfter["outcome"]!.GetValue<string>());
        Assert.Equal("separate request from contributor", ThreadNode(after, threadId)["latest_message"]!.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Omitted_report_wakes_the_delivery_it_settles()
    {
        var ct = TestContext.Current.CancellationToken;
        using var pair = await CollabReportsFixture.CreateAsync("octopus-reports-closure-omitted-");
        var contributor = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Contributor", Surface = AgentSurface.Gui };
        AppHost.Get<IProjectService>().AddItem(pair.Project, contributor, activate: false);
        var contributorBridge = new CollabReportsFixture.RecordingBridge(contributor.Id, "claude", contributor.Title, pair.Project.Path);
        pair.Coordinator.RegisterGuiSession(contributorBridge);

        var delegated = CollabReportsFixture.Ok(await pair.DelegateAsync("lead assigned job"));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var creationDelivery = delegated["delivery_id"]!.GetValue<string>();

        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = contributor.Id, ["thread_id"] = threadId, ["message"] = "join this review", ["expect_reply"] = false },
            ct));
        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            contributor.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = pair.Worker.Id, ["thread_id"] = threadId, ["message"] = "separate request from contributor" },
            ct));

        var leadPrompts = pair.ParentBridge.Prompts.Count;
        var contributorPrompts = contributorBridge.Prompts.Count;
        var report = CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "lead job response",
                ["outcome"] = "needs_input",
                ["summary"] = "Need lead input",
                ["artifacts"] = new JsonArray("  reports/雪  "),
            },
            ct));
        Assert.Equal(creationDelivery, report["delivery_id"]!.GetValue<string>());
        Assert.Equal(pair.Parent.Id, report["delivered_to"]!.GetValue<string>());

        await WaitForPromptsAsync(pair.ParentBridge, leadPrompts + 1);
        var read = await ReadAsync(pair, taskId, threadId);
        var task = TaskNode(read, taskId);
        Assert.Equal("running", task["status"]!.GetValue<string>());
        Assert.Equal("needs_input", task["outcome"]!.GetValue<string>());
        Assert.Equal(creationDelivery, task["result_delivery_id"]!.GetValue<string>());
        Assert.Equal(pair.Parent.Id, pair.Coordinator.FindThread(threadId)!.Messages.Last().ToItemId);
        Assert.Equal(leadPrompts + 1, pair.ParentBridge.Prompts.Count);
        Assert.Equal(contributorPrompts, contributorBridge.Prompts.Count);
    }

    [AvaloniaFact, FreshApp]
    public async Task Attributable_end_turn_wakes_the_settled_caller()
    {
        var ct = TestContext.Current.CancellationToken;
        using var pair = await CollabReportsFixture.CreateAsync("octopus-reports-closure-stop-");
        var contributor = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Contributor", Surface = AgentSurface.Gui };
        AppHost.Get<IProjectService>().AddItem(pair.Project, contributor, activate: false);
        var contributorBridge = new CollabReportsFixture.RecordingBridge(contributor.Id, "claude", contributor.Title, pair.Project.Path);
        pair.Coordinator.RegisterGuiSession(contributorBridge);

        var delegated = CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = pair.Worker.Id, ["title"] = "Task", ["goal"] = "lead assigned job" },
            ct));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var creationDelivery = delegated["delivery_id"]!.GetValue<string>();

        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = contributor.Id, ["thread_id"] = threadId, ["message"] = "join this review", ["expect_reply"] = false },
            ct));
        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            contributor.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = pair.Worker.Id, ["thread_id"] = threadId, ["message"] = "separate request from contributor" },
            ct));

        var leadPrompts = pair.ParentBridge.Prompts.Count;
        var contributorPrompts = contributorBridge.Prompts.Count;
        pair.Coordinator.NotifyTurnCompleted(pair.Worker.Id, "lead job response",
            new CollabTurnRef(threadId, taskId, creationDelivery));

        await WaitForPromptsAsync(pair.ParentBridge, leadPrompts + 1);
        var read = await ReadAsync(pair, taskId, threadId);
        var task = TaskNode(read, taskId);
        Assert.Equal("completed", task["status"]!.GetValue<string>());
        Assert.Null(task["outcome"]);
        Assert.Equal(creationDelivery, task["result_delivery_id"]!.GetValue<string>());
        Assert.Equal(pair.Parent.Id, pair.Coordinator.FindThread(threadId)!.Messages.Last().ToItemId);
        Assert.Equal(leadPrompts + 1, pair.ParentBridge.Prompts.Count);
        Assert.Equal(contributorPrompts, contributorBridge.Prompts.Count);
    }

    [AvaloniaFact, FreshApp]
    public async Task Contributor_delivery_does_not_fail_the_leads_needs_input_task()
    {
        var ct = TestContext.Current.CancellationToken;
        using var pair = await CollabReportsFixture.CreateAsync("octopus-reports-closure-three-");
        var contributor = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Contributor", Surface = AgentSurface.Gui };
        AppHost.Get<IProjectService>().AddItem(pair.Project, contributor, activate: false);
        var contributorBridge = new CollabReportsFixture.RecordingBridge(contributor.Id, "claude", contributor.Title, pair.Project.Path);
        pair.Coordinator.RegisterGuiSession(contributorBridge);

        var delegated = CollabReportsFixture.Ok(await pair.DelegateAsync("lead assigned job"));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var creationDelivery = delegated["delivery_id"]!.GetValue<string>();

        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = contributor.Id, ["thread_id"] = threadId, ["message"] = "join this review", ["expect_reply"] = false },
            ct));
        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            contributor.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = pair.Worker.Id, ["thread_id"] = threadId, ["message"] = "separate request from contributor" },
            ct));

        Assert.Equal(2, pair.WorkerBridge.Deliveries.Count);
        var contributorDelivery = pair.WorkerBridge.Deliveries[1]!;
        Assert.NotEqual(creationDelivery, contributorDelivery);

        var question = CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "answer for lead",
                ["outcome"] = "needs_input",
                ["summary"] = "Need lead input",
                ["delivery_id"] = creationDelivery,
            },
            ct));
        Assert.Equal(pair.Parent.Id, question["delivered_to"]!.GetValue<string>());
        await WaitForPromptsAsync(pair.ParentBridge, 1);

        var before = await ReadAsync(pair, taskId, threadId);
        var taskBefore = TaskNode(before, taskId);
        Assert.Equal("running", taskBefore["status"]!.GetValue<string>());
        Assert.Equal("needs_input", taskBefore["outcome"]!.GetValue<string>());
        Assert.Equal(creationDelivery, taskBefore["result_delivery_id"]!.GetValue<string>());
        Assert.Equal("Need lead input", taskBefore["structured_result"]!["summary"]!.GetValue<string>());

        var leadPromptsBefore = pair.ParentBridge.Prompts.Count;
        var contributorPromptsBefore = contributorBridge.Prompts.Count;

        var blocked = CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "answer for contributor",
                ["outcome"] = "blocked",
                ["summary"] = "Contributor blocked",
                ["delivery_id"] = contributorDelivery,
            },
            ct));
        Assert.Equal(contributor.Id, blocked["delivered_to"]!.GetValue<string>());
        Assert.Equal(contributorDelivery, blocked["delivery_id"]!.GetValue<string>());
        await WaitForPromptsAsync(contributorBridge, contributorPromptsBefore + 1);

        var after = await ReadAsync(pair, taskId, threadId);
        var taskAfter = TaskNode(after, taskId);
        var threadAfter = ThreadNode(after, threadId);

        Assert.Equal(WithoutNew(taskBefore).ToJsonString(), WithoutNew(taskAfter).ToJsonString());
        Assert.Equal(creationDelivery, taskAfter["delivery_id"]!.GetValue<string>());
        Assert.Equal(creationDelivery, taskAfter["result_delivery_id"]!.GetValue<string>());
        Assert.Equal("needs_input", taskAfter["outcome"]!.GetValue<string>());
        Assert.Equal(contributorDelivery, threadAfter["delivery_id"]!.GetValue<string>());
        Assert.Equal("answer for contributor", threadAfter["latest_message"]!.GetValue<string>());
        Assert.Equal(leadPromptsBefore, pair.ParentBridge.Prompts.Count);
        Assert.Equal(contributorPromptsBefore + 1, contributorBridge.Prompts.Count);
    }

    [AvaloniaFact, FreshApp]
    public async Task Same_caller_thread_only_follow_up_still_updates_the_task()
    {
        var ct = TestContext.Current.CancellationToken;
        using var pair = await CollabReportsFixture.CreateAsync("octopus-reports-closure-follow-");
        var delegated = CollabReportsFixture.Ok(await pair.DelegateAsync("lead assigned job"));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var creationDelivery = delegated["delivery_id"]!.GetValue<string>();

        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "first question",
                ["outcome"] = "needs_input",
                ["summary"] = "Need lead input",
                ["delivery_id"] = creationDelivery,
            },
            ct));

        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = pair.Worker.Id, ["thread_id"] = threadId, ["message"] = "use blue" },
            ct));
        Assert.Equal(2, pair.WorkerBridge.Deliveries.Count);
        var followUpDelivery = pair.WorkerBridge.Deliveries[1]!;
        Assert.NotEqual(creationDelivery, followUpDelivery);

        // No delivery_id: the only open turn is the lead's thread-only follow-up, so the task keeps following it.
        var reply = CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "used blue", ["outcome"] = "agreed", ["summary"] = "Done with blue" },
            ct));
        Assert.Equal(pair.Parent.Id, reply["delivered_to"]!.GetValue<string>());

        var read = await ReadAsync(pair, taskId, threadId);
        var task = TaskNode(read, taskId);
        var thread = ThreadNode(read, threadId);
        Assert.Equal("completed", task["status"]!.GetValue<string>());
        Assert.Equal("agreed", task["outcome"]!.GetValue<string>());
        Assert.Equal(creationDelivery, task["delivery_id"]!.GetValue<string>());
        Assert.Equal(followUpDelivery, task["result_delivery_id"]!.GetValue<string>());
        Assert.Equal("Done with blue", task["structured_result"]!["summary"]!.GetValue<string>());
        Assert.Equal(followUpDelivery, thread["delivery_id"]!.GetValue<string>());
    }

    private const string OldLedgerJson = """
        {
          "version": 1,
          "id_seq": 10,
          "event_seq": 9,
          "tasks": [
            {
              "task_id": "task_1_old",
              "caller": "lead-old",
              "target": "worker-old",
              "agent": "claude",
              "title": "old task",
              "goal": "old goal",
              "isolation": "shared",
              "thread_id": "t_2_old",
              "status": "Running",
              "activity": "Waiting for caller input",
              "result": "Summary of later report",
              "delivery_id": "dlv_3_old",
              "result_delivery_id": "dlv_8_old",
              "outcome": "needs_input",
              "exit_reason": "needs_input",
              "artifacts": ["  receipt/雪 #1  ", "urn:review:1", "  receipt/雪 #1  "],
              "modified_files": ["  source/é  "],
              "created": "2026-11-30T01:07:41.972086+00:00",
              "completed": null,
              "seq": 8
            },
            {
              "task_id": "task_9_noreport",
              "caller": "lead-old",
              "target": "worker-old",
              "agent": "claude",
              "title": "no report",
              "goal": "no report",
              "isolation": "shared",
              "thread_id": "t_2_old",
              "status": "Running",
              "activity": "Starting claude",
              "result": "Starting claude",
              "delivery_id": "dlv_4_none",
              "created": "2026-11-30T01:07:41.972086+00:00",
              "completed": null,
              "seq": 9
            }
          ],
          "threads": [
            {
              "thread_id": "t_2_old",
              "title": "old thread",
              "initiator": "lead-old",
              "participants": ["lead-old", "worker-old"],
              "hops": 4,
              "max_hops": 6,
              "status": "active",
              "updated": "2026-11-30T01:07:42.103548+00:00",
              "seq": 7,
              "messages": [
                { "id": "msg_4_old", "from": "lead-old", "to": "worker-old", "from_label": "Lead", "round": 1, "text": "old goal", "status": "continue" },
                { "id": "msg_5_old", "from": "worker-old", "to": "lead-old", "from_label": "Worker", "round": 2, "text": "first question", "status": "continue", "outcome": "needs_input", "summary": "Summary of first question", "delivery_id": "dlv_3_old", "exit_reason": "needs_input" },
                { "id": "msg_7_old", "from": "lead-old", "to": "worker-old", "from_label": "Lead", "round": 3, "text": "use blue", "status": "continue" },
                { "id": "msg_9_old", "from": "worker-old", "to": "lead-old", "from_label": "Worker", "round": 4, "text": "later report", "status": "continue", "outcome": "needs_input", "summary": "Summary of later report", "delivery_id": "dlv_8_old", "exit_reason": "needs_input" }
              ]
            }
          ],
          "seen": {}
        }
        """;

    private static CollabCoordinator NewReader(CollabStateStore store) =>
        new(
            AppHost.Get<IProjectService>(),
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            store: store);

    private static async Task<JsonObject> ReadLegacyAsync(CollabCoordinator reader)
    {
        return CollabReportsFixture.Ok(await reader.CallToolAsync(
            "lead-old",
            "await_events",
            new JsonObject
            {
                ["ids"] = new JsonArray("task_1_old", "task_9_noreport", "t_2_old"),
                ["timeout_seconds"] = 1,
            },
            TestContext.Current.CancellationToken));
    }

    private static void AssertRecovered(JsonObject read)
    {
        var task = TaskNode(read, "task_1_old");
        var noReport = TaskNode(read, "task_9_noreport");
        var thread = ThreadNode(read, "t_2_old");

        Assert.Equal("cancelled", task["status"]!.GetValue<string>());
        Assert.Contains("restart", task["result"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("dlv_3_old", task["delivery_id"]!.GetValue<string>());
        Assert.Equal("dlv_8_old", task["result_delivery_id"]!.GetValue<string>());
        Assert.Equal("needs_input", task["outcome"]!.GetValue<string>());
        Assert.Equal("Summary of later report", task["structured_result"]!["summary"]!.GetValue<string>());
        Assert.Equal(new[] { "  receipt/雪 #1  ", "urn:review:1", "  receipt/雪 #1  " },
            task["structured_result"]!["artifacts"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.Equal("  source/é  ",
            Assert.Single(task["structured_result"]!["modified_files"]!.AsArray())!.GetValue<string>());
        Assert.Equal("Summary of later report", thread["structured_result"]!["summary"]!.GetValue<string>());

        Assert.Equal("cancelled", noReport["status"]!.GetValue<string>());
        Assert.Contains("restart", noReport["result"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.Null(noReport["structured_result"]);
    }

    [AvaloniaFact, FreshApp]
    public async Task Old_ledger_recovers_the_attributable_report_summary_before_restart_cancellation()
    {
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(Directory.CreateTempSubdirectory("octopus-reports-old-ledger-").FullName);
        var parent = new ProjectItem { Id = "lead-old", Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Legacy lead", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);

        var store = AppHost.Get<CollabStateStore>();
        Assert.True(store.Save(OldLedgerJson));

        using (var first = NewReader(store))
        {
            AssertRecovered(await ReadLegacyAsync(first));
        }

        var persisted = File.ReadAllText(store.FilePath);
        var persistedDoc = JsonNode.Parse(persisted)!.AsObject();
        var persistedTask = persistedDoc["tasks"]!.AsArray().Single(t => t!["task_id"]!.GetValue<string>() == "task_1_old")!;
        Assert.Equal("Summary of later report", persistedTask["reported_summary"]!.GetValue<string>());
        var persistedNoReport = persistedDoc["tasks"]!.AsArray().Single(t => t!["task_id"]!.GetValue<string>() == "task_9_noreport")!;
        Assert.Null(persistedNoReport["reported_summary"]);

        using (var second = NewReader(store))
        {
            AssertRecovered(await ReadLegacyAsync(second));
        }
    }
}
