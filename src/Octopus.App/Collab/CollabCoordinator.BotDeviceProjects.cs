using Octopus.App.Bots;
using Octopus.App.Collab.Tools;
using Octopus.App.Common;
using Octopus.Core.Projects;
using Octopus.Git;

namespace Octopus.App.Collab;

public sealed partial class CollabCoordinator
{
    private readonly IGitService? _git;
    private readonly PathComparer? _paths;
    private readonly Func<IBotService?>? _botService;

    private async Task<ICollabSessionBridge?> FindBotCallerAsync(string itemId)
    {
        var registered = _sessions.Find(itemId);
        if (registered?.LocalBotItem is not null && registered is not Sessions.TerminalCollabSession) return registered;
        // A native CLI can call MCP before anything has asked the collaboration bus to attach to its PTY.
        if (!_settings.Current.Agents.Collab.EnableTerminalBridge || _botService is null ||
            _terminalSessions?.Find(itemId) is not { IsRunning: true } terminal || _index.FindItem(itemId) is not null)
        {
            return null;
        }

        ICollabSessionBridge? caller = null;
        await InvokeOnUiAsync(() =>
        {
            var bots = _botService();
            if (bots?.FindItem(itemId) is not { } item || bots.FindItemOwner(itemId) is not { } owner ||
                item.Surface == Octopus.Core.Agents.AgentSurface.Gui || !ReferenceEquals(_terminalSessions.Find(itemId), terminal) ||
                !terminal.IsRunning)
            {
                return;
            }
            caller = _sessions.TryAttach(bots.GetBackingProject(owner), item);
        }).ConfigureAwait(false);
        return caller?.LocalBotItem is null ? null : caller;
    }

    public async Task<IReadOnlyList<CollabSourceProject>> ListDeviceSourceProjectsAsync(string callerItemId, CancellationToken ct)
    {
        if (_git is null || ListDevices().Count == 0 || await FindBotCallerAsync(callerItemId).ConfigureAwait(false) is null) return [];
        var sources = new List<CollabSourceProject>();
        foreach (var project in _index.Projects.Where(ProjectLocation.IsOnThisComputer))
        {
            if (Directory.Exists(project.Path) && await _git.GetHeadHashAsync(project.Path, ct).ConfigureAwait(false) is { Length: > 0 })
            {
                sources.Add(new CollabSourceProject(project.Id, project.Name));
            }
        }
        return sources;
    }

    // A Bot chat lives in a private backing project. Device workspaces and their fetch-back commit refs
    // belong to a real project on this host, while reports and wake-ups still belong to the Bot chat.
    private async Task<(Project? Project, string? Directory, string? Error)> ResolveBotDeviceSourceAsync(
        ICollabSessionBridge session, CollabDelegateRequest request, CancellationToken ct)
    {
        if (_git is null || _paths is null) return (null, null, "Git project discovery is unavailable.");
        var local = _index.Projects.Where(ProjectLocation.IsOnThisComputer).ToArray();
        var explicitSource = !string.IsNullOrWhiteSpace(request.ProjectId);
        var project = explicitSource ? local.FirstOrDefault(p => p.Id == request.ProjectId) : null;
        var directory = explicitSource ? project?.Path : session.LaunchedWorkingDirectory ?? session.WorkingDirectory;
        var root = !string.IsNullOrWhiteSpace(directory) && Path.IsPathFullyQualified(directory)
            ? await _git.FindRepositoryRootAsync(directory, ct).ConfigureAwait(false)
            : null;
        if (root is null || await _git.GetHeadHashAsync(root, ct).ConfigureAwait(false) is not { Length: > 0 })
        {
            var choices = await ListDeviceSourceProjectsAsync(session.ItemId, ct).ConfigureAwait(false);
            var hint = choices.Count == 0
                ? "Add a local Git project containing a commit on this computer first."
                : "Choose a local source by passing project_id with device: " + string.Join(", ", choices.Select(p => $"{p.Name} ({p.ProjectId})")) + ".";
            return (null, null, (explicitSource ? "The selected source is not a local Git project with a commit. " :
                "This Bot's working directory has no checked-out Git commit. ") + hint);
        }

        if (_budgetGuard is not null)
        {
            var decision = _budgetGuard.CheckLaunch(ResolveAgentAlias(request.Target) ?? request.Target, project?.Path ?? root, isBackground: true, consumeOneTimeBypass: false);
            if (!decision.Allowed) return (null, null, $"Usage budget limit reached: {decision.BlockedReason}");
        }

        if (project is null)
        {
            // A linked local worktree may be outside its owning project's folder. Match the actual checkout root
            // first, then the most specific registered project containing the Bot's directory in this repository.
            project = local.FirstOrDefault(p => _index.WorkspacesOf(p).Any(w => !w.IsOnOtherDevice() && _paths.Equals(w.Path, root)))
                ?? local.Where(p => _paths.IsUnderOrEqual(root, p.Path) && _paths.IsUnderOrEqual(p.Path, directory!))
                    .OrderByDescending(p => p.Path.Length).FirstOrDefault();
            if (project is null)
            {
                await InvokeOnUiAsync(() => project = _projects.AddProject(root, activate: false)).ConfigureAwait(false);
            }
        }
        return (project, directory, null);
    }
}
