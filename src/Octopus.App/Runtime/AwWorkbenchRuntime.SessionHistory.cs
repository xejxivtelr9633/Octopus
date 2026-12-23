using System.Collections.Concurrent;
using System.Globalization;
using Octopus.Acp.Protocol;
using Octopus.Agents.Sessions;
using Octopus.App.AgentGui;
using Octopus.App.Composition;

namespace Octopus.App.Runtime;

/// <summary>The session history popover of an agent tab: scope, paging, and the project a session belongs to.</summary>
public sealed partial class AwWorkbenchRuntime
{
    private readonly ConcurrentDictionary<string, string> _historyCursors = new(StringComparer.Ordinal);

    /// <summary>Loads the first page of saved sessions for the scope chosen in the popover.</summary>
    public Task RefreshAgentSessionHistoryAsync(string itemId, CancellationToken cancellationToken = default) =>
        LoadAgentSessionHistoryPageAsync(itemId, append: false, cancellationToken);

    /// <summary>Appends the next page of saved sessions; does nothing on the last one.</summary>
    public Task LoadMoreAgentSessionHistoryAsync(string itemId, CancellationToken cancellationToken = default) =>
        LoadAgentSessionHistoryPageAsync(itemId, append: true, cancellationToken);

    private async Task LoadAgentSessionHistoryPageAsync(string itemId, bool append, CancellationToken cancellationToken)
    {
        if (_disposed
            || FindAgentSession(itemId) is not { } controller
            || _projects.FindItem(itemId) is not { } item
            || _projects.FindProjectOf(itemId) is not { } project)
        {
            return;
        }

        var cursor = append ? _historyCursors.GetValueOrDefault(itemId) : null;
        if (append && cursor is null)
        {
            return;
        }

        var state = controller.State;
        var scope = state.HistoryScope;
        RunOnUi(() =>
        {
            state.ProjectDirectory = project.Path;
            state.IsLoadingMoreHistory = append;
            state.IsSessionHistoryLoading = !append;
            state.SessionHistoryError = null;
        });

        try
        {
            var paths = Paths;
            List<string> projectFolders =
            [
                .. new[] { state.WorkingDirectory, project.Path }
                    .Concat(project.PreviousPaths)
                    .Concat(project.Workspaces.Select(static w => w.Path))
                    .Where(static p => !string.IsNullOrWhiteSpace(p))
                    .Distinct(paths),
            ];
            IReadOnlyCollection<string>? folders = scope switch
            {
                "workspace" when !string.IsNullOrWhiteSpace(state.WorkingDirectory) => [state.WorkingDirectory],
                "project" => projectFolders,
                _ => null,
            };
            var page = await controller.ListHistoryPageAsync(
                folders,
                cwd => folders?.Any(folder => paths.IsUnderOrEqual(folder, cwd)) != false,
                cursor,
                AwAppHost.TryGetExisting<IAgentSessionService>(),
                cancellationToken).ConfigureAwait(false);

            var currentId = controller.SessionId ?? item.AcpSessionId;
            var entries = page.Sessions.Select(info => ToHistoryEntry(
                info,
                isCurrent: string.Equals(info.SessionId, currentId, StringComparison.Ordinal),
                // A worktree can live outside the project folder, so its sessions name their project here.
                projectPath: !string.IsNullOrWhiteSpace(info.Cwd) && projectFolders.Any(folder => paths.IsUnderOrEqual(folder, info.Cwd))
                    ? project.Path
                    : null)).ToList();
            RunOnUi(() =>
            {
                // The user picked another scope while this one loaded; its own load fills the list.
                if (_disposed || !string.Equals(state.HistoryScope, scope, StringComparison.Ordinal))
                {
                    return;
                }

                if (!append)
                {
                    state.SessionHistoryEntries.Clear();
                }

                var known = state.SessionHistoryEntries.Select(static e => e.SessionId).ToHashSet(StringComparer.Ordinal);
                foreach (var entry in entries.Where(e => known.Add(e.SessionId)))
                {
                    state.SessionHistoryEntries.Add(entry);
                }

                if (page.NextCursor is { } next)
                {
                    _historyCursors[itemId] = next;
                }
                else
                {
                    _historyCursors.TryRemove(itemId, out _);
                }

                state.HasMoreHistory = page.NextCursor is not null;
                state.IsSessionHistoryLoading = false;
                state.IsLoadingMoreHistory = false;
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RunOnUi(() =>
            {
                state.IsSessionHistoryLoading = false;
                state.IsLoadingMoreHistory = false;
                if (append)
                {
                    // Keep the loaded pages; the button stays for another try.
                    state.AppendDiagnosticLine(ex.Message);
                }
                else if (ex is not OperationCanceledException)
                {
                    state.SessionHistoryError = ex.Message;
                }
            });
        }
    }

    private static AwSessionHistoryEntry ToHistoryEntry(AcpSessionInfo info, bool isCurrent, string? projectPath) => new(
        SessionId: info.SessionId,
        Title: !string.IsNullOrWhiteSpace(info.Title)
            ? info.Title.Trim()
            : (!string.IsNullOrWhiteSpace(info.Summary) ? info.Summary.Trim() : info.SessionId),
        Model: info.Model,
        MessageCount: info.MessageCount,
        UpdatedAtText: info.UpdatedAt?.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture),
        Cwd: info.Cwd,
        IsCurrent: isCurrent,
        UpdatedAt: info.UpdatedAt,
        ProjectPath: projectPath);

    /// <summary>Brings the tab of a session to the front, switching projects when it belongs to another one.</summary>
    public void FocusSession(string itemId)
    {
        if (_disposed || TryFocusDetachedSession?.Invoke(itemId) == true)
        {
            return;
        }

        if (_projects.FindProjectOf(itemId) is not { } project || _projects.FindItem(itemId) is not { } item)
        {
            return;
        }

        if (!string.Equals(project.Id, _projects.Current?.Id, StringComparison.Ordinal))
        {
            SwitchCurrentProjectAndSyncExpandedGroup(project);
            SyncFromProjectService();
        }

        OpenProjectItem(project, item);
    }
}
