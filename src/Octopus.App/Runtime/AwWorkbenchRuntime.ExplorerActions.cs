using AwA.Arc.Dock;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Explorer;
using Octopus.App.Localization;

namespace Octopus.App.Runtime;

public sealed partial class AwWorkbenchRuntime
{
    private const int BranchGraphCommitCount = 40;

    private static PathComparer Paths => AwAppHost.TryGetExisting<PathComparer>() ?? new PathComparer(ignoreCase: false);

    /// <summary>Opens the working-tree diff of a changed file from the file tree; null when Git reports no change for it.</summary>
    public async Task<DockPane?> OpenFileNodeDiffAsync(AwFileTreeNode node, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(node);

        var paths = Paths;
        var isRemote = !string.IsNullOrWhiteSpace(_projects.Current?.RemoteHost);
        // The innermost repository owns the file when one repository sits inside another.
        var owner = ExplorerState.GitRepositories
            .Where(repo => isRemote
                ? IsUnderOrEqualRemotePath(repo.RootPath, node.FullPath)
                : paths.IsUnderOrEqual(repo.RootPath, node.FullPath))
            .OrderByDescending(static repo => repo.RootPath.Length)
            .FirstOrDefault();
        if (owner is null)
        {
            return null;
        }

        var git = ResolveGitService();
        var status = await git.GetStatusAsync(owner.RootPath, cancellationToken).ConfigureAwait(false);
        var change = status?.Changes
            .Where(c => isRemote
                ? string.Equals(NormalizeRemotePathForGit(c.FullPath), NormalizeRemotePathForGit(node.FullPath), StringComparison.Ordinal)
                : paths.Equals(c.FullPath, node.FullPath))
            // A file can be staged and edited again: the newer edit is what the tree's badge is about.
            .OrderBy(static c => c.IsStaged)
            .FirstOrDefault();
        return change is null ? null : await OpenGitDiffTabAsync(owner.RootPath, change, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Opens a pull request's page; ignores anything that is not a web address.</summary>
    public void OpenPullRequestInBrowser(AwGitPullRequestSummary pullRequest)
    {
        ArgumentNullException.ThrowIfNull(pullRequest);
        if (!_disposed
            && Uri.TryCreate(pullRequest.Url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
        {
            _ = _platformServices.Launcher.LaunchUriAsync(uri);
        }
    }

    /// <summary>Loads recent branch-graph commits when the user expands a repository's branch graph.</summary>
    public async Task ToggleGitBranchGraphAsync(AwGitRepositoryGroup repo, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);
        if (!repo.IsBranchGraphVisible || string.IsNullOrWhiteSpace(repo.RootPath))
        {
            NotifyStateChanged();
            return;
        }

        RunOnUi(() =>
        {
            if (!_disposed)
            {
                repo.IsBusy = true;
                NotifyStateChanged();
            }
        });

        try
        {
            var commits = await ResolveGitService().GetBranchGraphAsync(repo.RootPath, BranchGraphCommitCount, cancellationToken).ConfigureAwait(false);
            if (_disposed)
            {
                return;
            }

            var branches = new HashSet<string>(StringComparer.Ordinal);
            foreach (var commit in commits)
            {
                foreach (var branch in commit.Branches)
                {
                    if (!string.IsNullOrWhiteSpace(branch))
                    {
                        branches.Add(branch);
                    }
                }
            }

            if (branches.Count == 0 && !string.IsNullOrWhiteSpace(repo.Branch))
            {
                branches.Add(repo.Branch);
            }

            var summary = commits.Count > 0
                ? AppLangResources.Format(AppLangResourceKind.ExplorerBranchGraphSummary, commits.Count, Math.Max(1, branches.Count))
                : null;

            RunOnUi(() =>
            {
                if (_disposed)
                {
                    return;
                }

                repo.BranchGraphCommits.Clear();
                foreach (var commit in commits)
                {
                    repo.BranchGraphCommits.Add(commit);
                }

                repo.BranchGraphSummary = summary;
                NotifyStateChanged();
            });
        }
        catch (Exception)
        {
            RunOnUi(() =>
            {
                if (!_disposed)
                {
                    repo.BranchGraphCommits.Clear();
                    repo.BranchGraphSummary = null;
                    NotifyStateChanged();
                }
            });
        }
        finally
        {
            RunOnUi(() =>
            {
                if (!_disposed)
                {
                    repo.IsBusy = false;
                    NotifyStateChanged();
                }
            });
        }
    }

    /// <summary>Prefills the commit message from HEAD when enabling amend with an empty message box.</summary>
    public async Task ToggleGitAmendAsync(AwGitRepositoryGroup repo, bool isAmend, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);
        if (!isAmend || !string.IsNullOrWhiteSpace(repo.CommitMessage) || string.IsNullOrWhiteSpace(repo.RootPath))
        {
            return;
        }

        try
        {
            var message = await ResolveGitService().GetLastCommitMessageAsync(repo.RootPath, cancellationToken).ConfigureAwait(false);
            if (_disposed || string.IsNullOrWhiteSpace(message))
            {
                return;
            }

            RunOnUi(() =>
            {
                if (!_disposed && repo.IsAmendCommit && string.IsNullOrWhiteSpace(repo.CommitMessage))
                {
                    repo.CommitMessage = message;
                    NotifyStateChanged();
                }
            });
        }
        catch (Exception)
        {
            // Leave the commit message untouched when HEAD cannot be read (e.g. unborn branch).
        }
    }
}
