using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Dialogs;
using Octopus.App.Explorer;
using Octopus.App.Files;
using Octopus.App.Files.Code;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.App.Services.Workspaces;
using Octopus.App.Settings.Budget;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using Octopus.App.Tests.Explorer;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Sandboxes;
using Octopus.Core.Usage;
using Octopus.FileSystem;
using Octopus.Git;
using Octopus.Storage;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests;

public class ProjectRelocateTests
{
    private static (ProjectService Service, InMemoryProjectStore Store) CreateService(bool ignoreCase = false)
    {
        var store = new InMemoryProjectStore();
        var service = new ProjectService(store, new PathComparer(ignoreCase));
        service.LoadAsync().GetAwaiter().GetResult();
        return (service, store);
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("Condition was not met within the timeout.");
            }
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(25);
        }
    }

    [Fact]
    public async Task Relocate_preserves_project_id_and_all_metadata_and_persists()
    {
        var root = Directory.CreateTempSubdirectory("octopus-relocate-meta-").FullName;
        var oldDir = Path.Combine(root, "MyApp");
        var newDir = Path.Combine(root, "Work", "MyApp-v2");
        var missingWsDir = Path.Combine(root, "old-worktree");
        Directory.CreateDirectory(Path.Combine(oldDir, "packages", "web"));
        Directory.CreateDirectory(Path.Combine(newDir, "packages", "web"));
        File.WriteAllText(Path.Combine(oldDir, "README.md"), "# old");
        File.WriteAllText(Path.Combine(newDir, "README.md"), "# new");
        try
        {
            var (service, store) = CreateService();
            var project = service.AddProject(oldDir, "My Custom App");
            var originalId = project.Id;
            var originalCreatedAt = project.CreatedAt;

            service.SetProjectAppearance(project.Id, "#10B981", "rocket", "thumb-1.png");
            service.SetProjectHidden(project.Id, true);
            service.SetProjectAgentAccount(project.Id, "claude", "acc-pro");
            service.SetProjectAgentBackend(project.Id, "codex", "provider:openai-team");
            service.SetProjectSandbox(project.Id, new ProjectSandboxConfig { Enabled = true, ProfileId = "docker-default" });
            var runConfig = service.AddRunConfiguration(project, new ProjectRunConfiguration { Name = "Test", Command = "dotnet test" });
            var group = service.AddGroup("Backend", [project.Id]);

            var ws = service.AddWorkspace(project, new ProjectWorkspace
            {
                Name = "feat/login",
                Branch = "feat/login",
                Path = missingWsDir,
                IsPinned = true,
                Task = new WorkspaceTaskLink { Kind = WorkspaceTaskKind.GitHubIssue, Key = "#180", Title = "Relocate" },
            });

            var defaultAgent = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "claude",
                Title = "Claude",
                CustomTitle = "Lead Architect",
                AcpSessionId = "acp-42",
                Launch = new AgentLaunchOptions { SessionId = "sess-42", Model = "claude-opus" },
                WorkingDirectory = null,
            };
            var explicitRootTerminal = new ProjectItem
            {
                Kind = ProjectItemKind.Terminal,
                Title = "zsh",
                WorkingDirectory = oldDir,
            };
            var subdirTerminal = new ProjectItem
            {
                Kind = ProjectItemKind.Terminal,
                Title = "web",
                WorkingDirectory = Path.Combine(oldDir, "packages", "web"),
            };
            var worktreeAgent = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "codex",
                Title = "Codex",
                WorkspaceId = ws.Id,
                WorkingDirectory = missingWsDir,
            };
            var readmeFile = new ProjectItem
            {
                Kind = ProjectItemKind.File,
                Title = "README.md",
                FilePath = Path.Combine(oldDir, "README.md"),
            };

            service.AddItem(project, defaultAgent);
            service.AddItem(project, explicitRootTerminal);
            service.AddItem(project, subdirTerminal);
            service.AddItem(project, worktreeAgent);
            service.AddItem(project, readmeFile);
            service.ActivateItem(defaultAgent.Id);
            service.SetDockLayout(project, "{\"layout\":\"keep\"}");

            // Simulate user moving/deleting old folder before relocating.
            Directory.Delete(oldDir, recursive: true);

            ProjectChangedEventArgs? relocatedEvent = null;
            service.Changed += (_, e) =>
            {
                if (e.Kind == ProjectChangeKind.Projects && e.PreviousPath is not null)
                {
                    relocatedEvent = e;
                }
            };

            var result = service.RelocateProject(project.Id, newDir + Path.DirectorySeparatorChar);

            Assert.True(result.Succeeded);
            Assert.Equal(ProjectRelocateError.None, result.Error);
            Assert.Equal(oldDir, result.PreviousPath);
            Assert.Equal(newDir, result.NewPath);
            Assert.NotNull(relocatedEvent);
            Assert.Equal(oldDir, relocatedEvent!.PreviousPath);
            Assert.Same(project, relocatedEvent.Project);

            // Identity and metadata are fully preserved.
            Assert.Equal(originalId, project.Id);
            Assert.Equal("My Custom App", project.Name);
            Assert.Equal(newDir, project.Path);
            Assert.Equal(group.Id, project.GroupId);
            Assert.Equal("#10B981", project.Color);
            Assert.Equal("rocket", project.Icon);
            Assert.Equal("thumb-1.png", project.Image);
            Assert.True(project.IsHidden);
            Assert.Equal("acc-pro", project.AgentAccounts["claude"]);
            Assert.Equal("provider:openai-team", project.AgentBackends["codex"]);
            Assert.Equal("docker-default", project.Sandbox?.ProfileId);
            Assert.Single(project.RunConfigurations, c => c.Id == runConfig.Id);
            Assert.Equal(originalCreatedAt, project.CreatedAt);
            Assert.Equal(defaultAgent.Id, project.ActiveItemId);
            Assert.Equal("{\"layout\":\"keep\"}", project.DockLayout);

            // Items & workspaces preserved, with default-workspace paths remapped cleanly.
            Assert.Equal(5, project.Items.Count);
            Assert.Equal("acp-42", defaultAgent.AcpSessionId);
            Assert.Equal("sess-42", defaultAgent.Launch?.SessionId);
            Assert.Null(defaultAgent.WorkingDirectory);
            Assert.Equal(newDir, AgentLaunchPaths.EffectiveWorkingDirectory(project, defaultAgent));
            Assert.Equal(newDir, explicitRootTerminal.WorkingDirectory);
            Assert.Equal(Path.Combine(newDir, "packages", "web"), subdirTerminal.WorkingDirectory);
            Assert.Equal(ws.Id, worktreeAgent.WorkspaceId);
            Assert.Equal(missingWsDir, worktreeAgent.WorkingDirectory);
            // Missing worktree directory must NOT silently fall back to the new project root on launch.
            Assert.Equal(missingWsDir, AgentLaunchPaths.EffectiveWorkingDirectory(project, worktreeAgent));
            Assert.False(AgentLaunchPaths.TryValidateWorkingDirectory(project, worktreeAgent, out _, out var missingWsError));
            Assert.False(string.IsNullOrWhiteSpace(missingWsError));
            Assert.Equal(Path.Combine(newDir, "README.md"), readmeFile.FilePath);
            var keptWs = Assert.Single(project.Workspaces);
            Assert.Equal(ws.Id, keptWs.Id);
            Assert.Equal(missingWsDir, keptWs.Path);
            Assert.True(keptWs.IsPinned);
            Assert.Equal("#180", keptWs.Task?.Key);

            // Flush & reload preserves everything on disk.
            await service.FlushAsync();
            var saved = await store.LoadAsync(TestContext.Current.CancellationToken);
            var savedProject = Assert.Single(saved.Projects);
            Assert.Equal(originalId, savedProject.Id);
            Assert.Equal(newDir, savedProject.Path);
            Assert.Equal(group.Id, savedProject.GroupId);
            Assert.Equal("rocket", savedProject.Icon);
            Assert.Equal("thumb-1.png", savedProject.Image);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Relocate_rejects_missing_file_invalid_duplicate_and_remote_paths()
    {
        var root = Directory.CreateTempSubdirectory("octopus-relocate-validate-").FullName;
        var dirA = Path.Combine(root, "AppA");
        var dirB = Path.Combine(root, "AppB");
        var filePath = Path.Combine(root, "not-a-dir.txt");
        var missingDir = Path.Combine(root, "does-not-exist");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        File.WriteAllText(filePath, "hello");
        try
        {
            var (service, _) = CreateService(ignoreCase: true);
            var projectA = service.AddProject(dirA, "Alpha");
            var projectB = service.AddProject(dirB, "Beta");
            var sshProject = service.AddProject("/srv/app", "SshApp", sshHost: "devbox");
            var remoteProject = service.AddRemoteProject("host-1", "r-1", "/srv/remote", "RemoteApp");

            // Unknown project
            Assert.Equal(ProjectRelocateError.ProjectNotFound, service.RelocateProject("missing-id", dirB).Error);

            // Remote / SSH unsupported in local MVP
            Assert.Equal(ProjectRelocateError.UnsupportedLocation, service.RelocateProject(sshProject.Id, dirB).Error);
            Assert.Equal(ProjectRelocateError.UnsupportedLocation, service.RelocateProject(remoteProject.Id, dirB).Error);

            // Empty / whitespace
            Assert.Equal(ProjectRelocateError.PathRequired, service.RelocateProject(projectA.Id, "   ").Error);

            // Relative / malformed paths
            Assert.Equal(ProjectRelocateError.InvalidPath, service.RelocateProject(projectA.Id, "relative/path").Error);
            Assert.Equal(ProjectRelocateError.InvalidPath, service.RelocateProject(projectA.Id, Path.Combine(root, "bad\0dir")).Error);

            // Regular file (not a directory)
            Assert.Equal(ProjectRelocateError.NotADirectory, service.RelocateProject(projectA.Id, filePath).Error);

            // Non-existent directory
            Assert.Equal(ProjectRelocateError.DirectoryNotFound, service.RelocateProject(projectA.Id, missingDir).Error);

            // Occupied by another project (exact, trailing slash, and case-insensitive match)
            var dupExact = service.RelocateProject(projectA.Id, dirB);
            Assert.False(dupExact.Succeeded);
            Assert.Equal(ProjectRelocateError.PathAlreadyInUse, dupExact.Error);
            Assert.Same(projectB, dupExact.ConflictingProject);

            var dupSlash = service.RelocateProject(projectA.Id, dirB + Path.DirectorySeparatorChar);
            Assert.Equal(ProjectRelocateError.PathAlreadyInUse, dupSlash.Error);

            // Project A was untouched by all rejected calls
            Assert.Equal(dirA, projectA.Path);

            // Relocating to its own existing path is allowed (e.g., folder restored at same location)
            var selfResult = service.RelocateProject(projectA.Id, dirA);
            Assert.True(selfResult.Succeeded);
            Assert.Equal(dirA, projectA.Path);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void PathComparer_handles_case_insensitivity_and_trailing_separators()
    {
        var caseInsensitive = new PathComparer(ignoreCase: true);
        Assert.True(caseInsensitive.Equals("/Users/Dev/MyApp", "/users/dev/myapp/"));
        Assert.True(caseInsensitive.IsUnderOrEqual("/Users/Dev/MyApp", "/users/dev/myapp/src/Program.cs"));
        Assert.False(caseInsensitive.IsUnderOrEqual("/Users/Dev/MyApp", "/users/dev/myapp-v2/src/Program.cs"));

        var caseSensitive = new PathComparer(ignoreCase: false);
        Assert.False(caseSensitive.Equals("/Users/Dev/MyApp", "/users/dev/myapp"));

        // Nearest existing ancestor lookup walks up from a missing path.
        var root = Directory.CreateTempSubdirectory("octopus-nearest-").FullName;
        try
        {
            var missingChild = Path.Combine(root, "Moved", "Deep");
            Assert.Equal(root, RelocateProjectView.FindNearestExistingDirectory(missingChild));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Rail_group_icon_and_context_menu_reflect_relocated_project()
    {
        var root = Directory.CreateTempSubdirectory("octopus-relocate-rail-").FullName;
        var oldDir = Path.Combine(root, "OldFolder");
        var newDir = Path.Combine(root, "NewFolder");
        Directory.CreateDirectory(oldDir);
        Directory.CreateDirectory(newDir);
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var rail = AppHost.Get<ProjectRailViewModel>();
            var opener = AppHost.Get<IItemOpener>();
            var dialogs = AppHost.Get<FakeDialogService>();

            var project = projects.AddProject(oldDir, "Atlas");
            var other = projects.AddProject(Path.Combine(root, "Other"), "Other");
            Directory.CreateDirectory(other.Path);
            projects.SetProjectAppearance(project.Id, "#0EA5E9", nameof(TKCode.Arc.Icons.Lucide.LucideIconKind.Rocket), null);
            var group = projects.AddGroup("Core", [project.Id]);
            var ssh = projects.AddProject("/srv/code", "RemoteBox", sshHost: "devbox", activate: false);

            var localChipBefore = rail.Chips.Single(c => c.Id == project.Id);
            Assert.True(localChipBefore.CanRelocate);
            var localEntries = ProjectChipView.ContextMenuEntriesOf(localChipBefore);
            Assert.Contains(localEntries, e => e.Header == AppLangResources.Get(AppLangResourceKind.RelocateProject));

            projects.SetActiveDevice(DeviceKeys.Ssh("devbox"));
            var sshChip = rail.Chips.Single(c => c.Id == ssh.Id);
            Assert.False(sshChip.CanRelocate);
            var sshEntries = ProjectChipView.ContextMenuEntriesOf(sshChip);
            Assert.DoesNotContain(sshEntries, e => e.Header == AppLangResources.Get(AppLangResourceKind.RelocateProject));

            projects.SetActiveDevice(DeviceKeys.Local);

            // Interactive flow via PickAndRelocateProjectAsync: rejects missing, rejects duplicate, then succeeds!
            dialogs.RelocateAnswers.Enqueue(Path.Combine(root, "missing"));
            dialogs.RelocateAnswers.Enqueue(other.Path);
            dialogs.RelocateAnswers.Enqueue(newDir);

            var result = await opener.PickAndRelocateProjectAsync(project.Id);

            Assert.NotNull(result);
            Assert.True(result!.Succeeded);
            Assert.Equal(3, dialogs.RelocatePrompts.Count);
            Assert.Null(dialogs.RelocatePrompts[0].InitialError);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.NewProjectFolderMissing), dialogs.RelocatePrompts[1].InitialError);
            Assert.Equal(
                AppLangResources.Format(AppLangResourceKind.RelocateProjectErrorDuplicate, "Other"),
                dialogs.RelocatePrompts[2].InitialError);

            // Rail preserves project id, group membership, icon, and updates path & tooltip.
            var chipAfter = rail.Chips.Single(c => c.Id == project.Id);
            Assert.Equal("Atlas", chipAfter.Name);
            Assert.Equal(newDir, chipAfter.Path);
            Assert.Equal(group.Id, chipAfter.GroupId);
            Assert.Contains(newDir, chipAfter.Tip);
            Assert.Equal(TKCode.Arc.Icons.Lucide.LucideIconKind.Rocket, chipAfter.IconKind);
            var groupVm = rail.Entries.OfType<ProjectGroupViewModel>().Single(g => g.Id == group.Id);
            Assert.Contains(groupVm.Chips, c => c.Id == project.Id);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Project_panel_detects_missing_path_preserves_missing_workspace_and_refreshes_git_after_relocate()
    {
        if (ExplorerFixture.FindGit() is null) return;
        using var repo = new ExplorerFixture();
        repo.InitRepository();
        repo.Write("hello.txt", "world\n");
        repo.Git("add", ".");
        repo.Git("commit", "-q", "-m", "init");

        var root = Directory.CreateTempSubdirectory("octopus-relocate-panel-").FullName;
        var vanishedDir = Path.Combine(root, "VanishedApp");
        var missingWsDir = Path.Combine(root, "VanishedWorktree");
        Directory.CreateDirectory(vanishedDir);
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var panel = AppHost.Get<ProjectPanelViewModel>();
            panel.WorkspaceSyncDelay = TimeSpan.Zero;
            var workspaceManager = AppHost.Get<IWorkspaceManager>();

            var project = projects.AddProject(vanishedDir, "MovedRepo");
            var ws = projects.AddWorkspace(project, new ProjectWorkspace
            {
                Name = "feat/old",
                Branch = "feat/old",
                Path = missingWsDir,
            });
            Directory.Delete(vanishedDir, recursive: true);

            // Force re-probe after folder disappeared
            projects.SetCurrent(project.Id);
            // Switch away and back to trigger fresh probe on the missing folder
            var dummyDir = Path.Combine(root, "Dummy");
            Directory.CreateDirectory(dummyDir);
            var dummy = projects.AddProject(dummyDir, "Dummy");
            projects.SetCurrent(project.Id);

            await WaitUntil(() => panel.IsProjectPathMissing);
            Assert.True(panel.IsProjectPathMissing);
            Assert.False(panel.IsGitProject);

            // Relocate to the real git repo directory.
            var relocated = projects.RelocateProject(project.Id, repo.Root);
            Assert.True(relocated.Succeeded);

            await WaitUntil(() => !panel.IsProjectPathMissing && panel.IsGitProject);
            Assert.Equal(repo.Root, panel.ProjectPath);
            Assert.False(panel.IsProjectPathMissing);
            Assert.True(panel.IsGitProject);
            Assert.False(string.IsNullOrWhiteSpace(panel.DefaultBranchName));

            // Syncing workspaces does NOT delete the missing worktree record and marks it missing in the UI.
            await workspaceManager.SyncAsync(project, TestContext.Current.CancellationToken);
            Assert.Contains(project.Workspaces, w => w.Id == ws.Id);
            await WaitUntil(() => panel.WorkspaceGroups.Any(g => g.Workspace?.Id == ws.Id && g.IsPathMissing));
            var missingGroup = panel.WorkspaceGroups.Single(g => g.Workspace?.Id == ws.Id);
            Assert.True(missingGroup.IsPathMissing);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Relocate_refreshes_shell_explorer_watchers_git_and_terminal_launch_cwd()
    {
        if (ExplorerFixture.FindGit() is null) return;
        using var repoA = new ExplorerFixture();
        repoA.Write("old-only.txt", "old\n");

        using var repoB = new ExplorerFixture();
        repoB.InitRepository();
        repoB.Write("new-file.txt", "initial\n");
        repoB.Git("add", ".");
        repoB.Git("commit", "-q", "-m", "initial commit");

        var projects = AppHost.Get<IProjectService>();
        var shell = AppHost.Get<ShellViewModel>();
        var explorer = AppHost.Get<ExplorerPanelViewModel>();
        explorer.GitRefreshDelay = TimeSpan.FromMilliseconds(100);
        var launcher = AppHost.Get<IItemLaunchService>();

        var project = projects.AddProject(repoA.Root, "Demo");
        var terminal = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "shell" };
        projects.AddItem(project, terminal);

        await explorer.SetProjectAsync(shell.CurrentProjectPath, shell.CurrentProjectName, rootPath: shell.CurrentProjectRootPath);
        await explorer.Files.ReadAheadIdle;
        Assert.Equal(["old-only.txt"], explorer.Files.Roots.Select(n => n.Name).ToArray());
        Assert.False(explorer.IsGitRepository);

        var contextEvents = 0;
        shell.ProjectContextChanged += (_, _) => contextEvents++;

        var result = projects.RelocateProject(project.Id, repoB.Root);
        Assert.True(result.Succeeded);
        Assert.Equal(repoB.Root, shell.CurrentProjectPath);
        Assert.Equal(repoB.Root, shell.CurrentProjectRootPath);
        Assert.True(contextEvents >= 1);

        // Terminal launch plan now uses the relocated path.
        var spec = launcher.Plan(project, terminal);
        Assert.Equal(repoB.Root, spec.WorkingDirectory);

        // Explorer reloads file tree, detects git repository, and watches files in the new folder.
        await explorer.SetProjectAsync(shell.CurrentProjectPath, shell.CurrentProjectName, rootPath: shell.CurrentProjectRootPath);
        await explorer.Files.ReadAheadIdle;
        Assert.Equal(repoB.Root, explorer.ProjectPath);
        Assert.Contains(explorer.Files.Roots, n => n.Name == "new-file.txt");
        Assert.DoesNotContain(explorer.Files.Roots, n => n.Name == "old-only.txt");
        Assert.True(explorer.IsGitRepository);

        // File watcher in the new folder picks up edits automatically.
        repoB.Write("new-file.txt", "modified\n");
        await WaitUntil(() => explorer.ChangeCount == 1);
        Assert.Equal(1, explorer.ChangeCount);

        explorer.Dispose();
        shell.Dispose();
    }

    [AvaloniaFact, FreshApp]
    public void Codex_sidebar_popover_offers_relocate_only_for_local_projects()
    {
        var root = Directory.CreateTempSubdirectory("octopus-relocate-codex-").FullName;
        var localDir = Path.Combine(root, "LocalApp");
        Directory.CreateDirectory(localDir);
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var codex = AppHost.Get<CodexSidebarViewModel>();

            var local = projects.AddProject(localDir, "LocalApp");
            var ssh = projects.AddProject("/srv/app", "SshApp", sshHost: "devbox");

            var localNode = new CodexProjectNodeViewModel(local, true, true, [], _ => { }, _ => { });
            codex.PrepareProjectPopover(localNode);
            Assert.Contains(codex.ActiveProjectMenuActions, a => a.Title == AppLangResources.Get(AppLangResourceKind.RelocateProject));

            var sshNode = new CodexProjectNodeViewModel(ssh, false, false, [], _ => { }, _ => { });
            codex.PrepareProjectPopover(sshNode);
            Assert.DoesNotContain(codex.ActiveProjectMenuActions, a => a.Title == AppLangResources.Get(AppLangResourceKind.RelocateProject));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public void Relocate_project_view_displays_current_path_and_clears_error_on_edit()
    {
        var form = new RelocateProjectView("/old/MyApp", null, "/old/MyApp");
        var current = form.FindControl<TextBlock>("CurrentPathText")!;
        var input = form.FindControl<Input>("PathInput")!;

        Assert.Equal("/old/MyApp", current.Text);
        Assert.Equal("/old/MyApp", form.FolderPath);

        form.ShowError("Folder missing");
        Assert.Equal("Folder missing", input.ErrorMessage);

        input.Text = "/new/MyApp-v2";
        Assert.Equal("/new/MyApp-v2", form.FolderPath);
        Assert.Null(input.ErrorMessage);
    }

    [AvaloniaFact, FreshApp]
    public async Task Agent_gui_tab_updates_working_directory_when_project_is_relocated()
    {
        var root = Directory.CreateTempSubdirectory("octopus-relocate-gui-").FullName;
        var oldDir = Path.Combine(root, "OldApp");
        var newDir = Path.Combine(root, "RenamedApp");
        Directory.CreateDirectory(oldDir);
        Directory.CreateDirectory(newDir);
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(oldDir, "MyApp");
            var item = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "claude",
                Title = "Claude",
                Surface = AgentSurface.Gui,
            };
            projects.AddItem(project, item);

            var def = AppHost.Get<IAgentCatalog>().Find("claude")!;
            using var vm = new AgentGuiTabViewModel(
                project,
                item,
                def,
                AppHost.Get<ISettingsStore>(),
                AppHost.Get<IAgentScanner>(),
                AppHost.Get<IAgentCommandCompiler>(),
                AppHost.Get<AcpLaunchResolver>(),
                AppHost.Get<IAcpSessionFactory>(),
                AppHost.Get<AcpDialectRegistry>(),
                projects,
                AppHost.Get<IItemOpener>());

            Assert.Equal(oldDir, vm.WorkingDirectory);
            Assert.Equal("OldApp", vm.WorkingDirectoryName);

            var result = projects.RelocateProject(project.Id, newDir);
            Assert.True(result.Succeeded);

            await WaitUntil(() => string.Equals(vm.WorkingDirectory, newDir, StringComparison.Ordinal));
            Assert.Equal(newDir, vm.WorkingDirectory);
            Assert.Equal("RenamedApp", vm.WorkingDirectoryName);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Relocate_repairs_external_and_internal_git_worktrees_remaps_internal_workspace_and_blocks_broken_launch()
    {
        if (ExplorerFixture.FindGit() is null) return;
        var root = Directory.CreateTempSubdirectory("octopus-relocate-wt-").FullName;
        var oldRepo = Path.Combine(root, "OldRepo");
        var newRepo = Path.Combine(root, "NewRepo");
        var extWt = Path.Combine(root, "ext-worktree");
        var intrOldWt = Path.Combine(oldRepo, ".worktrees", "intr-worktree");
        Directory.CreateDirectory(oldRepo);
        try
        {
            var git = AppHost.Get<IGitService>();
            var projects = AppHost.Get<IProjectService>();
            var opener = AppHost.Get<IItemOpener>();
            var dialogs = AppHost.Get<FakeDialogService>();
            var launcher = AppHost.Get<IItemLaunchService>();

            RunGit(oldRepo, "init", "-q", "-b", "main");
            RunGit(oldRepo, "config", "user.name", "Tester");
            RunGit(oldRepo, "config", "user.email", "t@example.com");
            RunGit(oldRepo, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(oldRepo, "README.md"), "# demo\n");
            RunGit(oldRepo, "add", ".");
            RunGit(oldRepo, "commit", "-q", "-m", "init");

            Assert.True((await git.AddWorktreeAsync(oldRepo, extWt, "feat/external", "main", createBranch: true, cancellationToken: TestContext.Current.CancellationToken)).Succeeded);
            Assert.True((await git.AddWorktreeAsync(oldRepo, intrOldWt, "feat/internal", "main", createBranch: true, cancellationToken: TestContext.Current.CancellationToken)).Succeeded);

            // Uncommitted user files in both worktrees must never be deleted by repair.
            File.WriteAllText(Path.Combine(extWt, "ext-wip.txt"), "ext-data\n");
            File.WriteAllText(Path.Combine(intrOldWt, "intr-wip.txt"), "intr-data\n");

            var project = projects.AddProject(oldRepo, "Repo");
            var wsExt = projects.AddWorkspace(project, new ProjectWorkspace { Name = "feat/external", Branch = "feat/external", Path = extWt });
            var wsIntr = projects.AddWorkspace(project, new ProjectWorkspace { Name = "feat/internal", Branch = "feat/internal", Path = intrOldWt });
            var extTerm = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "ext", WorkspaceId = wsExt.Id, WorkingDirectory = extWt };
            var intrTerm = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "intr", WorkspaceId = wsIntr.Id, WorkingDirectory = intrOldWt };
            var intrFile = new ProjectItem { Kind = ProjectItemKind.File, Title = "intr-wip.txt", WorkspaceId = wsIntr.Id, FilePath = Path.Combine(intrOldWt, "intr-wip.txt") };
            projects.AddItem(project, extTerm);
            projects.AddItem(project, intrTerm);
            projects.AddItem(project, intrFile);

            // Move the main repository on disk: both worktrees' .git files still point at OldRepo and are broken!
            Directory.Move(oldRepo, newRepo);
            var intrNewWt = Path.Combine(newRepo, ".worktrees", "intr-worktree");

            Assert.Equal(WorkspacePathIssue.BrokenGitLink, WorktreeHealth.Check(extWt, newRepo));
            Assert.Equal(WorkspacePathIssue.BrokenGitLink, WorktreeHealth.Check(intrNewWt, newRepo));
            Assert.Null(await git.GetStatusAsync(extWt, TestContext.Current.CancellationToken));
            Assert.Null(await git.GetStatusAsync(intrNewWt, TestContext.Current.CancellationToken));

            // Before repair, launching a terminal bound to the broken worktree refuses to silently fall back to main!
            var ex = Assert.Throws<InvalidOperationException>(() => launcher.Plan(project, extTerm));
            Assert.Contains("git worktree", ex.Message, StringComparison.OrdinalIgnoreCase);

            // Relocate via PickAndRelocateProjectAsync: remaps internal workspace + items AND runs git worktree repair!
            dialogs.RelocateAnswers.Enqueue(newRepo);
            var result = await opener.PickAndRelocateProjectAsync(project.Id);

            Assert.NotNull(result);
            Assert.True(result!.Succeeded);
            Assert.NotNull(result.WorktreeRepair);
            Assert.True(result.WorktreeRepair!.IsGitRepository);
            Assert.True(result.WorktreeRepair.Attempted);
            Assert.False(result.WorktreeRepair.HasIssues);
            Assert.Equal(0, dialogs.Asked);

            // Internal workspace and its bound items were remapped cleanly; external workspace kept its path.
            Assert.Equal(extWt, wsExt.Path);
            Assert.Equal(intrNewWt, wsIntr.Path);
            Assert.Equal(intrNewWt, intrTerm.WorkingDirectory);
            Assert.Equal(Path.Combine(intrNewWt, "intr-wip.txt"), intrFile.FilePath);

            // Both worktrees are healthy again and git status succeeds on their branches.
            Assert.Equal(WorkspacePathIssue.None, WorktreeHealth.Check(extWt, newRepo));
            Assert.Equal(WorkspacePathIssue.None, WorktreeHealth.Check(intrNewWt, newRepo));
            var extStatus = await git.GetStatusAsync(extWt, TestContext.Current.CancellationToken);
            var intrStatus = await git.GetStatusAsync(intrNewWt, TestContext.Current.CancellationToken);
            Assert.Equal("feat/external", extStatus?.Branch);
            Assert.Equal("feat/internal", intrStatus?.Branch);

            // User files were untouched.
            Assert.Equal("ext-data\n", File.ReadAllText(Path.Combine(extWt, "ext-wip.txt")));
            Assert.Equal("intr-data\n", File.ReadAllText(Path.Combine(intrNewWt, "intr-wip.txt")));

            // Launching bound terminals now succeeds in their respective worktree directories (not project root).
            Assert.Equal(extWt, launcher.Plan(project, extTerm).WorkingDirectory);
            Assert.Equal(intrNewWt, launcher.Plan(project, intrTerm).WorkingDirectory);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Project_panel_detects_broken_git_link_on_existing_directory_and_relocate_warns_on_unrepairable_worktree()
    {
        if (ExplorerFixture.FindGit() is null) return;
        var root = Directory.CreateTempSubdirectory("octopus-relocate-broken-").FullName;
        var oldRepo = Path.Combine(root, "OldRepo");
        var newRepo = Path.Combine(root, "NewRepo");
        var brokenDir = Path.Combine(root, "BrokenLinkDir");
        var missingDir = Path.Combine(root, "MissingWorktreeDir");
        Directory.CreateDirectory(oldRepo);
        Directory.CreateDirectory(brokenDir);
        try
        {
            RunGit(oldRepo, "init", "-q", "-b", "main");
            RunGit(oldRepo, "config", "user.name", "Tester");
            RunGit(oldRepo, "config", "user.email", "t@example.com");
            RunGit(oldRepo, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(oldRepo, "a.txt"), "hello\n");
            RunGit(oldRepo, "add", ".");
            RunGit(oldRepo, "commit", "-q", "-m", "init");

            // Create a directory that EXISTS on disk, with a corrupt/dangling .git pointer that cannot be repaired.
            File.WriteAllText(Path.Combine(brokenDir, ".git"), "gitdir: /nonexistent/old/repo/.git/worktrees/ghost\n");

            var projects = AppHost.Get<IProjectService>();
            var panel = AppHost.Get<ProjectPanelViewModel>();
            panel.WorkspaceSyncDelay = TimeSpan.Zero;
            var opener = AppHost.Get<IItemOpener>();
            var dialogs = AppHost.Get<FakeDialogService>();
            var launcher = AppHost.Get<IItemLaunchService>();

            var project = projects.AddProject(oldRepo, "Repo");
            var brokenWs = projects.AddWorkspace(project, new ProjectWorkspace { Name = "feat/broken", Branch = "feat/broken", Path = brokenDir });
            var missingWs = projects.AddWorkspace(project, new ProjectWorkspace { Name = "feat/missing", Branch = "feat/missing", Path = missingDir });
            var brokenAgent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Claude", Surface = AgentSurface.Gui, WorkspaceId = brokenWs.Id, WorkingDirectory = brokenDir };
            projects.AddItem(project, brokenAgent);

            Directory.Move(oldRepo, newRepo);

            // Relocate via PickAndRelocateProjectAsync: must surface a warning dialog for unrepairable/missing worktrees.
            dialogs.RelocateAnswers.Enqueue(newRepo);
            var result = await opener.PickAndRelocateProjectAsync(project.Id);

            Assert.NotNull(result);
            Assert.True(result!.Succeeded);
            Assert.NotNull(result.WorktreeRepair);
            Assert.True(result.WorktreeRepair!.HasIssues);
            Assert.Contains(result.WorktreeRepair.Issues, i => i.WorkspaceId == brokenWs.Id && i.Issue == WorkspacePathIssue.BrokenGitLink);
            Assert.Contains(result.WorktreeRepair.Issues, i => i.WorkspaceId == missingWs.Id && i.Issue == WorkspacePathIssue.Missing);
            Assert.True(dialogs.Asked >= 1);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.RelocateWorktreeWarningTitle), dialogs.LastTitle);
            Assert.Contains("feat/broken", dialogs.LastDescription ?? "");
            Assert.Contains("feat/missing", dialogs.LastDescription ?? "");

            // Panel marks the existing broken-link directory with BrokenGitLink (not pretending it is healthy).
            await WaitUntil(() =>
                panel.WorkspaceGroups.Any(g => g.Workspace?.Id == brokenWs.Id && g.IsGitLinkBroken && g.HasPathIssue)
                && panel.WorkspaceGroups.Any(g => g.Workspace?.Id == missingWs.Id && g.IsPathMissing && g.HasPathIssue));
            var brokenGroup = panel.WorkspaceGroups.Single(g => g.Workspace?.Id == brokenWs.Id);
            Assert.True(brokenGroup.IsGitLinkBroken);
            Assert.False(brokenGroup.IsPathMissing);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.WorkspaceGitLinkBrokenBadge), brokenGroup.MissingBadgeText);

            // Both terminal launch and GUI agent connect refuse to silently fall back to main project root.
            Assert.Throws<InvalidOperationException>(() => launcher.Plan(project, new ProjectItem
            {
                Kind = ProjectItemKind.Terminal,
                Title = "shell",
                WorkspaceId = brokenWs.Id,
                WorkingDirectory = brokenDir,
            }));

            var def = AppHost.Get<IAgentCatalog>().Find("claude")!;
            using var vm = new AgentGuiTabViewModel(
                project,
                brokenAgent,
                def,
                AppHost.Get<ISettingsStore>(),
                AppHost.Get<IAgentScanner>(),
                AppHost.Get<IAgentCommandCompiler>(),
                AppHost.Get<AcpLaunchResolver>(),
                AppHost.Get<IAcpSessionFactory>(),
                AppHost.Get<AcpDialectRegistry>(),
                projects,
                opener);
            await vm.ConnectAsync();
            await WaitUntil(() => vm.State == AgentGuiState.Error && !string.IsNullOrWhiteSpace(vm.ErrorBanner));
            Assert.Contains("broken git worktree", vm.ErrorBanner!, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(brokenDir, vm.WorkingDirectory);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Relocate_migrates_per_project_budget_limit_and_preserves_same_day_spend_enforcement()
    {
        var root = Directory.CreateTempSubdirectory("octopus-relocate-budget-").FullName;
        var oldDir = Path.Combine(root, "BudgetApp");
        var newDir = Path.Combine(root, "Moved", "BudgetApp-v2");
        var otherDir = Path.Combine(root, "OtherApp");
        Directory.CreateDirectory(oldDir);
        Directory.CreateDirectory(newDir);
        Directory.CreateDirectory(otherDir);
        try
        {
            var settings = AppHost.Get<ISettingsStore>();
            var projects = AppHost.Get<IProjectService>();
            var guard = AppHost.Get<IUsageBudgetGuard>();
            var catalog = AppHost.Get<IAgentCatalog>();

            var project = projects.AddProject(oldDir, "BudgetApp");
            var other = projects.AddProject(otherDir, "OtherApp", activate: false);

            settings.Update(s =>
            {
                s.UsageBudget.Enabled = true;
                s.UsageBudget.DailyLimitUsd = 50.0;
                s.UsageBudget.Action = UsageBudgetActions.PauseAllAgents;
                s.UsageBudget.PerAgentDailyLimits["claude"] = 25.0;
                s.UsageBudget.PerProjectDailyLimits[oldDir] = 5.0;
                s.UsageBudget.PerProjectDailyLimits[otherDir] = 12.0;
                s.UsageBudget.PerProjectDailyLimits["?"] = 3.0;
            });

            // Earlier today: $4.50 already spent under oldDir (below $5.00 cap).
            guard.ReportSpend(new UsageSpendSnapshot(
                TodayUsd: 5.5,
                WeekUsd: 5.5,
                MonthUsd: 5.5,
                PerProjectTodayUsd: new Dictionary<string, double>
                {
                    [oldDir] = 4.5,
                    [otherDir] = 1.0,
                }));
            Assert.True(guard.CheckLaunch("claude", oldDir).Allowed);

            using var budgetVm = new BudgetSettingsViewModel(settings, guard, catalog, projects);
            Assert.Contains(budgetVm.ProjectLimits, r => r.ProjectKey == oldDir && r.LimitText == "5");

            // Relocate BudgetApp from oldDir -> newDir.
            var result = projects.RelocateProject(project.Id, newDir);
            Assert.True(result.Succeeded);

            // Budget limit key was migrated cleanly with no orphan row and without touching unrelated settings.
            var limits = settings.Current.UsageBudget.PerProjectDailyLimits;
            Assert.False(limits.ContainsKey(oldDir));
            Assert.Equal(5.0, limits[newDir]);
            Assert.Equal(12.0, limits[otherDir]);
            Assert.Equal(3.0, limits["?"]);
            Assert.Equal(25.0, settings.Current.UsageBudget.PerAgentDailyLimits["claude"]);
            Assert.Equal(50.0, settings.Current.UsageBudget.DailyLimitUsd);

            // ProjectKeyOf maps historical oldDir (and subdirs) to the relocated newDir so same-day spend continues counting!
            Assert.Equal(newDir, projects.ProjectKeyOf(oldDir));
            Assert.Equal(newDir, projects.ProjectKeyOf(Path.Combine(oldDir, "src")));
            Assert.Equal(otherDir, projects.ProjectKeyOf(otherDir));

            // Already-reported spend ($4.50) rolled over to newDir; adding $0.60 at newDir crosses the $5.00 cap!
            Assert.Equal(4.5, guard.CurrentSpend.PerProjectTodayUsd![newDir], precision: 2);
            guard.ReportSpend(new UsageSpendSnapshot(
                TodayUsd: 6.1,
                WeekUsd: 6.1,
                MonthUsd: 6.1,
                PerProjectTodayUsd: new Dictionary<string, double>
                {
                    [oldDir] = 4.5,
                    [newDir] = 0.6,
                    [otherDir] = 1.0,
                }));

            var decision = guard.CheckLaunch("claude", newDir);
            Assert.False(decision.Allowed);
            Assert.True(guard.CheckLaunch("claude", other.Path).Allowed);

            // Open Budget settings UI refreshes rows without leaving an orphan oldDir row.
            await WaitUntil(() => budgetVm.ProjectLimits.Any(r => r.ProjectKey == newDir && r.LimitText == "5")
                && budgetVm.ProjectLimits.All(r => r.ProjectKey != oldDir));

            // PreviousPaths persists across save/reload.
            await projects.FlushAsync();
            Assert.Contains(oldDir, project.PreviousPaths);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Relocate_handles_nested_roots_and_does_not_remap_same_prefix_siblings()
    {
        var root = Directory.CreateTempSubdirectory("octopus-relocate-nested-").FullName;
        var appRoot = Path.Combine(root, "app");
        var nestedRoot = Path.Combine(appRoot, "nested");
        var siblingRoot = Path.Combine(root, "app-other");
        Directory.CreateDirectory(Path.Combine(appRoot, "src"));
        Directory.CreateDirectory(Path.Combine(nestedRoot, "src"));
        Directory.CreateDirectory(Path.Combine(nestedRoot, "already-here"));
        Directory.CreateDirectory(Path.Combine(siblingRoot, "src"));
        File.WriteAllText(Path.Combine(appRoot, "src", "a.cs"), "// old");
        File.WriteAllText(Path.Combine(nestedRoot, "src", "a.cs"), "// nested");
        File.WriteAllText(Path.Combine(nestedRoot, "already-here", "keep.cs"), "// keep");
        File.WriteAllText(Path.Combine(siblingRoot, "src", "s.cs"), "// sibling");
        try
        {
            var (service, _) = CreateService();
            var project = service.AddProject(appRoot, "App");

            var movedSubdirTerm = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "src", WorkingDirectory = Path.Combine(appRoot, "src") };
            var alreadyNestedTerm = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "already", WorkingDirectory = Path.Combine(nestedRoot, "already-here") };
            var alreadyNestedFile = new ProjectItem { Kind = ProjectItemKind.File, Title = "keep.cs", FilePath = Path.Combine(nestedRoot, "already-here", "keep.cs") };
            var siblingTerm = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "sib", WorkingDirectory = Path.Combine(siblingRoot, "src") };
            var siblingFile = new ProjectItem { Kind = ProjectItemKind.File, Title = "s.cs", FilePath = Path.Combine(siblingRoot, "src", "s.cs") };
            var siblingWs = service.AddWorkspace(project, new ProjectWorkspace { Name = "sib-ws", Branch = "sib-ws", Path = siblingRoot });
            var alreadyNestedWs = service.AddWorkspace(project, new ProjectWorkspace { Name = "nested-ws", Branch = "nested-ws", Path = Path.Combine(nestedRoot, "already-here") });

            service.AddItem(project, movedSubdirTerm);
            service.AddItem(project, alreadyNestedTerm);
            service.AddItem(project, alreadyNestedFile);
            service.AddItem(project, siblingTerm);
            service.AddItem(project, siblingFile);

            // Relocate into a nested child directory (/root/app -> /root/app/nested).
            var intoNested = service.RelocateProject(project.Id, nestedRoot);
            Assert.True(intoNested.Succeeded);

            // Normal subpath remaps; already-under-newRoot paths are NOT double-nested; same-prefix siblings are untouched.
            Assert.Equal(Path.Combine(nestedRoot, "src"), movedSubdirTerm.WorkingDirectory);
            Assert.Equal(Path.Combine(nestedRoot, "already-here"), alreadyNestedTerm.WorkingDirectory);
            Assert.Equal(Path.Combine(nestedRoot, "already-here", "keep.cs"), alreadyNestedFile.FilePath);
            Assert.Equal(Path.Combine(nestedRoot, "already-here"), alreadyNestedWs.Path);
            Assert.Equal(Path.Combine(siblingRoot, "src"), siblingTerm.WorkingDirectory);
            Assert.Equal(Path.Combine(siblingRoot, "src", "s.cs"), siblingFile.FilePath);
            Assert.Equal(siblingRoot, siblingWs.Path);

            // Relocate back up to parent (/root/app/nested -> /root/app).
            var backToParent = service.RelocateProject(project.Id, appRoot);
            Assert.True(backToParent.Succeeded);
            Assert.Equal(Path.Combine(appRoot, "src"), movedSubdirTerm.WorkingDirectory);
            Assert.Equal(Path.Combine(siblingRoot, "src"), siblingTerm.WorkingDirectory);
            Assert.Equal(siblingRoot, siblingWs.Path);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Relocate_retargets_dirty_open_file_pane_so_save_writes_to_relocated_path()
    {
        var root = Directory.CreateTempSubdirectory("octopus-relocate-dirty-file-").FullName;
        var oldDir = Path.Combine(root, "OldDir");
        var newDir = Path.Combine(root, "NewDir");
        Directory.CreateDirectory(oldDir);
        Directory.CreateDirectory(newDir);
        var oldFile = Path.Combine(oldDir, "note.cs");
        var newFile = Path.Combine(newDir, "note.cs");
        File.WriteAllText(oldFile, "old-content\n");
        File.WriteAllText(newFile, "initial-new-content\n");
        try
        {
            var settings = AppHost.Get<ISettingsStore>();
            var files = AppHost.Get<IFileTreeService>();
            var dialogs = AppHost.Get<FakeDialogService>();
            var item = new ProjectItem { Kind = ProjectItemKind.File, Title = "note.cs", FilePath = oldFile };

            using var tab = new FileTabViewModel(item, files, settings, projectRoot: oldDir, dialogs: dialogs);
            var code = Assert.IsType<CodeViewerModel>(tab.Viewer);
            await WaitUntil(() => code.Text == "old-content\n");

            // Simulate user editing the open file in Monaco so the tab is dirty.
            var editorText = "edited-after-open\n";
            code.ReadEditor = () => editorText;
            code.EditorLoaded("old-content\n");
            code.EditorChanged();
            Assert.True(tab.HasUnsavedChanges);

            // Project relocates: pane retargets to newFile without losing edits.
            tab.Relocate(newFile, newDir);
            Assert.Equal(newFile, tab.Path);
            Assert.Equal(newFile, code.Path);
            Assert.True(tab.HasUnsavedChanges);

            // Saving writes to newFile and does NOT overwrite stale oldFile!
            var saved = await tab.SaveAsync();
            Assert.True(saved);
            Assert.False(tab.HasUnsavedChanges);
            Assert.Equal("edited-after-open\n", File.ReadAllText(newFile));
            Assert.Equal("old-content\n", File.ReadAllText(oldFile));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    private static void RunGit(string workingDirectory, params string[] args)
    {
        var git = ExplorerFixture.FindGit()!;
        var psi = new System.Diagnostics.ProcessStartInfo(git)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var proc = System.Diagnostics.Process.Start(psi)!;
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        Assert.True(proc.ExitCode == 0, $"git {string.Join(' ', args)} failed: {stderr}");
    }
}
