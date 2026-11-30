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
/// Local structured-report behavior: an inline answer clears the caller-input activity, a restart keeps the report's
/// summary, and an explicit delivery reaches the participant who sent it in a multi-participant thread.
/// </summary>
public sealed class CollabReportsBehaviorTests
{
    [AvaloniaFact, FreshApp]
    public async Task Inline_answer_clears_the_waiting_for_caller_activity()
    {
        var ct = TestContext.Current.CancellationToken;
        using var pair = await CollabReportsFixture.CreateAsync("octopus-reports-inline-");
        var delegated = CollabReportsFixture.Ok(await pair.DelegateAsync("Ask for the manifest label."));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();

        var question = CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Which manifest?",
                ["outcome"] = "needs_input",
                ["summary"] = "Need manifest label",
            },
            ct));
        Assert.Equal("needs_input", question["outcome"]!.GetValue<string>());
        Assert.Equal("Waiting for caller input", pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single().LatestActivity);

        var workerWait = pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "await_events",
            new JsonObject { ["ids"] = new JsonArray(taskId, threadId), ["timeout_seconds"] = 6 },
            ct);
        for (var i = 0; i < 80 && pair.Coordinator.PendingAwaitCount == 0; i++) await Task.Delay(25, ct);
        Assert.True(pair.Coordinator.PendingAwaitCount > 0);

        var answer = CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Manifest blue",
                ["outcome"] = "continue",
            },
            ct));
        Assert.Equal("delivered_via_await", answer["delivery"]!.GetValue<string>());

        var seen = CollabReportsFixture.Ok(await workerWait);
        Assert.Equal("Manifest blue",
            seen["threads"]!.AsArray().Single(t => t!["thread_id"]!.GetValue<string>() == threadId)!["latest_message"]!.GetValue<string>());

        var task = pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single();
        Assert.Equal(CollabTaskStatus.Running, task.Status);
        Assert.DoesNotContain("waiting for caller input", task.LatestActivity ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Contains("answered", task.LatestActivity ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [AvaloniaFact, FreshApp]
    public async Task Typed_summary_survives_restart_cancellation_and_keeps_the_report()
    {
        var ct = TestContext.Current.CancellationToken;
        var pair = await CollabReportsFixture.CreateAsync("octopus-reports-restart-");
        var delegated = CollabReportsFixture.Ok(await pair.DelegateAsync("Ask for the manifest label."));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var deliveryId = delegated["delivery_id"]!.GetValue<string>();
        var artifact = "  reports/manifest label.txt  ";

        var report = CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Which manifest?",
                ["outcome"] = "needs_input",
                ["summary"] = "Need manifest label",
                ["delivery_id"] = deliveryId,
                ["artifacts"] = new JsonArray(artifact),
            },
            ct));
        Assert.Equal("Need manifest label", report["summary"]!.GetValue<string>());

        pair.Coordinator.Dispose();
        Assert.True(File.Exists(pair.Store.FilePath));
        using var restored = new CollabCoordinator(
            AppHost.Get<IProjectService>(),
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            store: pair.Store);
        Assert.True(restored.Server.Start());
        var parentBridge = new CollabReportsFixture.RecordingBridge(pair.Parent.Id, "claude", pair.Parent.Title, pair.Project.Path);
        restored.RegisterGuiSession(parentBridge);

        var read = CollabReportsFixture.Ok(await restored.CallToolAsync(
            pair.Parent.Id,
            "await_events",
            new JsonObject { ["ids"] = new JsonArray(taskId, threadId), ["timeout_seconds"] = 2 },
            ct));
        var task = read["tasks"]!.AsArray().Single(t => t!["task_id"]!.GetValue<string>() == taskId)!;
        var thread = read["threads"]!.AsArray().Single(t => t!["thread_id"]!.GetValue<string>() == threadId)!;

        Assert.Equal("cancelled", task["status"]!.GetValue<string>());
        Assert.Equal("needs_input", task["outcome"]!.GetValue<string>());
        Assert.Equal(deliveryId, task["result_delivery_id"]!.GetValue<string>());
        Assert.Equal("Need manifest label", task["structured_result"]!["summary"]!.GetValue<string>());
        Assert.Equal(artifact,
            Assert.Single(task["structured_result"]!["artifacts"]!.AsArray())!.GetValue<string>());
        Assert.Equal("Need manifest label", thread["structured_result"]!["summary"]!.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Explicit_delivery_reaches_the_participant_who_sent_it_in_a_multi_participant_thread()
    {
        var ct = TestContext.Current.CancellationToken;
        using var pair = await CollabReportsFixture.CreateAsync("octopus-reports-directed-");
        var second = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Second participant", Surface = AgentSurface.Gui };
        AppHost.Get<IProjectService>().AddItem(pair.Project, second, activate: false);
        var secondBridge = new CollabReportsFixture.RecordingBridge(second.Id, "claude", second.Title, pair.Project.Path);
        pair.Coordinator.RegisterGuiSession(secondBridge);

        var delegated = CollabReportsFixture.Ok(await pair.DelegateAsync("Answer the first request."));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var firstDelivery = delegated["delivery_id"]!.GetValue<string>();

        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = second.Id, ["thread_id"] = threadId, ["message"] = "Please join this review.", ["expect_reply"] = false },
            ct));
        CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            second.Id,
            "send_message",
            new JsonObject { ["target_session_id"] = pair.Worker.Id, ["thread_id"] = threadId, ["message"] = "Independent follow-up within this group." },
            ct));

        Assert.Equal(2, pair.WorkerBridge.Deliveries.Count);
        var secondDelivery = pair.WorkerBridge.Deliveries[1]!;
        Assert.NotEqual(firstDelivery, secondDelivery);
        var parentPrompts = pair.ParentBridge.Prompts.Count;
        var secondPrompts = secondBridge.Prompts.Count;

        var first = CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Result for original delegator", ["outcome"] = "agreed", ["delivery_id"] = firstDelivery },
            ct));
        Assert.Equal(firstDelivery, first["delivery_id"]!.GetValue<string>());
        Assert.Equal(pair.Parent.Id, first["delivered_to"]!.GetValue<string>());
        Assert.Equal(parentPrompts + 1, pair.ParentBridge.Prompts.Count);
        Assert.Equal(secondPrompts, secondBridge.Prompts.Count);

        var secondReply = CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Result for later sender", ["outcome"] = "blocked", ["delivery_id"] = secondDelivery },
            ct));
        Assert.Equal(secondDelivery, secondReply["delivery_id"]!.GetValue<string>());
        Assert.Equal(second.Id, secondReply["delivered_to"]!.GetValue<string>());
        Assert.Equal(secondPrompts + 1, secondBridge.Prompts.Count);

        var ledgerThread = pair.Coordinator.FindThread(threadId)!;
        var firstMessage = ledgerThread.Messages.Single(m => m.MessageId == first["reply_id"]!.GetValue<string>());
        Assert.Equal(pair.Parent.Id, firstMessage.ToItemId);
        Assert.Equal(firstDelivery, firstMessage.DeliveryId);
        var secondMessage = ledgerThread.Messages.Single(m => m.MessageId == secondReply["reply_id"]!.GetValue<string>());
        Assert.Equal(second.Id, secondMessage.ToItemId);
        Assert.Equal(secondDelivery, secondMessage.DeliveryId);

        var read = CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "await_events",
            new JsonObject { ["ids"] = new JsonArray(taskId, threadId), ["timeout_seconds"] = 2 },
            ct));
        var thread = read["threads"]!.AsArray().Single(t => t!["thread_id"]!.GetValue<string>() == threadId)!;
        Assert.Equal(secondDelivery, thread["delivery_id"]!.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Long_summary_has_one_canonical_representation_in_receipt_task_and_thread()
    {
        var ct = TestContext.Current.CancellationToken;
        using var pair = await CollabReportsFixture.CreateAsync("octopus-reports-summary-");
        var delegated = CollabReportsFixture.Ok(await pair.DelegateAsync("Produce the long summary."));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var summary = new string('e', 3500) + " terminal detail";

        var reply = CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Finished.", ["outcome"] = "agreed", ["summary"] = summary },
            ct));
        var task = await pair.AwaitTaskAsync(taskId, threadId);
        var read = CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Parent.Id,
            "await_events",
            new JsonObject { ["ids"] = new JsonArray(threadId), ["timeout_seconds"] = 2 },
            ct));
        var thread = read["threads"]!.AsArray().Single(t => t!["thread_id"]!.GetValue<string>() == threadId)!;

        // This branch truncates once when the report is recorded, so every public projection agrees on the bound.
        var receiptSummary = reply["structured_result"]!["summary"]!.GetValue<string>();
        Assert.Equal(receiptSummary, task["structured_result"]!["summary"]!.GetValue<string>());
        Assert.Equal(receiptSummary, thread["structured_result"]!["summary"]!.GetValue<string>());
        Assert.Equal(3513, receiptSummary.Length);
        Assert.EndsWith("…(truncated)", receiptSummary, StringComparison.Ordinal);
    }
}
