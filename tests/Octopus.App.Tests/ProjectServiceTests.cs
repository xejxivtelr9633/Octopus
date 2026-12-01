using Octopus.App.Common;
using Octopus.App.Services;
using Octopus.Core.Projects;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public class ProjectServiceTests
{
    private static (ProjectService Service, InMemoryProjectStore Store) Create()
    {
        var store = new InMemoryProjectStore();
        var service = new ProjectService(store, new PathComparer(ignoreCase: false));
        service.LoadAsync().GetAwaiter().GetResult();
        return (service, store);
    }

    [Fact]
    public void Adding_a_directory_twice_returns_the_same_project()
    {
        var (service, _) = Create();
        var a = service.AddProject("/tmp/octopus-a");
        var b = service.AddProject("/tmp/octopus-a/");
        Assert.Same(a, b);
        Assert.Single(service.Projects);
        Assert.Equal("octopus-a", a.Name);
    }

    [Fact]
    public void New_projects_take_palette_colors_in_turn_and_become_current()
    {
        var (service, _) = Create();
        var first = service.AddProject("/tmp/p1");
        var second = service.AddProject("/tmp/p2");
        Assert.Equal(ProjectService.Palette[0], first.Color);
        Assert.Equal(ProjectService.Palette[1], second.Color);
        Assert.Same(second, service.Current);
        service.SetCurrent(first.Id);
        Assert.Same(first, service.Current);
    }

    [Fact]
    public void Rename_recolor_and_remove_a_project()
    {
        var (service, _) = Create();
        var a = service.AddProject("/tmp/p1");
        var b = service.AddProject("/tmp/p2");
        service.RenameProject(a.Id, "  Alpha ");
        service.SetProjectColor(a.Id, "#112233");
        Assert.Equal("Alpha", a.Name);
        Assert.Equal("#112233", a.Color);

        service.RemoveProject(b.Id);
        Assert.Single(service.Projects);
        Assert.Same(a, service.Current);
        service.RemoveProject(a.Id);
        Assert.Null(service.Current);
    }

    [Fact]
    public void Items_are_added_activated_renamed_and_removed()
    {
        var (service, _) = Create();
        var project = service.AddProject("/tmp/p1");
        var terminal = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "zsh" };
        var file = new ProjectItem { Kind = ProjectItemKind.File, Title = "README.md", FilePath = "/tmp/p1/README.md" };
        service.AddItem(project, terminal);
        service.AddItem(project, file);
        Assert.Equal(file.Id, project.ActiveItemId);

        service.ActivateItem(terminal.Id);
        Assert.Equal(terminal.Id, project.ActiveItemId);

        service.RenameItem(terminal.Id, "build");
        Assert.Equal("build", terminal.DisplayTitle);
        service.RenameItem(terminal.Id, "");
        Assert.Equal("zsh", terminal.DisplayTitle);

        service.RemoveItem(terminal.Id);
        Assert.Single(project.Items);
        Assert.Equal(file.Id, project.ActiveItemId);
        Assert.Same(project, service.FindProjectOf(file.Id));
    }

    [Fact]
    public void Changes_raise_events_of_the_right_kind()
    {
        var (service, _) = Create();
        var kinds = new List<ProjectChangeKind>();
        service.Changed += (_, e) => kinds.Add(e.Kind);
        var project = service.AddProject("/tmp/p1");
        service.AddItem(project, new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "zsh" });
        service.SetDockLayout(project, "{}");
        Assert.Contains(ProjectChangeKind.Projects, kinds);
        Assert.Contains(ProjectChangeKind.Items, kinds);
        Assert.Contains(ProjectChangeKind.Layout, kinds);
    }

    [Fact]
    public async Task Flush_writes_the_document_at_once_and_the_dock_layout_is_kept()
    {
        var (service, store) = Create();
        var project = service.AddProject("/tmp/p1");
        service.SetDockLayout(project, "{\"v\":1}");
        await service.FlushAsync();
        var saved = await store.LoadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(project.Id, Assert.Single(saved.Projects).Id);
        Assert.Equal("{\"v\":1}", saved.Projects[0].DockLayout);
        Assert.Equal(project.Id, saved.ActiveProjectId);
    }

    [Fact]
    public async Task Items_loaded_from_the_file_keep_agents_and_files_as_restored_and_drop_terminals()
    {
        var agent = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Claude",
            AcpSessionId = "acp-1",
            Launch = new Octopus.Core.Agents.AgentLaunchOptions { SessionId = "sess-1" },
        };
        var terminal = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "zsh" };
        var file = new ProjectItem { Kind = ProjectItemKind.File, Title = "README.md", FilePath = "/tmp/p/README.md" };
        var document = new ProjectsDocument { Projects = [new Project { Name = "p", Path = "/tmp/p", DockLayout = "{}", Items = [agent, terminal, file] }] };
        var store = new InMemoryProjectStore(document);
        var settings = new InMemorySettingsStore();
        var service = new ProjectService(store, new PathComparer(ignoreCase: false), settings);
        await service.LoadAsync();
        Assert.Equal([agent.Id, file.Id], service.Projects[0].Items.Select(i => i.Id));
        Assert.True(service.WasRestored(agent.Id));
        Assert.True(service.WasRestored(file.Id));
        Assert.False(service.WasRestored(terminal.Id));
        // Terminal was dropped from the saved layout, so layout resets.
        Assert.Null(service.Projects[0].DockLayout);

        // Newly opened agents are persisted (including their session ids), while terminals stay transient.
        var created = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "zsh" };
        var createdAgent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "agy", Title = "Antigravity CLI" };
        service.AddItem(service.Projects[0], created);
        service.AddItem(service.Projects[0], createdAgent);
        service.SetItemSessionId(createdAgent.Id, "conv-99", isAcp: false);
        service.SetItemSessionId(createdAgent.Id, "acp-99", isAcp: true);
        service.SetDockLayout(service.Projects[0], "{\"v\":1}");
        Assert.False(service.WasRestored(created.Id));
        Assert.False(service.WasRestored(createdAgent.Id));
        Assert.Equal(4, service.Projects[0].Items.Count);

        await service.FlushAsync();
        var saved = await store.LoadAsync(TestContext.Current.CancellationToken);
        Assert.Equal([agent.Id, file.Id, createdAgent.Id], saved.Projects[0].Items.Select(i => i.Id));
        var savedAgent = saved.Projects[0].Items.Single(i => i.Id == createdAgent.Id);
        Assert.Equal("conv-99", savedAgent.Launch?.SessionId);
        Assert.Equal("acp-99", savedAgent.AcpSessionId);
        Assert.Equal(createdAgent.Id, saved.Projects[0].ActiveItemId);
        // Terminal was omitted, so DockLayout is cleared when writing snapshot.
        Assert.Null(saved.Projects[0].DockLayout);

        // Without any transient terminal open, DockLayout is preserved alongside agents.
        service.RemoveItem(created.Id);
        service.SetDockLayout(service.Projects[0], "{\"v\":2}");
        await service.FlushAsync();
        var savedWithLayout = await store.LoadAsync(TestContext.Current.CancellationToken);
        Assert.Equal("{\"v\":2}", savedWithLayout.Projects[0].DockLayout);
    }

    [Fact]
    public async Task Disabling_restore_on_startup_drops_agents_on_load_and_omits_them_on_save()
    {
        var agent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Claude" };
        var file = new ProjectItem { Kind = ProjectItemKind.File, Title = "README.md", FilePath = "/tmp/p/README.md" };
        var remoteAgent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Remote Claude" };
        var document = new ProjectsDocument
        {
            Projects =
            [
                new Project { Name = "local", Path = "/tmp/p", DockLayout = "{}", Items = [agent, file] },
                new Project { Name = "remote", Path = "/srv/p", RemoteHost = "host-1", RemoteId = "r-1", Items = [remoteAgent] },
            ],
        };
        var store = new InMemoryProjectStore(document);
        var settings = new InMemorySettingsStore();
        settings.Update(s => s.Terminal.RestoreItemsOnStartup = false);

        var service = new ProjectService(store, new PathComparer(ignoreCase: false), settings);
        await service.LoadAsync();

        var kept = Assert.Single(service.Projects[0].Items);
        Assert.Equal(file.Id, kept.Id);
        Assert.Null(service.Projects[0].DockLayout);
        Assert.Empty(service.Projects[1].Items);

        // New agents opened while restore is disabled are not saved to disk either.
        var added = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "agy", Title = "Antigravity CLI" };
        service.AddItem(service.Projects[0], added);
        await service.FlushAsync();

        var saved = await store.LoadAsync(TestContext.Current.CancellationToken);
        Assert.Single(saved.Projects[0].Items);
        Assert.Equal(file.Id, saved.Projects[0].Items[0].Id);
    }

    [Fact]
    public void A_new_group_takes_its_projects_and_is_the_open_one()
    {
        var (service, _) = Create();
        var a = service.AddProject("/tmp/p1");
        var b = service.AddProject("/tmp/p2");
        var c = service.AddProject("/tmp/p3");
        var kinds = new List<ProjectChangeKind>();
        service.Changed += (_, e) => kinds.Add(e.Kind);

        var work = service.AddGroup("  Work ", [a.Id, c.Id]);

        Assert.Equal("Work", work.Name);
        Assert.Equal(ProjectService.Palette[0], work.Color);
        Assert.Equal(work.Id, a.GroupId);
        Assert.Null(b.GroupId);
        Assert.Equal(work.Id, c.GroupId);
        // Members go last, in the order given; projects in no group keep theirs.
        Assert.Equal(new[] { b, a, c }, service.Projects);
        Assert.Equal(work.Id, service.ExpandedGroupId);
        Assert.Equal(new[] { ProjectChangeKind.Groups }, kinds);
    }

    [Fact]
    public void Only_one_group_is_open_at_a_time()
    {
        var (service, _) = Create();
        var a = service.AddProject("/tmp/p1");
        var b = service.AddProject("/tmp/p2");
        var work = service.AddGroup("Work", [a.Id]);
        var oss = service.AddGroup("OSS", [b.Id]);
        Assert.Equal(oss.Id, service.ExpandedGroupId);

        service.SetExpandedGroup(work.Id);
        Assert.Equal(work.Id, service.ExpandedGroupId);
        service.SetExpandedGroup(null);
        Assert.Null(service.ExpandedGroupId);
        service.SetExpandedGroup("ghost");
        Assert.Null(service.ExpandedGroupId);
    }

    [Fact]
    public void Projects_move_between_groups_and_out_of_them()
    {
        var (service, _) = Create();
        var a = service.AddProject("/tmp/p1");
        var b = service.AddProject("/tmp/p2");
        var c = service.AddProject("/tmp/p3");
        var work = service.AddGroup("Work", [a.Id, b.Id]);
        var oss = service.AddGroup("OSS");

        service.MoveProjectToGroup(a.Id, oss.Id);
        Assert.Equal(oss.Id, a.GroupId);
        service.MoveProjectToGroup(b.Id, null);
        Assert.Null(b.GroupId);
        // Last among the projects in no group: after c.
        Assert.Equal(new[] { c, a, b }, service.Projects);

        var changes = 0;
        service.Changed += (_, _) => changes++;
        service.MoveProjectToGroup(a.Id, oss.Id);
        service.MoveProjectToGroup(a.Id, "ghost");
        Assert.Equal(0, changes);
        Assert.Equal(oss.Id, a.GroupId);
        Assert.Contains(work, service.Groups);
    }

    [Fact]
    public void A_project_moves_next_to_another_and_into_its_group()
    {
        var (service, _) = Create();
        var a = service.AddProject("/tmp/p1");
        var b = service.AddProject("/tmp/p2");
        var c = service.AddProject("/tmp/p3");
        var d = service.AddProject("/tmp/p4");
        var work = service.AddGroup("Work", [c.Id, d.Id]);
        var kinds = new List<ProjectChangeKind>();
        service.Changed += (_, e) => kinds.Add(e.Kind);

        // Within no group.
        service.MoveProject(b.Id, a.Id, after: false);
        Assert.Equal(new[] { b, a, c, d }, service.Projects);
        // Next to a project in a group: into that group, at that place.
        service.MoveProject(a.Id, d.Id, after: false);
        Assert.Equal(work.Id, a.GroupId);
        Assert.Equal(new[] { b, c, a, d }, service.Projects);
        // Next to a project in no group: out of the group.
        service.MoveProject(d.Id, b.Id, after: true);
        Assert.Null(d.GroupId);
        Assert.Equal(new[] { b, d, c, a }, service.Projects);
        Assert.Equal(3, kinds.Count);
        Assert.All(kinds, k => Assert.Equal(ProjectChangeKind.Groups, k));

        // Where it already is, on itself, or next to nothing: no change.
        service.MoveProject(d.Id, b.Id, after: true);
        service.MoveProject(d.Id, d.Id, after: true);
        service.MoveProject(d.Id, "ghost", after: true);
        Assert.Equal(3, kinds.Count);
    }

    [Fact]
    public void Groups_move_before_and_after_each_other()
    {
        var (service, _) = Create();
        var one = service.AddGroup("One");
        var two = service.AddGroup("Two");
        var three = service.AddGroup("Three");

        service.MoveGroup(three.Id, one.Id, after: false);
        Assert.Equal(new[] { three, one, two }, service.Groups);
        service.MoveGroup(three.Id, two.Id, after: true);
        Assert.Equal(new[] { one, two, three }, service.Groups);

        var changes = 0;
        service.Changed += (_, _) => changes++;
        service.MoveGroup(three.Id, two.Id, after: true);
        service.MoveGroup(three.Id, "ghost", after: true);
        Assert.Equal(0, changes);
    }

    [Fact]
    public void Opening_a_group_is_its_own_change()
    {
        var (service, _) = Create();
        var work = service.AddGroup("Work");
        service.SetExpandedGroup(null);
        var kinds = new List<ProjectChangeKind>();
        service.Changed += (_, e) => kinds.Add(e.Kind);
        service.SetExpandedGroup(work.Id);
        Assert.Equal(new[] { ProjectChangeKind.GroupExpanded }, kinds);
    }

    [Fact]
    public void Removing_a_group_keeps_its_projects()
    {
        var (service, _) = Create();
        var a = service.AddProject("/tmp/p1");
        var b = service.AddProject("/tmp/p2");
        var work = service.AddGroup("Work", [a.Id, b.Id]);
        service.RenameGroup(work.Id, " Clients ");
        service.SetGroupColor(work.Id, "#14B8A6");
        Assert.Equal("Clients", work.Name);
        Assert.Equal("#14B8A6", work.Color);

        service.RemoveGroup(work.Id);

        Assert.Empty(service.Groups);
        Assert.Equal(2, service.Projects.Count);
        Assert.All(service.Projects, p => Assert.Null(p.GroupId));
        Assert.Null(service.ExpandedGroupId);
    }

    [Fact]
    public void ProjectKeyOf_maps_a_working_directory_to_its_project()
    {
        if (OperatingSystem.IsWindows()) return; // posix-shaped paths: windows path normalization reshapes them
        var (service, _) = Create();
        var project = service.AddProject("/tmp/octopus-a");
        service.AddWorkspace(project, new ProjectWorkspace { Name = "feature", Path = "/tmp/octopus-workspaces/feature" });

        // The project root, a subdirectory of it and a branch workspace all belong to the project; the workspace is
        // outside the root, so only the workspace list can attribute it.
        Assert.Equal("/tmp/octopus-a", service.ProjectKeyOf("/tmp/octopus-a"));
        Assert.Equal("/tmp/octopus-a", service.ProjectKeyOf("/tmp/octopus-a/src/deep"));
        Assert.Equal("/tmp/octopus-a", service.ProjectKeyOf("/tmp/octopus-workspaces/feature"));
        Assert.Equal("/tmp/octopus-a", service.ProjectKeyOf("/tmp/octopus-workspaces/feature/sub"));

        // A trailing separator still resolves (usage records trim it).
        Assert.Equal("/tmp/octopus-a", service.ProjectKeyOf("/tmp/octopus-a/"));

        // A directory no project owns is its own key (normalized: trimmed, no trailing separator).
        Assert.Equal("/tmp/elsewhere", service.ProjectKeyOf("/tmp/elsewhere/"));
        // A look-alike prefix is not "inside": /tmp/octopus-ab is not under /tmp/octopus-a.
        Assert.Equal("/tmp/octopus-ab", service.ProjectKeyOf("/tmp/octopus-ab"));

        // No directory, and the unattributed bucket key.
        Assert.Null(service.ProjectKeyOf(null));
        Assert.Null(service.ProjectKeyOf("  "));
        Assert.Equal("?", service.ProjectKeyOf("?"));
    }

    [Fact]
    public void ProjectKeyOf_skips_remote_and_ssh_projects_and_uses_the_longest_root()
    {
        if (OperatingSystem.IsWindows()) return; // posix-shaped paths: windows path normalization reshapes them
        var (service, _) = Create();
        var local = service.AddProject("/tmp/octopus-a");
        service.AddRemoteProject("host-1", "r-1", "/tmp/octopus-a/inner", "remote-p");
        service.AddProject("/srv/ssh-p", sshHost: "nas");

        // Remote and SSH projects live on other machines: their paths can never own a local working directory.
        Assert.Equal("/tmp/octopus-a", service.ProjectKeyOf("/tmp/octopus-a/inner/deep"));
        Assert.Equal("/srv/ssh-p", service.ProjectKeyOf("/srv/ssh-p"));

        // A branch workspace nested inside another project's directory still belongs to its own project, because the
        // longest matching root wins over the outer project's own root.
        service.AddWorkspace(local, new ProjectWorkspace { Name = "nested", Path = "/tmp/octopus-a/inner/ws" });
        var outer = service.AddProject("/tmp/octopus-a/inner");
        Assert.Equal("/tmp/octopus-a", service.ProjectKeyOf("/tmp/octopus-a/inner/ws"));
        Assert.Equal("/tmp/octopus-a/inner", service.ProjectKeyOf("/tmp/octopus-a/inner/other"));
    }

    [Fact]
    public void Plugin_project_context_refreshes_workspace_paths_on_workspace_changes()
    {
        if (OperatingSystem.IsWindows()) return; // posix-shaped paths: windows path normalization reshapes them
        var (service, _) = Create();
        var project = service.AddProject("/tmp/octopus-a");
        var context = new Octopus.App.Plugins.AppProjectContext(service);
        Assert.Equal([], Assert.Single(context.All).WorkspacePaths!);

        service.AddWorkspace(project, new ProjectWorkspace { Name = "feature", Path = "/tmp/octopus-workspaces/feature" });
        Assert.Equal(["/tmp/octopus-workspaces/feature"], Assert.Single(context.All).WorkspacePaths!);

        var workspace = project.Workspaces[0];
        service.RemoveWorkspace(project, workspace.Id);
        Assert.Equal([], Assert.Single(context.All).WorkspacePaths!);
    }
}
