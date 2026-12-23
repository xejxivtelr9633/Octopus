using Octopus.Acp.Protocol;
using Octopus.Acp.Transport;
using Octopus.Agents.Sessions;
using Octopus.App.Localization;

namespace Octopus.App.AgentGui.Live;

/// <summary>One page of the session history list; <paramref name="NextCursor"/> is null on the last page.</summary>
public sealed record AwSessionHistoryPage(IReadOnlyList<AcpSessionInfo> Sessions, string? NextCursor);

public sealed partial class AwAcpSessionController
{
    // An agent that cannot filter by folder pages through every project; stop looking for this one's sessions after these.
    private const int MaxProjectScopeAutoPages = 5;

    /// <summary>Whether the connected agent advertises <c>auth.logout</c>.</summary>
    private bool SupportsLogout => _transport is { IsConnected: true, Initialized.AgentCapabilities.AuthCapabilities.Logout: true };

    /// <summary>
    /// Lists one page of saved sessions. <paramref name="folders"/> limits the list: one folder is asked of the agent
    /// directly, several are filtered here, null lists every project. The first page also holds the transcripts found
    /// on this computer that the agent did not report.
    /// </summary>
    public async Task<AwSessionHistoryPage> ListHistoryPageAsync(
        IReadOnlyCollection<string>? folders,
        Func<string, bool> isInFolders,
        string? cursor,
        IAgentSessionService? sessionService,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(isInFolders);

        var byId = new Dictionary<string, AcpSessionInfo>(StringComparer.Ordinal);
        var nextCursor = cursor;
        if (_transport is { IsConnected: true } transport)
        {
            var workingDirectory = folders is { Count: 1 } ? folders.First() : null;
            try
            {
                for (var page = 0; page < MaxProjectScopeAutoPages; page++)
                {
                    var listed = await transport.ListSessionsAsync(workingDirectory, nextCursor, cancellationToken).ConfigureAwait(false);
                    foreach (var info in listed.Sessions)
                    {
                        if (!string.IsNullOrWhiteSpace(info.SessionId)
                            && (folders is null || string.IsNullOrWhiteSpace(info.Cwd) || isInFolders(info.Cwd)))
                        {
                            byId.TryAdd(info.SessionId, info);
                        }
                    }

                    // Some agents repeat the last cursor instead of leaving it out.
                    var returned = string.IsNullOrWhiteSpace(listed.NextCursor)
                        || string.Equals(listed.NextCursor, nextCursor, StringComparison.Ordinal)
                            ? null
                            : listed.NextCursor;
                    nextCursor = returned;
                    if (returned is null || byId.Count > 0)
                    {
                        break;
                    }
                }
            }
            catch (Exception ex) when (cursor is null && ex is AcpRpcException or InvalidOperationException or IOException or TimeoutException)
            {
                // Agents without session/list, or that need a folder, still get the transcripts on this computer below.
                nextCursor = null;
                RunOnUi(() => State.AppendDiagnosticLine($"session/list: {ex.Message}"));
            }
        }

        if (cursor is null)
        {
            foreach (var local in await ListLocalIndexAsync(folders, sessionService, cancellationToken).ConfigureAwait(false))
            {
                if (!string.IsNullOrWhiteSpace(local.SessionId))
                {
                    byId.TryAdd(local.SessionId, ToSessionInfo(local));
                }
            }
        }

        return new AwSessionHistoryPage(
            [.. byId.Values.OrderByDescending(static s => s.UpdatedAt ?? s.CreatedAt ?? DateTimeOffset.MinValue)],
            nextCursor);
    }

    private async Task<IReadOnlyList<AgentSessionInfo>> ListLocalIndexAsync(
        IReadOnlyCollection<string>? folders,
        IAgentSessionService? sessionService,
        CancellationToken cancellationToken)
    {
        if (_catalog?.Find(State.AgentId) is not { } definition || sessionService?.CanRead(definition.Id) != true)
        {
            // Without the service only the tab's own folder can be read.
            return folders is { Count: 1 } ? await ListLocalSessionsAsync(sessionService, cancellationToken).ConfigureAwait(false) : [];
        }

        var environment = _transport?.LaunchEnvironment ?? AccountEnvironment;
        string[] accountVariables = ["CLAUDE_CONFIG_DIR", "CODEX_HOME", "GROK_HOME", "PI_CODING_AGENT_DIR", "PI_CODING_AGENT_SESSION_DIR"];
        var accountDirectories = accountVariables.Select(name => ResolveEnvValue(environment, name)).OfType<string>().ToList();
        try
        {
            return await sessionService.ListLocalIndexAsync(definition, folders, accountDirectories, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            RunOnUi(() => State.AppendDiagnosticLine($"session index: {ex.Message}"));
            return [];
        }
    }

    private AcpSessionInfo ToSessionInfo(AgentSessionInfo local) => new()
    {
        SessionId = local.SessionId,
        Cwd = local.WorkingDirectory ?? State.WorkingDirectory,
        Title = local.Title,
        Summary = local.Summary,
        SummaryRole = local.SummaryRole,
        Model = local.Model,
        MessageCount = local.MessageCount > 0 ? local.MessageCount : null,
        GitBranch = local.GitBranch,
        CreatedAt = local.StartedAt,
        UpdatedAt = local.UpdatedAt,
    };

    /// <summary>Signs the agent out of its account and leaves the tab asking for a new sign-in.</summary>
    public async Task LogoutAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_transport is not { } transport || !SupportsLogout)
        {
            return;
        }

        try
        {
            await transport.LogoutAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is AcpRpcException or InvalidOperationException or IOException or TimeoutException)
        {
            RunOnUi(() => State.ErrorBanner = FormatErrorBannerSummary(ex.Message));
            return;
        }

        await DisposeTransportAsync().ConfigureAwait(false);
        RunOnUi(() =>
        {
            State.CanLogout = false;
            State.IsAuthRequired = true;
            State.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiAuthRequiredTitle);
        });
    }
}
