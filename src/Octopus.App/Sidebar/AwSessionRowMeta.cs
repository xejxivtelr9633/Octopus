using Octopus.App.Localization;
using Octopus.Core.Agents;
using Octopus.Core.Projects;

namespace Octopus.App.Sidebar;

/// <summary>Colour of the sync state on a session row.</summary>
public enum AwSyncTone
{
    Neutral,
    Success,
    Warning,
    Danger,
}

/// <summary>What the sidebar must look up outside a project to word where a session runs and where it came from.</summary>
internal sealed record AwSessionRowContext(
    string? LocalDeviceId,
    string? LocalDeviceName,
    Func<string, string> HostName,
    Func<string, bool> IsCloudHost,
    Func<string, (Project Project, ProjectItem Item)?> FindSession,
    Func<string, AgentDefinition?> FindAgent,
    string Language);

/// <summary>
/// Fills the secondary details of sidebar rows and worktree headers: the computer a session runs on, who delegated it,
/// the sync state of its worktree and its model. <see cref="CollabPerspective"/> decides what is worth showing.
/// </summary>
internal static class AwSessionRowMeta
{
    /// <summary>
    /// Adds everything the row may show. Whether it ends up nested or inside a worktree group is only known when the
    /// list is laid out, so <see cref="ForPlacement"/> then drops what that place already says.
    /// </summary>
    public static AwSessionRowItem Describe(
        AwSessionRowItem row,
        Project project,
        ProjectItem item,
        ProjectWorkspace? workspace,
        AwSessionRowContext context)
    {
        var viewing = ViewingDevice(project, context);
        var target = ExecutionTargets.For(project, workspace);
        var hostId = target.IsRemote && target.HostId is { Length: > 0 } id ? id : null;
        var hostName = hostId is null
            ? null
            : workspace?.Device?.HostName is { Length: > 0 } named ? named : context.HostName(hostId);
        var hostKind = hostId is null
            ? ExecutionDeviceKind.Local
            : workspace?.Device?.IsCloud == true || context.IsCloudHost(hostId) ? ExecutionDeviceKind.Cloud : ExecutionDeviceKind.Desktop;

        var shown = CollabPerspective.Resolve(new CollabPerspective.Input(
            ViewingDeviceId: viewing.Id,
            ViewingDeviceName: viewing.Name,
            ExecutionHostId: hostId,
            ExecutionHostName: hostName,
            ExecutionKind: hostKind,
            Parent: DescribeParent(project, item, context),
            OriginDeviceId: item.CollabOriginDeviceId ?? workspace?.OriginDeviceId,
            OriginDeviceName: item.CollabOriginDevice ?? workspace?.OriginDeviceName,
            OriginSession: item.CollabOriginSession ?? workspace?.OriginSessionTitle,
            Isolation: item.CollabIsolation,
            WorkspaceBranch: workspace?.DisplayName,
            InsideWorktreeGroup: false,
            IsNestedUnderParent: false));

        var (originText, originTip) = DescribeOrigin(shown.Origin);
        var model = ShortModelName(item, context);
        return row with
        {
            HostBadge = shown.ExecutionHostName,
            HostBadgeTip = shown.ExecutionHostName is { } host
                ? AppLangResources.Format(AppLangResourceKind.SidebarCollabRunsOnHostTip, host)
                : null,
            IsCloudHost = shown.ExecutionKind == ExecutionDeviceKind.Cloud,
            BranchLabel = shown.ShortBranchLabel,
            BranchTip = workspace?.DisplayName,
            OriginText = originText,
            OriginTip = originTip,
            IsOriginLocal = shown.Origin.Kind == CollabOriginKind.LocalParentElsewhere,
            SyncStatusText = workspace is null ? null : SyncText(workspace),
            SyncTone = workspace is null ? AwSyncTone.Neutral : ToneOf(workspace),
            IsolationBadge = shown.IsolationBadge,
            ModelName = model,
            IsTunnelModel = AgentBackendRefs.TryParseTunnel(item.Launch?.BackendRef, out _),
            TipDetails = item.Kind is ProjectItemKind.Agent or ProjectItemKind.Terminal
                ? string.Join('\n', new[] { model, ProjectItemWorkingDirectory.Resolve(project, item, workspace) }
                    .Where(static line => !string.IsNullOrWhiteSpace(line)))
                : null,
        };
    }

    /// <summary>The row as it reads in its place: a worktree group and a parent row say some of the details themselves.</summary>
    public static AwSessionRowItem ForPlacement(AwSessionRowItem row, bool insideWorktreeGroup, bool isNested, bool groupShowsOrigin = false)
    {
        if (insideWorktreeGroup)
        {
            row = row with
            {
                HostBadge = null,
                BranchLabel = null,
                SyncStatusText = null,
                IsolationBadge = row.IsolationBadge == "wt" ? null : row.IsolationBadge,
            };
        }

        return groupShowsOrigin || (isNested && row.IsOriginLocal) ? row with { OriginText = null } : row;
    }

    /// <summary>The header of a worktree group.</summary>
    public static AwWorkspaceGroupItem DescribeWorkspace(Project project, ProjectWorkspace workspace, AwSessionRowContext context)
    {
        var device = workspace.IsOnOtherDevice() ? workspace.Device : null;
        var deviceName = device is null ? null : string.IsNullOrWhiteSpace(device.HostName) ? context.HostName(device.HostId) : device.HostName;
        var viewing = ViewingDevice(project, context);
        var showsOrigin = device is null
            && !string.IsNullOrWhiteSpace(workspace.OriginDeviceName)
            && !CollabOrigin.IsSameDevice(workspace.OriginDeviceId, workspace.OriginDeviceName, viewing.Id, viewing.Name);
        return new AwWorkspaceGroupItem(
            Id: workspace.Id,
            DisplayName: workspace.DisplayName,
            IsDefault: false,
            IsPinned: workspace.IsPinned,
            TaskKey: workspace.Task?.Key,
            DeviceName: deviceName,
            IsDeviceCloud: device is not null && (device.IsCloud || context.IsCloudHost(device.HostId)),
            OriginBadge: showsOrigin
                ? AppLangResources.Format(AppLangResourceKind.SidebarCollabDelegatedFromDevice, workspace.OriginDeviceName!)
                : null,
            SyncBadge: SyncText(workspace),
            IsExpanded: !workspace.IsCollapsed,
            IsDelegated: workspace.IsDelegated && ProjectLocation.IsOnThisComputer(project),
            IsDeviceMissing: device?.Missing == true);
    }

    /// <summary>
    /// How many conversations the session has with sessions it is not related to. Work it handed out, or was handed, is
    /// already shown by nesting. <paramref name="threads"/> holds the participants of each conversation.
    /// </summary>
    public static int CountPeerThreads(
        ProjectItem item,
        IReadOnlyList<IReadOnlyCollection<string>> threads,
        Func<string, (Project Project, ProjectItem Item)?> findSession) =>
        threads.Count(participants => participants.Any(id =>
            !string.Equals(id, item.Id, StringComparison.Ordinal)
            && !IsDelegatedBy(item, id)
            && !(findSession(id) is { } other && IsDelegatedBy(other.Item, item.Id))));

    private static bool IsDelegatedBy(ProjectItem item, string sessionId) =>
        string.Equals(item.ParentItemId, sessionId, StringComparison.Ordinal)
        || string.Equals(item.CollabOriginSessionId, sessionId, StringComparison.Ordinal);

    /// <summary>The computer whose sidebar the project's rows describe: a mirrored project reads as its own host does.</summary>
    private static (string? Id, string? Name) ViewingDevice(Project project, AwSessionRowContext context) =>
        project.RemoteHost is { Length: > 0 } hostId
            ? (hostId, context.HostName(hostId))
            : (context.LocalDeviceId, context.LocalDeviceName);

    private static (string Title, bool SameProject, string? Host)? DescribeParent(Project project, ProjectItem item, AwSessionRowContext context)
    {
        if (item.ParentItemId is not { Length: > 0 } parentId || context.FindSession(parentId) is not { } parent)
        {
            return null;
        }

        var target = ExecutionTargets.For(parent.Project, parent.Item);
        var host = target.IsRemote && target.HostId is { Length: > 0 } hostId
            ? context.HostName(hostId)
            : ProjectLocation.IsOnThisComputer(parent.Project) ? null : parent.Project.Name;
        return (parent.Item.DisplayTitle, ReferenceEquals(parent.Project, project), host);
    }

    private static (string? Text, string? Tip) DescribeOrigin(CollabOrigin origin)
    {
        switch (origin.Kind)
        {
            case CollabOriginKind.LocalParentElsewhere:
                var text = AppLangResources.Format(AppLangResourceKind.SidebarCollabDelegatedByLocal, origin.Session ?? "");
                return (text, text);
            case CollabOriginKind.OtherDevice:
                return (
                    AppLangResources.Format(AppLangResourceKind.SidebarCollabDelegatedFromDevice, origin.Device ?? ""),
                    AppLangResources.Format(AppLangResourceKind.SidebarCollabDelegatedFromDeviceTip, origin.Device ?? "", origin.Session ?? "?"));
            default:
                return (null, null);
        }
    }

    private static string? SyncText(ProjectWorkspace workspace)
    {
        AppLangResourceKind? text = workspace.Device?.Missing == true
            ? AppLangResourceKind.WorkspaceSyncRemovedRemotely
            : workspace.SyncState switch
            {
                WorkspaceSyncState.RemoteMissing => AppLangResourceKind.WorkspaceSyncRemovedRemotely,
                WorkspaceSyncState.Preparing => AppLangResourceKind.WorkspaceSyncPreparing,
                WorkspaceSyncState.Unfetched => AppLangResourceKind.WorkspaceSyncUnfetched,
                WorkspaceSyncState.Fetched => AppLangResourceKind.WorkspaceSyncFetched,
                WorkspaceSyncState.Conflict => AppLangResourceKind.WorkspaceSyncConflict,
                WorkspaceSyncState.Merged => AppLangResourceKind.WorkspaceSyncMerged,
                _ => null,
            };
        return text is { } kind ? AppLangResources.Get(kind) : null;
    }

    private static AwSyncTone ToneOf(ProjectWorkspace workspace) => workspace switch
    {
        { SyncState: WorkspaceSyncState.Conflict } => AwSyncTone.Danger,
        { Device.Missing: true } or { SyncState: WorkspaceSyncState.Unfetched or WorkspaceSyncState.RemoteMissing } => AwSyncTone.Warning,
        { SyncState: WorkspaceSyncState.Fetched or WorkspaceSyncState.Merged } => AwSyncTone.Success,
        _ => AwSyncTone.Neutral,
    };

    /// <summary>The model's label without the agent's own name in front ("Opus 5" for Claude), or the id of a custom one.</summary>
    private static string? ShortModelName(ProjectItem item, AwSessionRowContext context)
    {
        if (item.Kind != ProjectItemKind.Agent || item.Launch?.Model is not { Length: > 0 } model)
        {
            return null;
        }

        var agent = item.AgentId is null ? null : context.FindAgent(item.AgentId);
        var label = agent?.Capabilities.Model?.Options.FirstOrDefault(o => string.Equals(o.Id, model, StringComparison.Ordinal))
            ?.LabelFor(context.Language) ?? model;
        var words = label.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length > 1 && string.Equals(words[0], agent?.Name.Split(' ')[0], StringComparison.OrdinalIgnoreCase)
            ? string.Join(' ', words.Skip(1))
            : label;
    }
}
