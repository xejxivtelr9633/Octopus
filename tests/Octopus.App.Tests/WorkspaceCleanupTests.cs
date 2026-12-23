using AwA.Arc;
using AwAUI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.Composition;
using Octopus.App.Dialogs;
using Octopus.App.Services;
using Octopus.App.Services.Workspaces;
using Octopus.Core.Projects;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class WorkspaceCleanupTests
{
    [Fact]
    public async Task Auto_cleanup_removes_merged_workspaces_but_keeps_commits_added_after_the_merge()
    {
        var ct = TestContext.Current.CancellationToken;
        var tasks = new StubGitHubTasks();
        using var host = await StartAsync(ct, tasks);
        var (project, repo) = await AddProjectWithRemoteAsync(host, ct);
        var merged = AddWorkspace(host, project, repo, "feat/merged");
        Commit(merged, "a.txt");
        LiveRuntimeTestHost.RunGit(repo, "merge", "--no-ff", "-q", "-m", "merge", "feat/merged");
        LiveRuntimeTestHost.RunGit(repo, "push", "-q", "origin", "main");
        var squashed = AddWorkspace(host, project, repo, "feat/squashed");
        Commit(squashed, "b.txt");
        var continued = AddWorkspace(host, project, repo, "feat/continued");
        Commit(continued, "c.txt");
        tasks.Merged =
        [
            new PullRequestMergeInfo(1, "feat/squashed", Head(squashed), DateTimeOffset.UtcNow, "https://example.invalid/1"),
            new PullRequestMergeInfo(2, "feat/continued", Head(continued), DateTimeOffset.UtcNow, "https://example.invalid/2"),
        ];
        Commit(continued, "after-merge.txt");
        AwAppHost.Get<ISettingsStore>().Update(static s => s.WorkspaceCleanup.DeleteMerged = true);

        var summary = await host.Runtime.WorkspaceCleanup!.RunAutoCleanupAsync(isAutomatic: false, ct);

        Assert.Equal(2, summary.RemovedCount);
        Assert.Equal(2, summary.BranchesDeletedCount);
        Assert.False(Directory.Exists(merged.Path));
        Assert.False(Directory.Exists(squashed.Path));
        Assert.True(Directory.Exists(continued.Path));
        Assert.Equal(continued.Id, Assert.Single(project.Workspaces).Id);
        var branches = LiveRuntimeTestHost.RunGit(repo, "branch", "--format=%(refname:short)");
        Assert.DoesNotContain("feat/merged", branches, StringComparison.Ordinal);
        Assert.DoesNotContain("feat/squashed", branches, StringComparison.Ordinal);
        Assert.Contains("feat/continued", branches, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Auto_cleanup_never_removes_pinned_running_dirty_or_unpushed_workspaces()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await StartAsync(ct, new StubGitHubTasks());
        var (project, repo) = await AddProjectWithRemoteAsync(host, ct);
        var pinned = AddWorkspace(host, project, repo, "feat/pinned");
        AwAppHost.Get<IProjectService>().SetWorkspacePinned(project, pinned.Id, true);
        var running = AddWorkspace(host, project, repo, "feat/running");
        AwAppHost.Get<IProjectService>().AddItem(
            project,
            new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Agent", WorkspaceId = running.Id },
            activate: false);
        var dirty = AddWorkspace(host, project, repo, "feat/dirty");
        await File.WriteAllTextAsync(Path.Combine(dirty.Path, "draft.txt"), "draft", ct);
        var unpushed = AddWorkspace(host, project, repo, "feat/unpushed");
        Commit(unpushed, "local.txt");
        var idle = AddWorkspace(host, project, repo, "feat/idle");
        AwAppHost.Get<ISettingsStore>().Update(static s =>
        {
            s.WorkspaceCleanup.DeleteMerged = true;
            s.WorkspaceCleanup.DeleteUnchanged = true;
            s.WorkspaceCleanup.UnchangedGraceHours = 0;
        });
        var cleanup = host.Runtime.WorkspaceCleanup!;

        var protections = (await cleanup.InspectAllAsync(fetchRemotes: false, ct)).ToDictionary(static c => c.Workspace.Id, static c => c.Protections);
        Assert.True(protections[pinned.Id].HasFlag(WorkspaceProtectionReason.Pinned));
        Assert.True(protections[running.Id].HasFlag(WorkspaceProtectionReason.RunningSession));
        Assert.True(protections[dirty.Id].HasFlag(WorkspaceProtectionReason.UncommittedChanges));
        Assert.True(protections[unpushed.Id].HasFlag(WorkspaceProtectionReason.UnpushedCommits));

        var summary = await cleanup.RunAutoCleanupAsync(isAutomatic: false, ct);

        Assert.Equal(1, summary.RemovedCount);
        Assert.False(Directory.Exists(idle.Path));
        Assert.All([pinned, running, dirty, unpushed], static w => Assert.True(Directory.Exists(w.Path)));
        Assert.Equal(4, project.Workspaces.Count);
    }

    [Fact]
    public async Task Work_that_appears_after_the_inspection_is_not_deleted()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await StartAsync(ct, new StubGitHubTasks());
        var (project, repo) = await AddProjectWithRemoteAsync(host, ct);
        var workspace = AddWorkspace(host, project, repo, "feat/race");
        var opened = host.Runtime.PromptInspectWorkspacesAsync(ct);
        var request = Assert.IsType<AwInspectWorkspacesRequest>(host.Runtime.Dialogs.ActivePayload);
        var item = Assert.Single(await request.OnRefreshAsync!(ct));
        Assert.False(item.RequiresForceWarning);

        var draft = Path.Combine(workspace.Path, "new-work.txt");
        await File.WriteAllTextAsync(draft, "important", ct);
        var outcome = await request.OnRemoveSelectedAsync!([new(workspace.Id, item.RequiresForceWarning)], ct);

        Assert.Contains(workspace.DisplayName, outcome.Warning, StringComparison.Ordinal);
        Assert.True(File.Exists(draft));
        Assert.Single(project.Workspaces);

        // Once the warning has been shown, the user may still discard the work.
        item = Assert.Single(await request.OnRefreshAsync(ct));
        Assert.True(item.RequiresForceWarning);
        outcome = await request.OnRemoveSelectedAsync([new(workspace.Id, item.RequiresForceWarning)], ct);
        Assert.Null(outcome.Warning);
        Assert.False(Directory.Exists(workspace.Path));
        Assert.Empty(project.Workspaces);

        host.Runtime.Dialogs.Cancel();
        await opened;
    }

    [Fact]
    public async Task A_worktree_git_refuses_to_remove_stays_in_the_project()
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = await StartAsync(ct, new StubGitHubTasks());
        var (project, repo) = await AddProjectWithRemoteAsync(host, ct);
        var workspace = AddWorkspace(host, project, repo, "feat/locked");
        LiveRuntimeTestHost.RunGit(repo, "worktree", "lock", workspace.Path);

        var summary = await host.Runtime.WorkspaceCleanup!.CleanSelectedAsync(
            [new WorkspaceCleanupSelection(project, workspace, AllowForceRemoval: false)], ct);

        Assert.Equal(1, summary.FailedCount);
        Assert.False(string.IsNullOrWhiteSpace(Assert.Single(summary.Results).Error));
        Assert.True(Directory.Exists(workspace.Path));
        Assert.Single(project.Workspaces);
    }

    [Fact]
    public async Task Dialog_removes_only_after_selection_and_warns_about_work_at_risk()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var items = new List<AwInspectWorkspaceItem>
        {
            new("done", "Octopus", "feat/done", "~/done", IsRecommended: true, Badges: [new("Merged", BadgeVariant.Success)]),
            new("risky", "Octopus", "feat/risky", "~/risky", IsProtected: true, RequiresForceWarning: true),
            new("pinned", "Octopus", "feat/pinned", "~/pinned", IsPinned: true, IsProtected: true, CanSelect: false),
        };
        IReadOnlyList<AwInspectWorkspaceSelection>? removed = null;
        var dialog = new AwInspectWorkspacesDialogView
        {
            Request = new AwInspectWorkspacesRequest(
                items,
                OnRefreshAsync: _ => Task.FromResult<IReadOnlyList<AwInspectWorkspaceItem>>([.. items]),
                OnRemoveSelectedAsync: (selections, _) =>
                {
                    removed = selections;
                    items.RemoveAll(i => selections.Any(s => s.WorkspaceId == i.WorkspaceId));
                    return Task.FromResult(new AwInspectWorkspacesOutcome("removed"));
                }),
        };
        using var mounted = session.MountNode(dialog, new Size(740, 640));

        mounted.ClickAttribute("data-dialog-action", "remove-selected");
        Assert.Null(removed);

        mounted.ClickAttribute("data-dialog-action", "select-suggested");
        Assert.Equal(["done"], dialog.SelectedIds);
        Assert.False(dialog.ShowsForceWarning);

        dialog.SetSelected("pinned", selected: true);
        dialog.SetSelected("risky", selected: true);
        session.PumpFrames(2);
        Assert.DoesNotContain("pinned", dialog.SelectedIds);
        Assert.NotNull(mounted.FindByAttribute("data-dialog-warning", "force"));

        await dialog.RemoveSelectedAsync(ct);
        Assert.Equal([new("done", false), new("risky", true)], removed!);
        Assert.Equal("pinned", Assert.Single(dialog.CurrentWorkspaces).WorkspaceId);
        Assert.Empty(dialog.SelectedIds);
    }

    private static Task<LiveRuntimeTestHost> StartAsync(CancellationToken ct, IGitHubTaskProvider tasks) =>
        LiveRuntimeTestHost.StartAsync(ct, services =>
        {
            services.Replace(ServiceDescriptor.Singleton(tasks));
            services.AddSingleton(new WorkspaceCleanupOptions { AutoStart = false });
        });

    private static async Task<(Project Project, string Repository)> AddProjectWithRemoteAsync(LiveRuntimeTestHost host, CancellationToken ct)
    {
        var repo = await host.AddGitProjectAsync("cleanup-repo", ct);
        var remote = Path.Combine(host.Root, "origin.git");
        LiveRuntimeTestHost.RunGit(host.Root, "init", "--bare", "-q", remote);
        LiveRuntimeTestHost.RunGit(repo, "remote", "add", "origin", remote);
        LiveRuntimeTestHost.RunGit(repo, "push", "-q", "-u", "origin", "main");
        LiveRuntimeTestHost.RunGit(repo, "symbolic-ref", "refs/remotes/origin/HEAD", "refs/remotes/origin/main");
        return (host.Runtime.CurrentProject!, repo);
    }

    private static ProjectWorkspace AddWorkspace(LiveRuntimeTestHost host, Project project, string repo, string branch)
    {
        var path = Path.Combine(host.Root, "worktrees", branch.Replace('/', '-'));
        LiveRuntimeTestHost.RunGit(repo, "worktree", "add", "-q", "-b", branch, path, "main");
        return AwAppHost.Get<IProjectService>().AddWorkspace(project, new ProjectWorkspace
        {
            Name = branch,
            Branch = branch,
            Path = path,
            BaseRef = "main",
            InitialHead = LiveRuntimeTestHost.RunGit(repo, "rev-parse", "main").Trim(),
        });
    }

    private static void Commit(ProjectWorkspace workspace, string file)
    {
        File.WriteAllText(Path.Combine(workspace.Path, file), file);
        LiveRuntimeTestHost.RunGit(workspace.Path, "add", ".");
        LiveRuntimeTestHost.RunGit(workspace.Path, "commit", "-q", "-m", file);
    }

    private static string Head(ProjectWorkspace workspace) => LiveRuntimeTestHost.RunGit(workspace.Path, "rev-parse", "HEAD").Trim();

    private sealed class StubGitHubTasks : IGitHubTaskProvider
    {
        public IReadOnlyList<PullRequestMergeInfo> Merged { get; set; } = [];

        public Task<TaskProviderResult> ListIssuesAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TaskProviderResult(true, null, []));

        public Task<TaskProviderResult> ListPullRequestsAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TaskProviderResult(true, null, []));

        public Task<IReadOnlyList<PullRequestMergeInfo>> ListMergedPullRequestsAsync(
            string repositoryRoot, CancellationToken cancellationToken = default) => Task.FromResult(Merged);
    }
}
