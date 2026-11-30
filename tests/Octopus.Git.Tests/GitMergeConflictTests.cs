using Octopus.Platform;
using Octopus.Platform.Unix;

namespace Octopus.Git.Tests;

/// <summary>Regression tests for Issue #74 (merge, rebase, cherry-pick, linked worktree mid-operation state, and conflict resolution).</summary>
public sealed class GitMergeConflictTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octopus-git-merge-").FullName;
    private readonly string _repo;
    private readonly string? _gitExe;
    private readonly GitService _service;

    public GitMergeConflictTests()
    {
        _repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(_repo);
        var locator = new UnixExecutableLocator();
        _gitExe = locator.FindAll("git", null).FirstOrDefault();
        _service = new GitService(new ProcessRunner(), locator, new StubLoginEnvironment());
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public void Issue74_GitConflictParser_ParsesAndResolvesOursTheirsAndBoth()
    {
        const string sample = """
header
<<<<<<< HEAD
line-ours-1
line-ours-2
=======
line-theirs-1
>>>>>>> feature
middle
<<<<<<< HEAD
alpha
=======
beta
>>>>>>> feature
footer
""";

        var hunks = GitConflictParser.Parse(sample);
        Assert.Equal(2, hunks.Count);
        Assert.Equal("HEAD", hunks[0].OursLabel);
        Assert.Equal("feature", hunks[0].TheirsLabel);
        Assert.Equal("line-ours-1\nline-ours-2", hunks[0].OursText);
        Assert.Equal("line-theirs-1", hunks[0].TheirsText);

        // Resolve first hunk with Both, second hunk with Theirs
        var step1 = GitConflictParser.ResolveHunk(sample, 0, GitConflictChoice.Both);
        Assert.Single(GitConflictParser.Parse(step1));
        var step2 = GitConflictParser.ResolveHunk(step1, 0, GitConflictChoice.Theirs);
        Assert.False(GitConflictParser.HasConflictMarkers(step2));
        Assert.Contains("line-ours-1\nline-ours-2\nline-theirs-1", step2);
        Assert.Contains("beta", step2);
        Assert.DoesNotContain("alpha", step2);

        // ResolveAll Ours
        var allOurs = GitConflictParser.ResolveAll(sample, GitConflictChoice.Ours);
        Assert.False(GitConflictParser.HasConflictMarkers(allOurs));
        Assert.Contains("line-ours-1", allOurs);
        Assert.Contains("alpha", allOurs);
        Assert.DoesNotContain("line-theirs-1", allOurs);
    }

    [Fact]
    public async Task Issue74_MergeConflict_DetectsOperationStateAndResolvesWithOursOrTheirsAndContinues()
    {
        if (_gitExe is null) return;
        var ct = TestContext.Current.CancellationToken;
        await InitRepoAsync(ct);

        await File.WriteAllTextAsync(Path.Combine(_repo, "a.txt"), "base\n", ct);
        await RunGitAsync(_repo, ct, "add", "a.txt");
        await RunGitAsync(_repo, ct, "commit", "-m", "base");

        await RunGitAsync(_repo, ct, "checkout", "-b", "feature");
        await File.WriteAllTextAsync(Path.Combine(_repo, "a.txt"), "feature-change\n", ct);
        await RunGitAsync(_repo, ct, "add", "a.txt");
        await RunGitAsync(_repo, ct, "commit", "-m", "feature commit");

        await RunGitAsync(_repo, ct, "checkout", "main");
        await File.WriteAllTextAsync(Path.Combine(_repo, "a.txt"), "main-change\n", ct);
        await RunGitAsync(_repo, ct, "add", "a.txt");
        await RunGitAsync(_repo, ct, "commit", "-m", "main commit");

        // Trigger merge conflict
        var mergeResult = await _service.MergeAsync(_repo, "feature", ct);
        Assert.False(mergeResult.Succeeded);

        // Mid-merge state must be detected (survives app restart!)
        var state = await _service.GetOperationStateAsync(_repo, ct);
        Assert.Equal(GitOperationKind.Merge, state.Kind);
        Assert.Single(state.ConflictedPaths, "a.txt");

        // Three-way versions are readable (:1:, :2:, :3:, working)
        var versions = await _service.GetConflictVersionsAsync(_repo, "a.txt", ct);
        Assert.NotNull(versions);
        Assert.Equal("base\n", versions!.BaseText);
        Assert.Equal("main-change\n", versions.OursText);
        Assert.Equal("feature-change\n", versions.TheirsText);
        Assert.True(GitConflictParser.HasConflictMarkers(versions.WorkingText));

        // Resolve using Theirs and continue merge
        var resolved = await _service.ResolveConflictUseTheirsAsync(_repo, "a.txt", ct);
        Assert.True(resolved.Succeeded, resolved.Error);

        var afterResolve = await _service.GetOperationStateAsync(_repo, ct);
        Assert.Equal(GitOperationKind.Merge, afterResolve.Kind);
        Assert.Empty(afterResolve.ConflictedPaths);

        var continued = await _service.MergeContinueAsync(_repo, ct);
        Assert.True(continued.Succeeded, continued.Error);

        var idle = await _service.GetOperationStateAsync(_repo, ct);
        Assert.Equal(GitOperationKind.None, idle.Kind);
        Assert.Equal("feature-change\n", await File.ReadAllTextAsync(Path.Combine(_repo, "a.txt"), ct));
    }

    [Fact]
    public async Task Issue74_RebaseInLinkedWorktree_DetectsMidRebaseStateAndSupportsAbortAndCherryPick()
    {
        if (_gitExe is null) return;
        var ct = TestContext.Current.CancellationToken;
        await InitRepoAsync(ct);

        await File.WriteAllTextAsync(Path.Combine(_repo, "f.txt"), "v1\n", ct);
        await RunGitAsync(_repo, ct, "add", "f.txt");
        await RunGitAsync(_repo, ct, "commit", "-m", "init");

        // Create linked worktree on branch wt-branch
        var wtPath = Path.Combine(_root, "wt-1");
        await RunGitAsync(_repo, ct, "worktree", "add", "-q", "-b", "wt-branch", wtPath);

        // Diverging commit on main
        await File.WriteAllTextAsync(Path.Combine(_repo, "f.txt"), "main-v2\n", ct);
        await RunGitAsync(_repo, ct, "add", "f.txt");
        await RunGitAsync(_repo, ct, "commit", "-m", "main v2");

        // Also a clean commit on main for cherry-pick test
        await File.WriteAllTextAsync(Path.Combine(_repo, "extra.txt"), "hello\n", ct);
        await RunGitAsync(_repo, ct, "add", "extra.txt");
        await RunGitAsync(_repo, ct, "commit", "-m", "add extra");
        var extraHash = await _service.GetHeadHashAsync(_repo, ct);
        Assert.NotNull(extraHash);

        // Conflicting commit inside linked worktree
        await File.WriteAllTextAsync(Path.Combine(wtPath, "f.txt"), "wt-v2\n", ct);
        await RunGitAsync(wtPath, ct, "add", "f.txt");
        await RunGitAsync(wtPath, ct, "commit", "-m", "wt v2");

        // Rebase linked worktree onto main -> conflict!
        var rebaseRes = await _service.RebaseAsync(wtPath, "main", ct);
        Assert.False(rebaseRes.Succeeded);

        // Must detect mid-rebase in linked worktree (using per-worktree GitDirectory, NOT main .git!)
        var wtState = await _service.GetOperationStateAsync(wtPath, ct);
        Assert.Equal(GitOperationKind.Rebase, wtState.Kind);
        Assert.Single(wtState.ConflictedPaths, "f.txt");
        Assert.Equal(1, wtState.RebaseStep);
        Assert.Equal(1, wtState.RebaseTotal);

        // Main worktree must remain idle!
        var mainState = await _service.GetOperationStateAsync(_repo, ct);
        Assert.Equal(GitOperationKind.None, mainState.Kind);

        // Abort rebase in linked worktree
        var abortRes = await _service.RebaseAbortAsync(wtPath, ct);
        Assert.True(abortRes.Succeeded, abortRes.Error);
        Assert.Equal(GitOperationKind.None, (await _service.GetOperationStateAsync(wtPath, ct)).Kind);

        // Cherry-pick clean commit from main into linked worktree
        var pickRes = await _service.CherryPickAsync(wtPath, extraHash!, ct);
        Assert.True(pickRes.Succeeded, pickRes.Error);
        Assert.True(File.Exists(Path.Combine(wtPath, "extra.txt")));
    }

    [Fact]
    public async Task Issue113_SquashMergeConflict_DetectedAsSquashMergeAndAbortable()
    {
        if (_gitExe is null) return;
        var ct = TestContext.Current.CancellationToken;
        await InitRepoAsync(ct);

        await File.WriteAllTextAsync(Path.Combine(_repo, "a.txt"), "base\n", ct);
        await RunGitAsync(_repo, ct, "add", "a.txt");
        await RunGitAsync(_repo, ct, "commit", "-m", "base");

        await RunGitAsync(_repo, ct, "checkout", "-b", "feature");
        await File.WriteAllTextAsync(Path.Combine(_repo, "a.txt"), "feature-change\n", ct);
        await RunGitAsync(_repo, ct, "add", "a.txt");
        await RunGitAsync(_repo, ct, "commit", "-m", "feature commit");

        await RunGitAsync(_repo, ct, "checkout", "main");
        await File.WriteAllTextAsync(Path.Combine(_repo, "a.txt"), "main-change\n", ct);
        await RunGitAsync(_repo, ct, "add", "a.txt");
        await RunGitAsync(_repo, ct, "commit", "-m", "main commit");

        // git merge --squash writes SQUASH_MSG, never MERGE_HEAD — previously invisible to the panel.
        var squash = await TryRunGitAsync(_repo, ct, "merge", "--squash", "feature");
        Assert.NotEqual(0, squash.ExitCode);

        var state = await _service.GetOperationStateAsync(_repo, ct);
        Assert.Equal(GitOperationKind.SquashMerge, state.Kind);
        Assert.True(state.IsActive);
        Assert.Single(state.ConflictedPaths, "a.txt");

        // git reset --merge aborts the squash and clears its markers.
        var abort = await _service.SquashMergeAbortAsync(_repo, ct);
        Assert.True(abort.Succeeded, abort.Error);

        var idle = await _service.GetOperationStateAsync(_repo, ct);
        Assert.Equal(GitOperationKind.None, idle.Kind);
        Assert.False(idle.IsActive);
        Assert.Equal("main-change\n", await File.ReadAllTextAsync(Path.Combine(_repo, "a.txt"), ct));
    }

    [Fact]
    public async Task Issue113_RevertConflict_DetectedAsRevertAndAbortable()
    {
        if (_gitExe is null) return;
        var ct = TestContext.Current.CancellationToken;
        await InitRepoAsync(ct);

        await File.WriteAllTextAsync(Path.Combine(_repo, "r.txt"), "v1\n", ct);
        await RunGitAsync(_repo, ct, "add", "r.txt");
        await RunGitAsync(_repo, ct, "commit", "-m", "r1");
        await File.WriteAllTextAsync(Path.Combine(_repo, "r.txt"), "v2\n", ct);
        await RunGitAsync(_repo, ct, "add", "r.txt");
        await RunGitAsync(_repo, ct, "commit", "-m", "r2");

        // Reverting r1 while r2 touched the same file conflicts and leaves REVERT_HEAD.
        var revert = await TryRunGitAsync(_repo, ct, "revert", "HEAD~1");
        Assert.NotEqual(0, revert.ExitCode);

        var state = await _service.GetOperationStateAsync(_repo, ct);
        Assert.Equal(GitOperationKind.Revert, state.Kind);
        Assert.True(state.IsActive);
        Assert.Single(state.ConflictedPaths, "r.txt");

        var abort = await _service.RevertAbortAsync(_repo, ct);
        Assert.True(abort.Succeeded, abort.Error);
        Assert.Equal(GitOperationKind.None, (await _service.GetOperationStateAsync(_repo, ct)).Kind);
    }

    [Fact]
    public async Task Issue113_MultiCommitCherryPick_SequencerDetectedAsCherryPick()
    {
        if (_gitExe is null) return;
        var ct = TestContext.Current.CancellationToken;
        await InitRepoAsync(ct);

        await File.WriteAllTextAsync(Path.Combine(_repo, "f.txt"), "base\n", ct);
        await RunGitAsync(_repo, ct, "add", "f.txt");
        await RunGitAsync(_repo, ct, "commit", "-m", "base");

        await RunGitAsync(_repo, ct, "checkout", "-b", "feature");
        await File.WriteAllTextAsync(Path.Combine(_repo, "f.txt"), "feature\n", ct);
        await RunGitAsync(_repo, ct, "add", "f.txt");
        await RunGitAsync(_repo, ct, "commit", "-m", "feat 1");
        await File.WriteAllTextAsync(Path.Combine(_repo, "g.txt"), "g\n", ct);
        await RunGitAsync(_repo, ct, "add", "g.txt");
        await RunGitAsync(_repo, ct, "commit", "-m", "feat 2");

        await RunGitAsync(_repo, ct, "checkout", "main");
        await File.WriteAllTextAsync(Path.Combine(_repo, "f.txt"), "main\n", ct);
        await RunGitAsync(_repo, ct, "add", "f.txt");
        await RunGitAsync(_repo, ct, "commit", "-m", "main change");

        // A range pick that conflicts on its first commit leaves CHERRY_PICK_HEAD + sequencer/.
        var pick = await TryRunGitAsync(_repo, ct, "cherry-pick", "feature~1", "feature");
        Assert.NotEqual(0, pick.ExitCode);

        var state = await _service.GetOperationStateAsync(_repo, ct);
        Assert.Equal(GitOperationKind.CherryPick, state.Kind);
        Assert.True(state.IsActive);
        Assert.Single(state.ConflictedPaths, "f.txt");

        var abort = await _service.CherryPickAbortAsync(_repo, ct);
        Assert.True(abort.Succeeded, abort.Error);
        Assert.Equal(GitOperationKind.None, (await _service.GetOperationStateAsync(_repo, ct)).Kind);
    }

    [Fact]
    public async Task Issue113_Bisect_DetectedAsBisectAndReset()
    {
        if (_gitExe is null) return;
        var ct = TestContext.Current.CancellationToken;
        await InitRepoAsync(ct);

        await File.WriteAllTextAsync(Path.Combine(_repo, "b.txt"), "x\n", ct);
        await RunGitAsync(_repo, ct, "add", "b.txt");
        await RunGitAsync(_repo, ct, "commit", "-m", "c1");

        await RunGitAsync(_repo, ct, "bisect", "start");

        var state = await _service.GetOperationStateAsync(_repo, ct);
        Assert.Equal(GitOperationKind.Bisect, state.Kind);
        Assert.True(state.IsActive);

        var reset = await _service.BisectResetAsync(_repo, ct);
        Assert.True(reset.Succeeded, reset.Error);
        Assert.Equal(GitOperationKind.None, (await _service.GetOperationStateAsync(_repo, ct)).Kind);
    }

    [Fact]
    public async Task Issue113_CherryPickNoCommit_WithoutStateFilesStillCountsAsActive()
    {
        if (_gitExe is null) return;
        var ct = TestContext.Current.CancellationToken;
        await InitRepoAsync(ct);

        await File.WriteAllTextAsync(Path.Combine(_repo, "c.txt"), "base\n", ct);
        await RunGitAsync(_repo, ct, "add", "c.txt");
        await RunGitAsync(_repo, ct, "commit", "-m", "base");

        await RunGitAsync(_repo, ct, "checkout", "-b", "feature");
        await File.WriteAllTextAsync(Path.Combine(_repo, "c.txt"), "feature\n", ct);
        await RunGitAsync(_repo, ct, "add", "c.txt");
        await RunGitAsync(_repo, ct, "commit", "-m", "feature");

        await RunGitAsync(_repo, ct, "checkout", "main");
        await File.WriteAllTextAsync(Path.Combine(_repo, "c.txt"), "main\n", ct);
        await RunGitAsync(_repo, ct, "add", "c.txt");
        await RunGitAsync(_repo, ct, "commit", "-m", "main");

        // cherry-pick -n conflicts leave index conflicts but no CHERRY_PICK_HEAD: the conservative
        // fallback must still report the repository as busy so no new history op can start.
        var pick = await TryRunGitAsync(_repo, ct, "cherry-pick", "-n", "feature");
        Assert.NotEqual(0, pick.ExitCode);

        var state = await _service.GetOperationStateAsync(_repo, ct);
        Assert.Equal(GitOperationKind.None, state.Kind);
        Assert.True(state.IsActive);
        Assert.Single(state.ConflictedPaths, "c.txt");
    }

    private async Task InitRepoAsync(CancellationToken ct)
    {
        await RunGitAsync(_repo, ct, "init", "-b", "main");
        await RunGitAsync(_repo, ct, "config", "user.email", "test@octopus.local");
        await RunGitAsync(_repo, ct, "config", "user.name", "Octopus Test");
    }

    private async Task RunGitAsync(string cwd, CancellationToken ct, params string[] args)
    {
        var res = await TryRunGitAsync(cwd, ct, args);
        Assert.Equal(0, res.ExitCode);
    }

    /// <summary>Runs git without asserting, for commands an in-progress state deliberately makes fail.</summary>
    private async Task<ProcessResult> TryRunGitAsync(string cwd, CancellationToken ct, params string[] args)
    {
        var runner = new ProcessRunner();
        var fullArgs = new[] { "-C", cwd, "-c", "commit.gpgsign=false", "-c", "core.hooksPath=/dev/null" }.Concat(args).ToArray();
        return await runner.RunAsync(_gitExe!, fullArgs, null, null, TimeSpan.FromSeconds(15), ct);
    }

    private sealed class StubLoginEnvironment : ILoginEnvironment
    {
        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>
            {
                ["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? "",
            });
    }
}
