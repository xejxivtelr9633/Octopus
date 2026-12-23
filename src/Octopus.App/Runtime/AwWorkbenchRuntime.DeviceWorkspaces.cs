using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Services.Workspaces;
using Octopus.App.Sidebar;
using Octopus.Core.Agents;
using Octopus.Core.Projects;

namespace Octopus.App.Runtime;

/// <summary>Worktrees of local projects on other computers, and which computers agents may delegate to.</summary>
public sealed partial class AwWorkbenchRuntime
{
    private void OnSidebarDeviceCollabToggleRequested(object? sender, AwDeviceEntry device)
    {
        if (_disposed || device.IsCollabAllowed is null)
        {
            return;
        }

        _settings.Update(s =>
        {
            s.Agents.Collab.Devices ??= [];
            if (s.Agents.Collab.IsDeviceMentionable(device.Id)) s.Agents.Collab.Devices.Remove(device.Id);
            else s.Agents.Collab.Devices[device.Id] = new CollabDeviceOptions { Mentionable = true };
        });
        SyncFromProjectService();
        NotifyStateChanged();
    }

    /// <summary>
    /// A session started here cannot work in a worktree whose files are on another computer; says so and returns true.
    /// </summary>
    private bool RefuseSessionOnOtherDevice(Project project, string? workspaceId)
    {
        if (ExecutionTargets.FindWorkspace(project, workspaceId) is not { Device: { HostId.Length: > 0 } device })
        {
            return false;
        }

        _ = Dialogs.ConfirmAsync(
            AppLangResources.Get(AppLangResourceKind.RemoteItemFailed),
            AppLangResources.Format(AppLangResourceKind.WorkspaceOnOtherDeviceNoSession, device.HostName),
            AppLangResources.Get(AppLangResourceKind.RemoteOk));
        return true;
    }

    private async Task ConfirmAndRemoveDeviceWorkspaceAsync(Project project, ProjectWorkspace workspace)
    {
        if (workspace.Device is not { } device || !AwAppHost.IsInitialized || AwAppHost.TryGet<IDeviceWorkspaces>() is not { } devices)
        {
            return;
        }

        var status = await devices.GetStatusAsync(workspace, CancellationToken.None).ConfigureAwait(false);
        var isLossy = status.ChangedFiles > 0 || status.RunningItems > 0;
        var body = status.Reachable
            ? AppLangResources.Format(AppLangResourceKind.WorkspaceRemoveBody, $"{device.HostName} · {workspace.Path}")
            : AppLangResources.Format(AppLangResourceKind.WorkspaceRemoveDeviceOffline, device.HostName);
        if (status.ChangedFiles > 0)
        {
            body += "\n\n" + AppLangResources.Format(AppLangResourceKind.WorkspaceRemoveDirtyWarning, status.ChangedFiles);
        }

        if (status.RunningItems > 0)
        {
            body += "\n\n" + AppLangResources.Format(AppLangResourceKind.WorkspaceRemoveRunningWarning, status.RunningItems);
        }

        if (status is { Reachable: true, Exists: true }
            && !string.Equals(status.HeadSha, workspace.InitialHead, StringComparison.OrdinalIgnoreCase)
            && !await IsCommitHereAsync(project, status.HeadSha).ConfigureAwait(false))
        {
            body += "\n\n" + AppLangResources.Format(AppLangResourceKind.WorkspaceRemoveUnfetchedWarning, workspace.Branch, device.HostName);
        }

        var confirmed = await Dialogs.ConfirmAsync(
            title: AppLangResources.Format(AppLangResourceKind.WorkspaceRemoveTitle, workspace.DisplayName),
            message: body,
            confirmLabel: AppLangResources.Get(isLossy ? AppLangResourceKind.WorkspaceRemoveForceConfirm : AppLangResourceKind.WorkspaceRemoveConfirm),
            isDanger: true).ConfigureAwait(false);
        if (!confirmed || _disposed)
        {
            return;
        }

        if (!status.Reachable)
        {
            await devices.ForgetAsync(project, workspace).ConfigureAwait(false);
        }
        else
        {
            // The branch stays on the device, so commits that were never fetched are not lost with the folder.
            var removal = await devices.RemoveAsync(
                project, workspace, force: isLossy, deleteBranch: false, forceDeleteBranch: false, CancellationToken.None).ConfigureAwait(false);
            if (!removal.Removed)
            {
                _ = Dialogs.ConfirmAsync(
                    AppLangResources.Get(AppLangResourceKind.WorkspaceRemoveFailedTitle),
                    removal.Error ?? AppLangResources.Format(AppLangResourceKind.WorkspaceRemoveDeviceKept, device.HostName),
                    AppLangResources.Get(AppLangResourceKind.RemoteOk));
                return;
            }
        }

        await _projects.FlushAsync().ConfigureAwait(false);
        RunOnUi(() =>
        {
            SyncFromProjectService();
            RefreshQuickJumpSources();
            NotifyStateChanged();
        });
    }

    private async Task<bool> IsCommitHereAsync(Project project, string? sha)
    {
        if (string.IsNullOrEmpty(sha) || await _git.FindRepositoryRootAsync(project.Path).ConfigureAwait(false) is not { } repoRoot)
        {
            return false;
        }

        var tips = await _git.GetRefTipsAsync(repoRoot).ConfigureAwait(false);
        return tips.Any(t => string.Equals(t.Sha, sha, StringComparison.OrdinalIgnoreCase));
    }
}
