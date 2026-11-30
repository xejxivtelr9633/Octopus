using System.Diagnostics;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// PR #88 review regressions: stale structured fields must not wake awaiters after an answer or reopen, a report must
/// follow its delivery/task owner rather than the latest speaker, and one turn's progress/final reports keep their
/// exact delivery.
/// </summary>
public sealed class CollabReportsReviewTests
{
    private static async Task<JsonObject> ReadAsync(CollabReportsFixture pair, string taskId, string threadId, int seconds = 1)
    {
        return CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "await_events",
            new JsonObject { ["ids"] = new JsonArray(taskId, threadId), ["timeout_seconds"] = seconds },
            TestContext.Current.CancellationToken));
    }

    private static JsonNode TaskNode(JsonObject read, string taskId) =>
        read["tasks"]!.AsArray().Single(t => t!["task_id"]!.GetValue<string>() == taskId)!;

    private static JsonNode ThreadNode(JsonObject read, string threadId) =>
        read["threads"]!.AsArray().Single(t => t!["thread_id"]!.GetValue<string>() == threadId)!;

    private static async Task WaitForAsync(Func<bool> condition, string message)
    {
        for (var i = 0; i < 120 && !condition(); i++) await Task.Delay(25, TestContext.Current.CancellationToken);
        Assert.True(condition(), message);
    }

    [AvaloniaFact, FreshApp]
    public async Task Answering_needs_input_blocks_the_next_await_and_clears_stale_fields()
    {
        using var pair = await CollabReportsFixture.CreateAsync("octopus-pr88-review-answer-");
        var delegated = CollabReportsFixture.Ok(await pair.DelegateAsync("lead job"));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var deliveryId = delegated["delivery_id"]!.GetValue<string>();

        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Which manifest?", ["outcome"] = "needs_input", ["summary"] = "Need manifest", ["delivery_id"] = deliveryId },
            TestContext.Current.CancellationToken));
        var first = await ReadAsync(pair, taskId, threadId);
        Assert.Equal("needs_input", TaskNode(first, taskId)["outcome"]!.GetValue<string>());

        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = pair.Worker.Id, ["thread_id"] = threadId, ["message"] = "Use blue", ["expect_reply"] = true },
            TestContext.Current.CancellationToken));
        await WaitForAsync(
            () => pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single().Outcome is null,
            "answering should clear the open question");

        var stopwatch = Stopwatch.StartNew();
        var read = await ReadAsync(pair, taskId, threadId);
        stopwatch.Stop();

        Assert.True(stopwatch.ElapsedMilliseconds >= 700, $"await returned after {stopwatch.ElapsedMilliseconds}ms with a stale answer");
        var task = TaskNode(read, taskId);
        Assert.Equal("running", task["status"]!.GetValue<string>());
        Assert.Null(task["outcome"]);
        Assert.Null(task["exit_reason"]);
        Assert.Null(task["structured_result"]);
        Assert.Equal("Caller answered; waiting for delegate response", task["latest_activity"]!.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Reopening_a_completed_task_blocks_the_next_await_and_clears_the_old_result()
    {
        using var pair = await CollabReportsFixture.CreateAsync("octopus-pr88-review-reopen-");
        var delegated = CollabReportsFixture.Ok(await pair.DelegateAsync("lead job"));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var deliveryId = delegated["delivery_id"]!.GetValue<string>();

        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Done", ["outcome"] = "agreed", ["summary"] = "Done", ["delivery_id"] = deliveryId },
            TestContext.Current.CancellationToken));
        var completed = await ReadAsync(pair, taskId, threadId);
        Assert.Equal("completed", TaskNode(completed, taskId)["status"]!.GetValue<string>());

        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = pair.Worker.Id, ["thread_id"] = threadId, ["message"] = "One more thing", ["expect_reply"] = true },
            TestContext.Current.CancellationToken));
        await WaitForAsync(
            () => pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single().Status == CollabTaskStatus.Running,
            "follow-up should reopen the completed task");

        var stopwatch = Stopwatch.StartNew();
        var read = await ReadAsync(pair, taskId, threadId);
        stopwatch.Stop();

        Assert.True(stopwatch.ElapsedMilliseconds >= 700, $"await returned after {stopwatch.ElapsedMilliseconds}ms with the old result");
        var task = TaskNode(read, taskId);
        Assert.Equal("running", task["status"]!.GetValue<string>());
        Assert.Null(task["outcome"]);
        Assert.Null(task["exit_reason"]);
        Assert.Null(task["result_delivery_id"]);
        Assert.Null(task["structured_result"]);
    }

    [AvaloniaFact, FreshApp]
    public async Task Legacy_status_only_reply_wakes_the_task_owner_not_the_latest_sender()
    {
        using var pair = await CollabReportsFixture.CreateAsync("octopus-pr88-review-status-");
        var contributor = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Contributor", Surface = AgentSurface.Gui };
        AppHost.Get<IProjectService>().AddItem(pair.Project, contributor, activate: false);
        pair.Coordinator.RegisterGuiSession(new CollabReportsFixture.RecordingBridge(contributor.Id, "claude", contributor.Title, pair.Project.Path));

        var delegated = CollabReportsFixture.Ok(await pair.DelegateAsync("lead job"));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var deliveryId = delegated["delivery_id"]!.GetValue<string>();
        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Which manifest?", ["outcome"] = "needs_input", ["summary"] = "Need manifest", ["delivery_id"] = deliveryId },
            TestContext.Current.CancellationToken));
        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = pair.Worker.Id, ["thread_id"] = threadId, ["message"] = "Use blue", ["expect_reply"] = true },
            TestContext.Current.CancellationToken));
        var answerDelivery = pair.WorkerBridge.Deliveries.Last();
        Assert.False(string.IsNullOrWhiteSpace(answerDelivery));
        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            contributor.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = pair.Worker.Id, ["thread_id"] = threadId, ["message"] = "separate request" },
            TestContext.Current.CancellationToken));

        var reply = CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Done", ["status"] = "agreed" },
            TestContext.Current.CancellationToken));

        Assert.Equal(pair.Parent.Id, reply["delivered_to"]!.GetValue<string>());
        Assert.Equal(answerDelivery, reply["delivery_id"]!.GetValue<string>());
        var task = pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single();
        Assert.Equal(CollabTaskStatus.Completed, task.Status);
        Assert.Equal(answerDelivery, task.ResultDeliveryId);
        Assert.Equal(pair.Parent.Id, pair.Coordinator.FindThread(threadId)!.Messages.Last().ToItemId);
    }

    [AvaloniaFact, FreshApp]
    public async Task Plain_conversation_does_not_consume_or_finish_another_owners_delivery()
    {
        using var pair = await CollabReportsFixture.CreateAsync("octopus-pr88-review-plain-");
        var contributor = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Contributor", Surface = AgentSurface.Gui };
        AppHost.Get<IProjectService>().AddItem(pair.Project, contributor, activate: false);
        var contributorBridge = new CollabReportsFixture.RecordingBridge(contributor.Id, "claude", contributor.Title, pair.Project.Path);
        pair.Coordinator.RegisterGuiSession(contributorBridge);

        var delegated = CollabReportsFixture.Ok(await pair.DelegateAsync("lead job"));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var deliveryId = delegated["delivery_id"]!.GetValue<string>();
        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Which manifest?", ["outcome"] = "needs_input", ["summary"] = "Need manifest", ["delivery_id"] = deliveryId },
            TestContext.Current.CancellationToken));
        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = pair.Worker.Id, ["thread_id"] = threadId, ["message"] = "Use blue", ["expect_reply"] = true },
            TestContext.Current.CancellationToken));
        var answerDelivery = pair.WorkerBridge.Deliveries.Last()!;
        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            contributor.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = pair.Worker.Id, ["thread_id"] = threadId, ["message"] = "separate request" },
            TestContext.Current.CancellationToken));

        var plain = CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Just chatting" },
            TestContext.Current.CancellationToken));
        Assert.Equal(contributor.Id, plain["delivered_to"]!.GetValue<string>());
        var running = pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single();
        Assert.Equal(CollabTaskStatus.Running, running.Status);

        var follow = CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Finished", ["status"] = "agreed", ["delivery_id"] = answerDelivery },
            TestContext.Current.CancellationToken));
        Assert.Equal(pair.Parent.Id, follow["delivered_to"]!.GetValue<string>());
        Assert.Equal(answerDelivery, follow["delivery_id"]!.GetValue<string>());
        Assert.Equal(CollabTaskStatus.Completed, pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single().Status);
    }

    [AvaloniaFact, FreshApp]
    public async Task Continue_then_final_keeps_the_same_delivery_and_ignores_another_participant()
    {
        using var pair = await CollabReportsFixture.CreateAsync("octopus-pr88-review-continue-");
        var contributor = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Contributor", Surface = AgentSurface.Gui };
        AppHost.Get<IProjectService>().AddItem(pair.Project, contributor, activate: false);
        pair.Coordinator.RegisterGuiSession(new CollabReportsFixture.RecordingBridge(contributor.Id, "claude", contributor.Title, pair.Project.Path));

        var delegated = CollabReportsFixture.Ok(await pair.DelegateAsync("lead job"));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var deliveryId = delegated["delivery_id"]!.GetValue<string>();

        var progress = CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Working", ["outcome"] = "continue", ["summary"] = "Working", ["delivery_id"] = deliveryId },
            TestContext.Current.CancellationToken));
        Assert.Equal(deliveryId, progress["delivery_id"]!.GetValue<string>());
        Assert.Equal(deliveryId, pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single().ResultDeliveryId);

        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            contributor.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = pair.Worker.Id, ["thread_id"] = threadId, ["message"] = "unrelated follow-up" },
            TestContext.Current.CancellationToken));

        var final = CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Done", ["outcome"] = "agreed", ["summary"] = "Done" },
            TestContext.Current.CancellationToken));

        Assert.Equal(pair.Parent.Id, final["delivered_to"]!.GetValue<string>());
        Assert.Equal(deliveryId, final["delivery_id"]!.GetValue<string>());
        var task = pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single();
        Assert.Equal(CollabTaskStatus.Completed, task.Status);
        Assert.Equal(deliveryId, task.ResultDeliveryId);
    }

    [AvaloniaFact, FreshApp]
    public async Task Inline_answer_then_final_keeps_the_turn_delivery()
    {
        using var pair = await CollabReportsFixture.CreateAsync("octopus-pr88-review-inline-");
        var delegated = CollabReportsFixture.Ok(await pair.DelegateAsync("lead job"));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var deliveryId = delegated["delivery_id"]!.GetValue<string>();
        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Which manifest?", ["outcome"] = "needs_input", ["summary"] = "Need manifest", ["delivery_id"] = deliveryId },
            TestContext.Current.CancellationToken));

        var wait = pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "await_events",
            new JsonObject { ["ids"] = new JsonArray(taskId, threadId), ["timeout_seconds"] = 5 },
            TestContext.Current.CancellationToken);
        for (var i = 0; i < 80 && pair.Coordinator.PendingAwaitCount == 0; i++) await Task.Delay(25, TestContext.Current.CancellationToken);
        Assert.True(pair.Coordinator.PendingAwaitCount > 0);

        var answer = CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Use blue", ["outcome"] = "continue" },
            TestContext.Current.CancellationToken));
        Assert.Equal("delivered_via_await", answer["delivery"]!.GetValue<string>());
        CollabReportsFixture.Ok(await wait);

        var final = CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Done", ["outcome"] = "agreed", ["summary"] = "Done" },
            TestContext.Current.CancellationToken));
        Assert.Equal(deliveryId, final["delivery_id"]!.GetValue<string>());
        var task = pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single();
        Assert.Equal(CollabTaskStatus.Completed, task.Status);
        Assert.Equal(deliveryId, task.ResultDeliveryId);
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("outcome")]
    [InlineData("status")]
    [InlineData("summary")]
    public async Task Non_string_report_fields_are_rejected_without_mutation(string field)
    {
        using var pair = await CollabReportsFixture.CreateAsync("octopus-pr88-review-input-");
        var delegated = CollabReportsFixture.Ok(await pair.DelegateAsync("lead job"));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var before = pair.State(threadId);

        var args = new JsonObject { ["thread_id"] = threadId, ["message"] = "bad field" };
        args[field] = field == "summary" ? new JsonObject { ["x"] = 1 } : JsonValue.Create(123);
        var result = await pair.Coordinator.CallToolAsync(
            pair.Worker.Id, "reply_thread", args, TestContext.Current.CancellationToken);

        Assert.True(result["isError"]?.GetValue<bool>() == true);
        Assert.Contains(field, CollabReportsFixture.Text(result), StringComparison.Ordinal);
        Assert.Equal(before, pair.State(threadId));
        Assert.Null(pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single().Outcome);
    }

    [AvaloniaFact, FreshApp]
    public async Task Policy_skipped_wakeup_note_is_returned_for_a_terminal_result()
    {
        using var pair = await CollabReportsFixture.CreateAsync("octopus-pr88-review-note-");
        AppHost.Get<ISettingsStore>().Update(s => s.Agents.Collab.AutoWakeupCaller = false);
        var delegated = CollabReportsFixture.Ok(await pair.DelegateAsync("lead job"));
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var deliveryId = delegated["delivery_id"]!.GetValue<string>();

        var reply = CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Done", ["outcome"] = "agreed", ["delivery_id"] = deliveryId },
            TestContext.Current.CancellationToken));

        Assert.Equal("skipped", reply["delivery"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(reply["note"]?.GetValue<string>()));
    }

    [AvaloniaFact, FreshApp]
    public async Task Progress_and_final_may_share_the_original_delivery()
    {
        using var pair = await CollabReportsFixture.CreateAsync("octopus-pr88-review-same-delivery-");
        var delegated = CollabReportsFixture.Ok(await pair.DelegateAsync("lead job"));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var deliveryId = delegated["delivery_id"]!.GetValue<string>();

        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Working", ["outcome"] = "continue", ["delivery_id"] = deliveryId },
            TestContext.Current.CancellationToken));
        var final = CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Done", ["outcome"] = "agreed", ["delivery_id"] = deliveryId },
            TestContext.Current.CancellationToken));

        Assert.Equal(deliveryId, final["delivery_id"]!.GetValue<string>());
        var task = pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single();
        Assert.Equal(CollabTaskStatus.Completed, task.Status);
        Assert.Equal(deliveryId, task.ResultDeliveryId);
    }

    [AvaloniaFact, FreshApp]
    public async Task Duplicate_final_for_the_same_delivery_is_rejected()
    {
        using var pair = await CollabReportsFixture.CreateAsync("octopus-pr88-review-duplicate-");
        var delegated = CollabReportsFixture.Ok(await pair.DelegateAsync("lead job"));
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var deliveryId = delegated["delivery_id"]!.GetValue<string>();

        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Done", ["outcome"] = "agreed", ["delivery_id"] = deliveryId },
            TestContext.Current.CancellationToken));
        var before = pair.State(threadId);
        var duplicate = await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Done again", ["outcome"] = "agreed", ["delivery_id"] = deliveryId },
            TestContext.Current.CancellationToken);

        Assert.True(duplicate["isError"]?.GetValue<bool>() == true);
        Assert.Contains("already settled", CollabReportsFixture.Text(duplicate), StringComparison.Ordinal);
        Assert.Equal(before, pair.State(threadId));
    }

    [AvaloniaFact, FreshApp]
    public async Task One_way_and_closing_answers_do_not_claim_a_waiting_response()
    {
        using var pair = await CollabReportsFixture.CreateAsync("octopus-pr88-review-oneway-");
        var delegated = CollabReportsFixture.Ok(await pair.DelegateAsync("lead job"));
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var deliveryId = delegated["delivery_id"]!.GetValue<string>();

        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Which manifest?", ["outcome"] = "needs_input", ["delivery_id"] = deliveryId },
            TestContext.Current.CancellationToken));
        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = pair.Worker.Id, ["thread_id"] = threadId, ["message"] = "FYI", ["expect_reply"] = false },
            TestContext.Current.CancellationToken));

        var task = pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single();
        Assert.Equal("Caller replied", task.LatestActivity);
        Assert.Null(task.Outcome);

        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Closing", ["outcome"] = "agreed" },
            TestContext.Current.CancellationToken));
        var afterClosing = pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single();
        Assert.NotEqual("Caller answered; waiting for delegate response", afterClosing.LatestActivity);
    }

    [AvaloniaFact, FreshApp]
    public async Task Delegate_and_thread_prompts_expose_the_delivery_id()
    {
        using var pair = await CollabReportsFixture.CreateAsync("octopus-pr88-review-prompt-");
        var delegated = CollabReportsFixture.Ok(await pair.DelegateAsync("lead job"));
        var deliveryId = delegated["delivery_id"]!.GetValue<string>();
        Assert.Contains($"Delivery #{deliveryId}", Assert.Single(pair.WorkerBridge.Prompts), StringComparison.Ordinal);

        var threadId = delegated["thread_id"]!.GetValue<string>();
        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = pair.Worker.Id, ["thread_id"] = threadId, ["message"] = "follow up", ["expect_reply"] = true },
            TestContext.Current.CancellationToken));
        var prompt = pair.WorkerBridge.Prompts.Last();
        var nextDelivery = pair.WorkerBridge.Deliveries.Last();
        Assert.False(string.IsNullOrWhiteSpace(nextDelivery));
        Assert.Contains($"Delivery #{nextDelivery}", prompt, StringComparison.Ordinal);
    }
}
