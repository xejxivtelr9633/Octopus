using System.Diagnostics;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.Services.Workspaces;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Git;
using Octopus.Platform;
using Octopus.Platform.Unix;
using Xunit;

namespace Octopus.App.Tests.Workspaces;

/// <summary>Tests for Issue #76 multi-worktree convergence service (preflight checks, merge/combine/cherry-pick strategies, conflicts, and agent prompts).</summary>
public sealed class WorkspaceConvergenceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octopus-converge-app-").FullName;
    private readonly string _repo;
    private readonly string? _gitExe;
    private readonly GitService _git;

    public WorkspaceConvergenceTests()
    {
        _repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(_repo);
        var locator = new UnixExecutableLocator();
        _gitExe = locator.FindAll("git", Environment.GetEnvironmentVariable("PATH")).FirstOrDefault();
        _git = new GitService(new ProcessRunner(), locator, new StubLoginEnvironment());
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public async Task Issue76_Preflight_BlocksDirtyTarget_And_ListsWorktreesToDelete()
    {
        if (_gitExe is null) return;
        var ct = TestContext.Current.CancellationToken;

        InitRepo();
        WriteAndCommit(_repo, "base.txt", "v1\n", "init");

        var wsKeep = await CreateWorktreeAsync("feat-keep", ct);
        var wsDiscard = await CreateWorktreeAsync("feat-discard", ct);
        var project = new Project { Name = "demo", Path = _repo, Workspaces = [wsKeep, wsDiscard] };

        var service = CreateService();

        // Dirty the target repo
        await File.WriteAllTextAsync(Path.Combine(_repo, "base.txt"), "dirty\n", ct);

        var blocked = await service.EvaluatePreflightAsync(new ConvergenceRequest(
            project,
            "main",
            ConvergenceStrategy.SequentialMerge,
            RebaseBeforeMerge: false,
            KeepWorkspaceIds: [wsKeep.Id],
            DiscardWorkspaceIds: [wsDiscard.Id],
            RemoveMergedWorkspaces: true), ct);

        Assert.False(blocked.CanProceed);
        Assert.False(blocked.TargetBranchClean);
        Assert.Contains("feat-keep", blocked.BranchesToDelete);
        Assert.Contains("feat-discard", blocked.BranchesToDelete);
    }

    [Fact]
    public async Task Issue76_SequentialMerge_MergesKeptBranches_And_RemovesDiscardedWorktree()
    {
        if (_gitExe is null) return;
        var ct = TestContext.Current.CancellationToken;

        InitRepo();
        WriteAndCommit(_repo, "base.txt", "v1\n", "init");

        var wsKeep = await CreateWorktreeAsync("feat-keep", ct);
        WriteAndCommit(wsKeep.Path, "feature.txt", "hello from keep\n", "add feature");

        var wsDiscard = await CreateWorktreeAsync("feat-discard", ct);
        WriteAndCommit(wsDiscard.Path, "unused.txt", "discard me\n", "add unused");

        var project = new Project { Name = "demo", Path = _repo, Workspaces = [wsKeep, wsDiscard] };
        var fakeWsMgr = new StubWorkspaceManager(_git);
        var service = CreateService(fakeWsMgr);

        var res = await service.ExecuteAsync(new ConvergenceRequest(
            project,
            "main",
            ConvergenceStrategy.SequentialMerge,
            RebaseBeforeMerge: false,
            KeepWorkspaceIds: [wsKeep.Id],
            DiscardWorkspaceIds: [wsDiscard.Id],
            RemoveMergedWorkspaces: false), ct);

        Assert.True(res.Succeeded, res.Error);
        Assert.False(res.HasConflicts);
        Assert.Contains("feat-keep", res.MergedBranches);
        Assert.Contains("feat-discard", res.RemovedWorkspaces);
        Assert.True(File.Exists(Path.Combine(_repo, "feature.txt")));
        Assert.False(File.Exists(Path.Combine(_repo, "unused.txt")));
    }

    [Fact]
    public async Task Issue76_SequentialMerge_HaltsAndReportsConflictDetails()
    {
        if (_gitExe is null) return;
        var ct = TestContext.Current.CancellationToken;

        InitRepo();
        WriteAndCommit(_repo, "conflict.txt", "base\n", "init");

        var wsA = await CreateWorktreeAsync("feat-a", ct);
        WriteAndCommit(wsA.Path, "conflict.txt", "version A\n", "edit A");

        var wsB = await CreateWorktreeAsync("feat-b", ct);
        WriteAndCommit(wsB.Path, "conflict.txt", "version B\n", "edit B");

        var project = new Project { Name = "demo", Path = _repo, Workspaces = [wsA, wsB] };
        var service = CreateService();

        var res = await service.ExecuteAsync(new ConvergenceRequest(
            project,
            "main",
            ConvergenceStrategy.SequentialMerge,
            RebaseBeforeMerge: false,
            KeepWorkspaceIds: [wsA.Id, wsB.Id],
            DiscardWorkspaceIds: []), ct);

        Assert.False(res.Succeeded);
        Assert.True(res.HasConflicts);
        Assert.Equal("feat-b", res.ConflictingBranch);
        Assert.Contains("conflict.txt", res.ConflictedPaths);

        var prompt = service.BuildConflictResolutionPrompt("main", res.ConflictingBranch!, res.ConflictedPaths);
        Assert.Contains("conflict.txt", prompt);
        Assert.Contains("feat-b", prompt);
    }

    [Fact]
    public async Task Issue76_CombineIntoBranch_CreatesIntegrationBranchAndMergesAll()
    {
        if (_gitExe is null) return;
        var ct = TestContext.Current.CancellationToken;

        InitRepo();
        WriteAndCommit(_repo, "base.txt", "v1\n", "init");

        var wsA = await CreateWorktreeAsync("feat-a", ct);
        WriteAndCommit(wsA.Path, "a.txt", "a\n", "add a");

        var wsB = await CreateWorktreeAsync("feat-b", ct);
        WriteAndCommit(wsB.Path, "b.txt", "b\n", "add b");

        var project = new Project { Name = "demo", Path = _repo, Workspaces = [wsA, wsB] };
        var service = CreateService();

        var res = await service.ExecuteAsync(new ConvergenceRequest(
            project,
            "main",
            ConvergenceStrategy.CombineIntoBranch,
            RebaseBeforeMerge: false,
            KeepWorkspaceIds: [wsA.Id, wsB.Id],
            DiscardWorkspaceIds: [],
            IntegrationBranchName: "converge/combined"), ct);

        Assert.True(res.Succeeded, res.Error);
        Assert.Equal("converge/combined", res.CreatedBranch);
        Assert.True(File.Exists(Path.Combine(_repo, "a.txt")));
        Assert.True(File.Exists(Path.Combine(_repo, "b.txt")));
    }

    [Fact]
    public async Task Issue111_DiscardUnmergedBranch_PreservesBranchUnlessExplicitlyForced()
    {
        if (_gitExe is null) return;
        var ct = TestContext.Current.CancellationToken;

        InitRepo();
        WriteAndCommit(_repo, "base.txt", "v1\n", "init");

        var wsDiscard = await CreateWorktreeAsync("feat-discard", ct);
        WriteAndCommit(wsDiscard.Path, "precious.txt", "unmerged work\n", "add precious");

        var project = new Project { Name = "demo", Path = _repo, Workspaces = [wsDiscard] };
        var service = CreateService();

        var request = new ConvergenceRequest(
            project,
            "main",
            ConvergenceStrategy.SequentialMerge,
            RebaseBeforeMerge: false,
            KeepWorkspaceIds: [],
            DiscardWorkspaceIds: [wsDiscard.Id]);

        var preflight = await service.EvaluatePreflightAsync(request, ct);
        Assert.True(preflight.CanProceed, preflight.BlockingReason);
        Assert.Contains("feat-discard", preflight.UnmergedBranches ?? []);
        Assert.Contains(preflight.Warnings, w => w.Contains("not merged"));

        // The worktree will be removed, but the unmerged branch is listed as preserved, not deleted.
        Assert.Contains(wsDiscard.Path, preflight.WorktreesToRemove);
        Assert.DoesNotContain("feat-discard", preflight.BranchesToDelete);
        Assert.Contains("feat-discard", preflight.BranchesToPreserve);

        var res = await service.ExecuteAsync(request, ct);
        Assert.True(res.Succeeded, res.Error);
        Assert.Contains("feat-discard", res.PreservedBranches ?? []);
        Assert.Null(res.DeletedBranchTips);

        // The worktree is gone but the branch — and its unmerged commit — survive.
        Assert.False(Directory.Exists(wsDiscard.Path));
        Assert.Contains("feat-discard", GitOutput(_repo, "branch --list feat-discard"));
    }

    [Fact]
    public async Task Issue111_DiscardUnmergedBranch_WithForceOptIn_DeletesAndReportsRestoreTip()
    {
        if (_gitExe is null) return;
        var ct = TestContext.Current.CancellationToken;

        InitRepo();
        WriteAndCommit(_repo, "base.txt", "v1\n", "init");

        var wsDiscard = await CreateWorktreeAsync("feat-discard", ct);
        WriteAndCommit(wsDiscard.Path, "precious.txt", "unmerged work\n", "add precious");

        var project = new Project { Name = "demo", Path = _repo, Workspaces = [wsDiscard] };
        var service = CreateService();

        var request = new ConvergenceRequest(
            project,
            "main",
            ConvergenceStrategy.SequentialMerge,
            RebaseBeforeMerge: false,
            KeepWorkspaceIds: [],
            DiscardWorkspaceIds: [wsDiscard.Id],
            ForceDeleteUnmergedBranches: true);

        var preflight = await service.EvaluatePreflightAsync(request, ct);
        Assert.True(preflight.CanProceed, preflight.BlockingReason);
        Assert.Contains("feat-discard", preflight.BranchesToDelete);
        Assert.Empty(preflight.BranchesToPreserve);

        var res = await service.ExecuteAsync(request, ct);

        Assert.True(res.Succeeded, res.Error);
        Assert.Empty(GitOutput(_repo, "branch --list feat-discard"));
        var tips = Assert.IsAssignableFrom<IReadOnlyDictionary<string, string>>(res.DeletedBranchTips);
        Assert.True(tips.ContainsKey("feat-discard"));
        Assert.Matches("[0-9a-f]{7,40}", tips["feat-discard"]);
        Assert.Contains("restore:", res.Summary);
        Assert.Contains("feat-discard", res.Summary);
        Assert.Empty(res.PreservedBranches ?? []);
    }

    [Fact]
    public async Task Issue111_DiscardMergedBranch_DeletesWithoutForce()
    {
        if (_gitExe is null) return;
        var ct = TestContext.Current.CancellationToken;

        InitRepo();
        WriteAndCommit(_repo, "base.txt", "v1\n", "init");

        var wsDiscard = await CreateWorktreeAsync("feat-discard", ct);
        WriteAndCommit(wsDiscard.Path, "merged.txt", "merged work\n", "add merged");
        // The work already lives in the target: fast-forwarding main makes the branch fully merged.
        Git(_repo, "merge --ff-only feat-discard");

        var project = new Project { Name = "demo", Path = _repo, Workspaces = [wsDiscard] };
        var service = CreateService();

        var res = await service.ExecuteAsync(new ConvergenceRequest(
            project,
            "main",
            ConvergenceStrategy.SequentialMerge,
            RebaseBeforeMerge: false,
            KeepWorkspaceIds: [],
            DiscardWorkspaceIds: [wsDiscard.Id]), ct);

        Assert.True(res.Succeeded, res.Error);
        Assert.Empty(GitOutput(_repo, "branch --list feat-discard"));
        Assert.Empty(res.PreservedBranches ?? []);
        Assert.NotNull(res.DeletedBranchTips);
        Assert.True(res.DeletedBranchTips!.ContainsKey("feat-discard"));
    }

    [Fact]
    public async Task Issue115_Preflight_BlocksWhenParticipatingWorktreeIsMidRebase()
    {
        if (_gitExe is null) return;
        var ct = TestContext.Current.CancellationToken;

        InitRepo();
        WriteAndCommit(_repo, "f.txt", "v1\n", "init");

        var wsKeep = await CreateWorktreeAsync("feat-keep", ct);
        WriteAndCommit(wsKeep.Path, "f.txt", "keep change\n", "keep edit");

        WriteAndCommit(_repo, "f.txt", "main change\n", "main edit");

        // Force the worktree into a mid-rebase state (conflicting rebase leaves rebase-merge/).
        var rebase = await _git.RebaseAsync(wsKeep.Path, "main", ct);
        Assert.False(rebase.Succeeded);
        var wsOp = await _git.GetOperationStateAsync(wsKeep.Path, ct);
        Assert.Equal(GitOperationKind.Rebase, wsOp.Kind);

        var project = new Project { Name = "demo", Path = _repo, Workspaces = [wsKeep] };
        var service = CreateService();

        var report = await service.EvaluatePreflightAsync(new ConvergenceRequest(
            project,
            "main",
            ConvergenceStrategy.SequentialMerge,
            RebaseBeforeMerge: true,
            KeepWorkspaceIds: [wsKeep.Id],
            DiscardWorkspaceIds: []), ct);

        Assert.False(report.CanProceed);
        Assert.Contains("feat-keep", report.BlockingReason);
        Assert.Contains("Rebase", report.BlockingReason);

        var abort = await _git.RebaseAbortAsync(wsKeep.Path, ct);
        Assert.True(abort.Succeeded, abort.Error);
    }

    [Fact]
    public async Task Issue115_FailedRun_SwitchesCheckoutBackToOriginalBranch()
    {
        if (_gitExe is null) return;
        var ct = TestContext.Current.CancellationToken;

        InitRepo();
        WriteAndCommit(_repo, "base.txt", "v1\n", "init");

        // The main checkout sits on "dev", not on the convergence target.
        Git(_repo, "checkout -b dev");

        var wsKeep = await CreateWorktreeAsync("feat-keep", ct);
        WriteAndCommit(wsKeep.Path, "feature.txt", "x\n", "add feature");

        var project = new Project { Name = "demo", Path = _repo, Workspaces = [wsKeep] };
        var service = CreateService();

        // Integration branch "main" already exists → CreateBranchAsync fails after the switch to "main".
        var res = await service.ExecuteAsync(new ConvergenceRequest(
            project,
            "main",
            ConvergenceStrategy.CombineIntoBranch,
            RebaseBeforeMerge: false,
            KeepWorkspaceIds: [wsKeep.Id],
            DiscardWorkspaceIds: [],
            IntegrationBranchName: "main"), ct);

        Assert.False(res.Succeeded);
        Assert.False(res.HasConflicts);
        Assert.Equal("dev", res.CurrentBranch);
        Assert.Contains("switched back to 'dev'", res.Error ?? res.Summary);
        Assert.Equal("dev", (await _git.GetStatusAsync(_repo, ct))?.Branch);
    }

    [Fact]
    public async Task Issue115_ConflictRun_StaysOnTargetBranchAndSaysSo()
    {
        if (_gitExe is null) return;
        var ct = TestContext.Current.CancellationToken;

        InitRepo();
        WriteAndCommit(_repo, "conflict.txt", "base\n", "init");

        var wsKeep = await CreateWorktreeAsync("feat-keep", ct);
        WriteAndCommit(wsKeep.Path, "conflict.txt", "keep side\n", "keep edit");

        // Put main on a divergent line so merging feat-keep conflicts.
        WriteAndCommit(_repo, "conflict.txt", "main divergent\n", "main edit");

        // The main checkout sits on "dev" (same tip as main), not on the convergence target.
        Git(_repo, "checkout -b dev");

        var project = new Project { Name = "demo", Path = _repo, Workspaces = [wsKeep] };
        var service = CreateService();

        var res = await service.ExecuteAsync(new ConvergenceRequest(
            project,
            "main",
            ConvergenceStrategy.SequentialMerge,
            RebaseBeforeMerge: false,
            KeepWorkspaceIds: [wsKeep.Id],
            DiscardWorkspaceIds: []), ct);

        Assert.False(res.Succeeded);
        Assert.True(res.HasConflicts);
        Assert.Equal("main", res.CurrentBranch);
        var text = $"{res.Error} {res.Summary}";
        Assert.Contains("stays on 'main'", text);
        Assert.Contains("'dev'", text);

        // The repository really is left mid-merge on the target branch for in-place resolution.
        Assert.Equal("main", (await _git.GetStatusAsync(_repo, ct))?.Branch);
        var abort = await _git.MergeAbortAsync(_repo, ct);
        Assert.True(abort.Succeeded, abort.Error);
    }

    [Fact]
    public void Issue76_BuildAgentComparisonPrompt_IncludesBothBranchesAndDiffStats()
    {
        var service = CreateService();
        var snapA = new WorktreeReviewSnapshot(
            new ProjectWorkspace { Name = "jwt", Branch = "feat-jwt", Path = "/tmp/jwt" },
            "feat-jwt",
            "main",
            "Claude Code",
            ItemActivity.Done,
            DateTimeOffset.UtcNow,
            0,
            new GitBranchDiffSummary("main", "feat-jwt", 2, 0, 52, 11, [new GitBranchDiffFile("auth.cs", GitChangeKind.Modified, 52, 11)]));
        var snapB = new WorktreeReviewSnapshot(
            new ProjectWorkspace { Name = "oauth", Branch = "feat-oauth", Path = "/tmp/oauth" },
            "feat-oauth",
            "main",
            "Codex CLI",
            ItemActivity.Waiting,
            DateTimeOffset.UtcNow,
            0,
            new GitBranchDiffSummary("main", "feat-oauth", 1, 0, 30, 5, [new GitBranchDiffFile("oauth.cs", GitChangeKind.Added, 30, 5)]));

        var prompt = service.BuildAgentComparisonPrompt(snapA, snapB);
        Assert.Contains("feat-jwt", prompt);
        Assert.Contains("feat-oauth", prompt);
        Assert.Contains("Claude Code", prompt);
        Assert.Contains("Codex CLI", prompt);
        Assert.Contains("auth.cs", prompt);
        Assert.Contains("oauth.cs", prompt);
    }

    private WorkspaceConvergenceService CreateService(IWorkspaceManager? wsMgr = null) =>
        new(_git, wsMgr ?? new StubWorkspaceManager(_git), new StubActivityService(), new StubAgentCatalog());

    private async Task<ProjectWorkspace> CreateWorktreeAsync(string branch, CancellationToken ct)
    {
        var path = Path.Combine(_root, "wt-" + branch);
        var added = await _git.AddWorktreeAsync(_repo, path, branch, "main", createBranch: true, isRemote: false, ct);
        Assert.True(added.Succeeded, added.Error);
        return new ProjectWorkspace { Name = branch, Branch = branch, BaseRef = "main", Path = path };
    }

    private void InitRepo()
    {
        Git(_repo, "init -b main");
        Git(_repo, "config user.email test@octopus.local");
        Git(_repo, "config user.name OctopusTest");
    }

    private void WriteAndCommit(string dir, string relativePath, string content, string message)
    {
        var full = Path.Combine(dir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        Git(dir, $"add \"{relativePath}\"");
        Git(dir, $"commit -m \"{message}\"");
    }

    private void Git(string dir, string args)
    {
        using var proc = Process.Start(new ProcessStartInfo(_gitExe!, args)
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        })!;
        proc.WaitForExit();
        if (proc.ExitCode != 0) throw new InvalidOperationException($"git {args} failed: {proc.StandardError.ReadToEnd()}");
    }

    private string GitOutput(string dir, string args)
    {
        using var proc = Process.Start(new ProcessStartInfo(_gitExe!, args)
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        })!;
        var output = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0) throw new InvalidOperationException($"git {args} failed: {proc.StandardError.ReadToEnd()}");
        return output;
    }

    private sealed class StubLoginEnvironment : ILoginEnvironment
    {
        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>
            {
                ["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? "",
            });
    }

    private sealed class StubActivityService : IItemActivityService
    {
        public event EventHandler<string>? Changed { add { } remove { } }
        public ItemActivity Of(string itemId) => ItemActivity.Idle;
        public void ReportTitle(string itemId, string? rawTitle) { }
        public void ReportRemote(string itemId, ItemActivity activity) { }
        public void ReportStatus(string itemId, ItemActivity activity) { }
        public void MarkSeen(string itemId) { }
        public void ReportExit(string itemId) { }
    }

    private sealed class StubAgentCatalog : IAgentCatalog
    {
        public IReadOnlyList<AgentDefinition> Definitions => [];
        public AgentDefinition? Find(string id) => null;
        public event EventHandler? Changed { add { } remove { } }
        public void Reload() { }
    }

    private sealed class StubWorkspaceManager(IGitService git) : IWorkspaceManager
    {
        public string HomeDirectory => "";
        public string DefaultWorkspacesRootDirectory => "";
        public string WorkspacesRootDirectory => "";
        public string ComputeWorkspacePath(Project project, string branchName) => "";
        public string ProjectWorkspacesDirectory(Project project) => "";
        public Task SyncAsync(Project project, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ProjectWorkspace?> PromptAndCreateAsync(Project? project = null, CancellationToken cancellationToken = default) => Task.FromResult<ProjectWorkspace?>(null);
        public Task<CreateWorkspaceResult> CreateAsync(Project project, CreateWorkspaceRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CreateWorkspaceResult(false, null, "Not implemented"));
        public Task<bool> RemoveWithConfirmAsync(Project project, ProjectWorkspace workspace, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<GitCommandResult> RemoveAsync(Project project, ProjectWorkspace workspace, bool force = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(GitCommandResult.Ok);
        public async Task<RemoveWorkspaceResult> RemoveWorkspaceAsync(Project project, ProjectWorkspace workspace, bool force = false, bool deleteBranch = false, bool forceDeleteBranch = false, CancellationToken cancellationToken = default)
        {
            var rm = await git.RemoveWorktreeAsync(project.Path, workspace.Path, force, cancellationToken);
            if (!rm.Succeeded) return new RemoveWorkspaceResult(false, false, rm.Error);
            var branchDeleted = false;
            if (deleteBranch)
            {
                var del = await git.DeleteBranchAsync(project.Path, workspace.Branch, forceDeleteBranch, cancellationToken);
                branchDeleted = del.Succeeded;
            }
            project.Workspaces.Remove(workspace);
            return new RemoveWorkspaceResult(true, branchDeleted);
        }
        public string? DefaultAgentDisplayName() => null;
    }
}
