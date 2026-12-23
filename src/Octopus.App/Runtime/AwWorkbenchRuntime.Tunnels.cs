using Octopus.App.Composition;
using Octopus.App.Dialogs;
using Octopus.App.Explorer;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Core.Projects;
using Octopus.Ssh;

namespace Octopus.App.Runtime;

public sealed partial class AwWorkbenchRuntime
{
    /// <summary>Starts a tunnel that is off and stops one that is on.</summary>
    public void ToggleTunnel(AwTunnelRow row)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(row);
        if (_tunnelService is not { } tunnels || _projects.Current is not { SshHost.Length: > 0 } project)
        {
            return;
        }

        if (row.IsOn)
        {
            tunnels.Stop(row.Spec.Id);
        }
        else
        {
            tunnels.Start(project, row.Spec);
        }

        NotifyStateChanged();
    }

    /// <summary>Asks for a new tunnel of the current project and starts it: a tunnel that is made is wanted now.</summary>
    public async Task<TunnelSpec?> AddTunnelAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_projects.Current is not { SshHost: { Length: > 0 } host } project)
        {
            return null;
        }

        var spec = await AskTunnelAsync(null, host, cancellationToken).ConfigureAwait(false);
        if (spec is null || _disposed)
        {
            return null;
        }

        _projects.AddTunnel(project, spec);
        _tunnelService?.Start(project, spec);
        await _projects.FlushAsync().ConfigureAwait(false);
        RefreshTunnels();
        return spec;
    }

    /// <summary>Edits a tunnel; the service starts one that runs again with what was saved.</summary>
    public async Task<TunnelSpec?> EditTunnelAsync(AwTunnelRow row, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(row);
        if (_projects.Current is not { SshHost: { Length: > 0 } host } project)
        {
            return null;
        }

        var edited = await AskTunnelAsync(row.Spec, host, cancellationToken).ConfigureAwait(false);
        if (edited is null || _disposed)
        {
            return null;
        }

        _projects.UpdateTunnel(project, edited);
        await _projects.FlushAsync().ConfigureAwait(false);
        RefreshTunnels();
        return edited;
    }

    /// <summary>Asks, then stops the tunnel and removes it from the project.</summary>
    public async Task<bool> DeleteTunnelAsync(AwTunnelRow row, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(row);
        if (_projects.Current is not { } project)
        {
            return false;
        }

        var confirmed = await Dialogs.ConfirmAsync(
            AppLangResources.Get(AppLangResourceKind.TunnelsDeleteTitle),
            AppLangResources.Format(AppLangResourceKind.TunnelsDeleteDescription, row.Title),
            AppLangResources.Get(AppLangResourceKind.TunnelsDelete),
            isDanger: true,
            ct: cancellationToken).ConfigureAwait(false);
        if (!confirmed || _disposed)
        {
            return false;
        }

        _tunnelService?.Stop(row.Spec.Id);
        _projects.RemoveTunnel(project, row.Spec.Id);
        await _projects.FlushAsync().ConfigureAwait(false);
        RefreshTunnels();
        return true;
    }

    public void StartAllTunnels()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_tunnelService is not { } tunnels || _projects.Current is not { SshHost.Length: > 0 } project)
        {
            return;
        }

        // One that already runs is left alone: starting it again would cut the connections it carries.
        foreach (var spec in project.Tunnels.Where(spec => !tunnels.RunOf(spec.Id).Status.IsActive).ToList())
        {
            tunnels.Start(project, spec);
        }

        NotifyStateChanged();
    }

    public void StopAllTunnels()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_tunnelService is not { } tunnels || _projects.Current is not { } project)
        {
            return;
        }

        foreach (var spec in project.Tunnels)
        {
            tunnels.Stop(spec.Id);
        }

        NotifyStateChanged();
    }

    public void OpenTunnelInBrowser(AwTunnelRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (!_disposed && Uri.TryCreate(row.LocalPreviewUrl, UriKind.Absolute, out var uri))
        {
            _ = _platformServices.Launcher.LaunchUriAsync(uri);
        }
    }

    public void CopyTunnelAddress(AwTunnelRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (!_disposed)
        {
            _ = _platformServices.Clipboard.SetTextAsync(row.Address);
        }
    }

    private async Task<TunnelSpec?> AskTunnelAsync(TunnelSpec? initial, string host, CancellationToken cancellationToken)
    {
        var ports = AwAppHost.TryGetExisting<ILocalPorts>();
        var typed = initial;
        while (true)
        {
            typed = await Dialogs.ShowTunnelFormAsync(
                new AwTunnelFormRequest(initial is not null, host, typed, ports is null ? null : ports.FindFree),
                cancellationToken).ConfigureAwait(false);
            if (typed is null || _disposed)
            {
                return null;
            }

            // A port that other devices can reach is a decision to be made on purpose; "no" goes back to the form.
            if (SshTunnelCommand.IsLoopback(typed.BindAddress)
                || await Dialogs.ConfirmAsync(
                    AppLangResources.Get(AppLangResourceKind.TunnelExposeTitle),
                    AppLangResources.Format(
                        typed.Kind == TunnelKind.Local ? AppLangResourceKind.TunnelExposeLocal : AppLangResourceKind.TunnelExposeRemote,
                        typed.BindAddress,
                        typed.ListenPort),
                    AppLangResources.Get(AppLangResourceKind.TunnelExposeConfirm),
                    isDanger: true,
                    ct: cancellationToken).ConfigureAwait(false))
            {
                return typed;
            }
        }
    }

    private void RefreshTunnels() => RunOnUi(() =>
    {
        SyncTunnelsForCurrentProject();
        NotifyStateChanged();
    });

    private void SyncTunnelRows(Project project)
    {
        var known = ExplorerState.Tunnels.ToDictionary(static row => row.Spec.Id, StringComparer.Ordinal);
        ExplorerState.Tunnels.Clear();
        if (string.IsNullOrWhiteSpace(project.SshHost))
        {
            return;
        }

        foreach (var spec in project.Tunnels)
        {
            var previous = known.GetValueOrDefault(spec.Id);
            // An edited tunnel has a new spec, and so a new row; its log stays open.
            ExplorerState.Tunnels.Add(previous is not null && ReferenceEquals(previous.Spec, spec)
                ? previous
                : new AwTunnelRow(spec, _tunnelService?.RunOf(spec.Id), project.SshHost) { IsLogOpen = previous?.IsLogOpen ?? false });
        }
    }
}
