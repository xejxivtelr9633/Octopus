using AwAUI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp.Protocol;
using Octopus.Agents.Sessions;
using Octopus.Agents.Signals;
using Octopus.App.AgentGui.Live;
using Octopus.App.Explorer;
using Octopus.App.Sidebar;
using Octopus.Plugins.Security;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Entry points that were drawn but did nothing: each test drives one from the click or runtime call to its effect.</summary>
public sealed class RestoredEntryPointsTests
{
    [Fact]
    public async Task Sidebar_lists_live_subagents_and_a_click_selects_the_subagent_in_its_session()
    {
        var ct = TestContext.Current.CancellationToken;
        var factory = new FakeTransportFactory();
        using var host = await StartAsync(factory, ct);
        var project = await host.AddGitProjectAsync("subagents", ct);
        var pane = host.Runtime.OpenAgentTab("claude", project);
        Assert.NotNull(pane);
        var controller = await ConnectAsync(host, pane.Id, ct);

        factory.Last.Emit(new AcpSubagentUpdatedEvent(new AcpSubagentUpdate { ChildSessionId = "child-1", Title = "Explore", State = "running" }));
        var row = WaitForRow(host, pane.Id, static r => r.Subagents is [{ Status: AwSubagentStatus.Running }]);
        Assert.Equal("Explore", row.Subagents?[0].Title);

        host.Runtime.SidebarState.ToggleSubagentsExpanded(pane.Id);
        using var session = AwTestApp.Fresh();
        using var mounted = session.MountNode(new AwItemRowView { Item = row, State = host.Runtime.SidebarState }, new Size(260, 160));
        mounted.ClickAttribute("data-subagent", "child-1");
        Assert.Equal("child-1", controller.State.SelectedSubagentId);

        // A cancelled turn reports no end for its subagents; the row must not keep claiming they run.
        controller.Bridge.CancelUserTurn(0);
        _ = WaitForRow(host, pane.Id, static r => r.Subagents is [{ Status: AwSubagentStatus.Interrupted }]);
    }

    [Fact]
    public async Task History_scope_and_load_more_fetch_from_the_agent()
    {
        var ct = TestContext.Current.CancellationToken;
        var factory = new FakeTransportFactory();
        using var host = await StartAsync(factory, ct);
        var project = await host.AddGitProjectAsync("history", ct);
        var other = Path.Combine(host.Root, "elsewhere");
        var pane = host.Runtime.OpenAgentTab("claude", project);
        Assert.NotNull(pane);
        var state = (await ConnectAsync(host, pane.Id, ct)).State;
        var requests = new List<(string? Folder, string? Cursor)>();
        factory.Last.OnListSessions = (folder, cursor) =>
        {
            requests.Add((folder, cursor));
            return (folder, cursor) switch
            {
                (null, null) => Page("p2", ("here", project), ("there", other)),
                (null, "p2") => Page(null, ("older", other), ("here", project)),
                _ => Page(null, ("here", project)),
            };
        };

        await host.Runtime.RefreshAgentSessionHistoryAsync(pane.Id, ct);
        Assert.Equal(["here"], Ids());
        Assert.False(state.HasMoreHistory);
        Assert.Equal((project, null), requests[^1]);

        state.HistoryScope = "all";
        await host.Runtime.RefreshAgentSessionHistoryAsync(pane.Id, ct);
        Assert.Equal(["here", "there"], Ids().Order());
        Assert.True(state.HasMoreHistory);

        await host.Runtime.LoadMoreAgentSessionHistoryAsync(pane.Id, ct);
        Assert.Equal(["here", "older", "there"], Ids().Order());
        Assert.False(state.HasMoreHistory);
        Assert.False(state.IsLoadingMoreHistory);

        state.HistoryScope = "project";
        await host.Runtime.RefreshAgentSessionHistoryAsync(pane.Id, ct);
        Assert.Equal(["here"], Ids());

        IEnumerable<string> Ids() => state.SessionHistoryEntries.Select(static e => e.SessionId);
    }

    [Fact]
    public async Task Logout_is_offered_only_when_supported_and_leaves_the_tab_signed_out()
    {
        var ct = TestContext.Current.CancellationToken;
        var factory = new FakeTransportFactory();
        using var host = await StartAsync(factory, ct);
        var project = await host.AddGitProjectAsync("logout", ct);
        var plain = host.Runtime.OpenAgentTab("claude", project);
        Assert.NotNull(plain);
        Assert.False((await ConnectAsync(host, plain.Id, ct)).State.CanLogout);

        factory.Initialized = new AcpInitializeResult
        {
            AgentCapabilities = new AcpAgentCapabilities { AuthCapabilities = new AcpAuthCapabilities { Logout = true } },
        };
        var pane = host.Runtime.OpenAgentTab("claude", project);
        Assert.NotNull(pane);
        var controller = await ConnectAsync(host, pane.Id, ct);
        Assert.True(controller.State.CanLogout);
        var transport = factory.Last;

        await controller.LogoutAsync(ct);

        Assert.Equal(1, transport.LogoutCalledCount);
        Assert.False(controller.IsConnected);
        Assert.True(controller.State.IsAuthRequired);
        Assert.False(controller.State.CanLogout);
    }

    [Fact]
    public async Task File_tree_diff_opens_the_working_tree_change()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await StartAsync(new FakeTransportFactory(), ct);
        _ = await host.AddGitProjectAsync("diff", ct);
        // Git reports the resolved folder, which differs from the opened one when the temp folder is a link.
        var file = Path.Combine(Assert.Single(host.Runtime.ExplorerState.GitRepositories).RootPath, "README.md");
        var node = new AwFileTreeNode(file, "README.md", "README.md", isDirectory: false);
        Assert.Null(await host.Runtime.OpenFileNodeDiffAsync(node, ct));

        await File.WriteAllTextAsync(file, "# Changed\n", ct);

        Assert.NotNull(await host.Runtime.OpenFileNodeDiffAsync(node, ct));
    }

    [Fact]
    public async Task Git_branch_graph_and_amend_prefill_load_from_repository()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await StartAsync(new FakeTransportFactory(), ct);
        _ = await host.AddGitProjectAsync("git-graph", ct);
        var repo = Assert.Single(host.Runtime.ExplorerState.GitRepositories);

        repo.IsBranchGraphVisible = true;
        await host.Runtime.ToggleGitBranchGraphAsync(repo, ct);
        Assert.NotEmpty(repo.BranchGraphCommits);
        Assert.Contains(repo.BranchGraphCommits, static c => c.Subject == "Initial commit");
        Assert.False(string.IsNullOrWhiteSpace(repo.BranchGraphSummary));
        Assert.DoesNotContain("{0}", repo.BranchGraphSummary!, StringComparison.Ordinal);

        repo.CommitMessage = string.Empty;
        repo.IsAmendCommit = true;
        await host.Runtime.ToggleGitAmendAsync(repo, isAmend: true, ct);
        Assert.Equal("Initial commit", repo.CommitMessage.Trim());
    }

    [Fact]
    public void Fetch_back_button_is_shown_only_when_something_handles_it()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwExplorerPanelState { IsWorktreeWorkspace = true, WorkspaceBranchBanner = "feature/x" };
        using (var mounted = session.MountNode(new AwExplorerPanelView { State = state }, new Size(340, 600)))
        {
            Assert.Null(mounted.FindByAttribute("data-action", "explorer-fetch-back"));
        }

        var clicks = 0;
        using var handled = session.MountNode(new AwExplorerPanelView { State = state, OnFetchBackWorkspace = () => clicks++ }, new Size(340, 600));
        handled.ClickAttribute("data-action", "explorer-fetch-back");
        Assert.Equal(1, clicks);
    }

    private static Task<LiveRuntimeTestHost> StartAsync(FakeTransportFactory factory, CancellationToken cancellationToken) =>
        LiveRuntimeTestHost.StartAsync(
            cancellationToken,
            services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAwAgentTransportFactory>(factory));
                // CLAUDE_CONFIG_DIR and friends would point the real reader at the transcripts of whoever runs the tests.
                services.Replace(ServiceDescriptor.Singleton<IAgentSessionService>(static sp =>
                    new AgentSessionService(sp.GetRequiredService<IAgentAccountDiscovery>(), [], [], sp.GetRequiredService<UserHome>().Path)));
            });

    private static async Task<AwAcpSessionController> ConnectAsync(LiveRuntimeTestHost host, string itemId, CancellationToken cancellationToken)
    {
        var controller = host.Runtime.FindAgentSession(itemId);
        Assert.NotNull(controller);
        await controller.EnsureStartedAsync(cancellationToken: cancellationToken);
        Assert.True(controller.IsConnected);
        return controller;
    }

    private static AwSessionRowItem WaitForRow(LiveRuntimeTestHost host, string itemId, Predicate<AwSessionRowItem> ready)
    {
        AwSessionRowItem? row = null;
        Assert.True(SpinWait.SpinUntil(
            () =>
            {
                row = host.Runtime.ProjectService.Projects
                    .SelectMany(p => host.Runtime.SidebarState.GetFilteredSessions(p.Id))
                    .FirstOrDefault(s => s.Id == itemId);
                return row is not null && ready(row);
            },
            TimeSpan.FromSeconds(5)));
        return row ?? throw new InvalidOperationException("The session row is gone.");
    }

    private static AcpSessionListResult Page(string? nextCursor, params (string Id, string Folder)[] sessions) => new()
    {
        Sessions = [.. sessions.Select(static s => new AcpSessionInfo { SessionId = s.Id, Cwd = s.Folder, Title = s.Id })],
        NextCursor = nextCursor,
    };

    private sealed class FakeTransportFactory : IAwAgentTransportFactory
    {
        private LiveAcpSessionTests.InMemoryFakeAgentTransport? _last;

        public AcpInitializeResult? Initialized { get; set; }

        public LiveAcpSessionTests.InMemoryFakeAgentTransport Last => _last ?? throw new InvalidOperationException("No agent was started.");

        public IAwAgentTransport Create(string agentId) =>
            _last = new LiveAcpSessionTests.InMemoryFakeAgentTransport { Initialized = Initialized };
    }
}
