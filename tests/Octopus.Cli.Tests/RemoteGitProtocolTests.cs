using System.Text.Json;
using Octopus.App.Remote;
using Octopus.Git;
using Xunit;

namespace Octopus.Cli.Tests;

public sealed class RemoteGitProtocolTests
{
    private const string RepoRoot = "/workspace/repo";

    private static async Task<GitCallReply> RoundTripAsync(IGitService git, string method, GitCallArguments arguments)
    {
        var requestJson = JsonSerializer.Serialize(arguments, RemoteGitJsonContext.Default.GitCallArguments);
        var replyJson = await RemoteGitDispatcher.CallAsync(git, method, requestJson);
        return JsonSerializer.Deserialize(replyJson, RemoteGitJsonContext.Default.GitCallReply)
            ?? throw new InvalidOperationException("Deserialized GitCallReply was null.");
    }

    [Fact]
    public async Task GetFileDiffPairAsync_RoundTripsArgumentsAndReply()
    {
        var git = new FakeGitService
        {
            DiffPairResult = new GitFileDiffPair("old line\n", "new line\n", CanEditModified: true),
        };

        var reply = await RoundTripAsync(
            git,
            nameof(IGitService.GetFileDiffPairAsync),
            new GitCallArguments
            {
                Root = RepoRoot,
                Path = "src/NewName.cs",
                Flag = true,
                OriginalPath = "src/OldName.cs",
                Commit = "abc1234",
            });

        Assert.Equal(("GetFileDiffPairAsync", RepoRoot, "src/NewName.cs", true, "src/OldName.cs", "abc1234"), git.LastDiffPairCall);
        Assert.NotNull(reply.DiffPair);
        Assert.Equal("old line\n", reply.DiffPair.OriginalText);
        Assert.Equal("new line\n", reply.DiffPair.ModifiedText);
        Assert.True(reply.DiffPair.CanEditModified);
    }

    [Fact]
    public async Task GetOperationStateAsync_DispatchesBothOverloadsAndRoundTripsState()
    {
        var git = new FakeGitService
        {
            OperationStateResult = new GitOperationState(
                GitOperationKind.Rebase,
                "main",
                ["src/A.cs", "src/B.cs"],
                RebaseStep: 2,
                RebaseTotal: 5),
        };

        var withoutPaths = await RoundTripAsync(
            git,
            nameof(IGitService.GetOperationStateAsync),
            new GitCallArguments { Root = RepoRoot });

        Assert.True(git.OperationStateWithoutPathsCalled);
        Assert.False(git.OperationStateWithPathsCalled);
        Assert.NotNull(withoutPaths.OperationState);
        Assert.Equal(GitOperationKind.Rebase, withoutPaths.OperationState.Kind);
        Assert.Equal("main", withoutPaths.OperationState.TargetRef);
        Assert.Equal(["src/A.cs", "src/B.cs"], withoutPaths.OperationState.ConflictedPaths);
        Assert.Equal(2, withoutPaths.OperationState.RebaseStep);
        Assert.Equal(5, withoutPaths.OperationState.RebaseTotal);
        Assert.True(withoutPaths.OperationState.IsActive);

        git.OperationStateWithoutPathsCalled = false;
        var withPaths = await RoundTripAsync(
            git,
            nameof(IGitService.GetOperationStateAsync),
            new GitCallArguments { Root = RepoRoot, Paths = ["src/Conflict.cs"] });

        Assert.False(git.OperationStateWithoutPathsCalled);
        Assert.True(git.OperationStateWithPathsCalled);
        Assert.Equal(["src/Conflict.cs"], git.LastKnownConflictedPaths);
        Assert.NotNull(withPaths.OperationState);
        Assert.Equal(GitOperationKind.Rebase, withPaths.OperationState.Kind);
    }

    [Fact]
    public async Task GetHeadHashAsync_RoundTripsFullHash()
    {
        const string expectedHash = "0123456789abcdef0123456789abcdef01234567";
        var git = new FakeGitService { HeadHashResult = expectedHash };

        var reply = await RoundTripAsync(
            git,
            nameof(IGitService.GetHeadHashAsync),
            new GitCallArguments { Root = RepoRoot });

        Assert.Equal(expectedHash, reply.Text);
        Assert.Contains($"{nameof(IGitService.GetHeadHashAsync)}:{RepoRoot}", git.Calls);
    }

    [Fact]
    public async Task MergeAndRebaseAndOtherStateOperations_RoundTripResults()
    {
        var git = new FakeGitService();

        var mergeReply = await RoundTripAsync(
            git,
            nameof(IGitService.MergeAsync),
            new GitCallArguments { Root = RepoRoot, Name = "feature/cloud" });
        Assert.Equal(GitCommandResult.Ok, mergeReply.Result);

        var mergeContinue = await RoundTripAsync(git, nameof(IGitService.MergeContinueAsync), new GitCallArguments { Root = RepoRoot });
        Assert.Equal(GitCommandResult.Ok, mergeContinue.Result);

        var mergeAbort = await RoundTripAsync(git, nameof(IGitService.MergeAbortAsync), new GitCallArguments { Root = RepoRoot });
        Assert.Equal(GitCommandResult.Ok, mergeAbort.Result);

        var rebaseReply = await RoundTripAsync(
            git,
            nameof(IGitService.RebaseAsync),
            new GitCallArguments { Root = RepoRoot, Name = "origin/main" });
        Assert.Equal(GitCommandResult.Ok, rebaseReply.Result);

        var rebaseContinue = await RoundTripAsync(git, nameof(IGitService.RebaseContinueAsync), new GitCallArguments { Root = RepoRoot });
        Assert.Equal(GitCommandResult.Ok, rebaseContinue.Result);

        var rebaseAbort = await RoundTripAsync(git, nameof(IGitService.RebaseAbortAsync), new GitCallArguments { Root = RepoRoot });
        Assert.Equal(GitCommandResult.Ok, rebaseAbort.Result);

        var rebaseSkip = await RoundTripAsync(git, nameof(IGitService.RebaseSkipAsync), new GitCallArguments { Root = RepoRoot });
        Assert.Equal(GitCommandResult.Ok, rebaseSkip.Result);

        var squashMerge = await RoundTripAsync(
            git,
            nameof(IGitService.SquashMergeAsync),
            new GitCallArguments { Root = RepoRoot, Name = "feature/squash" });
        Assert.Equal(GitCommandResult.Ok, squashMerge.Result);

        var squashAbort = await RoundTripAsync(git, nameof(IGitService.SquashMergeAbortAsync), new GitCallArguments { Root = RepoRoot });
        Assert.Equal(GitCommandResult.Ok, squashAbort.Result);

        var cherryPick = await RoundTripAsync(
            git,
            nameof(IGitService.CherryPickAsync),
            new GitCallArguments { Root = RepoRoot, Commit = "deadbeef" });
        Assert.Equal(GitCommandResult.Ok, cherryPick.Result);

        var cherryPickContinue = await RoundTripAsync(git, nameof(IGitService.CherryPickContinueAsync), new GitCallArguments { Root = RepoRoot });
        Assert.Equal(GitCommandResult.Ok, cherryPickContinue.Result);

        var cherryPickAbort = await RoundTripAsync(git, nameof(IGitService.CherryPickAbortAsync), new GitCallArguments { Root = RepoRoot });
        Assert.Equal(GitCommandResult.Ok, cherryPickAbort.Result);

        var revertContinue = await RoundTripAsync(git, nameof(IGitService.RevertContinueAsync), new GitCallArguments { Root = RepoRoot });
        Assert.Equal(GitCommandResult.Ok, revertContinue.Result);

        var revertAbort = await RoundTripAsync(git, nameof(IGitService.RevertAbortAsync), new GitCallArguments { Root = RepoRoot });
        Assert.Equal(GitCommandResult.Ok, revertAbort.Result);

        var bisectReset = await RoundTripAsync(git, nameof(IGitService.BisectResetAsync), new GitCallArguments { Root = RepoRoot });
        Assert.Equal(GitCommandResult.Ok, bisectReset.Result);

        Assert.Contains($"{nameof(IGitService.MergeAsync)}:{RepoRoot}:feature/cloud", git.Calls);
        Assert.Contains($"{nameof(IGitService.MergeContinueAsync)}:{RepoRoot}", git.Calls);
        Assert.Contains($"{nameof(IGitService.MergeAbortAsync)}:{RepoRoot}", git.Calls);
        Assert.Contains($"{nameof(IGitService.RebaseAsync)}:{RepoRoot}:origin/main", git.Calls);
        Assert.Contains($"{nameof(IGitService.RebaseContinueAsync)}:{RepoRoot}", git.Calls);
        Assert.Contains($"{nameof(IGitService.RebaseAbortAsync)}:{RepoRoot}", git.Calls);
        Assert.Contains($"{nameof(IGitService.RebaseSkipAsync)}:{RepoRoot}", git.Calls);
        Assert.Contains($"{nameof(IGitService.SquashMergeAsync)}:{RepoRoot}:feature/squash", git.Calls);
        Assert.Contains($"{nameof(IGitService.SquashMergeAbortAsync)}:{RepoRoot}", git.Calls);
        Assert.Contains($"{nameof(IGitService.CherryPickAsync)}:{RepoRoot}:deadbeef", git.Calls);
        Assert.Contains($"{nameof(IGitService.CherryPickContinueAsync)}:{RepoRoot}", git.Calls);
        Assert.Contains($"{nameof(IGitService.CherryPickAbortAsync)}:{RepoRoot}", git.Calls);
        Assert.Contains($"{nameof(IGitService.RevertContinueAsync)}:{RepoRoot}", git.Calls);
        Assert.Contains($"{nameof(IGitService.RevertAbortAsync)}:{RepoRoot}", git.Calls);
        Assert.Contains($"{nameof(IGitService.BisectResetAsync)}:{RepoRoot}", git.Calls);
    }

    [Fact]
    public async Task ConflictVersionsAndResolution_RoundTripVersionsAndResults()
    {
        var git = new FakeGitService
        {
            ConflictVersionsResult = new GitConflictVersions(
                Path: "src/Conflict.cs",
                BaseText: "base\n",
                OursText: "ours\n",
                TheirsText: "theirs\n",
                WorkingText: "<<<<<<< HEAD\nours\n=======\ntheirs\n>>>>>>> branch\n",
                HasBase: true,
                HasOurs: true,
                HasTheirs: true),
            CommandResult = new GitCommandResult(false, "conflict error"),
        };

        var versionsReply = await RoundTripAsync(
            git,
            nameof(IGitService.GetConflictVersionsAsync),
            new GitCallArguments { Root = RepoRoot, Path = "src/Conflict.cs" });

        Assert.NotNull(versionsReply.ConflictVersions);
        Assert.Equal("src/Conflict.cs", versionsReply.ConflictVersions.Path);
        Assert.Equal("base\n", versionsReply.ConflictVersions.BaseText);
        Assert.Equal("ours\n", versionsReply.ConflictVersions.OursText);
        Assert.Equal("theirs\n", versionsReply.ConflictVersions.TheirsText);
        Assert.Contains("<<<<<<< HEAD", versionsReply.ConflictVersions.WorkingText);
        Assert.True(versionsReply.ConflictVersions.HasBase);
        Assert.True(versionsReply.ConflictVersions.HasOurs);
        Assert.True(versionsReply.ConflictVersions.HasTheirs);

        var oursReply = await RoundTripAsync(
            git,
            nameof(IGitService.ResolveConflictUseOursAsync),
            new GitCallArguments { Root = RepoRoot, Path = "src/Conflict.cs" });
        Assert.NotNull(oursReply.Result);
        Assert.False(oursReply.Result.Succeeded);
        Assert.Equal("conflict error", oursReply.Result.Error);

        git.CommandResult = GitCommandResult.Ok;
        var theirsReply = await RoundTripAsync(
            git,
            nameof(IGitService.ResolveConflictUseTheirsAsync),
            new GitCallArguments { Root = RepoRoot, Path = "src/Conflict.cs" });
        Assert.Equal(GitCommandResult.Ok, theirsReply.Result);

        Assert.Contains($"{nameof(IGitService.GetConflictVersionsAsync)}:{RepoRoot}:src/Conflict.cs", git.Calls);
        Assert.Contains($"{nameof(IGitService.ResolveConflictUseOursAsync)}:{RepoRoot}:src/Conflict.cs", git.Calls);
        Assert.Contains($"{nameof(IGitService.ResolveConflictUseTheirsAsync)}:{RepoRoot}:src/Conflict.cs", git.Calls);
    }

    private sealed class FakeGitService : IGitService
    {
        public List<string> Calls { get; } = [];
        public GitCommandResult CommandResult { get; set; } = GitCommandResult.Ok;
        public GitFileDiffPair? DiffPairResult { get; set; }
        public GitOperationState OperationStateResult { get; set; } = GitOperationState.Idle;
        public GitConflictVersions? ConflictVersionsResult { get; set; }
        public string? HeadHashResult { get; set; }
        public (string Method, string Root, string Path, bool Staged, string? OriginalPath, string? Commit)? LastDiffPairCall { get; private set; }
        public bool OperationStateWithoutPathsCalled { get; set; }
        public bool OperationStateWithPathsCalled { get; set; }
        public IReadOnlyList<string>? LastKnownConflictedPaths { get; private set; }

        public Task<string?> FindRepositoryRootAsync(string directory, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        public Task<GitStatus?> GetStatusAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
            Task.FromResult<GitStatus?>(null);

        public Task<IReadOnlyList<GitCommit>> GetLogAsync(string repositoryRoot, int count = 50, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<GitCommit>>([]);

        public Task<GitFileDiff?> GetFileDiffAsync(string repositoryRoot, string path, bool staged, string? originalPath = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<GitFileDiff?>(null);

        public Task<GitDirectories?> GetGitDirectoriesAsync(string directory, CancellationToken cancellationToken = default) =>
            Task.FromResult<GitDirectories?>(null);

        public Task<GitCommandResult> StageAsync(string repositoryRoot, IReadOnlyList<string> paths, CancellationToken cancellationToken = default) =>
            Task.FromResult(CommandResult);

        public Task<GitCommandResult> UnstageAsync(string repositoryRoot, IReadOnlyList<string> paths, CancellationToken cancellationToken = default) =>
            Task.FromResult(CommandResult);

        public Task<GitCommandResult> CommitAsync(string repositoryRoot, string message, CancellationToken cancellationToken = default) =>
            Task.FromResult(CommandResult);

        public Task<GitCommandResult> AmendAsync(string repositoryRoot, string? message, CancellationToken cancellationToken = default) =>
            Task.FromResult(CommandResult);

        public Task<string?> GetLastCommitMessageAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        public Task<GitCommandResult> DiscardAsync(string repositoryRoot, IReadOnlyList<string> paths, CancellationToken cancellationToken = default) =>
            Task.FromResult(CommandResult);

        public Task<GitCommandResult> DeleteUntrackedAsync(string repositoryRoot, IReadOnlyList<string> paths, CancellationToken cancellationToken = default) =>
            Task.FromResult(CommandResult);

        public Task<IReadOnlyList<GitBranch>> GetBranchesAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<GitBranch>>([]);

        public Task<GitCommandResult> SwitchBranchAsync(string repositoryRoot, string name, bool isRemote, CancellationToken cancellationToken = default) =>
            Task.FromResult(CommandResult);

        public Task<GitCommandResult> CreateBranchAsync(string repositoryRoot, string name, CancellationToken cancellationToken = default) =>
            Task.FromResult(CommandResult);

        public Task<GitCommandResult> DeleteBranchAsync(string repositoryRoot, string name, bool force, CancellationToken cancellationToken = default) =>
            Task.FromResult(CommandResult);

        public Task<bool> IsValidBranchNameAsync(string repositoryRoot, string name, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<GitCommandResult> FetchAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
            Task.FromResult(CommandResult);

        public Task<GitCommandResult> PullAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
            Task.FromResult(CommandResult);

        public Task<GitCommandResult> PushAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
            Task.FromResult(CommandResult);

        public Task<GitCommandResult> StashAsync(string repositoryRoot, string? message, CancellationToken cancellationToken = default) =>
            Task.FromResult(CommandResult);

        public Task<GitCommandResult> StashPopAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
            Task.FromResult(CommandResult);

        public Task<int> GetStashCountAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task<IReadOnlyList<GitCommitFile>> GetCommitFilesAsync(string repositoryRoot, string commit, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<GitCommitFile>>([]);

        public Task<GitFileDiff?> GetCommitFileDiffAsync(string repositoryRoot, string commit, string path, string? originalPath = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<GitFileDiff?>(null);

        public Task<GitFileDiffPair?> GetFileDiffPairAsync(string repositoryRoot, string path, bool staged, string? originalPath = null, string? commit = null, CancellationToken cancellationToken = default)
        {
            LastDiffPairCall = (nameof(GetFileDiffPairAsync), repositoryRoot, path, staged, originalPath, commit);
            return Task.FromResult(DiffPairResult);
        }

        public Task<IReadOnlyList<GitWorktree>> GetWorktreesAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<GitWorktree>>([]);

        public Task<GitCommandResult> AddWorktreeAsync(string repositoryRoot, string path, string branch, string? baseRef = null, bool createBranch = true, bool isRemote = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(CommandResult);

        public Task<GitCommandResult> RemoveWorktreeAsync(string repositoryRoot, string path, bool force = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(CommandResult);

        public Task<GitCommandResult> PruneWorktreesAsync(string repositoryRoot, CancellationToken cancellationToken = default) =>
            Task.FromResult(CommandResult);

        public Task<string?> GetHeadHashAsync(string repositoryRoot, CancellationToken cancellationToken = default)
        {
            Calls.Add($"{nameof(GetHeadHashAsync)}:{repositoryRoot}");
            return Task.FromResult(HeadHashResult);
        }

        public Task<GitWorkspaceCleanupProbe> ProbeWorkspaceCleanupAsync(
            string repositoryRoot,
            string worktreePath,
            string? baseRef = null,
            CancellationToken cancellationToken = default,
            bool allowObjectWrites = true) =>
            Task.FromResult(new GitWorkspaceCleanupProbe(null, null, null, 0, false, false, false, false, 0, null, false, 0, StatusUnavailable: true));

        public Task<GitOperationState> GetOperationStateAsync(string repositoryRoot, CancellationToken cancellationToken = default)
        {
            OperationStateWithoutPathsCalled = true;
            return Task.FromResult(OperationStateResult);
        }

        public Task<GitOperationState> GetOperationStateAsync(
            string repositoryRoot,
            IReadOnlyList<string>? knownConflictedPaths,
            CancellationToken cancellationToken = default)
        {
            OperationStateWithPathsCalled = true;
            LastKnownConflictedPaths = knownConflictedPaths;
            return Task.FromResult(OperationStateResult);
        }

        public Task<GitCommandResult> MergeAsync(string repositoryRoot, string branchName, CancellationToken cancellationToken = default)
        {
            Calls.Add($"{nameof(MergeAsync)}:{repositoryRoot}:{branchName}");
            return Task.FromResult(CommandResult);
        }

        public Task<GitCommandResult> MergeContinueAsync(string repositoryRoot, CancellationToken cancellationToken = default)
        {
            Calls.Add($"{nameof(MergeContinueAsync)}:{repositoryRoot}");
            return Task.FromResult(CommandResult);
        }

        public Task<GitCommandResult> MergeAbortAsync(string repositoryRoot, CancellationToken cancellationToken = default)
        {
            Calls.Add($"{nameof(MergeAbortAsync)}:{repositoryRoot}");
            return Task.FromResult(CommandResult);
        }

        public Task<GitCommandResult> RebaseAsync(string repositoryRoot, string ontoRef, CancellationToken cancellationToken = default)
        {
            Calls.Add($"{nameof(RebaseAsync)}:{repositoryRoot}:{ontoRef}");
            return Task.FromResult(CommandResult);
        }

        public Task<GitCommandResult> RebaseContinueAsync(string repositoryRoot, CancellationToken cancellationToken = default)
        {
            Calls.Add($"{nameof(RebaseContinueAsync)}:{repositoryRoot}");
            return Task.FromResult(CommandResult);
        }

        public Task<GitCommandResult> RebaseAbortAsync(string repositoryRoot, CancellationToken cancellationToken = default)
        {
            Calls.Add($"{nameof(RebaseAbortAsync)}:{repositoryRoot}");
            return Task.FromResult(CommandResult);
        }

        public Task<GitCommandResult> RebaseSkipAsync(string repositoryRoot, CancellationToken cancellationToken = default)
        {
            Calls.Add($"{nameof(RebaseSkipAsync)}:{repositoryRoot}");
            return Task.FromResult(CommandResult);
        }

        public Task<GitCommandResult> SquashMergeAsync(string repositoryRoot, string branchName, CancellationToken cancellationToken = default)
        {
            Calls.Add($"{nameof(SquashMergeAsync)}:{repositoryRoot}:{branchName}");
            return Task.FromResult(CommandResult);
        }

        public Task<GitCommandResult> SquashMergeAbortAsync(string repositoryRoot, CancellationToken cancellationToken = default)
        {
            Calls.Add($"{nameof(SquashMergeAbortAsync)}:{repositoryRoot}");
            return Task.FromResult(CommandResult);
        }

        public Task<GitCommandResult> CherryPickAsync(string repositoryRoot, string commitHash, CancellationToken cancellationToken = default)
        {
            Calls.Add($"{nameof(CherryPickAsync)}:{repositoryRoot}:{commitHash}");
            return Task.FromResult(CommandResult);
        }

        public Task<GitCommandResult> CherryPickContinueAsync(string repositoryRoot, CancellationToken cancellationToken = default)
        {
            Calls.Add($"{nameof(CherryPickContinueAsync)}:{repositoryRoot}");
            return Task.FromResult(CommandResult);
        }

        public Task<GitCommandResult> CherryPickAbortAsync(string repositoryRoot, CancellationToken cancellationToken = default)
        {
            Calls.Add($"{nameof(CherryPickAbortAsync)}:{repositoryRoot}");
            return Task.FromResult(CommandResult);
        }

        public Task<GitCommandResult> RevertContinueAsync(string repositoryRoot, CancellationToken cancellationToken = default)
        {
            Calls.Add($"{nameof(RevertContinueAsync)}:{repositoryRoot}");
            return Task.FromResult(CommandResult);
        }

        public Task<GitCommandResult> RevertAbortAsync(string repositoryRoot, CancellationToken cancellationToken = default)
        {
            Calls.Add($"{nameof(RevertAbortAsync)}:{repositoryRoot}");
            return Task.FromResult(CommandResult);
        }

        public Task<GitCommandResult> BisectResetAsync(string repositoryRoot, CancellationToken cancellationToken = default)
        {
            Calls.Add($"{nameof(BisectResetAsync)}:{repositoryRoot}");
            return Task.FromResult(CommandResult);
        }

        public Task<GitConflictVersions?> GetConflictVersionsAsync(string repositoryRoot, string path, CancellationToken cancellationToken = default)
        {
            Calls.Add($"{nameof(GetConflictVersionsAsync)}:{repositoryRoot}:{path}");
            return Task.FromResult(ConflictVersionsResult);
        }

        public Task<GitCommandResult> ResolveConflictUseOursAsync(string repositoryRoot, string path, CancellationToken cancellationToken = default)
        {
            Calls.Add($"{nameof(ResolveConflictUseOursAsync)}:{repositoryRoot}:{path}");
            return Task.FromResult(CommandResult);
        }

        public Task<GitCommandResult> ResolveConflictUseTheirsAsync(string repositoryRoot, string path, CancellationToken cancellationToken = default)
        {
            Calls.Add($"{nameof(ResolveConflictUseTheirsAsync)}:{repositoryRoot}:{path}");
            return Task.FromResult(CommandResult);
        }
    }
}
