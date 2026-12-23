using System.Text.Json;
using AwAUI;
using Octopus.Acp.Dialects;
using Octopus.Acp.Protocol;
using Octopus.Agents.Subagents;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>What an agent session reports about its subagents, down to the activity tray (ported from the Avalonia tests).</summary>
public sealed class SubagentTrackingTests
{
    private static readonly AcpDialectRegistry Dialects = new();

    [Fact]
    public void Child_session_events_become_steps_and_never_reach_the_parent_conversation()
    {
        var (state, bridge) = Start("opencode", "ses_parent");
        using var _ = bridge;
        var epoch = bridge.BeginUserTurn("probe");

        // Real OpenCode frames: pending with empty input, in progress, then a completion that lost every subagent trait.
        bridge.EnqueueEvent(Frame("opencode", """{ "toolCallId": "task-1", "title": "task", "kind": "think", "status": "pending", "rawInput": {} }"""));
        bridge.EnqueueEvent(Frame("opencode", """{ "toolCallId": "task-1", "title": "task", "kind": "think", "status": "in_progress", "rawInput": { "subagent_type": "explore", "description": "list files probe", "prompt": "List files" } }"""));
        bridge.EnqueueEvent(Frame("opencode", """{ "toolCallId": "child-bash-1", "title": "ls -la", "kind": "execute", "status": "completed", "rawInput": { "command": "ls -la" } }""") with { SessionId = "ses_child" });
        bridge.EnqueueEvent(new AcpTextDeltaEvent("assistant", "child secret", "m-child") { SessionId = "ses_child" });
        var running = Assert.Single(state.ActivityTray.Subagents);
        Assert.True(running.IsRunning);
        Assert.Equal("child secret", running.Summary);
        bridge.EnqueueEvent(Frame("opencode", """
            {
              "toolCallId": "task-1", "title": "list files probe", "status": "completed",
              "rawOutput": { "output": "3 files", "metadata": { "sessionId": "ses_child", "agent": "explore" } },
              "content": [{ "type": "content", "content": { "type": "text", "text": "3 files" } }]
            }
            """));
        bridge.EnqueueEvent(new AcpTextDeltaEvent("assistant", "parent summary", "m-parent"));
        bridge.EndUserTurn(epoch, new AcpPromptResult { StopReason = "end_turn" });

        var item = Assert.Single(state.ActivityTray.Subagents);
        Assert.True(item.IsDone);
        Assert.Equal("explore", item.AgentType);
        Assert.Equal("list files probe", item.DisplayTitle);
        Assert.Equal("List files", item.Prompt);
        Assert.Contains("3 files", item.Summary, StringComparison.Ordinal);
        Assert.Equal("child-bash-1", Assert.Single(item.Steps).Id);

        var parentTurns = state.Messages.Where(static m => m.Kind == AwTimelineItemKind.Assistant).ToList();
        Assert.Empty(parentTurns.SelectMany(static t => t.ToolCalls));
        var parentText = string.Concat(parentTurns.Select(static t => t.MarkdownText));
        Assert.Contains("parent summary", parentText, StringComparison.Ordinal);
        Assert.DoesNotContain("child secret", parentText, StringComparison.Ordinal);
        Assert.Empty(state.ActivityTray.BackgroundShells);
    }

    [Fact]
    public async Task Antigravity_subagents_outlive_their_launch_and_follow_their_transcripts()
    {
        var ct = TestContext.Current.CancellationToken;
        var dataDir = Directory.CreateTempSubdirectory("octopus-agy-sub-").FullName;
        try
        {
            var state = new AwAgentGuiTabState { AgentId = "agy" };
            using var bridge = new AwAgentTurnBridge(state);
            bridge.Subagents.AntigravityDataDir = dataDir;
            bridge.BeginSession(1);
            bridge.ApplySessionStart(new AcpSessionStartResult { SessionId = "agy-parent" });
            bridge.BeginUserTurn("Continue");
            bridge.EnqueueEvent(Frame("antigravity", """{ "toolCallId": "c1", "name": "invoke_subagent", "title": "Run invoke_subagent", "status": "completed", "rawInput": { "TypeName": "self", "Role": "Bridge Engineer", "Workspace": "share" } }"""));
            bridge.EnqueueEvent(Frame("antigravity", """{ "toolCallId": "c2", "name": "invoke_subagent", "title": "Run invoke_subagent", "status": "completed", "rawInput": { "TypeName": "research", "Role": "UI Engineer", "Model": "flash_lite" } }"""));

            // The launch completes at once; the subagents are only starting, and are no background terminals.
            var tray = state.ActivityTray;
            Assert.Equal(["Bridge Engineer", "UI Engineer"], tray.Subagents.Select(static s => s.DisplayTitle));
            Assert.All(tray.Subagents, static s => Assert.True(s.IsRunning));
            Assert.Equal("share", tray.Subagents[0].WorktreeIsolation);
            Assert.Equal("flash_lite", tray.Subagents[1].Model);
            Assert.Empty(tray.BackgroundShells);
            Assert.Empty(state.Messages.SelectMany(static m => m.ToolCalls));

            var parent = CreateTranscript("agy-parent", dataDir);
            var first = CreateTranscript("agy-child-1", dataDir);
            var second = CreateTranscript("agy-child-2", dataDir);
            await File.WriteAllLinesAsync(parent, [Spawned("agy-child-1", first), Spawned("agy-child-2", second)], ct);
            await File.WriteAllLinesAsync(
                first,
                [
                    """{"type":"PLANNER_RESPONSE","status":"DONE","tool_calls":[{"name":"read_file","args":{"Path":"\"/repo/Host.cs\""}},{"name":"run_command","args":{"CommandLine":"\"dotnet test\"","toolSummary":"\"Run the tests\""}}],"content":""}""",
                    """{"type":"GENERIC","status":"DONE","content":"ok"}""",
                ],
                ct);
            await bridge.Subagents.PollAsync(finalizeMissing: false);

            Assert.Equal("agy-child-1", tray.Subagents[0].ConversationId);
            Assert.Equal(first, tray.Subagents[0].TranscriptPath);
            Assert.Equal([false, true], tray.Subagents[0].Steps.Select(static s => s.IsRunning));
            Assert.Contains("Run the tests", tray.Subagents[0].LastAction, StringComparison.Ordinal);

            await File.AppendAllLinesAsync(
                parent,
                [Generic("SYSTEM_MESSAGE", "<SYSTEM_MESSAGE>\n[Message] timestamp=2026-11-24T09:33:37Z sender=agy-child-1 priority=MESSAGE_PRIORITY_HIGH content=60/60 tests passed.\n</SYSTEM_MESSAGE>")],
                ct);
            await bridge.Subagents.PollAsync(finalizeMissing: false);
            Assert.True(tray.Subagents[0].IsDone);
            Assert.Contains("60/60 tests passed", tray.Subagents[0].Summary, StringComparison.Ordinal);
            Assert.All(tray.Subagents[0].Steps, static s => Assert.False(s.IsRunning));

            bridge.EnqueueEvent(Frame("antigravity", """{ "toolCallId": "k", "name": "manage_subagents", "status": "completed", "rawInput": { "Action": "kill", "ConversationIds": ["agy-child-2"] } }"""));
            Assert.True(tray.Subagents[1].IsInterrupted);
        }
        finally
        {
            Directory.Delete(dataDir, recursive: true);
        }
    }

    [Fact]
    public void Stop_settles_only_that_subagent_and_a_new_turn_clears_finished_ones()
    {
        var (state, bridge) = Start("claude", "root");
        using var _ = bridge;
        var epoch = bridge.BeginUserTurn("go");
        bridge.EnqueueEvent(Launch("a"));
        bridge.EnqueueEvent(Launch("b"));
        bridge.StopSubagent("a");
        Assert.True(state.ActivityTray.Subagents[0].IsInterrupted);
        Assert.True(state.ActivityTray.Subagents[1].IsRunning);

        bridge.EndUserTurn(epoch, new AcpPromptResult { StopReason = "end_turn" });
        bridge.StopSubagent("b");
        bridge.BeginUserTurn("again");
        Assert.Empty(state.ActivityTray.Subagents);

        static AcpToolCallEvent Launch(string id) => Frame("claude", $$"""
            { "toolCallId": "{{id}}", "title": "Task", "kind": "think", "status": "in_progress", "_meta": { "claudeCode": { "toolName": "Task" } },
              "rawInput": { "subagent_type": "Explore", "description": "job {{id}}", "prompt": "do {{id}}" } }
            """);
    }

    [Fact]
    public void Tray_row_opens_the_inspector_instead_of_an_inline_card()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwAgentGuiTabState { AgentId = "claude" };
        state.ActivityTray.IsExpanded = true;
        var now = DateTimeOffset.UtcNow;
        state.ActivityTray.Subagents.Add(new AwSubagentActivityItem("s1", "Explore", "claude", now) { Description = "Scan routes", LastAction = "Read Program.cs" });
        state.ActivityTray.Subagents.Add(new AwSubagentActivityItem("s2", "Plan", "claude", now) { State = SubagentState.Done, EndedAt = now });
        var opened = new List<string>();
        var view = new AwAgentGuiTabView { State = state, OnSelectSubagent = s => opened.Add(s.Id), OnStopSubagent = static _ => { } };
        using var mounted = session.MountNode(view, new Size(900, 700));
        session.PumpFrames(2);

        mounted.ClickAttribute("data-slot", "activity-subagent-details");
        session.PumpFrames(2);
        mounted.ClickAttribute("data-slot", "activity-subagent-row");
        session.PumpFrames(2);

        Assert.Equal(["s1", "s1"], opened);
        Assert.Equal("s1", state.SelectedSubagentId);
        Assert.Null(mounted.FindByAttribute("data-slot", "subagent-inspector-drawer"));
        Assert.NotNull(mounted.FindByAttribute("data-slot", "activity-subagent-stop"));
        Assert.Contains("1/2", state.ActivityTray.SummaryText, StringComparison.Ordinal);
    }

    private static (AwAgentGuiTabState State, AwAgentTurnBridge Bridge) Start(string agentId, string sessionId)
    {
        var state = new AwAgentGuiTabState { AgentId = agentId };
        var bridge = new AwAgentTurnBridge(state);
        bridge.BeginSession(1);
        bridge.ApplySessionStart(new AcpSessionStartResult { SessionId = sessionId });
        return (state, bridge);
    }

    private static AcpToolCallEvent Frame(string dialect, string json)
    {
        using var doc = JsonDocument.Parse(json);
        return new AcpToolCallEvent(AcpProtocolParser.ParseToolCallUpdate(doc.RootElement, Dialects.Resolve(dialect)));
    }

    private static string CreateTranscript(string conversationId, string dataDir)
    {
        var path = AgySubagentTranscript.TranscriptPathFor(conversationId, dataDir);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    private static string Spawned(string conversationId, string transcript) => Generic(
        "GENERIC",
        $"Created the following subagent:\n{{\n  \"conversationId\": \"{conversationId}\",\n  \"logAbsoluteUri\": \"{new Uri(transcript).AbsoluteUri}\"\n}}");

    private static string Generic(string type, string content) => JsonSerializer.Serialize(new { type, status = "DONE", content });
}
