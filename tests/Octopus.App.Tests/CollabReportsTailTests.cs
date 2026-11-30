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
/// Importing a real old ledger keeps the task's attributable report summary when the report message has aged out of
/// the 40-message persist tail. Already-lost files and tasks with later supplements are not given invented text.
/// </summary>
public sealed class CollabReportsTailTests
{
    private const string ExpectedSummary = "Summary of verified last report";
    private const string RestartText =
        "Octopus restarted before this task finished; the delegate's turn was not resumed. Delegate it again if it is still needed.";
    private const string Lead = "lead-tail";
    private const string Worker = "worker-tail";
    private const string TaskId = "task_1_tail";
    private const string ThreadId = "t_2_tail";

    private static JsonObject TailLedger(bool finished, int later, bool lost, string? authoredSummary = null, string? activity = null)
    {
        var summary = authoredSummary ?? ExpectedSummary;
        var messages = new JsonArray();
        if (later < 40)
        {
            messages.Add((JsonNode)new JsonObject
            {
                ["id"] = "msg_report_tail",
                ["from"] = Worker,
                ["to"] = Lead,
                ["from_label"] = "Worker",
                ["round"] = 2,
                ["text"] = "verified last report",
                ["status"] = "continue",
                ["outcome"] = finished ? "agreed" : "needs_input",
                ["summary"] = summary,
                ["delivery_id"] = "dlv_8_tail",
                ["exit_reason"] = finished ? "agreed" : "needs_input",
            });
        }
        for (var i = 1; i <= later; i++)
        {
            messages.Add((JsonNode)new JsonObject
            {
                ["id"] = $"msg_supplement_{i}",
                ["from"] = finished ? Worker : Lead,
                ["to"] = finished ? Lead : Worker,
                ["from_label"] = finished ? "Worker" : "Lead",
                ["round"] = i + 2,
                ["text"] = $"supplement {i}",
                ["status"] = "continue",
                ["outcome"] = "agreed",
                ["summary"] = $"supplement detail {i}",
                ["exit_reason"] = "agreed",
            });
        }

        var task = new JsonObject
        {
            ["task_id"] = TaskId,
            ["caller"] = Lead,
            ["target"] = Worker,
            ["agent"] = "claude",
            ["title"] = "old task",
            ["goal"] = "old goal",
            ["isolation"] = "shared",
            ["thread_id"] = ThreadId,
            ["status"] = lost ? "Cancelled" : finished ? "Completed" : "Running",
            ["activity"] = lost ? "Interrupted by restart" : activity ?? (finished ? "Agreed & completed" : "Waiting for caller input"),
            ["result"] = lost ? RestartText : summary,
            ["delivery_id"] = "dlv_3_tail",
            ["result_delivery_id"] = "dlv_8_tail",
            ["outcome"] = finished ? "agreed" : "needs_input",
            ["exit_reason"] = finished ? "agreed" : "needs_input",
            ["artifacts"] = new JsonArray("  reports/雪  ", "urn:tail", "  reports/雪  "),
            ["modified_files"] = new JsonArray("  src/é  "),
            ["created"] = "2026-11-30T01:07:41.972086+00:00",
            ["completed"] = finished ? "2026-11-30T01:07:42.244763+00:00" : null,
            ["seq"] = 9,
        };

        var thread = new JsonObject
        {
            ["thread_id"] = ThreadId,
            ["title"] = "old thread",
            ["initiator"] = Lead,
            ["participants"] = new JsonArray(Lead, Worker),
            ["hops"] = later + 2,
            ["max_hops"] = 6,
            ["status"] = "active",
            ["updated"] = "2026-11-30T01:07:42.103548+00:00",
            ["seq"] = 10,
            ["messages"] = messages,
        };

        return new JsonObject
        {
            ["version"] = 1,
            ["id_seq"] = 20,
            ["event_seq"] = 20,
            ["tasks"] = new JsonArray(task),
            ["threads"] = new JsonArray(thread),
            ["seen"] = new JsonObject(),
        };
    }

    private static CollabCoordinator NewReader(CollabStateStore store) =>
        new(
            AppHost.Get<IProjectService>(),
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            store: store);

    private static async Task<JsonObject> ReadTailAsync(CollabCoordinator reader)
    {
        return CollabReportsFixture.Ok(await reader.CallToolAsync(
            Lead,
            "await_events",
            new JsonObject
            {
                ["ids"] = new JsonArray(TaskId, ThreadId),
                ["timeout_seconds"] = 1,
            },
            TestContext.Current.CancellationToken));
    }

    private static void AssertImported(JsonObject read, bool finished, int later, bool lost, string expectedSummary)
    {
        var task = read["tasks"]!.AsArray().Single(t => t!["task_id"]!.GetValue<string>() == TaskId)!;
        var thread = read["threads"]!.AsArray().Single(t => t!["thread_id"]!.GetValue<string>() == ThreadId)!;
        Assert.Equal(finished ? "completed" : "cancelled", task["status"]!.GetValue<string>());
        Assert.Equal("dlv_3_tail", task["delivery_id"]!.GetValue<string>());
        Assert.Equal("dlv_8_tail", task["result_delivery_id"]!.GetValue<string>());
        Assert.Equal(finished ? "agreed" : "needs_input", task["outcome"]!.GetValue<string>());
        Assert.Equal($"supplement {later}", thread["latest_message"]!.GetValue<string>());
        Assert.Null(thread["delivery_id"]);
        Assert.Equal(new[] { "  reports/雪  ", "urn:tail", "  reports/雪  " },
            task["artifacts"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());

        var summary = task["structured_result"]!["summary"]!.GetValue<string>();
        if (lost)
        {
            Assert.NotEqual(expectedSummary, summary);
            Assert.Contains("restart", summary, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("supplement", summary, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            Assert.Equal(expectedSummary, summary);
        }
    }

    private static async Task RunImportAsync(JsonObject ledger, bool finished, int later, bool lost, string expectedSummary)
    {
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(Directory.CreateTempSubdirectory("octopus-reports-tail-").FullName);
        var parent = new ProjectItem { Id = Lead, Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Legacy lead", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);

        var store = AppHost.Get<CollabStateStore>();
        Assert.True(store.Save(ledger.ToJsonString()));

        using (var first = NewReader(store))
        {
            AssertImported(await ReadTailAsync(first), finished, later, lost, expectedSummary);
        }

        var persisted = JsonNode.Parse(File.ReadAllText(store.FilePath))!;
        var persistedTask = persisted["tasks"]!.AsArray().Single(t => t!["task_id"]!.GetValue<string>() == TaskId)!;
        if (lost) Assert.Null(persistedTask["reported_summary"]);
        else Assert.Equal(expectedSummary, persistedTask["reported_summary"]!.GetValue<string>());

        using (var second = NewReader(store))
        {
            AssertImported(await ReadTailAsync(second), finished, later, lost, expectedSummary);
        }
    }

    [AvaloniaTheory, FreshApp]
    [InlineData(false, 40, false)]
    [InlineData(false, 39, false)]
    [InlineData(true, 1, false)]
    [InlineData(true, 40, false)]
    [InlineData(false, 40, true)]
    public async Task Tail_import_keeps_attributable_report_and_never_invents(bool finished, int later, bool lost) =>
        await RunImportAsync(TailLedger(finished, later, lost), finished, later, lost, ExpectedSummary);

    [AvaloniaTheory, FreshApp]
    [InlineData(40, "quote")]
    [InlineData(39, "quote")]
    [InlineData(40, "equal")]
    [InlineData(40, "lost")]
    public async Task Authored_diagnostic_text_is_recovered_unless_the_record_was_overwritten(int later, string variant)
    {
        var authored = variant == "equal"
            ? RestartText
            : "Summary of The operator observed: " + RestartText + " The export is still pending.";
        var lost = variant == "lost";
        var ledger = TailLedger(false, later, lost, authored, "Caller answered; waiting for delegate response");
        await RunImportAsync(ledger, finished: false, later, lost, authored);
    }
}
