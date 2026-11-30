using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.App.Collab;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Public-input fidelity for local structured reports: a present malformed selector is not an omitted one, and
/// malformed references are rejected before any settlement or mutation.
/// </summary>
public sealed class CollabReportsInputFidelityTests
{
    private static JsonNode? MalformedDelivery(string variant) => variant switch
    {
        "number" => JsonValue.Create(217),
        "boolean" => JsonValue.Create(true),
        "null" => null,
        "array" => new JsonArray("dlv_other"),
        "object" => new JsonObject { ["id"] = "dlv_other" },
        _ => throw new ArgumentOutOfRangeException(nameof(variant)),
    };

    [AvaloniaTheory, FreshApp]
    [InlineData("number")]
    [InlineData("boolean")]
    [InlineData("null")]
    [InlineData("array")]
    [InlineData("object")]
    public async Task Present_but_malformed_delivery_id_is_rejected_without_mutating_the_open_turn(string variant)
    {
        var ct = TestContext.Current.CancellationToken;
        using var pair = await CollabReportsFixture.CreateAsync("octopus-reports-input-id-");
        var delegated = CollabReportsFixture.Ok(await pair.DelegateAsync("Inspect the delivery selector."));
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var deliveryId = delegated["delivery_id"]!.GetValue<string>();
        var before = pair.State(threadId);
        var promptsBefore = pair.ParentBridge.Prompts.Count;

        var arguments = new JsonObject
        {
            ["thread_id"] = threadId,
            ["message"] = "Malformed selector must not settle.",
            ["outcome"] = "blocked",
            ["summary"] = "Malformed selector.",
        };
        arguments["delivery_id"] = MalformedDelivery(variant);
        var rejected = await pair.Coordinator.CallToolAsync(pair.Worker.Id, "reply_thread", arguments, ct);

        Assert.True(rejected["isError"]?.GetValue<bool>() == true, $"variant {variant} was accepted");
        Assert.Contains("delivery_id", CollabReportsFixture.Text(rejected), StringComparison.Ordinal);
        Assert.Equal(before, pair.State(threadId));
        Assert.Equal(promptsBefore, pair.ParentBridge.Prompts.Count);
        var task = pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single();
        Assert.Equal(CollabTaskStatus.Running, task.Status);
        Assert.Null(task.Outcome);
        Assert.Equal(deliveryId, task.DeliveryId);

        // Omission still selects the open turn: the explicit malformed value must not have spent it.
        var accepted = CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Omitted selector.", ["outcome"] = "agreed" },
            ct));
        Assert.Equal(deliveryId, accepted["delivery_id"]!.GetValue<string>());
        Assert.Equal("agreed", accepted["outcome"]!.GetValue<string>());
        Assert.Equal("agreed", pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single().Outcome);
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("artifacts-number")]
    [InlineData("artifacts-object")]
    [InlineData("artifacts-blank")]
    [InlineData("modified-files-number")]
    [InlineData("artifacts-not-an-array")]
    public async Task Present_but_malformed_references_are_rejected_before_any_mutation(string variant)
    {
        var ct = TestContext.Current.CancellationToken;
        using var pair = await CollabReportsFixture.CreateAsync("octopus-reports-input-refs-");
        var delegated = CollabReportsFixture.Ok(await pair.DelegateAsync("Inspect references."));
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var deliveryId = delegated["delivery_id"]!.GetValue<string>();
        var before = pair.State(threadId);

        var arguments = new JsonObject
        {
            ["thread_id"] = threadId,
            ["message"] = "Malformed references must not be dropped.",
            ["outcome"] = "agreed",
            ["delivery_id"] = deliveryId,
        };
        switch (variant)
        {
            case "artifacts-number": arguments["artifacts"] = new JsonArray("reports/a.json", 42); break;
            case "artifacts-object": arguments["artifacts"] = new JsonArray(new JsonObject { ["path"] = "reports/a.json" }); break;
            case "artifacts-blank": arguments["artifacts"] = new JsonArray("reports/a.json", "   "); break;
            case "modified-files-number": arguments["modified_files"] = new JsonArray("src/A.cs", 7); break;
            case "artifacts-not-an-array": arguments["artifacts"] = JsonValue.Create("reports/a.json"); break;
        }

        var rejected = await pair.Coordinator.CallToolAsync(pair.Worker.Id, "reply_thread", arguments, ct);
        Assert.True(rejected["isError"]?.GetValue<bool>() == true, $"variant {variant} was accepted");
        Assert.Equal(before, pair.State(threadId));
        var task = pair.Coordinator.GetTasksForItem(pair.Parent.Id).Single();
        Assert.Equal(CollabTaskStatus.Running, task.Status);
        Assert.Null(task.Outcome);
        Assert.Equal(deliveryId, task.DeliveryId);

        // The same open delivery remains available and exact nonblank strings still round-trip unchanged.
        var exactA = "  reports/with space #1.json  ";
        var exactB = "urn:example:report#case";
        var accepted = CollabReportsFixture.Ok(await pair.Coordinator.CallToolAsync(
            pair.Worker.Id,
            "reply_thread",
            new JsonObject
            {
                ["thread_id"] = threadId,
                ["message"] = "Exact references.",
                ["outcome"] = "agreed",
                ["delivery_id"] = deliveryId,
                ["artifacts"] = new JsonArray(exactA, exactB, exactA),
                ["modified_files"] = new JsonArray(exactA),
            },
            ct));
        Assert.Equal(new[] { exactA, exactB, exactA },
            accepted["structured_result"]!["artifacts"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.Equal(exactA,
            Assert.Single(accepted["structured_result"]!["modified_files"]!.AsArray())!.GetValue<string>());
    }
}
