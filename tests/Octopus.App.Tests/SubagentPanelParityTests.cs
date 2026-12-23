using AwAUI;
using Octopus.Agents.Subagents;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Explorer;
using Xunit;

namespace Octopus.App.Tests;

public sealed class SubagentPanelParityTests
{
    [Fact]
    public async Task Panel_tails_the_transcript_and_replaces_the_snapshot_with_it()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "octopus-sa-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var transcript = Path.Combine(tempDir, "agent-sub1.jsonl");
            await File.WriteAllTextAsync(
                transcript,
                """
                {"type":"user","message":{"role":"user","content":"Audit the auth middleware"}}
                {"type":"assistant","message":{"role":"assistant","content":[{"type":"thinking","thinking":"Inspecting auth files"},{"type":"tool_use","id":"tu-1","name":"Read","input":{"file_path":"src/Auth.cs"}}]}}
                {"type":"user","message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"tu-1","content":"public class Auth {}"}]}}
                {"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"Auth middleware looks solid."}]}}
                """.Trim() + "\n",
                TestContext.Current.CancellationToken);

            var target = new AwSubagentPanelTarget("item-1", "sub1")
            {
                AgentType = "Explore",
                Title = "Audit auth",
                WorkingDirectory = tempDir,
                TranscriptPath = transcript,
            };
            var state = new AwSubagentPanelState();
            state.Show(target);
            Assert.Empty(state.Messages); // Nothing is read while the panel is not on screen.

            state.Activate(this);
            await state.PendingRead;
            Assert.Equal(2, state.Messages.Count);
            Assert.Equal("Audit the auth middleware", state.Messages[0].Text);
            var turn = state.Messages[1];
            Assert.True(turn.IsStreaming);
            Assert.Contains("Inspecting auth files", turn.ThinkingText, StringComparison.Ordinal);
            var tool = Assert.Single(turn.ToolCalls);
            Assert.Equal("Auth.cs", tool.Title);
            Assert.False(tool.IsRunning);
            Assert.Contains("public class Auth", tool.TerminalOutput, StringComparison.Ordinal);
            Assert.Equal("Auth middleware looks solid.", state.CopyableConclusion);

            // A new line lands in the same turn, without a second copy of what was there.
            await File.AppendAllTextAsync(
                transcript,
                """{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"Added follow-up recommendation."}]}}""" + "\n",
                TestContext.Current.CancellationToken);
            state.Show(target with { State = SubagentState.Done });
            await state.PendingRead;
            Assert.Equal(2, state.Messages.Count);
            Assert.Same(turn, state.Messages[1]);
            Assert.Single(turn.ToolCalls);
            Assert.EndsWith("Added follow-up recommendation.", turn.MarkdownText, StringComparison.Ordinal);
            Assert.EndsWith("Added follow-up recommendation.", state.CopyableConclusion, StringComparison.Ordinal);
            Assert.False(turn.IsStreaming);

            state.Deactivate(this);
            Assert.Empty(state.Messages);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void Panel_shows_prompt_steps_and_answer_of_a_session_subagent_and_follows_it()
    {
        var state = new AwSubagentPanelState();
        state.Activate(this);
        var target = new AwSubagentPanelTarget("item-1", "sub1")
        {
            AgentType = "explore",
            Title = "List files",
            Prompt = "List every file under src",
            Steps = [new AwSubagentStep("s1", "Bash", "ls -la", "execute")],
        };
        state.Show(target);

        Assert.Equal("List every file under src", state.Messages[0].Text);
        var turn = state.Messages[1];
        Assert.True(turn.IsStreaming);
        Assert.True(Assert.Single(turn.ToolCalls).IsRunning);

        state.Show(target with
        {
            State = SubagentState.Done,
            Steps = [new AwSubagentStep("s1", "Bash", "ls -la", "execute", "completed"), new AwSubagentStep("s2", "Read", "a.cs", "read", "completed")],
            Summary = "3 files",
        });
        Assert.Same(turn, state.Messages[1]);
        Assert.Equal(["ls -la", "a.cs"], turn.ToolCalls.Select(static t => t.Title));
        Assert.All(turn.ToolCalls, static t => Assert.False(t.IsRunning));
        Assert.Equal("3 files", turn.MarkdownText);
        Assert.False(turn.IsStreaming);
        Assert.Equal("3 files", state.CopyableConclusion);
    }

    [Fact]
    public void Panel_switches_siblings_stops_copies_the_conclusion_and_closes()
    {
        using var session = AwTestApp.Fresh();
        string? selectedSibling = null;
        string? copiedText = null;
        string? stopped = null;
        var closed = 0;

        var state = new AwSubagentPanelState
        {
            OnSelectSibling = (_, id) => selectedSibling = id,
            OnStop = (_, id) => stopped = id,
            OnCopyText = text => copiedText = text,
            OnClosed = () => closed++,
        };
        state.Show(new AwSubagentPanelTarget("item-1", "sub-a")
        {
            AgentType = "Explore",
            Title = "First helper",
            WorkingDirectory = "/tmp",
            ElapsedText = "8s",
            ToolsText = "3 tools",
            Model = "haiku",
            Summary = "All checks green.",
            CanStop = true,
            Siblings =
            [
                new AwSubagentSiblingRow("sub-a", "Explore", "First helper", SubagentState.Running, "8s", true),
                new AwSubagentSiblingRow("sub-b", "Plan", "Second helper", SubagentState.Running, "3s", false),
            ],
        });

        using var h = session.MountNode(new AwSubagentPanelView { State = state }, new Size(340, 520));
        session.PumpFrames(2);
        Assert.NotNull(h.FindByAttribute("data-slot", "subagent-panel-view"));
        Assert.NotNull(h.FindByAttribute("data-slot", "agent-timeline-view"));
        Assert.Null(h.FindByAttribute("data-slot", "subagent-switcher-menu"));

        h.ClickAttribute("data-action", "subagent-switcher-toggle");
        session.PumpFrames(2);
        Assert.NotNull(h.FindByAttribute("data-slot", "subagent-switcher-menu"));
        h.ClickAttribute("data-subagent-sibling", "sub-b");
        Assert.Equal("sub-b", selectedSibling);

        h.ClickAttribute("data-action", "subagent-stop");
        Assert.Equal("sub-a", stopped);

        h.ClickAttribute("data-action", "subagent-copy-conclusion");
        Assert.Equal("All checks green.", copiedText);

        h.ClickAttribute("data-action", "subagent-panel-close");
        Assert.Equal(1, closed);
        Assert.False(state.HasTarget);
    }

    [Fact]
    public async Task Runtime_opens_right_panel_subagent_inspector_for_hook_subagent_and_restores_tab_on_close()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await LiveRuntimeTestHost.StartAsync(ct);

        var projectDir = await host.AddGitProjectAsync("subagent-panel-repo", ct);
        var pane = host.Runtime.OpenTerminalTab(projectDir);
        Assert.NotNull(pane);

        var subagentService = AwAppHost.Get<ISubagentService>();
        subagentService.ReportExternal(
            pane!.Id,
            [
                SubagentRun.CreateExternal("hook-1", "Explore", "Scan routes", SubagentState.Running, DateTimeOffset.Now.AddSeconds(-5), toolCount: 2, lastAction: "Read Program.cs"),
                SubagentRun.CreateExternal("hook-2", "Plan", "Draft plan", SubagentState.Done, DateTimeOffset.Now.AddSeconds(-15), DateTimeOffset.Now.AddSeconds(-2), toolCount: 4, lastAction: "Finished plan"),
            ]);

        host.Runtime.ExplorerState.SelectBuiltInTab(AwExplorerTabKind.Git);
        Assert.True(host.Runtime.OpenSubagentInspector(pane.Id, "hook-1"));
        Assert.True(host.Runtime.LayoutState.ShowSecondarySidebar);
        Assert.Equal(AwExplorerTabKind.Subagent, host.Runtime.ExplorerState.ActiveTab);
        Assert.Equal("Scan routes", host.Runtime.ExplorerState.Subagent.DisplayTitle);
        Assert.Equal(2, host.Runtime.ExplorerState.Subagent.Siblings.Count);

        // Switch to sibling via state action.
        host.Runtime.ExplorerState.Subagent.SelectSibling("hook-2");
        Assert.Equal("hook-2", host.Runtime.ExplorerState.Subagent.SubagentId);
        Assert.Equal("Draft plan", host.Runtime.ExplorerState.Subagent.DisplayTitle);
        Assert.Equal(SubagentState.Done, host.Runtime.ExplorerState.Subagent.State);

        // Closing the subagent inspector restores the previous Explorer tab (Git).
        host.Runtime.ExplorerState.Subagent.Close();
        Assert.False(host.Runtime.ExplorerState.Subagent.HasTarget);
        Assert.Equal(AwExplorerTabKind.Git, host.Runtime.ExplorerState.ActiveTab);
    }
}
