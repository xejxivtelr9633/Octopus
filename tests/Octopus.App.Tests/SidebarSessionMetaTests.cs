using AwAUI;
using Octopus.App.Sidebar;
using Octopus.Core.Projects;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>The second line of session rows and worktree headers, the model, and the isolation and peer badges.</summary>
public sealed class SidebarSessionMetaTests
{
    private static readonly Project Local = new() { Id = "p1", Path = "/one", Name = "One" };

    private static AwSessionRowContext Context(params (Project Project, ProjectItem Item)[] sessions) => new(
        LocalDeviceId: "dev-mac",
        LocalDeviceName: "MacBook",
        HostName: static id => id == "dev-cloud" ? "HK Cloud" : "Studio",
        IsCloudHost: static id => id == "dev-cloud",
        FindSession: id => sessions.Where(s => s.Item.Id == id).Select(static s => ((Project, ProjectItem)?)s).FirstOrDefault(),
        FindAgent: static _ => null,
        Language: "en-US");

    private static ProjectItem Item(string id = "s1") => new() { Id = id, Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Task " + id };

    private static AwSessionRowItem Describe(Project project, ProjectItem item, ProjectWorkspace? workspace, AwSessionRowContext? context = null) =>
        AwSessionRowMeta.Describe(
            new AwSessionRowItem(item.Id, project.Id, item.DisplayTitle, item.Kind, item.AgentId, workspace?.Id),
            project,
            item,
            workspace,
            context ?? Context());

    private static ProjectWorkspace Workspace() => new() { Id = "w1", Name = "collab/agy-8097", Branch = "collab/agy-8097", Path = "/wt/agy-8097" };

    [Fact]
    public void Plain_local_session_has_no_second_line()
    {
        var row = Describe(Local, Item(), workspace: null);

        Assert.Null(row.HostBadge);
        Assert.Null(row.BranchLabel);
        Assert.Null(row.OriginText);
        Assert.Null(row.SyncStatusText);
        Assert.Equal("/one", row.TipDetails);
    }

    [Theory]
    [InlineData("dev-cloud", true, "HK Cloud")]
    [InlineData("dev-studio", false, "Studio")]
    public void Delegate_in_a_worktree_of_another_device_names_it_with_branch_and_sync_state(string hostId, bool isCloud, string name)
    {
        var workspace = Workspace();
        workspace.Device = new WorkspaceDeviceBinding { HostId = hostId, HostName = "" };
        workspace.SyncState = WorkspaceSyncState.Unfetched;

        var row = Describe(Local, Item(), workspace);

        Assert.Equal(name, row.HostBadge);
        Assert.Equal(isCloud, row.IsCloudHost);
        Assert.Equal(workspace.ShortBranchName, row.BranchLabel);
        Assert.Equal(workspace.DisplayName, row.BranchTip);
        Assert.NotNull(row.SyncStatusText);
        Assert.Equal(AwSyncTone.Warning, row.SyncTone);
    }

    [Fact]
    public void Origin_is_shown_for_another_computer_but_not_for_the_one_being_viewed()
    {
        var fromStudio = Item();
        fromStudio.CollabOriginDevice = "Studio";
        fromStudio.CollabOriginDeviceId = "dev-studio";
        fromStudio.CollabOriginSession = "Lead";
        var fromHere = Item();
        fromHere.CollabOriginDevice = "Renamed since";
        fromHere.CollabOriginDeviceId = "dev-mac";

        var row = Describe(Local, fromStudio, workspace: null);
        Assert.Contains("Studio", row.OriginText, StringComparison.Ordinal);
        Assert.Contains("Lead", row.OriginTip, StringComparison.Ordinal);
        Assert.Null(Describe(Local, fromHere, workspace: null).OriginText);

        // A mirrored project reads as its host does: work sent from this computer came from elsewhere.
        var mirrored = new Project { Id = "p2", Path = "/two", Name = "Two", RemoteHost = "dev-studio", RemoteId = "r2" };
        var mirroredRow = Describe(mirrored, fromHere, workspace: null);
        Assert.NotNull(mirroredRow.OriginText);
        Assert.Null(mirroredRow.HostBadge);
    }

    [Fact]
    public void Parent_in_another_project_is_named_only_where_the_row_is_not_nested_under_it()
    {
        var other = new Project { Id = "p2", Path = "/two", Name = "Two" };
        var parent = Item("lead");
        var child = Item();
        child.ParentItemId = "lead";

        var row = Describe(Local, child, workspace: null, Context((other, parent)));

        Assert.Contains("Task lead", row.OriginText, StringComparison.Ordinal);
        Assert.NotNull(AwSessionRowMeta.ForPlacement(row, insideWorktreeGroup: false, isNested: false).OriginText);
        Assert.Null(AwSessionRowMeta.ForPlacement(row, insideWorktreeGroup: false, isNested: true).OriginText);
        Assert.Null(Describe(Local, child, workspace: null, Context((Local, parent))).OriginText);
    }

    [Fact]
    public void Worktree_header_takes_over_device_branch_sync_and_origin()
    {
        var workspace = Workspace();
        workspace.OriginDeviceId = "dev-studio";
        workspace.OriginDeviceName = "Studio";
        workspace.SyncState = WorkspaceSyncState.Conflict;
        var item = Item();
        item.CollabIsolation = "worktree";

        var header = AwSessionRowMeta.DescribeWorkspace(Local, workspace, Context());
        var row = Describe(Local, item, workspace);
        var inside = AwSessionRowMeta.ForPlacement(row, insideWorktreeGroup: true, isNested: false, groupShowsOrigin: header.OriginBadge is not null);

        Assert.Contains("Studio", header.OriginBadge, StringComparison.Ordinal);
        Assert.NotNull(header.SyncBadge);
        Assert.Equal(AwSyncTone.Danger, row.SyncTone);
        Assert.NotNull(row.OriginText);
        Assert.Null(inside.OriginText);
        Assert.Null(inside.BranchLabel);
        Assert.Null(inside.SyncStatusText);
        Assert.Null(inside.IsolationBadge);
    }

    [Theory]
    [InlineData("read_only", "ro")]
    [InlineData("worktree", "wt")]
    [InlineData("shared", null)]
    public void Isolation_is_a_badge_only_when_nothing_else_says_it(string isolation, string? badge)
    {
        var item = Item();
        item.CollabIsolation = isolation;

        Assert.Equal(badge, Describe(Local, item, workspace: null).IsolationBadge);
    }

    [Fact]
    public void Peer_threads_leave_out_sessions_related_by_delegation()
    {
        var item = Item();
        item.ParentItemId = "lead";
        item.CollabOriginSessionId = "remote-lead";
        var child = Item("child");
        child.ParentItemId = item.Id;
        var find = Context((Local, item), (Local, child)).FindSession;

        Assert.Equal(0, AwSessionRowMeta.CountPeerThreads(item, [["s1"], ["s1", "lead"], ["s1", "remote-lead"], ["s1", "child"]], find));
        Assert.Equal(2, AwSessionRowMeta.CountPeerThreads(item, [["s1", "peer"], ["s1", "child", "closed-peer"]], find));
    }

    [Fact]
    public void Row_shows_the_model_until_a_second_line_or_nested_sessions_take_its_place()
    {
        using var session = AwTestApp.Fresh();
        var plain = new AwSessionRowItem(
            "plain", "p1", "Plain", ProjectItemKind.Agent, "claude", ModelName: "Opus 5", TipDetails: "Opus 5\n/one", PeerThreadCount: 1, IsolationBadge: "ro");
        var withMeta = plain with
        {
            HostBadge = "HK Cloud",
            IsCloudHost = true,
            BranchLabel = "agy-8097",
            OriginText = "From Studio",
            SyncStatusText = "Conflict",
            SyncTone = AwSyncTone.Danger,
        };

        using (var mounted = session.MountNode(new AwItemRowView { Item = plain }, new Size(300, 80)))
        {
            Assert.NotNull(mounted.FindByAttribute("data-slot", "session-model"));
            Assert.NotNull(mounted.FindByAttribute("data-slot", "session-peer-badge"));
            Assert.NotNull(mounted.FindByAttribute("data-slot", "session-isolation-badge"));
            Assert.NotNull(mounted.FindByAttribute("title", "Plain\nOpus 5\n/one"));
        }

        using (var mounted = session.MountNode(new AwItemRowView { Item = withMeta }, new Size(420, 80)))
        {
            Assert.Null(mounted.FindByAttribute("data-slot", "session-model"));
            Assert.Null(mounted.FindByAttribute("data-slot", "session-isolation-badge"));
            string[] slots = ["session-host", "session-branch", "session-origin", "session-sync"];
            var lefts = slots.Select(slot => mounted.FindByAttribute("data-slot", slot)!.GetBoundingRect().X).ToList();
            Assert.Equal(lefts.Order(), lefts);
        }

        using (var mounted = session.MountNode(new AwItemRowView { Item = withMeta, IsInsideWorktreeGroup = true }, new Size(420, 80)))
        {
            Assert.Null(mounted.FindByAttribute("data-slot", "session-host"));
            Assert.NotNull(mounted.FindByAttribute("data-slot", "session-origin"));
        }
    }
}
