using Octopus.Core.Agents;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Conversations;

internal sealed record DirectDispatchResult(
    IReadOnlyList<ConversationDispatchedTask> Dispatched,
    IReadOnlyList<string> Errors,
    string? Summary);

/// <summary>
/// Cross-host target aggregation, workspace file scanning, and direct cross-device dispatch for mobile <c>@</c> mentions.
/// </summary>
internal static class ConversationMentionService
{
    private const int MaxWorkspaceMentionFiles = 80;
    private const int MaxWorkspaceScanFolders = 6;

    private static readonly HashSet<string> SkippedMentionFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".svn", ".hg", "node_modules", "bin", "obj", ".vs", ".idea", "dist", "build", "target", ".next", "out", "__pycache__",
    };

    /// <summary>Fills host metadata and localized branch hints for host-provided <c>device-agent</c> mention targets.</summary>
    public static IReadOnlyList<ConversationMentionTarget> EnrichHostTargets(
        IReadOnlyList<ConversationMentionTarget> rawTargets,
        IReadOnlyList<RemoteHost> hosts)
    {
        if (rawTargets.Count == 0) return rawTargets;
        var hostLookup = hosts.ToDictionary(static h => h.Id, StringComparer.Ordinal);
        var result = new List<ConversationMentionTarget>(rawTargets.Count);

        foreach (var raw in rawTargets)
        {
            if (raw.Kind == CollabMentionKinds.DeviceAgent
                && CollabMentionKinds.TryParseDeviceAgent(raw.TargetId, out var devHostId, out _))
            {
                hostLookup.TryGetValue(devHostId, out var matchedHost);
                var hostName = matchedHost?.Name ?? raw.Name.TrimStart('@').Split('/')[0];
                result.Add(raw with
                {
                    HostId = devHostId,
                    HostName = hostName,
                    HostIsCloud = matchedHost?.IsCloud ?? false,
                    Subtitle = string.IsNullOrWhiteSpace(raw.Subtitle)
                        ? MobileLangResources.Format(MobileLangResourceKind.MentionDeviceBranchHint, hostName)
                        : raw.Subtitle,
                });
            }
            else
            {
                result.Add(raw);
            }
        }

        return result;
    }

    /// <summary>
    /// Collects cross-host ACP agents (on other online paired machines) and other GUI sessions across online paired hosts.
    /// Duplicates already returned by the active host are filtered out by <see cref="ConversationComposerState"/>.
    /// </summary>
    public static IReadOnlyList<ConversationMentionTarget> BuildCrossHostTargets(
        RemoteSession currentSession,
        IReadOnlyList<RemoteHost> hosts)
    {
        var results = new List<ConversationMentionTarget>();
        var currentHostId = currentSession.Project.Host.Id;

        foreach (var host in hosts)
        {
            if (!host.IsPaired || !host.IsOnline) continue;
            if (string.Equals(host.Id, currentHostId, StringComparison.Ordinal)) continue;

            var targetProject = ResolveDefaultDispatchProject(currentSession, host);
            foreach (var agent in host.Agents)
            {
                if (!agent.SupportsAcp) continue;
                var subtitle = targetProject is not null
                    ? MobileLangResources.Format(MobileLangResourceKind.MentionDeviceDirectHint, host.Name, targetProject.Name)
                    : MobileLangResources.Format(MobileLangResourceKind.MentionDeviceRootHint, host.Name);
                results.Add(new ConversationMentionTarget(
                    Kind: MobileMentionKinds.RemoteDeviceAgent,
                    TargetId: CollabMentionKinds.DeviceAgentTarget(host.Id, agent.Id),
                    Name: $"{host.Name}/{agent.Name}",
                    Detail: null,
                    AgentId: agent.Id,
                    Subtitle: subtitle,
                    HostId: host.Id,
                    HostName: host.Name,
                    HostIsCloud: host.IsCloud,
                    TargetProject: targetProject));
            }
        }

        var seenSessions = new HashSet<string>(StringComparer.Ordinal) { currentSession.Id };
        foreach (var host in hosts)
        {
            if (!host.IsPaired || !host.IsOnline) continue;
            var isCurrentHost = string.Equals(host.Id, currentHostId, StringComparison.Ordinal);

            foreach (var project in host.Projects)
            {
                foreach (var session in project.Sessions)
                {
                    if (!session.IsGuiConversation || !seenSessions.Add(session.Id)) continue;
                    results.Add(CreateRemoteSessionTarget(host, project, session, isCurrentHost));
                }
            }

            foreach (var bot in host.Bots)
            {
                foreach (var session in bot.Sessions)
                {
                    if (!session.IsGuiConversation || !seenSessions.Add(session.Id)) continue;
                    results.Add(CreateRemoteSessionTarget(host, session.Project, session, isCurrentHost, botName: bot.Name));
                }
            }
        }

        return results;
    }

    /// <summary>Scans the current project root and up to 6 non-ignored subdirectories for <c>@file</c> mention candidates.</summary>
    public static async Task<IReadOnlyList<ConversationMentionTarget>> ScanWorkspaceFilesAsync(
        IRemoteWorkspace workspace,
        RemoteProject project,
        CancellationToken cancellationToken)
    {
        var collected = new List<ConversationMentionTarget>();
        var seenPaths = new HashSet<string>(StringComparer.Ordinal);
        var topEntries = await workspace.ListFilesAsync(project, folder: null, cancellationToken).ConfigureAwait(false);
        var subDirs = new List<RemoteFileEntry>();

        foreach (var entry in topEntries)
        {
            if (entry.IsDirectory)
            {
                if (!SkippedMentionFolders.Contains(entry.Name) && subDirs.Count < MaxWorkspaceScanFolders)
                {
                    subDirs.Add(entry);
                }
                continue;
            }

            if (seenPaths.Add(entry.Path))
            {
                collected.Add(CreateFileTarget(entry, relativePrefix: null));
                if (collected.Count >= MaxWorkspaceMentionFiles) return collected;
            }
        }

        foreach (var dir in subDirs)
        {
            if (collected.Count >= MaxWorkspaceMentionFiles || cancellationToken.IsCancellationRequested) break;
            IReadOnlyList<RemoteFileEntry> children;
            try
            {
                children = await workspace.ListFilesAsync(project, dir.Path, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or OperationCanceledException or NotSupportedException)
            {
                continue;
            }

            foreach (var child in children)
            {
                if (child.IsDirectory || !seenPaths.Add(child.Path)) continue;
                collected.Add(CreateFileTarget(child, dir.Name));
                if (collected.Count >= MaxWorkspaceMentionFiles) break;
            }
        }

        return collected;
    }

    /// <summary>Dispatches cross-device direct-dispatch mentions (<c>remote-session</c> and <c>remote-device-agent</c>).</summary>
    public static async Task<DirectDispatchResult> DispatchDirectMentionsAsync(
        IRemoteWorkspace workspace,
        RemoteSession currentSession,
        TakenMessage taken,
        CancellationToken cancellationToken)
    {
        var dispatched = new List<ConversationDispatchedTask>(taken.DirectMentions.Count);
        var errors = new List<string>();
        var singleBody = taken.DirectMentions.Count == 1
            ? StripSingleMentionToken(taken.Text, taken.DirectMentions[0].Text)
            : taken.Text;

        foreach (var token in taken.DirectMentions)
        {
            var body = taken.DirectMentions.Count == 1 ? singleBody : taken.Text;
            ConversationMentionTarget? target = null;
            taken.MentionTargets?.TryGetValue((token.Kind, token.TargetId), out target);

            try
            {
                if (token.Kind == MobileMentionKinds.RemoteSession)
                {
                    var session = target?.TargetSession ?? ResolveRemoteSession(workspace.Hosts, token.TargetId);
                    if (session is null)
                    {
                        errors.Add(MobileLangResources.Format(MobileLangResourceKind.MentionDispatchFailed, token.Text, "Session unavailable"));
                        continue;
                    }

                    await workspace.SendConversationMessageAsync(session, new ConversationMessage(body), cancellationToken).ConfigureAwait(false);
                    dispatched.Add(new ConversationDispatchedTask(session, session.Project.Host.Name, session.Title, CreatedNewSession: false));
                }
                else if (token.Kind == MobileMentionKinds.RemoteDeviceAgent)
                {
                    if (!CollabMentionKinds.TryParseDeviceAgent(token.TargetId, out var hostId, out var agentId))
                    {
                        continue;
                    }

                    var host = workspace.Hosts.FirstOrDefault(h => string.Equals(h.Id, hostId, StringComparison.Ordinal));
                    var project = target?.TargetProject ?? (host is not null ? ResolveDefaultDispatchProject(currentSession, host) : null);
                    var hostName = host?.Name ?? target?.HostName ?? hostId;
                    if (project is null)
                    {
                        errors.Add(MobileLangResources.Format(MobileLangResourceKind.MentionDispatchNoProject, hostName));
                        continue;
                    }

                    var created = await workspace.CreateSessionAsync(
                        project,
                        new NewSessionRequest(
                            SessionKind.Agent,
                            AgentId: agentId,
                            Model: null,
                            Effort: null,
                            Prompt: body,
                            UseGui: true),
                        cancellationToken).ConfigureAwait(false);
                    var agentLabel = host?.Agents.FirstOrDefault(a => string.Equals(a.Id, agentId, StringComparison.OrdinalIgnoreCase))?.Name ?? agentId;
                    dispatched.Add(new ConversationDispatchedTask(created, hostName, agentLabel, CreatedNewSession: true));
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or NotSupportedException)
            {
                errors.Add(MobileLangResources.Format(MobileLangResourceKind.MentionDispatchFailed, token.Text, ex.Message));
            }
        }

        var summary = dispatched.Count switch
        {
            0 => null,
            1 => MobileLangResources.Format(MobileLangResourceKind.MentionDispatchedSingle, dispatched[0].HostName, dispatched[0].TargetLabel),
            _ => MobileLangResources.Format(MobileLangResourceKind.MentionDispatchedMulti, dispatched.Count),
        };

        return new DirectDispatchResult(dispatched, errors, summary);
    }

    internal static RemoteProject? ResolveDefaultDispatchProject(RemoteSession currentSession, RemoteHost host)
    {
        var sameName = host.Projects.FirstOrDefault(p =>
            string.Equals(p.Name, currentSession.Project.Name, StringComparison.OrdinalIgnoreCase));
        if (sameName is not null) return sameName;

        var nonBot = host.Projects.FirstOrDefault(p => !p.Id.StartsWith("bot:", StringComparison.Ordinal));
        if (nonBot is not null) return nonBot;

        return host.Projects.FirstOrDefault();
    }

    internal static RemoteSession? ResolveRemoteSession(IReadOnlyList<RemoteHost> hosts, string targetId)
    {
        var slash = targetId.IndexOf('/');
        if (slash <= 0 || slash >= targetId.Length - 1) return null;
        var hostId = targetId[..slash];
        var sessionId = targetId[(slash + 1)..];
        var host = hosts.FirstOrDefault(h => string.Equals(h.Id, hostId, StringComparison.Ordinal));
        if (host is null) return null;

        foreach (var project in host.Projects)
        {
            var found = project.Sessions.FirstOrDefault(s => string.Equals(s.Id, sessionId, StringComparison.Ordinal));
            if (found is not null) return found;
        }

        foreach (var bot in host.Bots)
        {
            var found = bot.Sessions.FirstOrDefault(s => string.Equals(s.Id, sessionId, StringComparison.Ordinal));
            if (found is not null) return found;
        }

        return null;
    }

    internal static string StripSingleMentionToken(string prompt, string tokenText)
    {
        if (string.IsNullOrWhiteSpace(tokenText)) return prompt;
        var idx = prompt.IndexOf(tokenText, StringComparison.Ordinal);
        if (idx < 0) return prompt;
        var stripped = string.Concat(prompt.AsSpan(0, idx), prompt.AsSpan(idx + tokenText.Length)).Trim();
        return stripped.Length > 0 ? stripped : prompt;
    }

    private static ConversationMentionTarget CreateFileTarget(RemoteFileEntry entry, string? relativePrefix)
    {
        var relative = string.IsNullOrEmpty(relativePrefix) ? entry.Name : $"{relativePrefix}/{entry.Name}";
        var subtitle = string.IsNullOrEmpty(relativePrefix) ? null : $"{relativePrefix}/";
        return new ConversationMentionTarget(
            Kind: MobileMentionKinds.File,
            TargetId: entry.Path,
            Name: entry.Name,
            Detail: relative,
            Subtitle: subtitle,
            FileRemotePath: entry.Path);
    }

    private static ConversationMentionTarget CreateRemoteSessionTarget(
        RemoteHost host,
        RemoteProject project,
        RemoteSession session,
        bool isCurrentHost,
        string? botName = null)
    {
        var isBotHome = !string.IsNullOrWhiteSpace(botName);
        var agentName = isBotHome
            ? botName!
            : host.Agents.FirstOrDefault(a => string.Equals(a.Id, session.AgentId, StringComparison.OrdinalIgnoreCase))?.Name
              ?? session.AgentId
              ?? session.Title;
        var detail = isBotHome
            ? (string.Equals(session.Title, "Home Chat", StringComparison.OrdinalIgnoreCase) ? botName : $"{botName} · {session.Title}")
            : session.Title;
        var subtitle = isCurrentHost
            ? $"{project.Name} · {FormatActivity(session.Activity)}"
            : MobileLangResources.Format(MobileLangResourceKind.MentionRemoteSessionHint, host.Name, project.Name);

        return new ConversationMentionTarget(
            Kind: MobileMentionKinds.RemoteSession,
            TargetId: $"{host.Id}/{session.Id}",
            Name: agentName,
            Detail: detail,
            AgentId: session.AgentId,
            Subtitle: subtitle,
            HostId: host.Id,
            HostName: host.Name,
            HostIsCloud: host.IsCloud,
            TargetProject: project,
            TargetSession: session);
    }

    private static string FormatActivity(SessionActivity activity) => MobileLangResources.Get(activity switch
    {
        SessionActivity.Working => MobileLangResourceKind.ConversationWorking,
        SessionActivity.Waiting => MobileLangResourceKind.ConversationWaiting,
        SessionActivity.Error => MobileLangResourceKind.ConversationFailed,
        _ => MobileLangResourceKind.Idle,
    });
}
