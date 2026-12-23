using AwAUI;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Octopus.App.AgentGui.Live;
using Octopus.App.AgentGui;
using Octopus.App.Sidebar;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Sessions an agent delegated to are listed under it, next to its subagents and in the same row shape.</summary>
public sealed class SidebarNestedSessionsTests
{
    private static AwSessionRowItem Session(
        string id,
        string? parent = null,
        AwSessionActivity activity = AwSessionActivity.Idle,
        string projectId = "p1") =>
        new(id, projectId, "Title " + id, ProjectItemKind.Agent, AgentId: "claude", Activity: activity, ParentId: parent);

    private static AwSidebarState State(params AwSessionRowItem[] sessions)
    {
        var state = new AwSidebarState();
        state.SetProjects([new AwProjectChipItem("p1", "One", "/one"), new AwProjectChipItem("p2", "Two", "/two")], []);
        state.ActiveProjectId = "p1";
        state.SetProjectSessions("p1", sessions);
        return state;
    }

    private static string[] Ids(IEnumerable<AwSessionRowItem>? rows) => [.. (rows ?? []).Select(static r => r.Id)];

    [Fact]
    public void Delegated_sessions_nest_under_their_parent_with_running_ones_first()
    {
        var state = State(
            Session("lead"),
            Session("idle", "lead"),
            Session("busy", "lead", AwSessionActivity.Working),
            Session("grandchild", "idle"),
            Session("other"),
            Session("orphan", "closed-session"));

        var rows = state.GetFilteredSessions("p1");

        Assert.Equal(["lead", "other", "orphan"], Ids(rows));
        Assert.Equal(["busy", "idle"], Ids(rows[0].SpawnedChildren));
        Assert.Equal(["grandchild"], Ids(rows[0].SpawnedChildren![1].SpawnedChildren));
    }

    [Fact]
    public void Parent_links_that_form_a_loop_lose_no_session()
    {
        var rows = State(Session("a", "b"), Session("b", "a"), Session("self", "self")).GetFilteredSessions("p1");

        Assert.Equal(["self", "a"], Ids(rows));
        Assert.Equal(["b"], Ids(rows[1].SpawnedChildren));
    }

    [Fact]
    public void Status_filter_and_counts_treat_a_tree_as_one_session()
    {
        var state = State(
            Session("lead", activity: AwSessionActivity.Done),
            Session("child", "lead", AwSessionActivity.Waiting),
            Session("done", activity: AwSessionActivity.Done),
            Session("idle"));

        Assert.Equal(new AwSessionCounts(All: 3, Working: 1, Completed: 1, HasWaiting: true), state.CountSessions("p1"));
        state.SetStatusFilter(SessionStatusFilter.Working);
        Assert.Equal(["lead"], Ids(state.GetFilteredSessions("p1")));
        state.SetStatusFilter(SessionStatusFilter.Completed);
        Assert.Equal(["done"], Ids(state.GetFilteredSessions("p1")));
    }

    [Fact]
    public void Text_filter_lists_a_matching_child_on_its_own()
    {
        var state = State(Session("lead"), Session("child", "lead"));

        state.FilterQuery = "child";
        Assert.Equal(["child"], Ids(state.GetFilteredSessions("p1")));
        state.FilterQuery = "lead";
        Assert.Equal(["child"], Ids(Assert.Single(state.GetFilteredSessions("p1")).SpawnedChildren));
    }

    [Fact]
    public void Session_delegated_into_another_project_nests_with_the_name_of_where_it_runs()
    {
        var state = State(Session("lead"));
        state.SetProjectSessions("p2", [Session("far", "lead", projectId: "p2")]);

        var child = Assert.Single(Assert.Single(state.GetFilteredSessions("p1")).SpawnedChildren!);
        Assert.Equal("far", child.Id);
        Assert.Equal("p2", child.ProjectId);
        Assert.Equal("Two", child.HostBadge);
        Assert.Equal(["far"], Ids(state.GetFilteredSessions("p2")));
    }

    [Fact]
    public void Delegated_sessions_and_subagents_share_one_toggle_and_one_list()
    {
        using var session = AwTestApp.Fresh();
        var state = State(
            Session("lead") with
            {
                Subagents =
                [
                    new AwSubagentItem("sub-run", "research", "Audit files", "Reading README.md", AwSubagentStatus.Running),
                    new AwSubagentItem("sub-failed", "research", "Audit bots", "Failed", AwSubagentStatus.Failed),
                    new AwSubagentItem("sub-done", "research", "Audit shell", "Done", AwSubagentStatus.Done),
                ],
            },
            Session("child", "lead"),
            Session("only-subagents") with { Subagents = [new AwSubagentItem("sub-x", "x", "X", "", AwSubagentStatus.Running)] });
        using var mounted = session.MountNode(new AwProjectPanelView { State = state }, new Size(300, 600));

        // A session that delegated work opens by itself; one with nothing but subagents stays folded.
        var list = mounted.FindByAttribute("data-slot", "session-nested-list");
        Assert.NotNull(list);
        Assert.NotNull(mounted.FindByAttribute("data-session-row", "child"));
        Assert.Null(mounted.FindByAttribute("data-subagent", "sub-x"));

        // Same left edge and height for both kinds of nested row; failures are not folded away with the finished ones.
        var child = mounted.FindByAttribute("data-session-row", "child")!.GetBoundingRect();
        var failed = mounted.FindByAttribute("data-subagent", "sub-failed")!.GetBoundingRect();
        Assert.Equal(child.X, failed.X, 1.0);
        Assert.Equal(child.Width, failed.Width, 1.0);
        Assert.Equal(child.Height, failed.Height, 1.0);
        Assert.Null(mounted.FindByAttribute("data-subagent", "sub-done"));

        // The running subagent has a second line; its icon must not shift against the one-line rows.
        static float IconLeft(Element row) => row.ElementChildren[0].ElementChildren[0].GetBoundingRect().X;
        Assert.Equal(
            IconLeft(mounted.FindByAttribute("data-subagent", "sub-failed")!),
            IconLeft(mounted.FindByAttribute("data-subagent", "sub-run")!),
            0.5f);
        mounted.ClickAttribute("data-slot", "subagents-fold");
        session.PumpFrames(2);
        Assert.NotNull(mounted.FindByAttribute("data-subagent", "sub-done"));

        mounted.ClickAttribute("data-slot", "session-subagents-toggle");
        session.PumpFrames(2);
        Assert.Null(mounted.FindByAttribute("data-slot", "session-nested-list"));
        Assert.Null(mounted.FindByAttribute("data-session-row", "child"));
    }

    [Fact]
    public void Clicking_a_nested_session_activates_and_highlights_it()
    {
        using var session = AwTestApp.Fresh();
        var state = State(Session("lead"), Session("child", "lead"));
        state.ActiveSessionId = "lead";
        using var mounted = session.MountNode(new AwProjectPanelView { State = state }, new Size(300, 600));

        mounted.ClickAttribute("data-session-row", "child");
        session.PumpFrames(2);

        Assert.Equal("child", state.ActiveSessionId);
        Assert.Contains("selected", mounted.FindByAttribute("data-session-row", "child")!.GetAttribute("class"), StringComparison.Ordinal);
    }

    [Fact]
    public void Hover_buttons_sit_beside_the_toggle_not_over_it()
    {
        using var session = AwTestApp.Fresh();
        var state = State(Session("lead"), Session("child", "lead"));
        using var mounted = session.MountNode(new AwProjectPanelView { State = state }, new Size(260, 600));

        // The first match is the lead row's: it comes before its children.
        var toggle = mounted.FindByAttribute("data-slot", "session-subagents-toggle")!.GetBoundingRect();
        var popout = mounted.FindByAttribute("data-slot", "session-row-popout")!.GetBoundingRect();
        var close = mounted.FindByAttribute("data-slot", "session-row-close")!.GetBoundingRect();
        Assert.Equal(toggle.Y + (toggle.Height / 2), close.Y + (close.Height / 2), 2.0);
        Assert.True(popout.X < close.X);
        Assert.True(close.X + close.Width <= toggle.X, $"close ends at {close.X + close.Width}, toggle starts at {toggle.X}");
    }

    [Fact]
    public void Toggle_count_leaves_failures_out_like_the_finished_fold()
    {
        using var session = AwTestApp.Fresh();
        var state = State(
            Session("lead") with
            {
                Subagents =
                [
                    new AwSubagentItem("s1", "t", "One", "", AwSubagentStatus.Done),
                    new AwSubagentItem("s2", "t", "Two", "", AwSubagentStatus.Failed),
                ],
            },
            Session("ok", "lead"),
            Session("broken", "lead", AwSessionActivity.Error));
        using var mounted = session.MountNode(new AwProjectPanelView { State = state }, new Size(260, 600));

        Assert.Contains("2/4", mounted.FindByAttribute("data-slot", "session-subagents-toggle")!.TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public void Completed_filter_keeps_sessions_already_viewed_and_puts_the_latest_first()
    {
        var early = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var state = State(
            Session("old") with { CompletedAt = early },
            Session("lead"),
            Session("child", "lead") with { CompletedAt = early.AddHours(1) },
            Session("never"));

        state.SetStatusFilter(SessionStatusFilter.Completed);

        var rows = state.GetFilteredSessions("p1");
        Assert.Equal(["lead", "old"], Ids(rows));
        Assert.All(rows, static r => Assert.False(r.CanReorder));
    }

    [Fact]
    public void Working_filter_puts_sessions_waiting_for_the_user_first()
    {
        var state = State(
            Session("busy", activity: AwSessionActivity.Working),
            Session("lead"),
            Session("asking", "lead", AwSessionActivity.Waiting));

        state.SetStatusFilter(SessionStatusFilter.Working);

        Assert.Equal(["lead", "busy"], Ids(state.GetFilteredSessions("p1")));
    }

    [Fact]
    public void Worktree_of_a_nested_delegate_gets_no_empty_group_and_unknown_worktrees_lose_no_session()
    {
        using var session = AwTestApp.Fresh();
        var state = State(
            Session("lead"),
            Session("child", "lead") with { WorkspaceId = "ws-delegated" },
            Session("stray") with { WorkspaceId = "ws-removed" });
        state.SetProjectWorkspaces("p1",
        [
            new AwWorkspaceGroupItem("default:p1", "Default", IsDefault: true),
            new AwWorkspaceGroupItem("ws-delegated", "collab/agy", IsDefault: false, IsDelegated: true),
            new AwWorkspaceGroupItem("ws-own", "feature", IsDefault: false),
        ]);
        using var mounted = session.MountNode(new AwProjectPanelView { State = state }, new Size(300, 600));

        Assert.Null(mounted.FindByAttribute("data-workspace-group", "ws-delegated"));
        Assert.NotNull(mounted.FindByAttribute("data-workspace-group", "ws-own"));
        Assert.NotNull(mounted.FindByAttribute("data-session-row", "child"));
        Assert.NotNull(mounted.FindByAttribute("data-session-row", "stray"));
    }

    [Fact]
    public void Closing_the_subagent_panel_folds_what_was_opened_and_keeps_delegates_in_view()
    {
        var state = State(Session("lead"), Session("child", "lead"), Session("solo"), Session("lead2"), Session("child2", "lead2"));
        state.ToggleSubagentsExpanded("solo");
        state.ToggleSubagentsExpanded("lead2");

        state.CollapseOpenedSubagents();

        Assert.True(state.AreSubagentsExpanded("lead"));
        Assert.False(state.AreSubagentsExpanded("solo"));
        Assert.False(state.AreSubagentsExpanded("lead2"));
    }

    [Fact]
    public async Task Runtime_nests_delegated_sessions_and_side_quests_but_not_forks()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await LiveRuntimeTestHost.StartAsync(
            ct,
            static services => services.Replace(ServiceDescriptor.Singleton<IAwAgentTransportFactory>(new InMemoryTransportFactory())));
        await host.AddGitProjectAsync("delegation", ct);
        var runtime = host.Runtime;
        var project = runtime.ProjectService.Current!;
        var lead = runtime.OpenAgentTab("claude")!;
        var leadItem = runtime.ProjectService.FindItem(lead.Id)!;
        var leadState = runtime.FindAgentSession(lead.Id)!.State;

        // What the collab bus does for delegate_task.
        runtime.ProjectService.AddItem(
            project,
            new ProjectItem { Id = "delegate", Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "1+1=?", ParentItemId = lead.Id },
            activate: false);
        var fork = runtime.ForkAgentSession(project, leadItem, leadState)!;
        var sideQuest = runtime.ForkAgentSession(
            project,
            leadItem,
            leadState,
            initialQuote: new AwQuoteChip("q", "assistant", "excerpt", null))!;

        var rows = runtime.SidebarState.GetFilteredSessions(project.Id);
        Assert.Equal([lead.Id, fork.Id], Ids(rows).Order(StringComparer.Ordinal).OrderBy(id => id != lead.Id));
        Assert.Equal(
            new[] { "delegate", sideQuest.Id }.Order(StringComparer.Ordinal),
            Ids(rows.Single(r => r.Id == lead.Id).SpawnedChildren).Order(StringComparer.Ordinal));
    }

    private sealed class InMemoryTransportFactory : IAwAgentTransportFactory
    {
        public IAwAgentTransport Create(string agentId) => new LiveAcpSessionTests.InMemoryFakeAgentTransport();
    }
}
