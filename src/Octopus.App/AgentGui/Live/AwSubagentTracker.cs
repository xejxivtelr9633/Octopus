using System.Collections.Concurrent;
using Octopus.Acp.Protocol;
using Octopus.Agents.Subagents;
using Octopus.App.Platform;

namespace Octopus.App.AgentGui.Live;

/// <summary>
/// Follows the subagents of one agent session into <see cref="AwActivityTrayState.Subagents"/>: launch frames, events of
/// child sessions, management tools (stop, wait, resume), and for Antigravity, which reports none of that over ACP, the
/// transcripts it writes on this computer. Everything but <see cref="IsKnownChildSession"/> runs on the UI thread.
/// </summary>
internal sealed class AwSubagentTracker : IDisposable
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(1);

    private readonly AwAgentGuiTabState _state;
    private readonly AwUiDispatcher? _dispatcher;
    private readonly TimeProvider _timeProvider;

    // Launch tool-call id, child session or thread id, and Antigravity conversation id of each subagent -> its row id.
    private readonly ConcurrentDictionary<string, string> _aliases = new(StringComparer.Ordinal);
    private readonly HashSet<string> _boundToChildSession = new(StringComparer.Ordinal);

    private readonly Queue<AgySubagentSpawn> _unmatchedSpawns = new();
    private readonly Dictionary<string, AgySubagentMessage> _earlyMessages = new(StringComparer.OrdinalIgnoreCase);
    private string? _rootSessionId;
    private string? _parentTranscriptPath;
    private long _parentTranscriptOffset;
    private Task? _poll;
    private bool _finalizeOnNextPoll;
    private int _generation;
    private int _sequence;
    private ITimer? _timer;
    private volatile bool _disposed;

    public AwSubagentTracker(AwAgentGuiTabState state, AwUiDispatcher? dispatcher, TimeProvider timeProvider)
    {
        _state = state;
        _dispatcher = dispatcher;
        _timeProvider = timeProvider;
    }

    /// <summary>Set for agents of the Antigravity dialect, whose subagents are only visible in local transcripts.</summary>
    public bool ReadsAntigravityTranscripts { get; set; }

    /// <summary>Antigravity data directory override, so tests never read the real one.</summary>
    internal string? AntigravityDataDir { get; set; }

    private IList<AwSubagentActivityItem> Items => _state.ActivityTray.Subagents;

    private DateTimeOffset Now => _timeProvider.GetUtcNow();

    /// <summary>Starts following a new agent session.</summary>
    public void Attach(string? sessionId)
    {
        if (_rootSessionId is not null && string.Equals(_rootSessionId, sessionId, StringComparison.Ordinal))
        {
            return;
        }

        _rootSessionId = sessionId;
        _parentTranscriptPath = null;
        if (ReadsAntigravityTranscripts && !string.IsNullOrWhiteSpace(sessionId))
        {
            _parentTranscriptPath = AgySubagentTranscript.TranscriptPathFor(sessionId, AntigravityDataDir);
            // A resumed conversation already lists the subagents of earlier turns; only new ones belong to this run.
            _parentTranscriptOffset = AgySubagentTranscript.CurrentLength(_parentTranscriptPath);
        }
    }

    /// <summary>Forgets the ids of the previous agent session; its rows stay as history.</summary>
    public void Reset()
    {
        _generation++;
        _rootSessionId = null;
        _parentTranscriptPath = null;
        _parentTranscriptOffset = 0;
        _aliases.Clear();
        _boundToChildSession.Clear();
        _unmatchedSpawns.Clear();
        _earlyMessages.Clear();
        InterruptRunning();
    }

    /// <summary>True for a session id already attributed to a subagent. Callable from any thread.</summary>
    public bool IsKnownChildSession(string? sessionId) => !string.IsNullOrEmpty(sessionId) && _aliases.ContainsKey(sessionId);

    /// <summary>True when an event's session is not the agent's own, so it must never show in the parent conversation.</summary>
    public bool IsChildSession(string? sessionId) =>
        IsKnownChildSession(sessionId)
        || (!string.IsNullOrEmpty(sessionId)
            && !string.IsNullOrWhiteSpace(_rootSessionId)
            && !string.Equals(sessionId, _rootSessionId, StringComparison.Ordinal));

    /// <summary>True when the frame belongs to a subagent even though it arrives after the turn settled.</summary>
    public bool Concerns(AcpToolCallUpdate update) =>
        update.IsSubagentLaunch
        || IsManagement(update.WorkflowAction)
        || Find(update.ToolCallId) is not null
        || Find(update.ParentToolCallId) is not null;

    /// <summary>
    /// Routes a live tool-call frame to the subagent it belongs to. Returns false for the parent's own tools, the only
    /// ones that belong in the parent conversation.
    /// </summary>
    /// <param name="isSubagentWork">True when the subagent itself ran the tool, so its file changes still count.</param>
    public bool TryHandleToolCall(AcpToolCallUpdate update, string? sessionId, out bool isSubagentWork)
    {
        isSubagentWork = false;
        if (IsChildSession(sessionId))
        {
            isSubagentWork = true;
            if (ResolveChildSession(sessionId!) is { } host)
            {
                UpsertStep(host, update);
            }

            return true;
        }

        if (update.IsSubagentLaunch || Find(update.ToolCallId) is not null)
        {
            HandleLaunch(update);
            return true;
        }

        if (IsManagement(update.WorkflowAction))
        {
            HandleManagement(update);
            return true;
        }

        if (Find(update.ParentToolCallId) is { } parent)
        {
            isSubagentWork = true;
            UpsertStep(parent, update);
            return true;
        }

        return false;
    }

    public void HandleUpdate(AcpSubagentUpdate update)
    {
        if (string.IsNullOrWhiteSpace(update.ChildSessionId))
        {
            return;
        }

        var id = Find(update.ChildSessionId)
            ?? Add(update.ChildSessionId, update.Description is { Length: <= 40 } type ? type : null, update.Title ?? ShortName(update.ChildSessionId));
        Bind(id, update.ChildSessionId);
        Change(id, item => item.ApplyUpdate(update, Now));
    }

    public void HandleText(string sessionId, string? channel, string text, string? messageId)
    {
        if (ResolveChildSession(sessionId) is { } id)
        {
            var isThought = string.Equals(channel, "reasoning", StringComparison.OrdinalIgnoreCase);
            Change(id, item => isThought ? item.AppendThought(text) : item.AppendText(text, messageId));
        }
    }

    public void HandleConfigOptions(string sessionId, IReadOnlyList<AcpSessionConfigOption> options)
    {
        var model = options.FirstOrDefault(static o =>
            string.Equals(o.Category, "model", StringComparison.OrdinalIgnoreCase)
            || string.Equals(o.Id, "model", StringComparison.OrdinalIgnoreCase));
        if (Find(sessionId) is not { } id || string.IsNullOrWhiteSpace(model?.CurrentValue))
        {
            return;
        }

        var name = model.Options.FirstOrDefault(o => string.Equals(o.Value, model.CurrentValue, StringComparison.Ordinal))?.Name;
        Change(id, item => item with { Model = string.IsNullOrWhiteSpace(name) ? model.CurrentValue : name });
    }

    public void HandleTitle(string sessionId, string? title)
    {
        if (Find(sessionId) is { } id && AwWorkFormat.ToSingleLine(title) is { } line)
        {
            Change(id, item => item with { Description = line });
        }
    }

    /// <summary>A message the parent sent to a subagent becomes part of its prompt. Returns false when it is not for one.</summary>
    public bool TryHandleMessage(AcpSessionMessageUpdate message, string? envelopeSessionId)
    {
        var id = IsChildSession(message.RecipientSessionId)
            ? Find(message.RecipientSessionId) ?? AddChildSession(message.RecipientSessionId!)
            : Find(envelopeSessionId);
        if (id is null || string.IsNullOrWhiteSpace(message.Text))
        {
            return id is not null;
        }

        Change(id, item => item.AppendPrompt(message.Text));
        return true;
    }

    /// <summary>
    /// Marks one subagent as stopped. ACP has no request to stop a single subagent, so like the Avalonia version this
    /// only settles the row; the agent itself decides what happens to the work.
    /// </summary>
    public void Stop(string id) => Change(id, item => item.Finish(SubagentState.Interrupted, summary: null, Now));

    public void InterruptRunning()
    {
        foreach (var item in Items.Where(static i => i.IsRunning).ToList())
        {
            Stop(item.Id);
        }
    }

    /// <summary>A new turn starts with a clean tray: finished foreground subagents of the previous one go away.</summary>
    public void PruneFinished()
    {
        var removed = false;
        for (var i = Items.Count - 1; i >= 0; i--)
        {
            var item = Items[i];
            if (item.IsRunning || item.IsBackground)
            {
                continue;
            }

            foreach (var alias in _aliases.Where(a => string.Equals(a.Value, item.Id, StringComparison.Ordinal)).ToList())
            {
                _aliases.TryRemove(alias.Key, out _);
            }

            _boundToChildSession.Remove(item.Id);
            Items.RemoveAt(i);
            removed = true;
        }

        if (removed)
        {
            _state.ActivityTray.NotifyDerivedChanged();
        }
    }

    /// <summary>The turn ended: a last look for subagents whose transcript never appeared, which would run forever otherwise.</summary>
    public void OnTurnEnded()
    {
        if (HasAntigravityWork())
        {
            _ = PollAsync(finalizeMissing: true);
        }
    }

    private void HandleLaunch(AcpToolCallUpdate update)
    {
        var id = Find(update.ToolCallId)
            ?? Find(update.SubagentChildSessionId)
            ?? update.TargetSubagentIds.Select(Find).FirstOrDefault(static found => found is not null)
            ?? Add(
                string.IsNullOrWhiteSpace(update.ToolCallId) ? $"subagent-{++_sequence}" : update.ToolCallId,
                update.SubagentType,
                description: null);
        if (!string.IsNullOrWhiteSpace(update.ToolCallId))
        {
            _aliases[update.ToolCallId] = id;
        }

        Bind(id, update.SubagentChildSessionId);
        foreach (var target in update.TargetSubagentIds)
        {
            Bind(id, target);
        }

        Change(id, item => item.ApplyLaunch(update, Now));
        ApplyStatuses(update);
        if (ReadsAntigravityTranscripts && Get(id) is { RunsAsynchronously: true, ConversationId: null } && _unmatchedSpawns.TryDequeue(out var spawn))
        {
            BindSpawn(id, spawn);
        }

        if (string.Equals(update.Status, "completed", StringComparison.OrdinalIgnoreCase) && HasAntigravityWork() && _dispatcher is not null)
        {
            _ = PollAsync(finalizeMissing: false);
        }
    }

    private static bool IsManagement(string? action) =>
        action is "subagent_stop" or "subagent_stop_all" or "subagent_wait" or "subagent_interact"
            or "subagent_resume" or "subagent_complete" or "subagent_list";

    private void HandleManagement(AcpToolCallUpdate update)
    {
        if (update.WorkflowAction == "subagent_stop_all")
        {
            InterruptRunning();
            return;
        }

        foreach (var id in update.TargetSubagentIds.Select(Find).OfType<string>().Distinct(StringComparer.Ordinal))
        {
            Change(id, item => update.WorkflowAction switch
            {
                "subagent_stop" => item.Finish(SubagentState.Interrupted, summary: null, Now),
                "subagent_resume" => item.Resume(),
                "subagent_complete" => item.Finish(SubagentState.Done, summary: null, Now),
                "subagent_interact" => Interact(item),
                _ => item,
            });
        }

        ApplyStatuses(update);

        AwSubagentActivityItem Interact(AwSubagentActivityItem item)
        {
            var next = string.IsNullOrWhiteSpace(update.SubagentPrompt) ? item : item.AppendPrompt(update.SubagentPrompt);
            return string.Equals(update.Status, "in_progress", StringComparison.OrdinalIgnoreCase) ? next.Resume() : next;
        }
    }

    private void ApplyStatuses(AcpToolCallUpdate update)
    {
        foreach (var snapshot in update.SubagentStates)
        {
            if (string.IsNullOrWhiteSpace(snapshot.AgentId))
            {
                continue;
            }

            // A wait or close frame may name the thread by its raw id next to the session id that is already known.
            var id = Find(snapshot.AgentId) ?? update.TargetSubagentIds.Select(Find).FirstOrDefault(static found => found is not null);
            if (id is not null)
            {
                Bind(id, snapshot.AgentId);
                Change(id, item => item.ApplyStatus(snapshot, Now));
            }
        }
    }

    private void UpsertStep(string id, AcpToolCallUpdate update)
    {
        // Terminal output of a step is not shown here, and a bare output chunk must not open a nameless step.
        var isBareOutput = !string.IsNullOrEmpty(update.StdoutDelta) && update.Status is null && update.Name is null && update.Title is null;
        if (!isBareOutput)
        {
            Change(id, item => item.UpsertStep(update));
        }
    }

    /// <summary>
    /// The subagent a child session belongs to. OpenCode names the child session only when the task completes, so while
    /// exactly one running subagent has none yet, an unknown session is attributed to it. With several candidates the
    /// events are dropped rather than shown under the wrong one.
    /// </summary>
    private string? ResolveChildSession(string sessionId)
    {
        if (Find(sessionId) is { } known)
        {
            return known;
        }

        var unbound = Items.Where(i => i.IsRunning && !_boundToChildSession.Contains(i.Id)).Take(2).ToList();
        if (unbound.Count > 1)
        {
            return null;
        }

        if (unbound.Count == 1)
        {
            Bind(unbound[0].Id, sessionId);
            return unbound[0].Id;
        }

        return AddChildSession(sessionId);
    }

    private string AddChildSession(string sessionId)
    {
        var id = Add(sessionId, agentType: null, ShortName(sessionId));
        Bind(id, sessionId);
        Change(id, static item => item with { IsBackground = true });
        return id;
    }

    private static string ShortName(string sessionId)
    {
        var id = AcpProtocolParser.TryExtractCodexSubagentThreadId(sessionId) is { Length: > 0 } threadId ? threadId : sessionId;
        return $"Agent {(id.Length > 8 ? id[^8..] : id)}";
    }

    private string Add(string id, string? agentType, string? description)
    {
        Items.Add(new AwSubagentActivityItem(
            id,
            string.IsNullOrWhiteSpace(agentType) ? "subagent" : agentType.Trim(),
            _state.AgentId,
            Now)
        {
            Description = AwWorkFormat.ToSingleLine(description) ?? string.Empty,
        });
        _aliases[id] = id;
        _state.ActivityTray.NotifyDerivedChanged();
        UpdateTimer();
        return id;
    }

    private void Bind(string id, string? sessionOrThreadId)
    {
        if (string.IsNullOrWhiteSpace(sessionOrThreadId))
        {
            return;
        }

        var trimmed = sessionOrThreadId.Trim();
        _aliases[trimmed] = id;
        _boundToChildSession.Add(id);
        if (AcpProtocolParser.TryExtractCodexSubagentThreadId(trimmed) is { Length: > 0 } threadId)
        {
            _aliases[threadId] = id;
        }
    }

    private string? Find(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var trimmed = id.Trim();
        return _aliases.TryGetValue(trimmed, out var found)
            || (AcpProtocolParser.TryExtractCodexSubagentThreadId(trimmed) is { Length: > 0 } threadId && _aliases.TryGetValue(threadId, out found))
                ? found
                : null;
    }

    private AwSubagentActivityItem? Get(string id) => Items.FirstOrDefault(i => string.Equals(i.Id, id, StringComparison.Ordinal));

    private void Change(string id, Func<AwSubagentActivityItem, AwSubagentActivityItem> change)
    {
        for (var i = 0; i < Items.Count; i++)
        {
            if (!string.Equals(Items[i].Id, id, StringComparison.Ordinal))
            {
                continue;
            }

            var next = change(Items[i]);
            if (!next.Equals(Items[i]))
            {
                Items[i] = next;
                _state.ActivityTray.NotifyDerivedChanged();
                UpdateTimer();
            }

            return;
        }
    }

    // ---- Once a second while anything runs: elapsed times, and Antigravity transcripts ----

    private void UpdateTimer()
    {
        // Without a dispatcher (unit tests) a timer would change UI state from a pool thread.
        if (_dispatcher is null)
        {
            return;
        }

        var needed = !_disposed && Items.Any(static i => i.IsRunning);
        if (needed && _timer is null)
        {
            _timer = _timeProvider.CreateTimer(
                static state => ((AwSubagentTracker)state!).PostTick(),
                this,
                TickInterval,
                TickInterval);
        }
        else if (!needed && _timer is not null)
        {
            _timer.Dispose();
            _timer = null;
        }
    }

    private void PostTick()
    {
        if (_disposed || _dispatcher is null || _dispatcher.IsShutDown)
        {
            return;
        }

        _dispatcher.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            _state.ActivityTray.NotifyElapsedChanged();
            if (HasAntigravityWork())
            {
                _ = PollAsync(finalizeMissing: false);
            }

            UpdateTimer();
        });
    }

    private bool HasAntigravityWork() =>
        !_disposed && ReadsAntigravityTranscripts && Items.Any(static i => i is { IsRunning: true, RunsAsynchronously: true });

    /// <summary>Reads what the parent and child transcripts gained. One read at a time; a later request waits for the next tick.</summary>
    internal Task PollAsync(bool finalizeMissing)
    {
        _finalizeOnNextPoll |= finalizeMissing;
        if (_poll is { IsCompleted: false } running)
        {
            return finalizeMissing ? PollAfterAsync(running) : running;
        }

        return _poll = PollCoreAsync();

        async Task PollAfterAsync(Task previous)
        {
            await previous.ConfigureAwait(false);
            await InvokeAsync(() => _poll = PollCoreAsync()).ConfigureAwait(false);
            await (_poll ?? Task.CompletedTask).ConfigureAwait(false);
        }
    }

    private async Task PollCoreAsync()
    {
        if (!HasAntigravityWork())
        {
            return;
        }

        var generation = _generation;
        var finalize = _finalizeOnNextPoll;
        _finalizeOnNextPoll = false;
        if (_parentTranscriptPath is null && !string.IsNullOrWhiteSpace(_rootSessionId))
        {
            _parentTranscriptPath = AgySubagentTranscript.TranscriptPathFor(_rootSessionId, AntigravityDataDir);
            _parentTranscriptOffset = 0;
        }

        var parentPath = _parentTranscriptPath;
        var parentOffset = _parentTranscriptOffset;
        var dataDir = AntigravityDataDir;
        var (parentExists, parent) = await Task.Run(() => parentPath is not null && File.Exists(parentPath)
            ? (true, AgySubagentTranscript.ReadParentDelta(parentPath, parentOffset, dataDir))
            : (false, null)).ConfigureAwait(false);

        // Bind new children first, so the steps of a child that finished at once are still read below.
        var children = new List<(string Id, string Path, long Offset)>();
        await InvokeAsync(() =>
        {
            if (_disposed || generation != _generation)
            {
                return;
            }

            if (parent is not null)
            {
                _parentTranscriptOffset = parent.ToOffset;
                foreach (var spawn in parent.Spawns.Where(s => Find(s.ConversationId) is null))
                {
                    if (Items.FirstOrDefault(static i => i is { RunsAsynchronously: true, ConversationId: null }) is { } waiting)
                    {
                        BindSpawn(waiting.Id, spawn);
                    }
                    else
                    {
                        _unmatchedSpawns.Enqueue(spawn);
                    }
                }
            }

            children.AddRange(Items
                .Where(static i => i is { RunsAsynchronously: true, TranscriptPath: not null } && (i.IsRunning || i.TranscriptOffset == 0))
                .Select(static i => (i.Id, i.TranscriptPath!, i.TranscriptOffset)));
        }).ConfigureAwait(false);

        var progress = children.Count == 0
            ? []
            : await Task.Run(() => children.ConvertAll(static c => (c.Id, Delta: AgySubagentTranscript.ReadChildDelta(c.Path, c.Offset)))).ConfigureAwait(false);

        await InvokeAsync(() =>
        {
            if (_disposed || generation != _generation)
            {
                return;
            }

            foreach (var (id, delta) in progress)
            {
                Change(id, item => ApplyProgress(item, delta));
            }

            foreach (var message in parent?.Messages ?? [])
            {
                if (Find(message.ConversationId) is { } id)
                {
                    ApplyMessage(id, message);
                }
                else
                {
                    _earlyMessages[message.ConversationId] = message;
                }
            }

            if (finalize && !parentExists)
            {
                foreach (var item in Items.Where(static i => i is { IsRunning: true, RunsAsynchronously: true, TranscriptPath: null }).ToList())
                {
                    Change(item.Id, i => i.Finish(SubagentState.Done, summary: null, Now));
                }
            }
        }).ConfigureAwait(false);
    }

    private static AwSubagentActivityItem ApplyProgress(AwSubagentActivityItem item, AgyChildTranscriptDelta delta)
    {
        var next = item with { TranscriptOffset = delta.ToOffset };
        const string idPrefix = "agy-";
        var lastId = next.Steps.Count > 0 ? next.Steps[^1].Id : string.Empty;
        var sequence = lastId.StartsWith(idPrefix, StringComparison.Ordinal) && int.TryParse(lastId.AsSpan(idPrefix.Length), out var last) ? last : 0;
        foreach (var call in delta.ToolCalls)
        {
            next = next.UpsertStep(new AcpToolCallUpdate
            {
                ToolCallId = $"{idPrefix}{++sequence}",
                Name = call.Name,
                Kind = call.Kind,
                Title = call.Target ?? call.Name,
                Description = call.Target,
                Status = "in_progress",
            });
        }

        next = next.SettleOldestSteps(delta.CompletedResults, failed: false).SettleOldestSteps(delta.FailedResults, failed: true);
        // Its result can reach the parent before its own steps were read.
        return next.IsRunning ? next : next.SettleOldestSteps(next.Steps.Count, next.IsFailed);
    }

    private void BindSpawn(string id, AgySubagentSpawn spawn)
    {
        _aliases[spawn.ConversationId] = id;
        Change(id, item => item with { ConversationId = spawn.ConversationId, TranscriptPath = spawn.TranscriptPath, TranscriptOffset = 0 });
        if (_earlyMessages.Remove(spawn.ConversationId, out var early))
        {
            ApplyMessage(id, early);
        }
    }

    private void ApplyMessage(string id, AgySubagentMessage message) =>
        Change(id, item => item.Finish(message.IsError ? SubagentState.Failed : SubagentState.Done, message.Content, Now));

    private Task InvokeAsync(Action action)
    {
        if (_dispatcher is null || _dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        // Nothing drains the queue after shutdown, so waiting on it would never end.
        return _dispatcher.IsShutDown ? Task.CompletedTask : _dispatcher.InvokeAsync(action);
    }

    public void Dispose()
    {
        _disposed = true;
        _timer?.Dispose();
        _timer = null;
    }
}
