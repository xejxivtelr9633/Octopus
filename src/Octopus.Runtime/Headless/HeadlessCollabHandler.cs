using System.Globalization;
using System.Text.Json.Nodes;
using Octopus.Agents;
using Octopus.App.Collab;
using Octopus.App.Services;
using Octopus.App.Services.Workspaces;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Usage;
using Octopus.Git;
using Octopus.Platform;
using Octopus.Storage;

namespace Octopus.Runtime.Headless;

/// <summary>
/// Pure-.NET, zero-UI <see cref="ICollabToolHandler"/> backing <see cref="CollabMcpServer"/> on headless hosts
/// (<c>Octopus.Host</c> and CLI daemon) as well as desktop runtime collaboration. Supports multi-agent peer discovery,
/// session inspection, messaging, task delegation, cancellation, thread replies, and event polling/waiting.
/// </summary>
public sealed partial class HeadlessCollabHandler : ICollabToolHandler, IDisposable
{
    private const double MaxAwaitTimeoutSeconds = 300d;
    private const int MaxRetainedEvents = 1000;

    private readonly IProjectService _projects;
    private readonly IAgentCatalog _catalog;
    private readonly IAgentScanner _scanner;
    private readonly ISettingsStore _settings;
    private readonly Func<IRuntimeSessionHost?> _sessions;
    private readonly TimeProvider _timeProvider;
    private readonly IUsageBudgetGuard? _budgetGuard;
    private readonly object _gate = new();
    private readonly Dictionary<string, TrackedTask> _tasks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TrackedThread> _threads = new(StringComparer.Ordinal);
    private readonly List<CollabEvent> _events = [];
    private readonly List<EventWaiter> _waiters = [];
    private readonly HashSet<string> _changedParticipants = new(StringComparer.Ordinal);
    private long _nextSeq;

    private sealed record TrackedTask(
        string TaskId, string ThreadId, string TargetItemId, string CallerItemId, string? WorkspaceId = null, string? DeviceId = null);

    private sealed class TrackedThread
    {
        public required string InitiatorItemId { get; init; }
        public string? TaskId { get; set; }
        public HashSet<string> Participants { get; } = new(StringComparer.Ordinal);
        public HashSet<string> EventParticipants { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> ReservedParticipantCounts { get; } = new(StringComparer.Ordinal);
        public string Status { get; set; } = CollabResults.Continue;
        public bool HasEvents { get; set; }
        public int ActiveReservations { get; set; }
        public bool ParticipantsDirty { get; set; }
    }

    private sealed record ThreadReservation(
        string ThreadId,
        string? TaskId,
        bool CreatedTask,
        bool SetTaskId,
        List<string> ReservedParticipants);

    private sealed record CollabEvent(
        long Seq,
        string Kind,
        string ThreadId,
        string? TaskId,
        string FromItemId,
        string? TargetItemId,
        string? Outcome,
        string? Summary,
        DateTimeOffset Timestamp,
        HashSet<string> VisibleToItemIds);

    private sealed class EventWaiter
    {
        public required string CallerItemId { get; init; }
        public required long AfterSeq { get; init; }
        public string? ThreadId { get; init; }
        public string? TaskId { get; init; }
        public HashSet<string>? FilterIds { get; init; }
        public TaskCompletionSource<bool> Signal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public HeadlessCollabHandler(
        IProjectService projects,
        IAgentCatalog catalog,
        IAgentScanner scanner,
        ISettingsStore settings,
        Func<IRuntimeSessionHost?> sessions,
        TimeProvider? timeProvider = null,
        IUsageBudgetGuard? budgetGuard = null,
        IGitService? git = null,
        IAppPaths? paths = null,
        ICollabDevices? devices = null,
        IDeviceWorkspaces? deviceWorkspaces = null)
    {
        _git = git;
        _paths = paths;
        _devices = devices;
        _deviceWorkspaces = deviceWorkspaces;
        _projects = projects;
        _budgetGuard = budgetGuard;
        _catalog = catalog;
        _scanner = scanner;
        _settings = settings;
        _sessions = sessions;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Number of <c>await_events</c> calls currently blocked waiting for an update.</summary>
    internal int PendingAwaitCount
    {
        get
        {
            lock (_gate)
            {
                return _waiters.Count;
            }
        }
    }

    public JsonArray? ListTools() => BuildToolSchemas();

    public async Task<JsonObject> CallToolAsync(string callerItemId, string toolName, JsonObject? arguments, CancellationToken cancellationToken)
    {
        if (!_settings.Current.Agents.Collab.Enabled)
        {
            return Error("Multi-agent collaboration is disabled in settings.");
        }

        var result = toolName switch
        {
            "list_peers" => HandleListPeers(callerItemId),
            "read_session" => await HandleReadSessionAsync(arguments, cancellationToken).ConfigureAwait(false),
            "send_message" => await HandleSendMessageAsync(callerItemId, arguments, cancellationToken).ConfigureAwait(false),
            "delegate_task" => await HandleDelegateTaskAsync(callerItemId, arguments, cancellationToken).ConfigureAwait(false),
            "cancel_task" => await HandleCancelTaskAsync(callerItemId, arguments).ConfigureAwait(false),
            "reply_thread" => HandleReplyThread(callerItemId, arguments),
            "await_events" => await HandleAwaitEventsAsync(callerItemId, arguments, cancellationToken).ConfigureAwait(false),
            "workspace_status" => await HandleWorkspaceStatusAsync(callerItemId, arguments, cancellationToken).ConfigureAwait(false),
            "fetch_workspace" => await HandleFetchWorkspaceAsync(callerItemId, arguments, cancellationToken).ConfigureAwait(false),
            "remove_workspace" => await HandleRemoveWorkspaceAsync(callerItemId, arguments, cancellationToken).ConfigureAwait(false),
            "orchestrator_capabilities" => HandleCapabilities(),
            _ => Error($"Unknown collaboration tool '{toolName}'."),
        };
        NotifyThreadParticipants();
        return result;
    }

    /// <summary>
    /// Sessions that joined a conversation, once per tool call and outside the lock. Raised on the calling thread.
    /// </summary>
    internal event Action<IReadOnlyCollection<string>>? ThreadParticipantsChanged;

    /// <summary>The participants of each conversation the session is in, leaving out those that carry a delegated task.</summary>
    internal IReadOnlyList<IReadOnlyCollection<string>> GetPeerThreads(string itemId)
    {
        lock (_gate)
        {
            return [.. _threads.Values
                .Where(t => string.IsNullOrWhiteSpace(t.TaskId) && t.Participants.Contains(itemId))
                .Select(static t => (IReadOnlyCollection<string>)[.. t.Participants])];
        }
    }

    private void NotifyThreadParticipants()
    {
        string[] changed;
        lock (_gate)
        {
            if (_changedParticipants.Count == 0)
            {
                return;
            }

            changed = [.. _changedParticipants];
            _changedParticipants.Clear();
        }

        ThreadParticipantsChanged?.Invoke(changed);
    }

    private JsonObject HandleListPeers(string callerItemId)
    {
        var project = _projects.FindProjectOf(callerItemId);
        var sessions = new JsonArray();
        if (project is not null)
        {
            foreach (var item in project.Items)
            {
                if (item.Kind != ProjectItemKind.Agent || item.Id == callerItemId || item.TabClosed) continue;
                var target = _sessions()?.FindCollabBridge(item.Id);
                var session = new JsonObject
                {
                    ["item_id"] = item.Id,
                    ["agent_id"] = item.AgentId,
                    ["title"] = item.DisplayTitle,
                    ["busy"] = target?.IsBusy ?? IsFollowed(item.Id),
                    ["connected"] = target?.IsConnected ?? false,
                };
                DescribePlace(session, project, item);
                sessions.Add((JsonNode)session);
            }
        }

        var agents = new JsonArray();
        foreach (var def in _catalog.Definitions)
        {
            if (!_settings.Current.Agents.ProfileOf(def.Id).Enabled) continue;
            if (_scanner.Find(def.Id) is null) continue;
            agents.Add((JsonNode)new JsonObject
            {
                ["id"] = def.Id,
                ["name"] = def.Name,
                ["supports_acp"] = def.SupportsAcp,
            });
        }

        return Ok(new JsonObject
        {
            ["sessions"] = sessions,
            ["available_agents"] = agents,
            ["devices"] = DescribeDevices(),
        });
    }

    private async Task<JsonObject> HandleReadSessionAsync(JsonObject? args, CancellationToken ct)
    {
        var itemId = Str(args, "item_id") ?? Str(args, "target_item_id");
        if (string.IsNullOrWhiteSpace(itemId)) return Error("item_id is required.");
        var maxTurns = args?["max_turns"]?.GetValue<int>() ?? 5;
        if (DeviceOf(itemId) is { } deviceId) return await ReadDeviceSessionAsync(deviceId, itemId, maxTurns, ct).ConfigureAwait(false);
        var target = _sessions()?.FindCollabBridge(itemId);
        if (target is null) return Error($"No live session found for '{itemId}'.");
        return Ok(new JsonObject
        {
            ["item_id"] = itemId,
            ["busy"] = target.IsBusy,
            ["connected"] = target.IsConnected,
            ["summary"] = target.ReadRecentSummary(maxTurns),
        });
    }

    private async Task<JsonObject> HandleSendMessageAsync(string callerItemId, JsonObject? args, CancellationToken ct)
    {
        var targetId = Str(args, "item_id") ?? Str(args, "target_item_id") ?? Str(args, "target_session_id");
        var message = Str(args, "message") ?? Str(args, "prompt");
        if (string.IsNullOrWhiteSpace(targetId) || string.IsNullOrWhiteSpace(message))
        {
            return Error("item_id and message are required.");
        }

        var project = _projects.FindProjectOf(targetId);
        var item = _projects.FindItem(targetId);
        if (project is null || item is null) return Error($"Target session '{targetId}' was not found.");

        var threadId = Str(args, "thread_id") ?? NewId("thr");
        if (DeviceOf(targetId) is { } deviceId)
        {
            return await SendDeviceMessageAsync(callerItemId, deviceId, targetId, threadId, message, ct).ConfigureAwait(false);
        }

        var bridge = _sessions()?.GetOrCreateCollabBridge(project, item);
        if (bridge is null) return Error($"Target session '{targetId}' cannot receive collaboration messages.");

        var envelope = $"[Message from peer session {callerItemId} | thread={threadId}]\n{message}";
        // Reserve the thread before delivering so a reply_thread called during the peer's turn
        // knows both participants and marks the initiator as a recipient.
        var reservation = ReserveThread(threadId, taskId: null, callerItemId, targetId);
        var delivered = false;
        try
        {
            delivered = await bridge.DeliverCollabPromptAsync(envelope, threadId: threadId, cancellationToken: ct).ConfigureAwait(false);
        }
        finally
        {
            if (!delivered)
            {
                ReleaseReservation(reservation, rollback: true);
            }
        }

        if (!delivered)
        {
            return Error("Target session rejected the message.");
        }

        long seq;
        lock (_gate)
        {
            ReleaseReservationLocked(reservation, rollback: false);
            seq = RecordEventLocked(
                kind: "send_message",
                threadId: threadId,
                taskId: null,
                fromItemId: callerItemId,
                targetItemId: targetId,
                outcome: null,
                summary: message,
                includeSenderAsRecipient: false);
        }

        return Ok(new JsonObject
        {
            ["delivered"] = true,
            ["thread_id"] = threadId,
            ["item_id"] = targetId,
            ["seq"] = seq,
        });
    }

    private async Task<JsonObject> HandleDelegateTaskAsync(string callerItemId, JsonObject? args, CancellationToken ct)
    {
        var prompt = Str(args, "prompt") ?? Str(args, "task") ?? Str(args, "goal");
        if (string.IsNullOrWhiteSpace(prompt)) return Error("prompt is required.");

        var project = _projects.FindProjectOf(callerItemId) ?? _projects.Current;
        if (project is null) return Error("No active project for delegation.");
        if (!TryParseIsolation(Str(args, "isolation"), out var requestedIsolation))
        {
            return Error("Unknown isolation. Use shared, worktree or read_only.");
        }

        // Prompts written for @-mentions name the agent "target".
        var requestedAgent = Str(args, "agent_id") ?? Str(args, "target");
        if ((Str(args, "device") ?? Str(args, "device_id")) is { } device)
        {
            return await DelegateToDeviceAsync(callerItemId, project, device, requestedAgent, requestedIsolation, prompt, args, ct).ConfigureAwait(false);
        }

        if (requestedAgent is not null && _projects.FindItem(requestedAgent) is not null)
        {
            return Error($"'{requestedAgent}' is a session, not an agent. Use send_message to give it work.");
        }

        var agentId = requestedAgent ?? _settings.Current.Agents.DefaultAgentId ?? "claude";
        var def = _catalog.Find(agentId);
        if (def is null || !def.SupportsAcp) return Error($"Agent '{agentId}' is not available for ACP delegation.");

        // Checked before the session is added, so a blocked delegation leaves no empty session behind.
        if (_budgetGuard?.CheckLaunch(def.Id, project.Path, isBackground: true) is { Allowed: false } blocked)
        {
            return Error($"Usage budget limit reached: {blocked.BlockedReason}");
        }

        var caller = _projects.FindItem(callerItemId);
        var isolation = requestedIsolation ?? _settings.Current.Agents.Collab.DefaultIsolation;
        ProjectWorkspace? worktree = null;
        string? note = null;
        if (isolation == CollabIsolationMode.Worktree)
        {
            (worktree, var worktreeError) = await CreateLocalWorktreeAsync(project, caller, def.Id, ct).ConfigureAwait(false);
            if (worktree is null)
            {
                // Asked for by name, a worktree is a promise; as the user's default it only applies where git allows it.
                if (requestedIsolation is not null) return Error($"Could not create a git worktree: {worktreeError}");
                isolation = CollabIsolationMode.Shared;
                note = $"No git worktree could be made ({worktreeError}); the delegate shares your working directory.";
            }
        }

        var title = Str(args, "title") ?? $"[Collab] {def.Name}";
        var taskId = NewId("task");
        var threadId = Str(args, "thread_id") ?? NewId("thr");

        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = def.Id,
            Title = title,
            Surface = AgentSurface.Gui,
            ParentItemId = callerItemId,
            CollabIsolation = IsolationKey(isolation),
            WorkspaceId = worktree?.Id ?? caller?.WorkspaceId,
            WorkingDirectory = worktree?.Path ?? caller?.WorkingDirectory,
            Launch = new AgentLaunchOptions
            {
                Model = Str(args, "model"),
                Effort = Str(args, "effort"),
                Permission = isolation == CollabIsolationMode.ReadOnly ? PermissionModes.Plan : null,
            },
        };
        // The user stays in the session that delegated; the new one shows up nested under it.
        await HostDispatcher.InvokeAsync(() => _projects.AddItem(project, item, activate: false), CancellationToken.None).ConfigureAwait(false);

        var bridge = _sessions()?.GetOrCreateCollabBridge(project, item);
        var accepted = false;
        ThreadReservation? reservation = null;
        if (bridge is not null)
        {
            var envelope = $"[Delegated task {taskId} from session {callerItemId} | thread={threadId}]\n{prompt}{DescribeIsolation(isolation, worktree)}";
            reservation = ReserveThread(threadId, taskId, callerItemId, item.Id, registerTask: true, workspaceId: worktree?.Id);
            try
            {
                accepted = await bridge.DeliverCollabPromptAsync(envelope, threadId: threadId, taskId: taskId, cancellationToken: ct).ConfigureAwait(false);
            }
            finally
            {
                if (!accepted)
                {
                    ReleaseReservation(reservation, rollback: true);
                }
            }
        }

        if (!accepted)
        {
            if (worktree is not null) await DiscardUnusedWorktreeAsync(project, item, worktree).ConfigureAwait(false);
            return Error(bridge is null ? $"Could not start agent session for '{def.Id}'." : "Delegated agent session did not accept the task.");
        }

        long seq;
        lock (_gate)
        {
            if (reservation is not null)
            {
                ReleaseReservationLocked(reservation, rollback: false);
            }

            seq = RecordEventLocked(
                kind: "delegate_task",
                threadId: threadId,
                taskId: taskId,
                fromItemId: callerItemId,
                targetItemId: item.Id,
                outcome: null,
                summary: prompt,
                includeSenderAsRecipient: false);
        }

        var response = new JsonObject
        {
            ["task_id"] = taskId,
            ["thread_id"] = threadId,
            ["item_id"] = item.Id,
            ["agent_id"] = def.Id,
            ["status"] = "queued",
            ["isolation"] = IsolationKey(isolation),
            // Worktrees and plan mode steer the agent; they do not confine its process.
            ["isolation_enforced"] = false,
            ["seq"] = seq,
        };
        if (worktree is not null)
        {
            response["workspace_id"] = worktree.Id;
            response["worktree_branch"] = worktree.Branch;
            response["working_directory"] = worktree.Path;
            response["base_commit"] = worktree.InitialHead;
            note = "The worktree starts from your last commit; uncommitted changes are not in it. Nothing is merged automatically.";
        }

        if (note is not null) response["note"] = note;
        return Ok(response);
    }

    private async Task<JsonObject> HandleCancelTaskAsync(string callerItemId, JsonObject? args)
    {
        var taskId = Str(args, "task_id");
        if (string.IsNullOrWhiteSpace(taskId)) return Error("task_id is required.");

        TrackedTask? tracked = null;
        lock (_gate)
        {
            if (_tasks.Remove(taskId, out var removed))
            {
                tracked = removed;
            }
        }

        if (tracked is null)
        {
            return Error($"Unknown task_id '{taskId}'.");
        }

        if (tracked.DeviceId is { } deviceId)
        {
            if (await CancelDeviceTurnAsync(deviceId, tracked.TargetItemId).ConfigureAwait(false) is { } cancelError)
            {
                lock (_gate) _tasks[taskId] = tracked;
                return Error(cancelError);
            }
        }
        else if (_sessions()?.FindCollabBridge(tracked.TargetItemId) is { } target)
        {
            var turnRef = new CollabTurnRef(tracked.ThreadId, tracked.TaskId);
            target.CancelQueuedCollabPrompts(turnRef);
            await target.CancelActiveTurnAsync(turnRef).ConfigureAwait(false);
        }

        var seq = RecordEvent(
            kind: "cancel_task",
            threadId: tracked.ThreadId,
            taskId: tracked.TaskId,
            fromItemId: callerItemId,
            targetItemId: tracked.TargetItemId,
            outcome: "cancelled",
            summary: $"Task '{tracked.TaskId}' was cancelled.",
            includeSenderAsRecipient: true,
            additionalVisibleItemId: tracked.CallerItemId);

        return Ok(new JsonObject
        {
            ["task_id"] = taskId,
            ["thread_id"] = tracked.ThreadId,
            ["cancelled"] = true,
            ["seq"] = seq,
        });
    }

    private JsonObject HandleReplyThread(string callerItemId, JsonObject? args)
    {
        var threadId = Str(args, "thread_id");
        if (string.IsNullOrWhiteSpace(threadId))
        {
            return Error("thread_id is required.");
        }

        var outcome = CollabResults.NormalizeOutcome(Str(args, "outcome") ?? Str(args, "status")) ?? CollabResults.Agreed;
        var summary = Str(args, "summary") ?? Str(args, "message") ?? "";
        var explicitTaskId = Str(args, "task_id");

        long seq;
        string? resolvedTaskId;
        string threadStatus;
        lock (_gate)
        {
            string? targetItemId = null;
            if (_threads.TryGetValue(threadId, out var existing))
            {
                if (!string.Equals(existing.InitiatorItemId, callerItemId, StringComparison.Ordinal))
                {
                    targetItemId = existing.InitiatorItemId;
                }
                else
                {
                    foreach (var participant in existing.Participants)
                    {
                        if (!string.Equals(participant, callerItemId, StringComparison.Ordinal))
                        {
                            targetItemId = participant;
                            break;
                        }
                    }
                }

                resolvedTaskId = explicitTaskId ?? existing.TaskId;
            }
            else
            {
                resolvedTaskId = explicitTaskId;
            }

            seq = RecordEventLocked(
                kind: "reply_thread",
                threadId: threadId,
                taskId: resolvedTaskId,
                fromItemId: callerItemId,
                targetItemId: targetItemId,
                outcome: outcome,
                summary: summary,
                includeSenderAsRecipient: false);
            threadStatus = _threads[threadId].Status;
        }

        var payload = new JsonObject
        {
            ["recorded"] = true,
            ["caller_item_id"] = callerItemId,
            ["thread_id"] = threadId,
            ["outcome"] = outcome,
            ["status"] = threadStatus,
            ["summary"] = summary,
            ["seq"] = seq,
        };
        if (!string.IsNullOrWhiteSpace(resolvedTaskId))
        {
            payload["task_id"] = resolvedTaskId;
        }

        return Ok(payload);
    }

    private async Task<JsonObject> HandleAwaitEventsAsync(string callerItemId, JsonObject? args, CancellationToken ct)
    {
        var timeoutSeconds = Math.Clamp(Num(args, "timeout_seconds") ?? 0d, 0d, MaxAwaitTimeoutSeconds);
        var afterSeq = Math.Max(0L, Long(args, "after_seq") ?? Long(args, "cursor") ?? 0L);
        var threadId = Str(args, "thread_id");
        var taskId = Str(args, "task_id");
        var filterIds = StrList(args, "ids");

        if (timeoutSeconds <= 0d)
        {
            List<CollabEvent> immediate;
            lock (_gate)
            {
                immediate = CollectMatchingEventsLocked(callerItemId, afterSeq, threadId, taskId, filterIds);
            }

            return Ok(BuildAwaitResponse(immediate, afterSeq, timedOut: false));
        }

        var deadline = _timeProvider.GetUtcNow() + TimeSpan.FromSeconds(timeoutSeconds);
        while (true)
        {
            EventWaiter? waiter = null;
            List<CollabEvent> matched;
            var remaining = TimeSpan.Zero;
            lock (_gate)
            {
                matched = CollectMatchingEventsLocked(callerItemId, afterSeq, threadId, taskId, filterIds);
                if (matched.Count == 0)
                {
                    remaining = deadline - _timeProvider.GetUtcNow();
                    if (remaining > TimeSpan.Zero)
                    {
                        waiter = new EventWaiter
                        {
                            CallerItemId = callerItemId,
                            AfterSeq = afterSeq,
                            ThreadId = threadId,
                            TaskId = taskId,
                            FilterIds = filterIds,
                        };
                        _waiters.Add(waiter);
                    }
                }
            }

            if (matched.Count > 0)
            {
                return Ok(BuildAwaitResponse(matched, afterSeq, timedOut: false));
            }

            if (waiter is null)
            {
                return Ok(BuildAwaitResponse(matched, afterSeq, timedOut: true));
            }

            try
            {
                await waiter.Signal.Task.WaitAsync(remaining, _timeProvider, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Fall through so the next loop iteration takes a final snapshot past the deadline.
            }
            finally
            {
                lock (_gate)
                {
                    _waiters.Remove(waiter);
                }
            }
        }
    }

    private ThreadReservation ReserveThread(
        string threadId,
        string? taskId,
        string fromItemId,
        string? targetItemId,
        bool registerTask = false,
        string? workspaceId = null,
        string? deviceId = null)
    {
        lock (_gate)
        {
            var createdTask = false;
            if (registerTask && !string.IsNullOrWhiteSpace(taskId) && !string.IsNullOrWhiteSpace(targetItemId) && !_tasks.ContainsKey(taskId))
            {
                _tasks[taskId] = new TrackedTask(taskId, threadId, targetItemId, fromItemId, workspaceId, deviceId);
                createdTask = true;
            }

            if (!_threads.TryGetValue(threadId, out var thread))
            {
                thread = new TrackedThread
                {
                    InitiatorItemId = fromItemId,
                    TaskId = taskId,
                };
                _threads[threadId] = thread;
            }

            var setTaskId = false;
            if (!string.IsNullOrWhiteSpace(taskId) && string.IsNullOrWhiteSpace(thread.TaskId))
            {
                thread.TaskId = taskId;
                setTaskId = true;
            }

            var reservedParticipants = new List<string>(2);
            ReserveParticipant(thread, fromItemId, reservedParticipants);
            if (!string.IsNullOrWhiteSpace(targetItemId))
            {
                ReserveParticipant(thread, targetItemId, reservedParticipants);
            }

            thread.ActiveReservations++;
            return new ThreadReservation(threadId, taskId, createdTask, setTaskId, reservedParticipants);
        }

        static void ReserveParticipant(TrackedThread thread, string itemId, List<string> reserved)
        {
            if (thread.Participants.Add(itemId))
            {
                thread.ParticipantsDirty = true;
            }

            reserved.Add(itemId);
            thread.ReservedParticipantCounts.TryGetValue(itemId, out var count);
            thread.ReservedParticipantCounts[itemId] = count + 1;
        }
    }

    private void ReleaseReservation(ThreadReservation reservation, bool rollback)
    {
        lock (_gate)
        {
            ReleaseReservationLocked(reservation, rollback);
        }
    }

    private void ReleaseReservationLocked(ThreadReservation reservation, bool rollback)
    {
        if (!_threads.TryGetValue(reservation.ThreadId, out var thread))
        {
            if (rollback && reservation.CreatedTask && !string.IsNullOrWhiteSpace(reservation.TaskId))
            {
                _tasks.Remove(reservation.TaskId);
            }

            return;
        }

        if (thread.ActiveReservations > 0)
        {
            thread.ActiveReservations--;
        }

        foreach (var itemId in reservation.ReservedParticipants)
        {
            if (thread.ReservedParticipantCounts.TryGetValue(itemId, out var count))
            {
                if (count <= 1)
                {
                    thread.ReservedParticipantCounts.Remove(itemId);
                    if (rollback && !thread.EventParticipants.Contains(itemId))
                    {
                        thread.Participants.Remove(itemId);
                    }
                }
                else
                {
                    thread.ReservedParticipantCounts[itemId] = count - 1;
                }
            }
        }

        if (!rollback)
        {
            return;
        }

        if (reservation.CreatedTask
            && !string.IsNullOrWhiteSpace(reservation.TaskId)
            && !HasEventForTaskLocked(reservation.ThreadId, reservation.TaskId))
        {
            _tasks.Remove(reservation.TaskId);
        }

        if (reservation.SetTaskId
            && !string.IsNullOrWhiteSpace(reservation.TaskId)
            && string.Equals(thread.TaskId, reservation.TaskId, StringComparison.Ordinal)
            && !HasEventForTaskLocked(reservation.ThreadId, reservation.TaskId))
        {
            thread.TaskId = null;
        }

        if (!thread.HasEvents && thread.ActiveReservations == 0)
        {
            _threads.Remove(reservation.ThreadId);
        }
        else if (thread.Participants.Count == thread.EventParticipants.Count)
        {
            thread.ParticipantsDirty = false;
        }
    }

    private bool HasEventForTaskLocked(string threadId, string taskId)
    {
        for (var i = 0; i < _events.Count; i++)
        {
            var evt = _events[i];
            if (string.Equals(evt.ThreadId, threadId, StringComparison.Ordinal)
                && string.Equals(evt.TaskId, taskId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private long RecordEvent(
        string kind,
        string threadId,
        string? taskId,
        string fromItemId,
        string? targetItemId,
        string? outcome,
        string? summary,
        bool includeSenderAsRecipient,
        string? additionalVisibleItemId = null)
    {
        lock (_gate)
        {
            return RecordEventLocked(
                kind,
                threadId,
                taskId,
                fromItemId,
                targetItemId,
                outcome,
                summary,
                includeSenderAsRecipient,
                additionalVisibleItemId);
        }
    }

    private long RecordEventLocked(
        string kind,
        string threadId,
        string? taskId,
        string fromItemId,
        string? targetItemId,
        string? outcome,
        string? summary,
        bool includeSenderAsRecipient,
        string? additionalVisibleItemId = null)
    {
        var now = _timeProvider.GetUtcNow();
        var seq = ++_nextSeq;

        if (!_threads.TryGetValue(threadId, out var thread))
        {
            thread = new TrackedThread
            {
                InitiatorItemId = fromItemId,
                TaskId = taskId,
            };
            _threads[threadId] = thread;
        }

        if (!string.IsNullOrWhiteSpace(taskId) && string.IsNullOrWhiteSpace(thread.TaskId))
        {
            thread.TaskId = taskId;
        }

        var knownParticipants = thread.Participants.Count;
        thread.Participants.Add(fromItemId);
        thread.EventParticipants.Add(fromItemId);
        if (!string.IsNullOrWhiteSpace(targetItemId))
        {
            thread.Participants.Add(targetItemId);
            thread.EventParticipants.Add(targetItemId);
        }

        if (!string.IsNullOrWhiteSpace(additionalVisibleItemId))
        {
            thread.Participants.Add(additionalVisibleItemId);
            thread.EventParticipants.Add(additionalVisibleItemId);
        }

        thread.HasEvents = true;
        if (thread.ParticipantsDirty || thread.Participants.Count != knownParticipants)
        {
            _changedParticipants.UnionWith(thread.Participants);
            thread.ParticipantsDirty = false;
        }

        if (string.Equals(kind, "reply_thread", StringComparison.Ordinal))
        {
            thread.Status = CollabResults.StatusFromOutcome(outcome);
        }
        else if (string.Equals(kind, "cancel_task", StringComparison.Ordinal))
        {
            thread.Status = "cancelled";
        }

        var visibleTo = new HashSet<string>(thread.Participants, StringComparer.Ordinal);
        if (!includeSenderAsRecipient)
        {
            visibleTo.Remove(fromItemId);
        }

        var evt = new CollabEvent(
            Seq: seq,
            Kind: kind,
            ThreadId: threadId,
            TaskId: taskId ?? thread.TaskId,
            FromItemId: fromItemId,
            TargetItemId: targetItemId,
            Outcome: outcome,
            Summary: summary,
            Timestamp: now,
            VisibleToItemIds: visibleTo);

        _events.Add(evt);
        if (_events.Count > MaxRetainedEvents)
        {
            _events.RemoveRange(0, _events.Count - MaxRetainedEvents);
        }

        SignalWaitersLocked(evt);
        return seq;
    }

    private List<CollabEvent> CollectMatchingEventsLocked(
        string callerItemId,
        long afterSeq,
        string? threadId,
        string? taskId,
        HashSet<string>? filterIds)
    {
        var results = new List<CollabEvent>();
        for (var i = 0; i < _events.Count; i++)
        {
            var evt = _events[i];
            if (MatchesEvent(evt, callerItemId, afterSeq, threadId, taskId, filterIds))
            {
                results.Add(evt);
            }
        }

        return results;
    }

    private void SignalWaitersLocked(CollabEvent evt)
    {
        for (var i = 0; i < _waiters.Count; i++)
        {
            var waiter = _waiters[i];
            if (MatchesEvent(evt, waiter.CallerItemId, waiter.AfterSeq, waiter.ThreadId, waiter.TaskId, waiter.FilterIds))
            {
                waiter.Signal.TrySetResult(true);
            }
        }
    }

    private static bool MatchesEvent(
        CollabEvent evt,
        string callerItemId,
        long afterSeq,
        string? threadId,
        string? taskId,
        HashSet<string>? filterIds)
    {
        if (evt.Seq <= afterSeq) return false;
        if (!evt.VisibleToItemIds.Contains(callerItemId)) return false;
        if (!string.IsNullOrWhiteSpace(threadId) && !string.Equals(evt.ThreadId, threadId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(taskId) && !string.Equals(evt.TaskId, taskId, StringComparison.Ordinal))
        {
            return false;
        }

        if (filterIds is { Count: > 0 })
        {
            var matchesThread = filterIds.Contains(evt.ThreadId);
            var matchesTask = !string.IsNullOrWhiteSpace(evt.TaskId) && filterIds.Contains(evt.TaskId);
            if (!matchesThread && !matchesTask) return false;
        }

        return true;
    }

    private static JsonObject BuildAwaitResponse(List<CollabEvent> events, long afterSeq, bool timedOut)
    {
        var eventsArray = new JsonArray();
        var cursor = afterSeq;
        for (var i = 0; i < events.Count; i++)
        {
            var evt = events[i];
            var item = new JsonObject
            {
                ["seq"] = evt.Seq,
                ["kind"] = evt.Kind,
                ["thread_id"] = evt.ThreadId,
                ["from_item_id"] = evt.FromItemId,
                ["caller_item_id"] = evt.FromItemId,
                ["timestamp"] = evt.Timestamp.ToString("O", CultureInfo.InvariantCulture),
            };
            if (!string.IsNullOrWhiteSpace(evt.TaskId))
            {
                item["task_id"] = evt.TaskId;
            }

            if (!string.IsNullOrWhiteSpace(evt.TargetItemId))
            {
                item["target_item_id"] = evt.TargetItemId;
            }

            if (!string.IsNullOrWhiteSpace(evt.Outcome))
            {
                item["outcome"] = evt.Outcome;
            }

            if (evt.Summary is not null)
            {
                item["summary"] = evt.Summary;
            }

            eventsArray.Add((JsonNode)item);
            if (evt.Seq > cursor)
            {
                cursor = evt.Seq;
            }
        }

        return new JsonObject
        {
            ["events"] = eventsArray,
            ["next_seq"] = cursor,
            ["cursor"] = cursor,
            ["timed_out"] = timedOut,
        };
    }

    private JsonObject HandleCapabilities() => Ok(new JsonObject
    {
        ["mode"] = "headless",
        ["supports_delegation"] = true,
        ["supports_cancel"] = true,
        ["supports_await_events"] = true,
        ["supports_remote_hosts"] = _devices is not null,
        ["isolation_modes"] = new JsonArray("shared", "worktree", "read_only"),
        ["strict_isolation"] = false,
    });

    private static string? Str(JsonObject? obj, string key) =>
        obj?[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    private static double? Num(JsonObject? obj, string key)
    {
        if (obj?[key] is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d) && double.IsFinite(d)) return d;
        if (v.TryGetValue<float>(out var f) && float.IsFinite(f)) return f;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<string>(out var s)
            && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && double.IsFinite(parsed))
        {
            return parsed;
        }

        return null;
    }

    private static long? Long(JsonObject? obj, string key)
    {
        if (obj?[key] is not JsonValue v) return null;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<double>(out var d) && double.IsFinite(d)) return (long)d;
        if (v.TryGetValue<string>(out var s)
            && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static HashSet<string>? StrList(JsonObject? obj, string key)
    {
        if (obj?[key] is not JsonArray arr || arr.Count == 0) return null;
        HashSet<string>? set = null;
        foreach (var node in arr)
        {
            if (node is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
            {
                set ??= new HashSet<string>(StringComparer.Ordinal);
                set.Add(s.Trim());
            }
        }

        return set;
    }

    private static JsonObject Ok(JsonObject payload)
    {
        var content = new JsonArray();
        content.Add((JsonNode)new JsonObject
        {
            ["type"] = "text",
            ["text"] = payload.ToJsonString(),
        });
        return new JsonObject
        {
            ["content"] = content,
            ["isError"] = false,
        };
    }

    private static JsonObject Error(string message)
    {
        var content = new JsonArray();
        content.Add((JsonNode)new JsonObject
        {
            ["type"] = "text",
            ["text"] = message,
        });
        return new JsonObject
        {
            ["content"] = content,
            ["isError"] = true,
        };
    }

    private static JsonArray BuildToolSchemas()
    {
        static JsonObject Tool(string name, string desc, JsonObject props, params string[] required)
        {
            var req = new JsonArray();
            for (var i = 0; i < required.Length; i++) req.Add((JsonNode)required[i]);
            return new JsonObject
            {
                ["name"] = name,
                ["description"] = desc,
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = props,
                    ["required"] = req,
                },
            };
        }

        static JsonObject StrProp(string desc) => new() { ["type"] = "string", ["description"] = desc };
        static JsonObject BoolProp(string desc) => new() { ["type"] = "boolean", ["description"] = desc };
        static JsonObject NumProp(string desc) => new() { ["type"] = "number", ["description"] = desc };
        static JsonObject IntProp(string desc) => new() { ["type"] = "integer", ["description"] = desc };
        static JsonObject StrArrayProp(string desc) => new()
        {
            ["type"] = "array",
            ["items"] = new JsonObject { ["type"] = "string" },
            ["description"] = desc,
        };

        static JsonObject WorkspaceProps(params (string Name, JsonObject Schema)[] more)
        {
            var props = new JsonObject
            {
                ["task_id"] = StrProp("Task id returned by delegate_task."),
                ["workspace_id"] = StrProp("Workspace id returned by delegate_task; alternative to task_id."),
            };
            foreach (var (name, schema) in more) props[name] = schema;
            return props;
        }

        var array = new JsonArray();
        array.Add((JsonNode)Tool(
            "list_peers",
            "List peer agent sessions in this project, installed agents available for delegation, and other computers you may delegate to.",
            new JsonObject()));
        array.Add((JsonNode)Tool(
            "read_session",
            "Read a concise summary of recent turns from a peer session.",
            new JsonObject { ["item_id"] = StrProp("Peer session item id.") },
            "item_id"));
        array.Add((JsonNode)Tool(
            "send_message",
            "Send a collaboration message to an existing peer session.",
            new JsonObject
            {
                ["item_id"] = StrProp("Peer session item id."),
                ["message"] = StrProp("Message text."),
                ["thread_id"] = StrProp("Optional thread id."),
            },
            "item_id",
            "message"));
        array.Add((JsonNode)Tool(
            "delegate_task",
            "Spawn a new ACP agent session and delegate a task to it, here or on another computer listed by list_peers.",
            new JsonObject
            {
                ["prompt"] = StrProp("Task instructions."),
                ["agent_id"] = StrProp("Target agent id."),
                ["title"] = StrProp("Optional session title."),
                ["model"] = StrProp("Optional model override; omit unless the user asked for one."),
                ["effort"] = StrProp("Optional reasoning effort override; omit unless the user asked for one."),
                ["isolation"] = StrProp("shared (your working directory) | worktree (new git branch and folder from your last commit) | read_only (plan mode). Default: the user's setting."),
                ["device"] = StrProp("Id or name of another computer from list_peers. The task runs there in a new git worktree of this project, from your last commit."),
                ["permission"] = StrProp("With device only: permission mode there (default | acceptEdits | plan | auto | dontAsk | full). Default: the user's setting."),
                ["auto_fetch"] = BoolProp("With device only: fetch the finished work into a local octopus/device/... branch. Default: the user's setting."),
            },
            "prompt"));
        array.Add((JsonNode)Tool(
            "workspace_status",
            "Inspect the git worktree of a task you delegated: head commit, uncommitted files, running sessions, whether its commits are on this computer.",
            WorkspaceProps()));
        array.Add((JsonNode)Tool(
            "fetch_workspace",
            "Bring the commits of a worktree on another computer into a local octopus/device/... branch. Nothing is merged.",
            WorkspaceProps(("commit_dirty", BoolProp("Commit uncommitted files there first so they are included. Default false.")))));
        array.Add((JsonNode)Tool(
            "remove_workspace",
            "Remove the git worktree of a task you delegated. It is kept when sessions still run or work would be lost, unless force is true.",
            WorkspaceProps(
                ("force", BoolProp("Discard uncommitted and unfetched work. Default false.")),
                ("delete_branch", BoolProp("Also delete the worktree's branch. Default false.")))));
        array.Add((JsonNode)Tool(
            "cancel_task",
            "Cancel a delegated collaboration task.",
            new JsonObject { ["task_id"] = StrProp("Task id returned by delegate_task.") },
            "task_id"));
        array.Add((JsonNode)Tool(
            "reply_thread",
            "Report a structured collaboration outcome for a thread.",
            new JsonObject
            {
                ["thread_id"] = StrProp("Thread id."),
                ["outcome"] = StrProp("agreed | continue | blocked | needs_input"),
                ["summary"] = StrProp("Concise result summary."),
                ["message"] = StrProp("Optional alias for summary."),
            },
            "thread_id"));
        array.Add((JsonNode)Tool(
            "await_events",
            "Poll (timeout_seconds=0) or wait for collaboration updates (thread replies, task updates, cancellations) visible to this session.",
            new JsonObject
            {
                ["timeout_seconds"] = NumProp("Seconds to wait for new matching events (0-300, default 0 for immediate poll)."),
                ["after_seq"] = IntProp("Optional sequence cursor; returns only events with seq greater than this value."),
                ["cursor"] = IntProp("Alias for after_seq."),
                ["thread_id"] = StrProp("Optional thread_id filter."),
                ["task_id"] = StrProp("Optional task_id filter."),
                ["ids"] = StrArrayProp("Optional list of thread_id and/or task_id values to filter."),
            }));
        array.Add((JsonNode)Tool(
            "orchestrator_capabilities",
            "Inspect the collaboration capabilities supported by this Octopus host.",
            new JsonObject()));
        return array;
    }
}
