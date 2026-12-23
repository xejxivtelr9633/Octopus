using System.Collections;
using System.Text.Json;
using Octopus.Agents.Sessions;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Dialogs;
using Octopus.App.Explorer;
using Octopus.App.Localization;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;

namespace Octopus.App.Runtime;

public sealed partial class AwWorkbenchRuntime
{
    private const int MigrationRecentTurns = 8;

    /// <summary>Opens the migration dialog for a saved Explorer session and launches the migrated agent tab.</summary>
    public async Task<SessionMigrationResult?> MigrateExplorerSessionAsync(
        AwSessionItemRow row,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(row);

        var sessionService = AwAppHost.IsInitialized ? AwAppHost.TryGet<IAgentSessionService>() : null;
        var project = _projects.Current;
        if (sessionService is null
            || project is null
            || !ProjectLocation.IsOnThisComputer(project)
            || row.SourceInfo is not { } info
            || _agentCatalog.Find(info.AgentId) is not { } source)
        {
            return null;
        }

        var targetDirectory = row.IsWorktree && !string.IsNullOrEmpty(row.WorkspacePath) && Directory.Exists(row.WorkspacePath)
            ? row.WorkspacePath
            : project.Path;
        var paths = Paths;
        var targets = new List<AwSessionMigrationTarget>();
        foreach (var agent in InstalledMigrationTargets())
        {
            var accounts = await sessionService.AccountsAsync(agent, cancellationToken).ConfigureAwait(false);
            var same = string.Equals(agent.Id, source.Id, StringComparison.OrdinalIgnoreCase);
            if (same)
            {
                // Moving to the same agent only makes sense into a different account folder.
                accounts = accounts
                    .Where(a => !paths.Equals(a.Directory, info.AccountDirectory))
                    .ToList();
                if (accounts.Count == 0)
                {
                    continue;
                }
            }

            var kinds = sessionService.MigrationKinds(source.Id, agent);
            if (same)
            {
                kinds = kinds.Where(static k => k == SessionMigrationKind.Native).ToList();
            }

            targets.Add(new AwSessionMigrationTarget(agent, kinds, accounts));
        }

        var request = new AwSessionMigrationRequest(info, source.Name, row.AccountLabel, targets);
        var choice = await Dialogs.ShowSessionMigrationAsync(request, cancellationToken).ConfigureAwait(false);
        if (choice is null || _disposed)
        {
            return null;
        }

        try
        {
            var language = _settings.Current.Appearance.Language is { Length: > 0 } lang ? lang : "zh-CN";
            var result = await sessionService.MigrateAsync(
                info,
                choice.Kind,
                new SessionMigrationRequest(
                    choice.Target.Id,
                    choice.AccountDirectory,
                    targetDirectory,
                    choice.IncludeToolOutput,
                    choice.RecentOnly ? MigrationRecentTurns : null,
                    Path.Combine(_paths.DataDirectory, "handoffs"),
                    language),
                cancellationToken).ConfigureAwait(false);
            if (_disposed)
            {
                return result;
            }

            var env = choice.AccountDirectory is { } accountDir
                ? sessionService.AccountEnvironment(
                    choice.Target,
                    accountDir,
                    await ResolveInheritedMigrationEnvAsync(choice.Target, cancellationToken).ConfigureAwait(false))
                : null;
            var launch = result.Kind == SessionMigrationKind.Native
                ? new AgentLaunchOptions { SessionId = result.ResumeSessionId, Env = env }
                : new AgentLaunchOptions { Prompt = result.Prompt, Env = env };

            var targetWorkspaceId = row.IsWorktree && string.Equals(targetDirectory, row.WorkspacePath, StringComparison.Ordinal)
                ? row.WorkspaceId
                : null;
            var targetSurface = choice.Target.SupportsAcp ? AgentSurface.Gui : AgentSurface.Terminal;
            launch.Surface = targetSurface;

            var item = new ProjectItem
            {
                Id = "agent-" + Guid.NewGuid().ToString("N")[..8],
                Kind = ProjectItemKind.Agent,
                Title = !string.IsNullOrWhiteSpace(row.Title) ? row.Title : choice.Target.Name,
                AgentId = choice.Target.Id,
                Surface = targetSurface,
                AcpSessionId = result.Kind == SessionMigrationKind.Native ? result.ResumeSessionId : null,
                WorkingDirectory = targetDirectory,
                WorkspaceId = targetWorkspaceId,
                Launch = launch,
            };

            AwA.Arc.Dock.DockPane? openedPane = null;
            await _platformServices.Dispatcher.InvokeAsync(() =>
            {
                if (!_disposed)
                {
                    openedPane = OpenProjectItem(project, item);
                }
            }, cancellationToken).ConfigureAwait(false);

            if (targetSurface == AgentSurface.Gui
                && openedPane is not null
                && result.Kind == SessionMigrationKind.Handoff
                && !string.IsNullOrWhiteSpace(result.Prompt))
            {
                var agentSettings = _settings.Current.Agents;
                var profile = agentSettings.ProfileOf(choice.Target.Id);
                var payload = new AwComposerSendPayload(
                    Text: result.Prompt,
                    Attachments: [],
                    ModeId: string.Empty,
                    CustomAgentId: null,
                    ModelId: profile.Model ?? string.Empty,
                    PermissionId: profile.Permission ?? agentSettings.DefaultPermission ?? "default",
                    EffortIndex: 1,
                    FastMode: false,
                    ThinkingEnabled: false);
                _ = SendAgentPromptAsync(openedPane.Id, payload, cancellationToken);
            }

            if (result.Kind == SessionMigrationKind.Native)
            {
                _ = RefreshExplorerSessionsSafelyAsync();
            }

            return result;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException)
        {
            await Dialogs.ConfirmAsync(
                AppLangResources.Get(AppLangResourceKind.MigrateFailed),
                e.Message,
                AppLangResources.Get(AppLangResourceKind.MigrateFailedClose),
                ct: cancellationToken).ConfigureAwait(false);
            return null;
        }
    }

    private IReadOnlyList<AgentDefinition> InstalledMigrationTargets()
    {
        if (_agentScanner is not null)
        {
            var installed = _agentCatalog.Definitions
                .Where(d => _agentScanner.Find(d.Id) is not null)
                .ToList();
            if (installed.Count > 0)
            {
                return installed;
            }
        }

        return _agentCatalog.Definitions;
    }

    private async Task<IReadOnlyDictionary<string, string>> ResolveInheritedMigrationEnvAsync(
        AgentDefinition agent,
        CancellationToken cancellationToken)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        var login = AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<ILoginEnvironment>() : null;
        if (login is not null)
        {
            try
            {
                foreach (var (key, value) in await login.GetAsync(cancellationToken).ConfigureAwait(false))
                {
                    environment[key] = value;
                }
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or TimeoutException)
            {
                // Fall back to the process environment below.
            }
        }

        if (environment.Count == 0)
        {
            foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                if (entry.Key is string key && entry.Value is string value)
                {
                    environment[key] = value;
                }
            }
        }

        foreach (var (key, value) in _settings.Current.Agents.ProfileOf(agent.Id).Env)
        {
            environment[key] = value;
        }

        return environment;
    }
}
