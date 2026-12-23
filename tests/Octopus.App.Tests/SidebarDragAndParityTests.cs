using AwA.Arc;
using AwAUI;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Runtime;
using Octopus.App.Services;
using Octopus.App.Sidebar;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Security;
using Xunit;

namespace Octopus.App.Tests;

public sealed class SidebarDragAndParityTests
{
    [Fact]
    public void SidebarState_drag_operations_reorder_group_move_ungroup_and_reorder_sessions()
    {
        var state = new AwSidebarState();
        state.SetProjects(
            [
                new AwProjectChipItem("p1", "Alpha", "/tmp/a"),
                new AwProjectChipItem("p2", "Beta", "/tmp/b"),
                new AwProjectChipItem("p3", "Gamma", "/tmp/c"),
            ],
            []);

        var reorderedEvents = 0;
        var groupedEvents = 0;
        var movedEvents = 0;
        var ungroupedEvents = 0;
        var sessionReorderedEvents = 0;

        state.ProjectReordered += (_, _) => reorderedEvents++;
        state.ProjectGrouped += (_, _) => groupedEvents++;
        state.ProjectMovedToGroup += (_, _) => movedEvents++;
        state.ProjectUngrouped += (_, _) => ungroupedEvents++;
        state.SessionReordered += (_, _) => sessionReorderedEvents++;

        // Reorder p3 before p1
        Assert.True(state.ReorderProject("p3", "p1", insertAfter: false));
        Assert.Equal(["p3", "p1", "p2"], state.Projects.Select(static p => p.Id).ToArray());
        Assert.Equal(1, reorderedEvents);

        // Drop p1 onto p2 to form a group
        Assert.True(state.GroupProjects("p1", "p2", "My Group"));
        Assert.Single(state.Groups);
        var groupId = state.Groups[0].Id;
        Assert.Equal(groupId, state.Projects.Single(p => p.Id == "p1").GroupId);
        Assert.Equal(groupId, state.Projects.Single(p => p.Id == "p2").GroupId);
        Assert.Equal(1, groupedEvents);

        // Move p3 into the new group
        Assert.True(state.MoveProjectToGroup("p3", groupId));
        Assert.Equal(groupId, state.Projects.Single(p => p.Id == "p3").GroupId);
        Assert.Equal(1, movedEvents);

        // Ungroup p3 back out
        Assert.True(state.UngroupProject("p3"));
        Assert.Null(state.Projects.Single(p => p.Id == "p3").GroupId);
        Assert.Equal(1, ungroupedEvents);

        // Session reorder within same project + workspace
        state.SetProjectSessions(
            "p1",
            [
                new AwSessionRowItem("s1", "p1", "First", ProjectItemKind.Agent, AgentId: "claude"),
                new AwSessionRowItem("s2", "p1", "Second", ProjectItemKind.Agent, AgentId: "codex"),
            ]);
        Assert.True(state.ReorderSession("p1", "s2", "s1", insertAfter: false));
        Assert.Equal(["s2", "s1"], state.GetFilteredSessions("p1").Select(static s => s.Id).ToArray());
        Assert.Equal(1, sessionReorderedEvents);
    }

    [Fact]
    public void SidebarState_ActiveSessionId_change_notifies_Changed_for_panel_sync()
    {
        var state = new AwSidebarState();
        var changedCount = 0;
        state.Changed += (_, _) => changedCount++;

        state.ActiveSessionId = "item-1";
        state.ActiveSessionId = "item-2";

        Assert.Equal(2, changedCount);
        Assert.Equal("item-2", state.ActiveSessionId);
    }

    [Fact]
    public void SidebarState_excludes_file_items_from_session_list()
    {
        var state = new AwSidebarState();
        state.SetProjects([new AwProjectChipItem("p1", "Alpha", "/tmp/a")], []);

        state.SetProjectSessions(
            "p1",
            [
                new AwSessionRowItem("a1", "p1", "Claude", ProjectItemKind.Agent, AgentId: "claude"),
                new AwSessionRowItem("f1", "p1", "README.md", ProjectItemKind.File),
                new AwSessionRowItem("d1", "p1", "Program.cs (Diff)", ProjectItemKind.File),
                new AwSessionRowItem("t1", "p1", "zsh", ProjectItemKind.Terminal),
            ]);

        state.AddSession(new AwSessionRowItem("f2", "p1", "Notes.md", ProjectItemKind.File));

        var sessions = state.GetAllSessions("p1");
        Assert.Equal(["a1", "t1"], sessions.Select(static s => s.Id).ToArray());
        Assert.DoesNotContain(sessions, static s => s.Kind == ProjectItemKind.File);
    }

    [Fact]
    public async Task WorkbenchRuntime_persists_sidebar_drag_reorder_and_grouping_to_project_service()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.CacheDirectory);
        Directory.CreateDirectory(session.Paths.Home);

        var realOctopus = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".octopus");
        Assert.False(session.Paths.DataDirectory.StartsWith(realOctopus, StringComparison.OrdinalIgnoreCase));

        try
        {
            AwAppHost.Reset();
            AwAppHost.PlatformBackend = session.Platform;
            AwAppHost.ConfigureOverrides = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAppPaths>(session.Paths));
                services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(session.Paths)));
                services.Replace(ServiceDescriptor.Singleton(new UserHome(session.Paths.Home)));
                services.Replace(ServiceDescriptor.Singleton(new AgentCustomizationService(session.Paths.Home)));
            };

            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            var projectService = AwAppHost.Get<IProjectService>();
            await runtime.InitializeAsync(ct);

            var dirA = Path.Combine(session.Paths.Root, "proj-a");
            var dirB = Path.Combine(session.Paths.Root, "proj-b");
            var dirC = Path.Combine(session.Paths.Root, "proj-c");
            Directory.CreateDirectory(dirA);
            Directory.CreateDirectory(dirB);
            Directory.CreateDirectory(dirC);

            var pA = await runtime.AddProjectAsync(dirA, "Alpha", activate: true, ct);
            var pB = await runtime.AddProjectAsync(dirB, "Beta", activate: false, ct);
            var pC = await runtime.AddProjectAsync(dirC, "Gamma", activate: false, ct);

            // Reorder Gamma before Alpha via SidebarState drag event
            Assert.True(runtime.SidebarState.ReorderProject(pC.Id, pA.Id, insertAfter: false));
            Assert.Equal(pC.Id, projectService.Projects[0].Id);

            // Group Alpha onto Beta via SidebarState drag event
            Assert.True(runtime.SidebarState.GroupProjects(pA.Id, pB.Id));
            Assert.Single(projectService.Groups);
            var groupId = projectService.Groups[0].Id;
            Assert.Equal(groupId, projectService.Projects.Single(p => p.Id == pA.Id).GroupId);
            Assert.Equal(groupId, projectService.Projects.Single(p => p.Id == pB.Id).GroupId);

            // Ungroup Alpha via SidebarState drag event
            Assert.True(runtime.SidebarState.UngroupProject(pA.Id));
            Assert.Null(projectService.Projects.Single(p => p.Id == pA.Id).GroupId);
        }
        finally
        {
            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = null;
            AwAppHost.PlatformBackend = null;
            AppLangResources.SetLanguage("zh-CN");
            ArcThemeManager.Apply(ArcThemeState.Default);
        }
    }

    [Fact]
    public void SidebarState_SelectProject_keeps_selected_group_expanded_and_collapses_unselected_groups()
    {
        var state = new AwSidebarState();
        state.SetProjects(
            [
                new AwProjectChipItem("p-ungrouped", "Solo", "/tmp/solo"),
                new AwProjectChipItem("p-a1", "Alpha 1", "/tmp/a1", GroupId: "grp-a"),
                new AwProjectChipItem("p-a2", "Alpha 2", "/tmp/a2", GroupId: "grp-a"),
                new AwProjectChipItem("p-b1", "Beta 1", "/tmp/b1", GroupId: "grp-b"),
            ],
            [
                new AwProjectGroupItem("grp-a", "Group A", "#0EA5E9", IsExpanded: true),
                new AwProjectGroupItem("grp-b", "Group B", "#10B981", IsExpanded: true),
            ]);

        var expandedEvents = new List<string?>();
        state.GroupExpandedChanged += (_, id) => expandedEvents.Add(id);

        // Selecting a project in Group A keeps Group A expanded and collapses Group B
        state.SelectProject("p-a1");
        Assert.Equal("p-a1", state.ActiveProjectId);
        Assert.True(state.GetProjectGroup("grp-a")!.IsExpanded);
        Assert.False(state.GetProjectGroup("grp-b")!.IsExpanded);

        // Selecting a project in Group B expands Group B and collapses Group A
        state.SelectProject("p-b1");
        Assert.Equal("p-b1", state.ActiveProjectId);
        Assert.False(state.GetProjectGroup("grp-a")!.IsExpanded);
        Assert.True(state.GetProjectGroup("grp-b")!.IsExpanded);

        // Selecting an ungrouped project collapses all groups
        state.SelectProject("p-ungrouped");
        Assert.Equal("p-ungrouped", state.ActiveProjectId);
        Assert.False(state.GetProjectGroup("grp-a")!.IsExpanded);
        Assert.False(state.GetProjectGroup("grp-b")!.IsExpanded);

        // ToggleGroupExpanded expands target group, collapses others, and notifies listeners
        state.ToggleGroupExpanded("grp-a");
        Assert.True(state.GetProjectGroup("grp-a")!.IsExpanded);
        Assert.False(state.GetProjectGroup("grp-b")!.IsExpanded);

        state.ToggleGroupExpanded("grp-b");
        Assert.False(state.GetProjectGroup("grp-a")!.IsExpanded);
        Assert.True(state.GetProjectGroup("grp-b")!.IsExpanded);

        state.ToggleGroupExpanded("grp-b");
        Assert.False(state.GetProjectGroup("grp-a")!.IsExpanded);
        Assert.False(state.GetProjectGroup("grp-b")!.IsExpanded);
        Assert.Equal(["grp-a", "grp-b", null], expandedEvents);

        // Activating a session in the same project preserves manual collapse; switching project syncs group expansion
        state.SelectProject("p-a1");
        state.ToggleGroupExpanded("grp-a");
        Assert.False(state.GetProjectGroup("grp-a")!.IsExpanded);

        var sameProjectSession = new AwSessionRowItem("s-a", "p-a1", "Terminal", ProjectItemKind.Terminal);
        var otherProjectSession = new AwSessionRowItem("s-b", "p-b1", "Terminal", ProjectItemKind.Terminal);
        state.SetProjectSessions("p-a1", [sameProjectSession]);
        state.SetProjectSessions("p-b1", [otherProjectSession]);

        state.ActivateSession(sameProjectSession);
        Assert.False(state.GetProjectGroup("grp-a")!.IsExpanded);

        state.ActivateSession(otherProjectSession);
        Assert.False(state.GetProjectGroup("grp-a")!.IsExpanded);
        Assert.True(state.GetProjectGroup("grp-b")!.IsExpanded);
    }

    [Fact]
    public async Task WorkbenchRuntime_selecting_grouped_project_keeps_its_group_expanded_and_collapses_other_groups()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.CacheDirectory);
        Directory.CreateDirectory(session.Paths.Home);

        try
        {
            AwAppHost.Reset();
            AwAppHost.PlatformBackend = session.Platform;
            AwAppHost.ConfigureOverrides = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAppPaths>(session.Paths));
                services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(session.Paths)));
                services.Replace(ServiceDescriptor.Singleton(new UserHome(session.Paths.Home)));
                services.Replace(ServiceDescriptor.Singleton(new AgentCustomizationService(session.Paths.Home)));
            };

            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            var projectService = AwAppHost.Get<IProjectService>();
            await runtime.InitializeAsync(ct);

            var dirSolo = Path.Combine(session.Paths.Root, "solo");
            var dirA1 = Path.Combine(session.Paths.Root, "a1");
            var dirA2 = Path.Combine(session.Paths.Root, "a2");
            var dirB1 = Path.Combine(session.Paths.Root, "b1");
            Directory.CreateDirectory(dirSolo);
            Directory.CreateDirectory(dirA1);
            Directory.CreateDirectory(dirA2);
            Directory.CreateDirectory(dirB1);

            var pSolo = await runtime.AddProjectAsync(dirSolo, "Solo", activate: true, ct);
            var pA1 = await runtime.AddProjectAsync(dirA1, "Alpha 1", activate: false, ct);
            var pA2 = await runtime.AddProjectAsync(dirA2, "Alpha 2", activate: false, ct);
            var pB1 = await runtime.AddProjectAsync(dirB1, "Beta 1", activate: false, ct);

            var grpA = projectService.AddGroup("Group A", [pA1.Id, pA2.Id]);
            var grpB = projectService.AddGroup("Group B", [pB1.Id]);
            projectService.SetExpandedGroup(null);

            // Expand Group A via sidebar rail toggle -> persisted in IProjectService
            runtime.SidebarState.ToggleGroupExpanded(grpA.Id);
            Assert.Equal(grpA.Id, projectService.ExpandedGroupId);
            Assert.True(runtime.SidebarState.GetProjectGroup(grpA.Id)!.IsExpanded);
            Assert.False(runtime.SidebarState.GetProjectGroup(grpB.Id)!.IsExpanded);

            // Selecting a project inside Group A keeps Group A expanded and Group B collapsed
            await runtime.SelectProjectAsync(pA1.Id, ct);
            Assert.Equal(pA1.Id, projectService.Current?.Id);
            Assert.Equal(grpA.Id, projectService.ExpandedGroupId);
            Assert.True(runtime.SidebarState.GetProjectGroup(grpA.Id)!.IsExpanded);
            Assert.False(runtime.SidebarState.GetProjectGroup(grpB.Id)!.IsExpanded);

            // Selecting another project inside Group A still keeps Group A expanded
            await runtime.SelectProjectAsync(pA2.Id, ct);
            Assert.Equal(pA2.Id, projectService.Current?.Id);
            Assert.Equal(grpA.Id, projectService.ExpandedGroupId);
            Assert.True(runtime.SidebarState.GetProjectGroup(grpA.Id)!.IsExpanded);
            Assert.False(runtime.SidebarState.GetProjectGroup(grpB.Id)!.IsExpanded);

            // Selecting a project inside Group B expands Group B and collapses Group A
            await runtime.SelectProjectAsync(pB1.Id, ct);
            Assert.Equal(pB1.Id, projectService.Current?.Id);
            Assert.Equal(grpB.Id, projectService.ExpandedGroupId);
            Assert.False(runtime.SidebarState.GetProjectGroup(grpA.Id)!.IsExpanded);
            Assert.True(runtime.SidebarState.GetProjectGroup(grpB.Id)!.IsExpanded);

            // Selecting an ungrouped project collapses all groups
            await runtime.SelectProjectAsync(pSolo.Id, ct);
            Assert.Equal(pSolo.Id, projectService.Current?.Id);
            Assert.Null(projectService.ExpandedGroupId);
            Assert.False(runtime.SidebarState.GetProjectGroup(grpA.Id)!.IsExpanded);
            Assert.False(runtime.SidebarState.GetProjectGroup(grpB.Id)!.IsExpanded);
        }
        finally
        {
            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = null;
            AwAppHost.PlatformBackend = null;
            AppLangResources.SetLanguage("zh-CN");
            ArcThemeManager.Apply(ArcThemeState.Default);
        }
    }

    [Fact]
    public async Task WorkbenchRuntime_group_expansion_persists_across_background_updates_focus_session_and_external_SetCurrent()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.CacheDirectory);
        Directory.CreateDirectory(session.Paths.Home);

        try
        {
            AwAppHost.Reset();
            AwAppHost.PlatformBackend = session.Platform;
            AwAppHost.ConfigureOverrides = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAppPaths>(session.Paths));
                services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(session.Paths)));
                services.Replace(ServiceDescriptor.Singleton(new UserHome(session.Paths.Home)));
                services.Replace(ServiceDescriptor.Singleton(new AgentCustomizationService(session.Paths.Home)));
            };

            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            var projectService = AwAppHost.Get<IProjectService>();
            await runtime.InitializeAsync(ct);

            var dirA1 = Path.Combine(session.Paths.Root, "grp-a1");
            var dirA2 = Path.Combine(session.Paths.Root, "grp-a2");
            var dirB1 = Path.Combine(session.Paths.Root, "grp-b1");
            var dirB2 = Path.Combine(session.Paths.Root, "grp-b2");
            var dirB3 = Path.Combine(session.Paths.Root, "grp-b3");
            Directory.CreateDirectory(dirA1);
            Directory.CreateDirectory(dirA2);
            Directory.CreateDirectory(dirB1);
            Directory.CreateDirectory(dirB2);
            Directory.CreateDirectory(dirB3);

            var pA1 = await runtime.AddProjectAsync(dirA1, "Alpha 1", activate: true, ct);
            var pA2 = await runtime.AddProjectAsync(dirA2, "Alpha 2", activate: false, ct);
            var pB1 = await runtime.AddProjectAsync(dirB1, "Beta 1", activate: false, ct);
            var pB2 = await runtime.AddProjectAsync(dirB2, "Beta 2", activate: false, ct);
            var pB3 = await runtime.AddProjectAsync(dirB3, "Beta 3", activate: false, ct);

            var grpA = projectService.AddGroup("Group A", [pA1.Id, pA2.Id]);
            var grpB = projectService.AddGroup("Group B", [pB1.Id, pB2.Id, pB3.Id]);

            var fileA1 = Path.Combine(dirA1, "a1.txt");
            var fileB3 = Path.Combine(dirB3, "b3.txt");
            await File.WriteAllTextAsync(fileA1, "alpha", ct);
            await File.WriteAllTextAsync(fileB3, "beta", ct);

            var sessionA1 = new ProjectItem { Id = "sess-a1", Kind = ProjectItemKind.File, FilePath = fileA1, Title = "BG A1" };
            var sessionB1 = new ProjectItem { Id = "sess-b1", Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "BG B1" };
            var sessionB3 = new ProjectItem { Id = "sess-b3", Kind = ProjectItemKind.Terminal, Title = "Term B3" };
            var sessionB3Alt = new ProjectItem { Id = "sess-b3-alt", Kind = ProjectItemKind.File, FilePath = fileB3, Title = "File B3 Alt" };
            projectService.AddItem(pA1, sessionA1, activate: false);
            projectService.AddItem(pB1, sessionB1, activate: false);
            projectService.AddItem(pB3, sessionB3, activate: false);
            projectService.AddItem(pB3, sessionB3Alt, activate: false);

            // Start with Group A active and expanded.
            await runtime.SelectProjectAsync(pA1.Id, ct);
            Assert.Equal(grpA.Id, projectService.ExpandedGroupId);
            Assert.True(runtime.SidebarState.GetProjectGroup(grpA.Id)!.IsExpanded);
            Assert.False(runtime.SidebarState.GetProjectGroup(grpB.Id)!.IsExpanded);

            // User expands Group B via rail toggle -> Group A collapses and Group B expansion persists.
            runtime.SidebarState.ToggleGroupExpanded(grpB.Id);
            Assert.Equal(grpB.Id, projectService.ExpandedGroupId);
            Assert.False(runtime.SidebarState.GetProjectGroup(grpA.Id)!.IsExpanded);
            Assert.True(runtime.SidebarState.GetProjectGroup(grpB.Id)!.IsExpanded);

            // Background session updates in Group A and Group B must not snap Group A back open.
            projectService.SetItemTitle(sessionA1.Id, "BG A1 Updated");
            projectService.AddItem(
                pA2,
                new ProjectItem { Id = "sess-a2-bg", Kind = ProjectItemKind.Terminal, Title = "BG A2" },
                activate: false);
            Assert.Equal(grpB.Id, projectService.ExpandedGroupId);
            Assert.False(runtime.SidebarState.GetProjectGroup(grpA.Id)!.IsExpanded);
            Assert.True(runtime.SidebarState.GetProjectGroup(grpB.Id)!.IsExpanded);

            // Selecting a project inside Group B keeps Group B expanded and Group A collapsed.
            await runtime.SelectProjectAsync(pB2.Id, ct);
            Assert.Equal(pB2.Id, projectService.Current?.Id);
            Assert.Equal(grpB.Id, projectService.ExpandedGroupId);
            Assert.False(runtime.SidebarState.GetProjectGroup(grpA.Id)!.IsExpanded);
            Assert.True(runtime.SidebarState.GetProjectGroup(grpB.Id)!.IsExpanded);

            // Switching to a session in Group A via FocusSession must expand Group A and collapse Group B.
            runtime.FocusSession(sessionA1.Id);
            Assert.Equal(pA1.Id, projectService.Current?.Id);
            Assert.Equal(grpA.Id, projectService.ExpandedGroupId);
            Assert.True(runtime.SidebarState.GetProjectGroup(grpA.Id)!.IsExpanded);
            Assert.False(runtime.SidebarState.GetProjectGroup(grpB.Id)!.IsExpanded);

            // External IProjectService.SetCurrent to a project in Group B must expand Group B and collapse Group A.
            projectService.SetCurrent(pB3.Id);
            Assert.Equal(pB3.Id, projectService.Current?.Id);
            Assert.Equal(grpB.Id, projectService.ExpandedGroupId);
            Assert.False(runtime.SidebarState.GetProjectGroup(grpA.Id)!.IsExpanded);
            Assert.True(runtime.SidebarState.GetProjectGroup(grpB.Id)!.IsExpanded);

            // Manual collapse of the active group persists across same-project session switches and background updates.
            runtime.SidebarState.ToggleGroupExpanded(grpB.Id);
            Assert.Null(projectService.ExpandedGroupId);
            Assert.False(runtime.SidebarState.GetProjectGroup(grpA.Id)!.IsExpanded);
            Assert.False(runtime.SidebarState.GetProjectGroup(grpB.Id)!.IsExpanded);

            runtime.FocusSession(sessionB3Alt.Id);
            projectService.SetItemTitle(sessionA1.Id, "BG A1 Updated Again");
            Assert.Equal(pB3.Id, projectService.Current?.Id);
            Assert.Null(projectService.ExpandedGroupId);
            Assert.False(runtime.SidebarState.GetProjectGroup(grpA.Id)!.IsExpanded);
            Assert.False(runtime.SidebarState.GetProjectGroup(grpB.Id)!.IsExpanded);
        }
        finally
        {
            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = null;
            AwAppHost.PlatformBackend = null;
            AppLangResources.SetLanguage("zh-CN");
            ArcThemeManager.Apply(ArcThemeState.Default);
        }
    }

    [Fact]
    public void ProjectRail_clicking_group_b_project_after_hover_background_activity_and_drag_keeps_group_b_expanded()
    {
        using var session = AwTestApp.Fresh();
        ArcThemeManager.Apply(ArcThemeState.Default with { MotionLevel = ArcMotionLevel.Reduced });

        try
        {
            var state = new AwSidebarState();
            state.SetProjects(
                [
                    new AwProjectChipItem("p-a1", "Alpha 1", "/tmp/a1", GroupId: "grp-a"),
                    new AwProjectChipItem("p-a2", "Alpha 2", "/tmp/a2", GroupId: "grp-a"),
                    new AwProjectChipItem("p-b1", "Beta 1", "/tmp/b1", GroupId: "grp-b"),
                    new AwProjectChipItem("p-b2", "Beta 2", "/tmp/b2", GroupId: "grp-b"),
                    new AwProjectChipItem("p-b3", "Beta 3", "/tmp/b3", GroupId: "grp-b"),
                ],
                [
                    new AwProjectGroupItem("grp-a", "Group A", "#0EA5E9", IsExpanded: true),
                    new AwProjectGroupItem("grp-b", "Group B", "#10B981", IsExpanded: false),
                ]);
            state.SetProjectSessions("p-a1", [new AwSessionRowItem("s-a1", "p-a1", "Alpha Session", ProjectItemKind.Agent, AgentId: "claude")]);
            state.SetProjectSessions("p-b1", [new AwSessionRowItem("s-b1", "p-b1", "Beta Session", ProjectItemKind.Agent, AgentId: "codex")]);
            state.SelectProject("p-a1");

            var persistedExpandedGroupId = "grp-a";
            state.GroupExpandedChanged += (_, nextId) => persistedExpandedGroupId = nextId;

            using var mounted = session.MountNode(new AwProjectRailView { State = state }, new Size(280, 520));
            session.PumpFrames(3);

            var root = mounted.Root.RootElement;
            var folderB = Assert.IsType<Element>(FindByAttr(root, "data-rail-group-folder", "grp-b"));
            var folderBRect = folderB.GetBoundingRect();
            var folderBCenter = new Point(folderBRect.X + (folderBRect.Width * 0.5f), folderBRect.Y + (folderBRect.Height * 0.5f));

            // Click Group B collapsed folder -> Group B expands, Group A collapses, persisted id updates to grp-b.
            SendClick(mounted.Window, folderBCenter, timestampMs: 20);
            session.PumpFrames(3);

            Assert.Equal("grp-b", persistedExpandedGroupId);
            Assert.False(state.GetProjectGroup("grp-a")!.IsExpanded);
            Assert.True(state.GetProjectGroup("grp-b")!.IsExpanded);
            Assert.NotNull(FindByAttr(root, "data-rail-group-folder", "grp-a"));
            Assert.NotNull(FindByAttr(root, "data-rail-group-header", "grp-b"));

            // Hover over p-b2 inside Group B past tooltip delay and fire background session updates.
            var chipB2 = Assert.IsType<Element>(FindByAttr(root, "data-project-chip", "p-b2"));
            var chipB2Rect = chipB2.GetBoundingRect();
            var chipB2Center = new Point(chipB2Rect.X + (chipB2Rect.Width * 0.5f), chipB2Rect.Y + (chipB2Rect.Height * 0.5f));

            var hoverMove = new RawPointerEvent(
                RawPointerEventType.Move,
                PointerType.Mouse,
                pointerId: 1,
                chipB2Center,
                PointerButtons.None,
                PointerButtons.None,
                KeyModifiers.None,
                TimeSpan.FromMilliseconds(50));
            mounted.Window.SendPointer(in hoverMove);
            session.PumpFrames(2);
            Thread.Sleep(350);
            session.PumpFrames(3);

            Assert.True(state.TryUpdateSessionActivity("p-a1", "s-a1", AwSessionActivity.Working, AwSessionActivity.Working));
            Assert.True(state.TryUpdateSessionTitle("p-b1", "s-b1", "Beta Session Running"));
            session.PumpFrames(2);

            Assert.Equal("grp-b", persistedExpandedGroupId);
            Assert.False(state.GetProjectGroup("grp-a")!.IsExpanded);
            Assert.True(state.GetProjectGroup("grp-b")!.IsExpanded);

            // Click p-b2 inside Group B -> selection moves to p-b2 while Group B remains expanded and Group A collapsed.
            SendClick(mounted.Window, chipB2Center, timestampMs: 450);
            session.PumpFrames(3);

            Assert.Equal("p-b2", state.ActiveProjectId);
            Assert.Equal("grp-b", persistedExpandedGroupId);
            Assert.False(state.GetProjectGroup("grp-a")!.IsExpanded);
            Assert.True(state.GetProjectGroup("grp-b")!.IsExpanded);

            // Drag a chip slightly past threshold and release over empty space without firing a click on it;
            // the very next click on Group A's folder must not be swallowed by stale click suppression.
            var chipB1 = Assert.IsType<Element>(FindByAttr(root, "data-project-chip", "p-b1"));
            var chipB1Rect = chipB1.GetBoundingRect();
            var dragStart = new Point(chipB1Rect.X + (chipB1Rect.Width * 0.5f), chipB1Rect.Y + (chipB1Rect.Height * 0.5f));
            var dragMid = new Point(dragStart.X, dragStart.Y + 18f);
            DispatchMouse(mounted.Root, RawPointerEventType.Down, dragStart, PointerButtons.Left, PointerButtons.Left, chipB1);
            DispatchMouse(mounted.Root, RawPointerEventType.Move, dragMid, PointerButtons.None, PointerButtons.Left, chipB1);
            DispatchMouse(mounted.Root, RawPointerEventType.Up, dragMid, PointerButtons.Left, PointerButtons.None, chipB1);
            session.PumpFrames(2);

            var folderA = Assert.IsType<Element>(FindByAttr(root, "data-rail-group-folder", "grp-a"));
            var folderARect = folderA.GetBoundingRect();
            var folderACenter = new Point(folderARect.X + (folderARect.Width * 0.5f), folderARect.Y + (folderARect.Height * 0.5f));
            SendClick(mounted.Window, folderACenter, timestampMs: 600);
            session.PumpFrames(3);

            Assert.Equal("grp-a", persistedExpandedGroupId);
            Assert.True(state.GetProjectGroup("grp-a")!.IsExpanded);
            Assert.False(state.GetProjectGroup("grp-b")!.IsExpanded);
        }
        finally
        {
            ArcThemeManager.Apply(ArcThemeState.Default);
        }
    }

    private static void SendClick(HeadlessWindow window, Point point, double timestampMs)
    {
        var down = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            pointerId: 1,
            point,
            PointerButtons.Left,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(timestampMs));
        var up = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            pointerId: 1,
            point,
            PointerButtons.Left,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(timestampMs + 15));
        window.SendPointer(in down);
        window.SendPointer(in up);
    }

    [Fact]
    public void ProjectGroupView_springs_height_and_crossfades_on_expand_collapse_reversal_and_respects_reduced_motion()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();
        var motionLevel = ArcMotionLevel.Full;

        var group = new AwProjectGroupItem("grp-1", "Workspace", "#0EA5E9", IsExpanded: false);
        var members = new List<AwProjectChipItem>
        {
            new("p1", "Alpha", "/tmp/a", GroupId: "grp-1"),
            new("p2", "Beta", "/tmp/b", GroupId: "grp-1"),
            new("p3", "Gamma", "/tmp/c", GroupId: "grp-1"),
        };

        AwProjectGroupView? groupView = null;
        var layoutNotifications = 0;
        var harness = new ProjectGroupHarnessComponent
        {
            Group = group,
            Members = members,
            ClockOverride = clock,
            MotionLevelOverride = () => motionLevel,
            OnLayoutHeightChanged = () => layoutNotifications++,
            OnGroupViewCreated = v => groupView = v,
        };

        using var mounted = session.MountNode(harness, new Size(200, 420));
        session.PumpFrames(2);
        Assert.NotNull(groupView);

        var root = mounted.Root.RootElement;
        var frameEl = Assert.IsType<Element>(FindByAttr(root, "data-slot", "rail-group-frame"));
        var collapsedHeight = frameEl.GetBoundingRect().Height;

        // 1. Initial mount snaps cleanly at rest: folder only, not animating.
        Assert.False(groupView!.IsAnimating);
        Assert.Equal(0.0, groupView.Openness, precision: 3);
        Assert.InRange(collapsedHeight, 30.0, 46.0);
        Assert.NotNull(FindByAttr(root, "data-rail-group-folder", "grp-1"));
        Assert.Null(FindByAttr(root, "data-rail-group-header", "grp-1"));

        // 2. Expand under ArcMotionLevel.Full: starts ArcSpring.Settle, mounts both layers, smoothly interpolates height.
        harness.SetExpanded(true);
        session.PumpFrames(2);
        Assert.True(groupView.IsAnimating);
        Assert.NotNull(FindByAttr(root, "data-rail-group-folder", "grp-1"));
        Assert.NotNull(FindByAttr(root, "data-rail-group-header", "grp-1"));

        AdvanceClock(clock, steps: 6, stepMs: 16); // ~96ms mid-flight
        session.PumpFrames(1);
        var midExpandOpenness = groupView.Openness;
        var midExpandHeight = frameEl.GetBoundingRect().Height;
        Assert.True(groupView.IsAnimating);
        Assert.InRange(midExpandOpenness, 0.10, 0.92);
        Assert.True(midExpandHeight > collapsedHeight + 4.0, $"Expected mid-expand height ({midExpandHeight}) > collapsed height ({collapsedHeight}).");
        Assert.True(layoutNotifications > 0);

        // Settle full spring (~0.33s settle + tail)
        AdvanceClock(clock, steps: 60, stepMs: 16);
        session.PumpFrames(2);
        var expandedHeight = frameEl.GetBoundingRect().Height;
        Assert.False(groupView.IsAnimating);
        Assert.Equal(1.0, groupView.Openness, precision: 3);
        Assert.True(expandedHeight > midExpandHeight + 4.0, $"Expected expanded height ({expandedHeight}) > mid height ({midExpandHeight}).");
        Assert.Null(FindByAttr(root, "data-rail-group-folder", "grp-1"));
        Assert.NotNull(FindByAttr(root, "data-rail-group-header", "grp-1"));

        // 3. Collapse under ArcMotionLevel.Full: springs smoothly from expandedHeight back to collapsedHeight.
        harness.SetExpanded(false);
        session.PumpFrames(2);
        Assert.True(groupView.IsAnimating);
        Assert.NotNull(FindByAttr(root, "data-rail-group-folder", "grp-1"));
        Assert.NotNull(FindByAttr(root, "data-rail-group-header", "grp-1"));

        AdvanceClock(clock, steps: 6, stepMs: 16);
        session.PumpFrames(1);
        var midCollapseOpenness = groupView.Openness;
        var midCollapseHeight = frameEl.GetBoundingRect().Height;
        Assert.True(groupView.IsAnimating);
        Assert.InRange(midCollapseOpenness, 0.08, 0.90);
        Assert.InRange(midCollapseHeight, collapsedHeight + 2.0, expandedHeight - 2.0);

        // 4. Mid-flight reversal: click expand again while collapsing turns around cleanly from current openness.
        harness.SetExpanded(true);
        session.PumpFrames(1);
        Assert.True(groupView.IsAnimating);
        Assert.InRange(groupView.Openness, 0.05, 0.95);

        AdvanceClock(clock, steps: 60, stepMs: 16);
        session.PumpFrames(2);
        Assert.False(groupView.IsAnimating);
        Assert.Equal(1.0, groupView.Openness, precision: 3);
        Assert.Equal(expandedHeight, frameEl.GetBoundingRect().Height, precision: 1);

        // 5. Reduced motion snaps immediately without animating.
        motionLevel = ArcMotionLevel.Reduced;
        harness.SetExpanded(false);
        session.PumpFrames(2);
        Assert.False(groupView.IsAnimating);
        Assert.Equal(0.0, groupView.Openness, precision: 3);
        Assert.Equal(collapsedHeight, frameEl.GetBoundingRect().Height, precision: 1);
        Assert.NotNull(FindByAttr(root, "data-rail-group-folder", "grp-1"));
        Assert.Null(FindByAttr(root, "data-rail-group-header", "grp-1"));
    }

    [Fact]
    public void ProjectRail_hovering_project_chip_shows_project_name_tooltip_on_right()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwSidebarState();
        state.SetProjects(
            [
                new AwProjectChipItem("p1", "Octopus Core", "/tmp/octopus-core"),
                new AwProjectChipItem("p2", "Relay Server", "/tmp/relay-server"),
            ],
            []);
        state.SelectProject("p1");

        using var mounted = session.MountNode(new AwProjectRailView { State = state }, new Size(320, 480));
        session.PumpFrames(3);

        var root = mounted.Root.RootElement;
        var chip = Assert.IsType<Element>(FindByAttr(root, "data-project-chip", "p2"));
        var rect = chip.GetBoundingRect();
        var center = new Point(rect.X + (rect.Width * 0.5f), rect.Y + (rect.Height * 0.5f));

        // Move pointer over project chip p2 and wait past Tooltip.DelayMs (250ms)
        var enterMove = new RawPointerEvent(
            RawPointerEventType.Move,
            PointerType.Mouse,
            pointerId: 1,
            center,
            PointerButtons.None,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(10));
        mounted.Window.SendPointer(in enterMove);
        session.PumpFrames(2);

        Thread.Sleep(350);
        session.PumpFrames(4);

        var tooltipContent = FindByAttr(root, "data-slot", "arc-tooltip-content");
        Assert.NotNull(tooltipContent);
        Assert.Equal("right", tooltipContent!.GetAttribute("data-side"));
        Assert.Equal("open", tooltipContent.GetAttribute("data-state"));
        var tooltipText = CollectText(tooltipContent);
        Assert.Contains("Relay Server", tooltipText, StringComparison.Ordinal);
        Assert.Contains("/tmp/relay-server", tooltipText, StringComparison.Ordinal);

        // Clicking the chip while wrapped in Tooltip + ContextMenu still selects the project
        var down = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            pointerId: 1,
            center,
            PointerButtons.Left,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(400));
        var up = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            pointerId: 1,
            center,
            PointerButtons.Left,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(420));
        mounted.Window.SendPointer(in down);
        mounted.Window.SendPointer(in up);
        session.PumpFrames(2);

        Assert.Equal("p2", state.CurrentProject?.Id);
    }

    [Fact]
    public void ProjectRail_hides_scrollbar_while_preserving_scroll_behavior()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwSidebarState();
        var projects = Enumerable.Range(1, 20)
            .Select(i => new AwProjectChipItem($"p{i}", $"Project {i}", $"/tmp/project-{i}"))
            .ToArray();
        state.SetProjects(projects, []);
        state.SelectProject("p1");

        using var mounted = session.MountNode(new AwProjectRailView { State = state }, new Size(56, 280));
        session.PumpFrames(3);

        var root = mounted.Root.RootElement;
        var scrollEl = FindByClass(root, "octopus-rail-projects-scroll");
        Assert.NotNull(scrollEl);
        Assert.Equal(AwAUI.Css.Values.CssScrollbarWidth.None, scrollEl!.ComputedStyle?.ScrollbarWidth);

        var firstChip = Assert.IsType<Element>(FindByAttr(root, "data-project-chip", "p1"));
        var beforeY = firstChip.GetBoundingRect().Y;

        var rect = scrollEl.GetBoundingRect();
        var center = new Point(rect.X + (rect.Width * 0.5f), rect.Y + (rect.Height * 0.5f));
        mounted.Window.WheelNotches(center, down: 4f, timestamp: TimeSpan.FromMilliseconds(20));
        session.PumpFrames(6);

        var afterY = firstChip.GetBoundingRect().Y;
        Assert.True(afterY < beforeY, $"Expected project rail to scroll down: beforeY={beforeY}, afterY={afterY}");
    }

    private static Element? FindByClass(Element root, string className)
    {
        var cls = root.GetAttribute("class");
        if (cls is not null && cls.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(className, StringComparer.Ordinal))
        {
            return root;
        }

        foreach (var child in root.ElementChildren)
        {
            var found = FindByClass(child, className);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    [Fact]
    public void ProjectPanelView_session_drag_lifts_displaces_neighbors_with_spring_and_settles_smoothly()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();
        var motionLevel = ArcMotionLevel.Full;

        var state = new AwSidebarState();
        state.SetProjects([new AwProjectChipItem("p1", "Alpha", "/tmp/a")]);
        state.SetProjectSessions(
            "p1",
            [
                new AwSessionRowItem("s1", "p1", "First", ProjectItemKind.Agent, AgentId: "claude"),
                new AwSessionRowItem("s2", "p1", "Second", ProjectItemKind.Agent, AgentId: "codex"),
                new AwSessionRowItem("s3", "p1", "Third", ProjectItemKind.Terminal),
            ]);

        var panel = new AwProjectPanelView
        {
            State = state,
            ClockOverride = clock,
            MotionLevelOverride = () => motionLevel,
        };

        using var mounted = session.MountNode(panel, new Size(280, 520));
        session.PumpFrames(2);

        var root = mounted.Root.RootElement;
        var slot1 = Assert.IsType<Element>(FindByAttr(root, "data-session-drag-slot", "s1"));
        var slot2 = Assert.IsType<Element>(FindByAttr(root, "data-session-drag-slot", "s2"));
        var row1 = Assert.IsType<Element>(FindByAttr(root, "data-session-top-row", "s1"));
        Assert.NotNull(FindByAttr(slot1, "data-slot", "session-lift-backdrop"));
        Assert.NotNull(FindByAttr(slot1, "data-slot", "session-drag-handle"));

        var r1 = row1.GetBoundingRect();
        var r2 = slot2.GetBoundingRect();
        var startPt = new Point(r1.X + (r1.Width * 0.5f), r1.Y + (r1.Height * 0.5f));
        // Drag s1 down past s2's center so s2 swaps upward into slot 0, stopping mid-slot so landing must animate.
        var dragPt = new Point(startPt.X, r2.Y + (r2.Height * 0.85f));

        DispatchMouse(mounted.Root, RawPointerEventType.Down, startPt, PointerButtons.Left, PointerButtons.Left, row1);
        DispatchMouse(mounted.Root, RawPointerEventType.Move, dragPt, PointerButtons.None, PointerButtons.Left, row1);
        session.PumpFrames(1);

        Assert.True(panel.IsDraggingSession);
        Assert.Equal("s1", panel.DraggingSessionId);
        Assert.Equal("true", slot1.GetAttribute("data-dragging"));
        Assert.True(panel.GetActiveDragOffsetY("s1") > 10.0);
        Assert.NotNull(panel.CurrentSessionDropTarget);
        Assert.Equal("s2", panel.CurrentSessionDropTarget!.TargetSessionId);
        Assert.True(panel.CurrentSessionDropTarget.InsertAfter);

        // Advance mid-flight: lifted scale springs above 1.0 and displaced neighbor s2 springs upward.
        AdvanceClock(clock, steps: 4, stepMs: 16);
        session.PumpFrames(1);
        Assert.InRange(panel.GetActiveDragScale("s1"), 1.002, 1.025);
        Assert.True(panel.GetActiveDragOffsetY("s2") < -2.0, $"Expected s2 to displace upward, got {panel.GetActiveDragOffsetY("s2")}");
        Assert.Equal(0.0, panel.GetActiveDragOffsetY("s3"), precision: 2);

        // Release pointer: .dragging clears immediately for backdrop fade-out while row springs to landing slot.
        DispatchMouse(mounted.Root, RawPointerEventType.Up, dragPt, PointerButtons.Left, PointerButtons.None, row1);
        session.PumpFrames(1);

        Assert.False(panel.IsDraggingSession);
        Assert.True(panel.IsSettlingSessionDrag);

        // Advance clock to let ArcSpring.Snappy settle cleanly and commit reorder.
        AdvanceClock(clock, steps: 50, stepMs: 16);
        session.PumpFrames(2);

        Assert.False(panel.IsSettlingSessionDrag);
        Assert.Equal(["s2", "s1", "s3"], state.GetFilteredSessions("p1").Select(static s => s.Id).ToArray());
        Assert.Equal(0.0, panel.GetActiveDragOffsetY("s1"), precision: 2);
        Assert.Equal(1.0, panel.GetActiveDragScale("s1"), precision: 3);
    }

    [Fact]
    public void ProjectPanelView_session_drag_escape_cancels_and_springs_back_without_reordering()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();

        var state = new AwSidebarState();
        state.SetProjects([new AwProjectChipItem("p1", "Alpha", "/tmp/a")]);
        state.SetProjectSessions(
            "p1",
            [
                new AwSessionRowItem("s1", "p1", "First", ProjectItemKind.Agent, AgentId: "claude"),
                new AwSessionRowItem("s2", "p1", "Second", ProjectItemKind.Agent, AgentId: "codex"),
                new AwSessionRowItem("s3", "p1", "Third", ProjectItemKind.Terminal),
            ]);

        var panel = new AwProjectPanelView
        {
            State = state,
            ClockOverride = clock,
            MotionLevelOverride = () => ArcMotionLevel.Full,
        };

        using var mounted = session.MountNode(panel, new Size(280, 520));
        session.PumpFrames(2);

        var root = mounted.Root.RootElement;
        var row1 = Assert.IsType<Element>(FindByAttr(root, "data-session-top-row", "s1"));
        var slot2 = Assert.IsType<Element>(FindByAttr(root, "data-session-drag-slot", "s2"));
        var r1 = row1.GetBoundingRect();
        var r2 = slot2.GetBoundingRect();
        var startPt = new Point(r1.X + (r1.Width * 0.5f), r1.Y + (r1.Height * 0.5f));
        var dragPt = new Point(startPt.X, r2.Y + (r2.Height * 0.8f));

        DispatchMouse(mounted.Root, RawPointerEventType.Down, startPt, PointerButtons.Left, PointerButtons.Left, row1);
        DispatchMouse(mounted.Root, RawPointerEventType.Move, dragPt, PointerButtons.None, PointerButtons.Left, row1);
        AdvanceClock(clock, steps: 6, stepMs: 16);
        session.PumpFrames(1);

        Assert.True(panel.IsDraggingSession);
        Assert.True(panel.GetActiveDragOffsetY("s2") < -2.0);

        // Cancel via Escape key.
        mounted.Window.TypeKey(PhysicalKey.Escape, KeyModifiers.None);
        session.PumpFrames(1);

        Assert.False(panel.IsDraggingSession);
        Assert.True(panel.IsSettlingSessionDrag);

        AdvanceClock(clock, steps: 50, stepMs: 16);
        session.PumpFrames(2);

        Assert.False(panel.IsSettlingSessionDrag);
        Assert.Equal(["s1", "s2", "s3"], state.GetFilteredSessions("p1").Select(static s => s.Id).ToArray());
        Assert.Equal(0.0, panel.GetActiveDragOffsetY("s1"), precision: 2);
        Assert.Equal(0.0, panel.GetActiveDragOffsetY("s2"), precision: 2);
    }

    [Fact]
    public void ProjectPanelView_session_drag_works_in_workspace_groups_isolates_pinned_tier_and_respects_reduced_motion()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();

        var state = new AwSidebarState();
        state.SetProjects([new AwProjectChipItem("p1", "Alpha", "/tmp/a")]);
        state.SetProjectWorkspaces(
            "p1",
            [
                new AwWorkspaceGroupItem("ws-main", "main", IsDefault: true),
            ]);
        state.SetProjectSessions(
            "p1",
            [
                new AwSessionRowItem("s-pin", "p1", "Pinned", ProjectItemKind.Agent, AgentId: "claude", WorkspaceId: "ws-main", IsPinned: true),
                new AwSessionRowItem("s-a", "p1", "Work A", ProjectItemKind.Agent, AgentId: "codex", WorkspaceId: "ws-main", IsPinned: false),
                new AwSessionRowItem("s-b", "p1", "Work B", ProjectItemKind.Terminal, WorkspaceId: "ws-main", IsPinned: false),
            ]);

        // Cross-pin-tier reorder must be rejected at the state layer too.
        Assert.False(state.ReorderSession("p1", "s-a", "s-pin", insertAfter: false));

        var panel = new AwProjectPanelView
        {
            State = state,
            ClockOverride = clock,
            MotionLevelOverride = () => ArcMotionLevel.Reduced,
        };

        using var mounted = session.MountNode(panel, new Size(280, 520));
        session.PumpFrames(2);

        var root = mounted.Root.RootElement;
        // Single pinned item cannot reorder against unpinned items, so its drag handle is not shown.
        var pinnedSlot = Assert.IsType<Element>(FindByAttr(root, "data-session-drag-slot", "s-pin"));
        Assert.Equal("false", pinnedSlot.GetAttribute("data-draggable"));

        var rowA = Assert.IsType<Element>(FindByAttr(root, "data-session-top-row", "s-a"));
        var slotB = Assert.IsType<Element>(FindByAttr(root, "data-session-drag-slot", "s-b"));
        var rA = rowA.GetBoundingRect();
        var rB = slotB.GetBoundingRect();
        var startPt = new Point(rA.X + (rA.Width * 0.5f), rA.Y + (rA.Height * 0.5f));
        var dragPt = new Point(startPt.X, rB.Y + (rB.Height * 0.8f));

        // Under Reduced motion, displacement and drop settle snap immediately without pending spring.
        DispatchMouse(mounted.Root, RawPointerEventType.Down, startPt, PointerButtons.Left, PointerButtons.Left, rowA);
        DispatchMouse(mounted.Root, RawPointerEventType.Move, dragPt, PointerButtons.None, PointerButtons.Left, rowA);
        session.PumpFrames(1);

        Assert.True(panel.IsDraggingSession);
        Assert.True(panel.GetActiveDragOffsetY("s-b") < -10.0);

        DispatchMouse(mounted.Root, RawPointerEventType.Up, dragPt, PointerButtons.Left, PointerButtons.None, rowA);
        session.PumpFrames(1);

        Assert.False(panel.IsDraggingSession);
        Assert.False(panel.IsSettlingSessionDrag);
        Assert.Equal(["s-pin", "s-b", "s-a"], state.GetFilteredSessions("p1").Select(static s => s.Id).ToArray());

        // Dragging from a close action button must not start a session drag.
        var closeBtn = Assert.IsType<Element>(FindByAttr(root, "data-slot", "session-row-close"));
        var closeRect = closeBtn.GetBoundingRect();
        var closePt = new Point(closeRect.X + (closeRect.Width * 0.5f), closeRect.Y + (closeRect.Height * 0.5f));
        DispatchMouse(mounted.Root, RawPointerEventType.Down, closePt, PointerButtons.Left, PointerButtons.Left, closeBtn);
        DispatchMouse(mounted.Root, RawPointerEventType.Move, new Point(closePt.X, closePt.Y + 40f), PointerButtons.None, PointerButtons.Left, closeBtn);
        Assert.False(panel.IsDraggingSession);
        DispatchMouse(mounted.Root, RawPointerEventType.Up, new Point(closePt.X, closePt.Y + 40f), PointerButtons.Left, PointerButtons.None, closeBtn);
    }

    [Fact]
    public async Task WorkbenchRuntime_sidebar_session_drag_to_top_persists_in_auto_and_manual_modes_without_reverting()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.CacheDirectory);
        Directory.CreateDirectory(session.Paths.Home);

        try
        {
            AwAppHost.Reset();
            AwAppHost.PlatformBackend = session.Platform;
            AwAppHost.ConfigureOverrides = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAppPaths>(session.Paths));
                services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(session.Paths)));
                services.Replace(ServiceDescriptor.Singleton(new UserHome(session.Paths.Home)));
                services.Replace(ServiceDescriptor.Singleton(new AgentCustomizationService(session.Paths.Home)));
            };

            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            var projectService = AwAppHost.Get<IProjectService>();
            await runtime.InitializeAsync(ct);

            var dirA = Path.Combine(session.Paths.Root, "proj-drag-top");
            Directory.CreateDirectory(dirA);
            var project = await runtime.AddProjectAsync(dirA, "DragTop", activate: true, ct);

            var t0 = new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);
            var s1 = new ProjectItem { Id = "s1", Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "First", CreatedAt = t0, LastActivityAt = t0 };
            var s2 = new ProjectItem { Id = "s2", Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Second", CreatedAt = t0.AddMinutes(1), LastActivityAt = t0.AddMinutes(5), WorkspaceId = string.Empty };
            var s3 = new ProjectItem { Id = "s3", Kind = ProjectItemKind.Terminal, Title = "Third", CreatedAt = t0.AddMinutes(2), LastActivityAt = t0.AddMinutes(2) };

            projectService.AddItem(project, s1, activate: false);
            projectService.AddItem(project, s2, activate: false);
            projectService.AddItem(project, s3, activate: false);

            // Auto mode: sidebar must display ProjectItemOrder (s2 most recent, then s3, then s1).
            Assert.Equal(["s2", "s3", "s1"], runtime.SidebarState.GetAllSessions(project.Id).Select(static s => s.Id).ToArray());

            // Drag s1 (WorkspaceId: null) to top before s2 (WorkspaceId: "") -> switches to Manual and stays at top.
            Assert.True(runtime.SidebarState.ReorderSession(project.Id, "s1", "s2", insertAfter: false));
            Assert.Equal(ProjectItemSortMode.Manual, project.ItemSortMode);
            Assert.Equal(["s1", "s2", "s3"], runtime.SidebarState.GetAllSessions(project.Id).Select(static s => s.Id).ToArray());

            // Add a new session s4 in Manual mode: TrackAddedItem puts it at the top of ManualItemOrder,
            // and the sidebar must immediately match so dragging any lower session to top does not revert.
            var s4 = new ProjectItem { Id = "s4", Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Fourth", CreatedAt = t0.AddMinutes(10) };
            projectService.AddItem(project, s4, activate: false);
            Assert.Equal(["s4", "s1", "s2", "s3"], runtime.SidebarState.GetAllSessions(project.Id).Select(static s => s.Id).ToArray());

            Assert.True(runtime.SidebarState.ReorderSession(project.Id, "s3", "s4", insertAfter: false));
            Assert.Equal(["s3", "s4", "s1", "s2"], runtime.SidebarState.GetAllSessions(project.Id).Select(static s => s.Id).ToArray());
        }
        finally
        {
            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = null;
            AwAppHost.PlatformBackend = null;
            AppLangResources.SetLanguage("zh-CN");
            ArcThemeManager.Apply(ArcThemeState.Default);
        }
    }

    [Fact]
    public void ProjectPanelView_session_drag_to_top_commits_when_background_state_reorders_or_switches_while_settling()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();

        var state = new AwSidebarState();
        state.SetProjects(
            [
                new AwProjectChipItem("p1", "Alpha", "/tmp/a"),
                new AwProjectChipItem("p2", "Beta", "/tmp/b"),
            ]);
        state.SetProjectSessions(
            "p1",
            [
                new AwSessionRowItem("s1", "p1", "First", ProjectItemKind.Agent, AgentId: "claude"),
                new AwSessionRowItem("s2", "p1", "Second", ProjectItemKind.Agent, AgentId: "codex"),
                new AwSessionRowItem("s3", "p1", "Third", ProjectItemKind.Terminal),
            ]);
        state.SetProjectSessions(
            "p2",
            [
                new AwSessionRowItem("b1", "p2", "Other", ProjectItemKind.Terminal),
            ]);

        var panel = new AwProjectPanelView
        {
            State = state,
            ClockOverride = clock,
            MotionLevelOverride = () => ArcMotionLevel.Full,
        };

        using var mounted = session.MountNode(panel, new Size(280, 520));
        session.PumpFrames(2);

        var root = mounted.Root.RootElement;
        var slot1 = Assert.IsType<Element>(FindByAttr(root, "data-session-drag-slot", "s1"));
        var row3 = Assert.IsType<Element>(FindByAttr(root, "data-session-top-row", "s3"));
        var r1 = slot1.GetBoundingRect();
        var r3 = row3.GetBoundingRect();
        var startPt = new Point(r3.X + (r3.Width * 0.5f), r3.Y + (r3.Height * 0.5f));
        var topPt = new Point(startPt.X, r1.Y - 12f);

        // Drag s3 all the way to the top overshoot and release -> enters settling spring animation.
        DispatchMouse(mounted.Root, RawPointerEventType.Down, startPt, PointerButtons.Left, PointerButtons.Left, row3);
        DispatchMouse(mounted.Root, RawPointerEventType.Move, topPt, PointerButtons.None, PointerButtons.Left, row3);
        DispatchMouse(mounted.Root, RawPointerEventType.Up, topPt, PointerButtons.Left, PointerButtons.None, row3);
        session.PumpFrames(1);
        Assert.True(panel.IsSettlingSessionDrag);

        // Background auto-sort reorders s2 ahead of s1 during the settle animation.
        state.SetProjectSessions(
            "p1",
            [
                new AwSessionRowItem("s2", "p1", "Second", ProjectItemKind.Agent, AgentId: "codex"),
                new AwSessionRowItem("s1", "p1", "First", ProjectItemKind.Agent, AgentId: "claude"),
                new AwSessionRowItem("s3", "p1", "Third", ProjectItemKind.Terminal),
            ]);
        session.PumpFrames(2);

        // The already-released drag to top must still commit and place s3 at slot 0 above s2.
        Assert.False(panel.IsSettlingSessionDrag);
        Assert.Equal(["s3", "s2", "s1"], state.GetFilteredSessions("p1").Select(static s => s.Id).ToArray());

        // Now drag s1 to top and immediately switch project while settling -> pending commit must still land on p1.
        var slotTop = Assert.IsType<Element>(FindByAttr(root, "data-session-drag-slot", "s3"));
        var rowBottom = Assert.IsType<Element>(FindByAttr(root, "data-session-top-row", "s1"));
        var rTop = slotTop.GetBoundingRect();
        var rBottom = rowBottom.GetBoundingRect();
        var start2 = new Point(rBottom.X + (rBottom.Width * 0.5f), rBottom.Y + (rBottom.Height * 0.5f));
        var top2 = new Point(start2.X, rTop.Y - 12f);

        DispatchMouse(mounted.Root, RawPointerEventType.Down, start2, PointerButtons.Left, PointerButtons.Left, rowBottom);
        DispatchMouse(mounted.Root, RawPointerEventType.Move, top2, PointerButtons.None, PointerButtons.Left, rowBottom);
        DispatchMouse(mounted.Root, RawPointerEventType.Up, top2, PointerButtons.Left, PointerButtons.None, rowBottom);
        session.PumpFrames(1);
        Assert.True(panel.IsSettlingSessionDrag);

        state.SelectProject("p2");
        session.PumpFrames(2);

        Assert.False(panel.IsSettlingSessionDrag);
        Assert.Equal(["s1", "s3", "s2"], state.GetFilteredSessions("p1").Select(static s => s.Id).ToArray());
    }

    [Fact]
    public void ProjectPanelView_session_drag_to_top_respects_pointer_up_position_and_ignores_non_reorderable_rows()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();

        var state = new AwSidebarState();
        state.SetProjects([new AwProjectChipItem("p1", "Alpha", "/tmp/a")]);
        state.SetProjectSessions(
            "p1",
            [
                new AwSessionRowItem("s1", "p1", "First", ProjectItemKind.Agent, AgentId: "claude"),
                new AwSessionRowItem("s2", "p1", "Second", ProjectItemKind.Agent, AgentId: "codex"),
                new AwSessionRowItem("s3", "p1", "Third", ProjectItemKind.Terminal),
                new AwSessionRowItem("ro", "p1", "Readonly Remote", ProjectItemKind.Agent, AgentId: "claude", CanReorder: false),
            ]);

        var panel = new AwProjectPanelView
        {
            State = state,
            ClockOverride = clock,
            MotionLevelOverride = () => ArcMotionLevel.Reduced,
        };

        using var mounted = session.MountNode(panel, new Size(280, 520));
        session.PumpFrames(2);

        var root = mounted.Root.RootElement;
        var roSlot = Assert.IsType<Element>(FindByAttr(root, "data-session-drag-slot", "ro"));
        var roRow = Assert.IsType<Element>(FindByAttr(root, "data-session-top-row", "ro"));
        Assert.Equal("false", roSlot.GetAttribute("data-draggable"));

        var roRect = roRow.GetBoundingRect();
        var roStart = new Point(roRect.X + (roRect.Width * 0.5f), roRect.Y + (roRect.Height * 0.5f));
        DispatchMouse(mounted.Root, RawPointerEventType.Down, roStart, PointerButtons.Left, PointerButtons.Left, roRow);
        DispatchMouse(mounted.Root, RawPointerEventType.Move, new Point(roStart.X, roStart.Y - 80f), PointerButtons.None, PointerButtons.Left, roRow);
        Assert.False(panel.IsDraggingSession);
        DispatchMouse(mounted.Root, RawPointerEventType.Up, new Point(roStart.X, roStart.Y - 80f), PointerButtons.Left, PointerButtons.None, roRow);

        // Fast flick: Move only crosses threshold slightly, while PointerUp carries the final Y at the top.
        var slot1 = Assert.IsType<Element>(FindByAttr(root, "data-session-drag-slot", "s1"));
        var row3 = Assert.IsType<Element>(FindByAttr(root, "data-session-top-row", "s3"));
        var r1 = slot1.GetBoundingRect();
        var r3 = row3.GetBoundingRect();
        var startPt = new Point(r3.X + (r3.Width * 0.5f), r3.Y + (r3.Height * 0.5f));
        var slightMovePt = new Point(startPt.X, startPt.Y - 10f);
        var flickTopPt = new Point(startPt.X, r1.Y - 12f);

        DispatchMouse(mounted.Root, RawPointerEventType.Down, startPt, PointerButtons.Left, PointerButtons.Left, row3);
        DispatchMouse(mounted.Root, RawPointerEventType.Move, slightMovePt, PointerButtons.None, PointerButtons.Left, row3);
        Assert.True(panel.IsDraggingSession);
        DispatchMouse(mounted.Root, RawPointerEventType.Up, flickTopPt, PointerButtons.Left, PointerButtons.None, row3);
        session.PumpFrames(1);

        Assert.Equal(["s3", "s1", "s2", "ro"], state.GetFilteredSessions("p1").Select(static s => s.Id).ToArray());
    }

    private static void DispatchMouse(
        UIRoot root,
        RawPointerEventType type,
        Point position,
        PointerButtons button,
        PointerButtons buttons,
        Element? target) =>
        root.Input.DispatchPointer(
            new RawPointerEvent(type, PointerType.Mouse, 0, position, button, buttons, KeyModifiers.None, TimeSpan.Zero),
            target);

    private static string CollectText(Element element)
    {
        var sb = new System.Text.StringBuilder();
        CollectTextCore(element, sb);
        return sb.ToString();
    }

    private static void CollectTextCore(Element element, System.Text.StringBuilder sb)
    {
        if (element is TextElement text && !string.IsNullOrEmpty(text.Content))
        {
            sb.Append(text.Content);
        }
        else if (element.Children.Count == 0 && !string.IsNullOrEmpty(element.TextContent))
        {
            sb.Append(element.TextContent);
        }

        foreach (var child in element.Children)
        {
            if (child is Element childEl)
            {
                CollectTextCore(childEl, sb);
            }
        }
    }

    private static void AdvanceClock(ManualUIClock clock, int steps, double stepMs)
    {
        var delta = TimeSpan.FromMilliseconds(stepMs);
        for (var i = 0; i < steps; i++)
        {
            clock.Advance(delta);
        }
    }

    private static Element? FindByAttr(Element root, string attr, string value)
    {
        if (string.Equals(root.GetAttribute(attr), value, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.ElementChildren)
        {
            var found = FindByAttr(child, attr, value);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private sealed class ProjectGroupHarnessComponent : Component
    {
        private AwProjectGroupView? _groupView;

        public required AwProjectGroupItem Group { get; set; }

        public required IReadOnlyList<AwProjectChipItem> Members { get; set; }

        public UIClock? ClockOverride { get; set; }

        public Func<ArcMotionLevel>? MotionLevelOverride { get; set; }

        public Action? OnLayoutHeightChanged { get; set; }

        public Action<AwProjectGroupView>? OnGroupViewCreated { get; set; }

        public void SetExpanded(bool expanded)
        {
            Group = Group with { IsExpanded = expanded };
            Invalidate();
        }

        protected override Node Build()
        {
            var next = new AwProjectGroupView
            {
                Key = $"rail-group-{Group.Id}",
                Group = Group,
                Members = Members,
                ClockOverride = ClockOverride,
                MotionLevelOverride = MotionLevelOverride,
                OnLayoutHeightChanged = OnLayoutHeightChanged,
            };

            if (_groupView is null)
            {
                _groupView = next;
                OnGroupViewCreated?.Invoke(next);
            }

            return new Div
            {
                Class = "octopus-rail-column",
                Children =
                [
                    new Div
                    {
                        Class = "octopus-rail-entries-stack",
                        Children = [next],
                    },
                ],
            };
        }
    }
}
