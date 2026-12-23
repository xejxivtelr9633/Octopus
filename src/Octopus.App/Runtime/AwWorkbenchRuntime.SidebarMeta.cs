using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Sidebar;
using Octopus.Core.Projects;
using Octopus.Runtime.Headless;
using Octopus.App.Remote;

namespace Octopus.App.Runtime;

/// <summary>Where sidebar sessions run, who delegated them, and which of them are talking to each other.</summary>
public sealed partial class AwWorkbenchRuntime
{
    private HeadlessCollabHandler? _collabThreads;

    private void SubscribeCollabThreads()
    {
        _collabThreads = AwAppHost.TryGetExisting<HeadlessCollabHandler>();
        _collabThreads?.ThreadParticipantsChanged += OnCollabThreadParticipantsChanged;
    }

    private void UnsubscribeCollabThreads() =>
        _collabThreads?.ThreadParticipantsChanged -= OnCollabThreadParticipantsChanged;

    // Raised on the thread that serves the agent's tool call.
    private void OnCollabThreadParticipantsChanged(IReadOnlyCollection<string> participants) => RunOnUi(() =>
    {
        if (_disposed)
        {
            return;
        }

        using (EnterSidebarSync())
        {
            using (SidebarState.DeferNotifications())
            {
                foreach (var project in participants.Select(_projects.FindProjectOf).OfType<Project>().Distinct().ToList())
                {
                    SyncSingleProjectSessions(project);
                }
            }
        }

        NotifyStateChanged();
    });

    private AwSessionRowContext CreateSessionRowContext()
    {
        var clientRuntime = _remoteHost?.ClientRuntime ?? AwAppHost.TryGetExisting<RemoteClientRuntime>();
        var deviceName = _settings.Current.Remote.DeviceName;
        return new AwSessionRowContext(
            LocalDeviceId: _remoteHost?.LocalDeviceId is { Length: > 0 } id ? id : clientRuntime?.LocalDeviceId,
            LocalDeviceName: string.IsNullOrWhiteSpace(deviceName) ? Environment.MachineName : deviceName.Trim(),
            HostName: ResolveRemoteHostDisplayName,
            IsCloudHost: hostId => clientRuntime?.IsCloudHost(hostId) == true || _cloudAutoStartService?.IsCloudHost(hostId) == true,
            FindSession: FindSessionWithProject,
            FindAgent: _agentCatalog.Find,
            Language: AppLangResources.CurrentLanguage);
    }

    private (Project Project, ProjectItem Item)? FindSessionWithProject(string itemId) =>
        _projects.FindProjectOf(itemId) is { } project && _projects.FindItem(itemId) is { } item ? (project, item) : null;

    private int CountPeerThreads(ProjectItem item) =>
        _collabThreads?.GetPeerThreads(item.Id) is { Count: > 0 } threads
            ? AwSessionRowMeta.CountPeerThreads(item, threads, FindSessionWithProject)
            : 0;

    /// <summary>Rows of other projects name the session that delegated to them, so they follow its title.</summary>
    private void SyncProjectsDelegatedFrom(Project owner, ProjectItem item)
    {
        foreach (var project in _projects.Projects.Where(p =>
            !ReferenceEquals(p, owner)
            && p.Items.Any(i => string.Equals(i.ParentItemId, item.Id, StringComparison.Ordinal))).ToList())
        {
            SyncSingleProjectSessions(project);
        }
    }
}
