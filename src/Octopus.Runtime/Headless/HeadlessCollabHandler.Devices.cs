using System.Text;
using System.Text.Json.Nodes;
using Octopus.App.Collab;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;

namespace Octopus.Runtime.Headless;

/// <summary>Delegation to agents on other computers, and the conversations that follow from it.</summary>
public sealed partial class HeadlessCollabHandler
{
    private readonly ICollabDevices? _devices;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, FollowedTurn> _followed = new(StringComparer.Ordinal);
    // What delegate_task was told about fetching, for the turns that follow the first one.
    private readonly Dictionary<string, bool> _autoFetch = new(StringComparer.Ordinal);

    private sealed record FollowedTurn(string CallerItemId, string ThreadId, string? TaskId, CancellationTokenSource Stop);

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    /// <summary>The computer the session runs on, or null when it runs here.</summary>
    private string? DeviceOf(string itemId) =>
        _projects.FindProjectOf(itemId) is { } project && _projects.FindItem(itemId) is { } item
            && ExecutionTargets.For(project, item) is { IsRemote: true } target
            ? target.HostId
            : null;

    private bool IsFollowed(string itemId)
    {
        lock (_gate) return _followed.ContainsKey(itemId);
    }

    private static void DescribePlace(JsonObject session, Project project, ProjectItem item)
    {
        if (item.CollabIsolation is { } isolation) session["isolation"] = isolation;
        if (ExecutionTargets.FindWorkspace(project, item.WorkspaceId) is not { } workspace) return;
        session["branch"] = workspace.Branch;
        if (workspace.Device is { } device) session["host"] = device.HostName;
    }

    /// <summary>Only computers the user switched on for mentions and delegation.</summary>
    private IEnumerable<CollabDevice> AllowedDevices()
    {
        var collab = _settings.Current.Agents.Collab;
        return _devices is null || !collab.AllowRemoteHosts ? [] : _devices.ListDevices().Where(d => collab.IsDeviceMentionable(d.DeviceId));
    }

    private JsonArray DescribeDevices()
    {
        var devices = new JsonArray();
        foreach (var device in AllowedDevices())
        {
            var agents = new JsonArray();
            foreach (var agent in device.Agents) agents.Add((JsonNode)new JsonObject { ["id"] = agent.AgentId, ["name"] = agent.Name });
            devices.Add((JsonNode)new JsonObject
            {
                ["device_id"] = device.DeviceId,
                ["name"] = device.Name,
                ["online"] = device.IsOnline,
                ["agents"] = agents,
            });
        }
        return devices;
    }

    private async Task<JsonObject> DelegateToDeviceAsync(
        string callerItemId,
        Project project,
        string deviceKey,
        string? requestedAgent,
        CollabIsolationMode? isolation,
        string prompt,
        JsonObject? args,
        CancellationToken ct)
    {
        if (_devices is null || _deviceWorkspaces is null) return Error("Other computers are not available here.");
        var allowed = AllowedDevices().ToList();
        var device = allowed.FirstOrDefault(d => d.DeviceId == deviceKey)
            ?? allowed.FirstOrDefault(d => string.Equals(d.Name, deviceKey, StringComparison.OrdinalIgnoreCase));
        if (device is null)
        {
            return Error($"'{deviceKey}' is not a computer you may delegate to. The user allows a computer with the @ button in the device menu; list_peers shows the allowed ones.");
        }

        if (isolation is not (null or CollabIsolationMode.Worktree))
        {
            return Error($"A delegate on {device.Name} always works in its own git worktree. Omit isolation; pass permission=\"plan\" for a task that must not change files.");
        }

        var caller = _projects.FindItem(callerItemId);
        if (caller is null || !ProjectLocation.IsOnThisComputer(project) || DeviceOf(callerItemId) is not null)
        {
            return Error("Delegating to another computer starts from a session in a project on this computer.");
        }

        var permission = Str(args, "permission") ?? _settings.Current.Agents.Collab.DefaultRemotePermission;
        permission = PermissionModes.All.FirstOrDefault(m => string.Equals(m, permission, StringComparison.OrdinalIgnoreCase));
        if (permission is null) return Error($"Unknown permission. Use one of: {string.Join(", ", PermissionModes.All)}.");

        ICollabDeviceConnection connection;
        try
        {
            connection = await _devices.ConnectAsync(device.DeviceId, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (IsConnectionFailure(e))
        {
            return Error($"{device.Name} cannot be reached right now ({e.Message}).");
        }

        if (!connection.SupportsGuiSessions) return Error($"Octopus on {device.Name} is too old to follow a delegated session. Update it first.");

        // The agents are only known once the device has been connected.
        var agents = _devices.ListDevices().FirstOrDefault(d => d.DeviceId == device.DeviceId)?.Agents ?? [];
        var wanted = requestedAgent ?? agents.FirstOrDefault(static a => a.IsDefault)?.AgentId ?? _settings.Current.Agents.DefaultAgentId ?? "claude";
        var agent = agents.FirstOrDefault(a => string.Equals(a.AgentId, wanted, StringComparison.OrdinalIgnoreCase))
            ?? agents.FirstOrDefault(a => string.Equals(a.Name, wanted, StringComparison.OrdinalIgnoreCase));
        if (agent is null && agents.Count > 0)
        {
            return Error($"{device.Name} does not offer '{wanted}'. It offers: {string.Join(", ", agents.Select(static a => a.AgentId))}.");
        }

        var agentId = agent?.AgentId ?? wanted;
        var agentName = agent?.Name ?? _catalog.Find(agentId)?.Name ?? agentId;
        var made = await _deviceWorkspaces.CreateDelegatedAsync(
            project, device.DeviceId, BranchFor(agentId), BaseDirectoryOf(project, caller), caller.DisplayTitle, callerItemId, ct).ConfigureAwait(false);
        if (made.Workspace is not { Device: { } binding } workspace) return Error($"Could not prepare a git worktree on {device.Name}: {made.Error}");

        var taskId = NewId("task");
        var threadId = Str(args, "thread_id") ?? NewId("thr");
        var title = Str(args, "title") ?? $"[Collab] {agentName}";
        var goal = $"{prompt}\n\n(You run on {device.Name}, in the git worktree {workspace.Path} on branch {workspace.Branch}. Commit your work on that branch; nothing is merged automatically.)";
        ItemMessage created;
        try
        {
            created = await connection.CreateItemAsync(
                new CreateItemMessage
                {
                    ProjectId = binding.RemoteProjectId,
                    WorkspaceId = binding.RemoteWorkspaceId,
                    Kind = ItemKinds.Agent,
                    AgentId = agentId,
                    Model = Str(args, "model"),
                    Effort = Str(args, "effort"),
                    Permission = permission,
                    Prompt = CollabEnvelope.Delegation(taskId, threadId, caller.DisplayTitle, goal, [], fromDevice: _devices.LocalDeviceName, worktreeBranch: workspace.Branch),
                    Surface = ItemSurfaces.Gui,
                    Title = title,
                    OriginDevice = _devices.LocalDeviceName,
                    OriginDeviceId = _devices.LocalDeviceId,
                    OriginSession = caller.DisplayTitle,
                    OriginSessionId = callerItemId,
                },
                ct).ConfigureAwait(false);
        }
        catch (Exception e) when (IsConnectionFailure(e) || e is OperationCanceledException)
        {
            _ = await _deviceWorkspaces.RemoveAsync(
                project, workspace, force: false, deleteBranch: true, forceDeleteBranch: false, CancellationToken.None).ConfigureAwait(false);
            if (e is OperationCanceledException) throw;
            return Error($"{device.Name} could not start {agentName}: {e.Message}");
        }

        // The id is the device's: the tab, the activity and the follow-ups of this row all go to that session.
        await HostDispatcher.InvokeAsync(
            () => _projects.AddItem(
                project,
                new ProjectItem
                {
                    Id = created.Id,
                    Kind = ProjectItemKind.Agent,
                    AgentId = agentId,
                    Title = title,
                    Surface = AgentSurface.Gui,
                    ParentItemId = callerItemId,
                    CollabIsolation = IsolationKey(CollabIsolationMode.Worktree),
                    WorkspaceId = workspace.Id,
                    WorkingDirectory = workspace.Path,
                    Launch = new AgentLaunchOptions { Model = created.Model, Effort = created.Effort, Permission = permission },
                },
                activate: false),
            CancellationToken.None).ConfigureAwait(false);

        var autoFetch = Flag(args, "auto_fetch") ?? _settings.Current.Agents.Collab.AutoFetchDeviceWorkspaces;
        long seq;
        lock (_gate)
        {
            _tasks[taskId] = new TrackedTask(taskId, threadId, created.Id, callerItemId, workspace.Id, device.DeviceId);
            _autoFetch[created.Id] = autoFetch;
            seq = RecordEventLocked(
                kind: "delegate_task",
                threadId: threadId,
                taskId: taskId,
                fromItemId: callerItemId,
                targetItemId: created.Id,
                outcome: null,
                summary: prompt,
                includeSenderAsRecipient: false);
        }
        Follow(device.DeviceId, created.Id, callerItemId, threadId, taskId, new HashSet<string>(StringComparer.Ordinal));

        return Ok(new JsonObject
        {
            ["task_id"] = taskId,
            ["thread_id"] = threadId,
            ["item_id"] = created.Id,
            ["agent_id"] = agentId,
            ["status"] = "queued",
            ["isolation"] = "worktree",
            ["isolation_enforced"] = false,
            ["device_id"] = device.DeviceId,
            ["host"] = device.Name,
            ["permission"] = permission,
            ["workspace_id"] = workspace.Id,
            ["worktree_branch"] = workspace.Branch,
            ["working_directory"] = workspace.Path,
            ["base_commit"] = workspace.InitialHead,
            ["auto_fetch"] = autoFetch,
            ["note"] = "The worktree starts from your last commit; uncommitted changes are not in it. Its answer arrives through await_events. Nothing is merged automatically.",
            ["seq"] = seq,
        });
    }

    private async Task<JsonObject> SendDeviceMessageAsync(
        string callerItemId, string deviceId, string itemId, string threadId, string message, CancellationToken ct)
    {
        if (_devices is null || !_settings.Current.Agents.Collab.AllowRemoteHosts)
        {
            return Error("Collaborating with other computers is turned off in Octopus settings.");
        }

        HashSet<string> earlier;
        ThreadReservation? reservation = null;
        var delivered = false;
        try
        {
            var connection = await _devices.ConnectAsync(deviceId, ct).ConfigureAwait(false);
            var before = await connection.AttachAsync(itemId, ct).ConfigureAwait(false);
            earlier = before.Entries.Select(static e => e.Id).ToHashSet(StringComparer.Ordinal);
            var from = _projects.FindItem(callerItemId)?.DisplayTitle ?? callerItemId;
            // Reserve before sending so any reply arriving during PromptAsync keeps the initiator as recipient.
            reservation = ReserveThread(threadId, taskId: null, callerItemId, itemId);
            await connection.PromptAsync(
                itemId, CollabEnvelope.Message(threadId, from, 1, CollabSettings.DefaultMaxNegotiationHops, message, expectReply: true, toRemote: true), ct).ConfigureAwait(false);
            delivered = true;
        }
        catch (Exception e) when (IsConnectionFailure(e))
        {
            return Error($"{_devices.HostName(deviceId)} did not take the message: {e.Message}");
        }
        finally
        {
            if (!delivered && reservation is not null)
            {
                ReleaseReservation(reservation, rollback: true);
            }
        }

        long seq;
        lock (_gate)
        {
            if (reservation is not null)
            {
                ReleaseReservationLocked(reservation, rollback: false);
            }

            seq = RecordEventLocked(
                kind: "send_message",
                threadId: threadId,
                taskId: null,
                fromItemId: callerItemId,
                targetItemId: itemId,
                outcome: null,
                summary: message,
                includeSenderAsRecipient: false);
        }
        Follow(deviceId, itemId, callerItemId, threadId, taskId: null, earlier);
        return Ok(new JsonObject
        {
            ["delivered"] = true,
            ["thread_id"] = threadId,
            ["item_id"] = itemId,
            ["seq"] = seq,
        });
    }

    private async Task<JsonObject> ReadDeviceSessionAsync(string deviceId, string itemId, int maxTurns, CancellationToken ct)
    {
        if (_devices is null) return Error("Other computers are not available here.");
        AcpSnapshotMessage snapshot;
        try
        {
            var connection = await _devices.ConnectAsync(deviceId, ct).ConfigureAwait(false);
            snapshot = await connection.AttachAsync(itemId, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (IsConnectionFailure(e))
        {
            return Error($"{_devices.HostName(deviceId)} cannot be reached right now ({e.Message}).");
        }

        var summary = new StringBuilder();
        foreach (var entry in snapshot.Entries
            .Where(static e => e.Kind is AcpEntryKinds.User or AcpEntryKinds.Assistant && !string.IsNullOrWhiteSpace(e.Text))
            .TakeLast(Math.Max(1, maxTurns) * 2))
        {
            summary.Append(entry.Kind == AcpEntryKinds.User ? "User: " : "Assistant: ").AppendLine(entry.Text!.Trim());
        }
        return Ok(new JsonObject
        {
            ["item_id"] = itemId,
            ["host"] = _devices.HostName(deviceId),
            ["busy"] = snapshot.State is AcpStates.Working or AcpStates.Waiting,
            ["connected"] = snapshot.State is not (AcpStates.Connecting or AcpStates.Error),
            ["summary"] = summary.ToString().TrimEnd(),
        });
    }

    /// <summary>Null when the turn was stopped; otherwise why it could not be.</summary>
    private async Task<string?> CancelDeviceTurnAsync(string deviceId, string itemId)
    {
        if (_devices is null) return "Other computers are not available here.";
        try
        {
            var connection = await _devices.ConnectAsync(deviceId, _lifetime.Token).ConfigureAwait(false);
            await connection.CancelTurnAsync(itemId, _lifetime.Token).ConfigureAwait(false);
        }
        catch (RemoteException e) when (e.Code == RemoteMethods.NotFound)
        {
            // The session is gone, and its turn with it.
        }
        catch (Exception e) when (IsConnectionFailure(e))
        {
            return $"{_devices.HostName(deviceId)} cannot be reached, so the task is still running there ({e.Message}).";
        }

        lock (_gate)
        {
            if (_followed.Remove(itemId, out var turn)) turn.Stop.Cancel();
        }
        _devices.ReportActivity(itemId, Octopus.App.Activity.ItemActivity.Idle);
        return null;
    }

    private void Follow(string deviceId, string itemId, string callerItemId, string threadId, string? taskId, HashSet<string> earlierEntries)
    {
        var turn = new FollowedTurn(callerItemId, threadId, taskId, CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token));
        lock (_gate) _followed[itemId] = turn;
        _ = Task.Run(() => FollowAsync(deviceId, itemId, turn, earlierEntries), CancellationToken.None);
    }

    private async Task FollowAsync(string deviceId, string itemId, FollowedTurn turn, HashSet<string> earlierEntries)
    {
        CollabDeviceTurnResult result;
        string? workspaceNote = null;
        try
        {
            result = await new CollabDeviceTurn(
                _devices!,
                deviceId,
                itemId,
                earlierEntries,
                waitingForUser: () => Answer("task_waiting", CollabResults.NeedsInput, $"Waiting for the user to answer a request on {_devices!.HostName(deviceId)}."),
                _timeProvider).RunAsync(turn.Stop.Token).ConfigureAwait(false);
            if (result.Answer is not null) workspaceNote = await AutoFetchAsync(itemId, turn.Stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (turn.Stop.IsCancellationRequested)
        {
            return;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Whoever waits for this task must hear that it will not be answered.
            result = new CollabDeviceTurnResult(null, $"Following the session failed: {e.Message}");
        }

        lock (_gate)
        {
            if (ReferenceEquals(_followed.GetValueOrDefault(itemId), turn)) _followed.Remove(itemId);
        }
        Answer("reply_thread", result.Error is null ? CollabResults.Agreed : CollabResults.Blocked, result.Answer ?? result.Error!, workspaceNote);

        void Answer(string kind, string outcome, string text, string? note = null)
        {
            _ = RecordEvent(
                kind: kind,
                threadId: turn.ThreadId,
                taskId: turn.TaskId,
                fromItemId: itemId,
                targetItemId: turn.CallerItemId,
                outcome: outcome,
                summary: note is null ? text : $"{text}\n\n{note}",
                includeSenderAsRecipient: false);
            NotifyThreadParticipants();
        }
    }

    /// <summary>Brings finished work here when asked to; the note says where it is.</summary>
    private async Task<string?> AutoFetchAsync(string itemId, CancellationToken ct)
    {
        bool wanted;
        lock (_gate) wanted = _autoFetch.TryGetValue(itemId, out var asked) ? asked : _settings.Current.Agents.Collab.AutoFetchDeviceWorkspaces;
        if (!wanted || _deviceWorkspaces is null
            || _projects.FindProjectOf(itemId) is not { } project
            || _projects.FindWorkspace(project, _projects.FindItem(itemId)?.WorkspaceId) is not { IsDelegated: true } workspace
            || !workspace.IsOnOtherDevice())
        {
            return null;
        }

        var fetched = await _deviceWorkspaces.FetchBackAsync(project, workspace, commitDirty: false, ct).ConfigureAwait(false);
        if (!fetched.Succeeded) return $"[Workspace {workspace.Id} could not be fetched: {fetched.Error}. Retry with fetch_workspace.]";
        var stat = string.IsNullOrWhiteSpace(fetched.DiffStat) ? "" : $" ({fetched.DiffStat.Trim()})";
        var left = fetched.LeftUncommitted > 0 ? $" {fetched.LeftUncommitted} uncommitted file(s) stayed there; fetch_workspace with commit_dirty=true includes them." : "";
        return $"[Workspace {workspace.Id} fetched into local branch {fetched.LocalBranch}{stat}. Nothing was merged.{left}]";
    }

    private static bool IsConnectionFailure(Exception e) => e is IOException or RemoteException or ObjectDisposedException
        or InvalidOperationException or TimeoutException or HandshakeException;
}
