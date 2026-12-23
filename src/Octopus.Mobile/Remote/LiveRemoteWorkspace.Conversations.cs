using System.Text;
using Octopus.Core.Agents;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;

namespace Octopus.Mobile.Remote;

// Real-time ACP GUI conversation sync and approval resolution for LiveRemoteWorkspace.
public sealed partial class LiveRemoteWorkspace
{
    private readonly Dictionary<string, ConversationTrack> _conversationTracks = new(StringComparer.Ordinal);

    // Streaming text arrives as many tiny deltas per second. Repainting for each one starves input and scrolling on a phone.
    internal const int ConversationPublishIntervalMs = 100;

    private int _pendingApprovalsRevision;

    public event Action<RemoteSession>? ConversationChanged;

    private readonly Dictionary<RemoteHostClient, (string HostId, Action<AcpUpdateMessage> Listener)> _acpListeners =
        new(ReferenceEqualityComparer.Instance);

    private sealed class ConversationTrack(RemoteSession session)
    {
        public RemoteSession Session { get; } = session;
        public RemoteHostClient? Client { get; set; }
        public long Sequence { get; set; }
        public List<AcpEntryMessage> WireEntries { get; } = [];
        public List<ConversationEntry> RenderedEntries { get; } = [];

        // Lets an update re-render only the entries it touched, and keeps the others reference-equal for the page.
        public Dictionary<string, (AcpEntryMessage Wire, ConversationEntry Entry)> RenderedCache { get; } = new(StringComparer.Ordinal);
        public long? LastPublishedTick { get; set; }
        public bool PublishScheduled { get; set; }
        public Dictionary<string, List<AcpOptionMessage>> PermissionOptions { get; } = new(StringComparer.Ordinal);
        public bool Attaching { get; set; }
        public ConversationDetails Details { get; set; } = ConversationDetails.Empty;
    }

    public IReadOnlyList<ConversationEntry> GetConversationEntries(RemoteSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_stateGate)
        {
            if (_conversationTracks.TryGetValue(session.Id, out var track))
            {
                return [.. track.RenderedEntries];
            }
        }

        return [];
    }

    public ConversationDetails GetConversationDetails(RemoteSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_stateGate)
        {
            return _conversationTracks.TryGetValue(session.Id, out var track) ? track.Details : ConversationDetails.Empty;
        }
    }

    Task<IReadOnlyList<ConversationEntry>> IRemoteWorkspace.AttachConversationAsync(
        RemoteSession session,
        CancellationToken cancellationToken) =>
        AttachConversationAsync(session, reconnect: false, cancellationToken);

    /// <summary>
    /// Attaches to a host ACP GUI conversation, fetches the initial <see cref="AcpSnapshotMessage"/>,
    /// and subscribes to live <c>acp/update</c> deltas (both v1 and v2 block deltas).
    /// </summary>
    public async Task<IReadOnlyList<ConversationEntry>> AttachConversationAsync(
        RemoteSession session,
        bool reconnect = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var client = await EnsureClientAsync(session.Project.Host.Id, cancellationToken).ConfigureAwait(false);
        if (!client.SupportsAcpGui)
        {
            throw new IOException("The host does not support ACP GUI conversations.");
        }

        await AttachConversationCoreAsync(session, client, reconnect, cancellationToken).ConfigureAwait(false);
        return GetConversationEntries(session);
    }

    /// <summary>Detaches from a host ACP GUI conversation and stops receiving <c>acp/update</c> frames for it.</summary>
    public async Task DetachConversationAsync(RemoteSession session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        RemoteHostClient? client;
        lock (_stateGate)
        {
            _conversationTracks.TryGetValue(session.Id, out var track);
            client = track?.Client ?? _connections.ClientOf(session.Project.Host.Id);
            _conversationTracks.Remove(session.Id);
        }

        if (client is not null)
        {
            try
            {
                await client.DetachConversationAsync(session.Id, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }

        // Streaming only notified the open conversation, so let the list pages catch up on summaries and ordering.
        RaiseChanged();
    }

    public Task<ConversationEntry> SendConversationMessageAsync(
        RemoteSession session,
        string text,
        CancellationToken cancellationToken = default) =>
        SendConversationMessageAsync(session, new ConversationMessage(text ?? string.Empty), cancellationToken);

    public async Task<ConversationEntry> SendConversationMessageAsync(
        RemoteSession session,
        ConversationMessage message,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(message);
        var body = message.Text.Trim();
        var client = await EnsureClientAsync(session.Project.Host.Id, cancellationToken).ConfigureAwait(false);

        if (client.SupportsAcpGui)
        {
            bool needsAttach;
            lock (_stateGate)
            {
                needsAttach = !_conversationTracks.TryGetValue(session.Id, out var track) || !ReferenceEquals(track.Client, client);
            }

            if (needsAttach)
            {
                await AttachConversationCoreAsync(session, client, reconnect: false, cancellationToken).ConfigureAwait(false);
            }
        }

        // Behind a running turn the host queues it, and the queue tray shows it instead of the timeline.
        var isQueued = !message.Immediate && session.Activity is (SessionActivity.Working or SessionActivity.Waiting);
        var mentions = client.SupportsAcpMentions
            ? message.Mentions?
                .Select(static m => new AcpMentionMessage { Kind = m.Kind, TargetId = m.TargetId, Text = m.Text, AgentId = m.AgentId })
                .ToList()
            : null;
        HashSet<string> alreadyThere;
        lock (_stateGate)
        {
            alreadyThere = _conversationTracks.TryGetValue(session.Id, out var current)
                ? current.RenderedEntries.Select(static e => e.Id).ToHashSet(StringComparer.Ordinal)
                : [];
        }

        try
        {
            await client.SendPromptAsync(session.Id, body, message.Attachments, mentions, message.Immediate, cancellationToken).ConfigureAwait(false);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }

        var optimistic = new ConversationEntry(
            $"local-{Guid.NewGuid():N}",
            IsUser: true,
            body,
            DateTimeOffset.UtcNow)
        {
            Attachments = message.Attachments is { Count: > 0 } ? message.Attachments : null,
        };

        await UiAsync(() =>
        {
            session.LastActivityAt = DateTimeOffset.UtcNow;
            if (body.Length > 0) session.Summary = body;
            if (isQueued) return;
            if (!_conversationTracks.TryGetValue(session.Id, out var track))
            {
                track = new ConversationTrack(session) { Client = client };
                _conversationTracks[session.Id] = track;
            }

            // The host may have echoed it already. Entries from before do not count: people do send "continue" twice.
            var hasAlready = track.RenderedEntries.Any(e =>
                e.IsUser && !alreadyThere.Contains(e.Id) && string.Equals(e.Markdown, body, StringComparison.Ordinal));
            if (!hasAlready)
            {
                track.RenderedEntries.Add(optimistic);
            }
        }).ConfigureAwait(false);

        RaiseChanged();
        return optimistic;
    }

    public Task SetConversationOptionAsync(
        RemoteSession session,
        string kind,
        string value,
        string? configId = null,
        CancellationToken cancellationToken = default) =>
        CallConversationAsync(session, client => client.SetConversationOptionAsync(session.Id, kind, value, configId, cancellationToken), cancellationToken);

    public Task ManageConversationQueueAsync(
        RemoteSession session,
        string action,
        string? promptId = null,
        CancellationToken cancellationToken = default) =>
        CallConversationAsync(session, client => client.ManageQueueAsync(session.Id, action, promptId, cancellationToken), cancellationToken);

    private async Task CallConversationAsync(RemoteSession session, Func<RemoteHostClient, Task> call, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        var client = await EnsureClientAsync(session.Project.Host.Id, cancellationToken).ConfigureAwait(false);
        try
        {
            await call(client).ConfigureAwait(false);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task<string> UploadConversationAttachmentAsync(
        RemoteSession session,
        string name,
        byte[] data,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        var path = string.Empty;
        await CallConversationAsync(
            session,
            async client => path = await client.UploadAsync(session.Id, name, data, progress, cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
        return path;
    }

    public async Task<IReadOnlyList<ConversationMentionTarget>> ListMentionTargetsAsync(RemoteSession session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var client = await EnsureClientAsync(session.Project.Host.Id, cancellationToken).ConfigureAwait(false);
        if (!client.SupportsAcpMentions) return [];
        try
        {
            // Everything at once: filtering here answers each keystroke without a round trip.
            var answer = await client.ListMentionTargetsAsync(session.Id, string.Empty, cancellationToken).ConfigureAwait(false);
            return
            [
                .. answer.Targets
                    .Where(static t => CollabMentionKinds.IsCollab(t.Kind) && !string.IsNullOrWhiteSpace(t.TargetId))
                    .Select(static t => new ConversationMentionTarget(t.Kind, t.TargetId, t.Name, t.Detail, t.AgentId, t.Subtitle, t.Aliases)),
            ];
        }
        catch (RemoteException)
        {
            // An older host does not know the request. Typing an @ is no reason for an error message.
            return [];
        }
    }

    public async Task<bool> LoadEarlierConversationEntriesAsync(RemoteSession session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        string beforeId;
        lock (_stateGate)
        {
            if (!_conversationTracks.TryGetValue(session.Id, out var track) || track.WireEntries.Count == 0) return false;
            beforeId = track.WireEntries[0].Id;
        }

        AcpHistoryMessage? history = null;
        await CallConversationAsync(
            session,
            async client => history = await client.ReadConversationHistoryAsync(session.Id, beforeId, cancellationToken: cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
        if (history is null) return false;

        var added = false;
        await UiAsync(() =>
        {
            // A snapshot may have replaced the entries while the page was on its way.
            if (!_conversationTracks.TryGetValue(session.Id, out var track)
                || track.WireEntries.Count == 0
                || !string.Equals(track.WireEntries[0].Id, beforeId, StringComparison.Ordinal))
            {
                return;
            }

            var known = track.WireEntries.Select(static e => e.Id).ToHashSet(StringComparer.Ordinal);
            var older = history.Entries.Where(e => known.Add(e.Id)).ToList();
            track.WireEntries.InsertRange(0, older);
            // An empty page that still claims more would leave a button that never does anything.
            track.Details = track.Details with { HasEarlier = history.HasEarlier && older.Count > 0 };
            added = older.Count > 0;
            RebuildRenderedEntriesLocked(track);
        }).ConfigureAwait(false);

        ConversationChanged?.Invoke(session);
        return added;
    }

    public async Task CancelConversationAsync(RemoteSession session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var client = await EnsureClientAsync(session.Project.Host.Id, cancellationToken).ConfigureAwait(false);
        try
        {
            await client.CancelTurnAsync(session.Id, cancellationToken).ConfigureAwait(false);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task AnswerQuestionAsync(
        RemoteSession session,
        string entryId,
        IReadOnlyDictionary<string, List<string>>? answers,
        IReadOnlyDictionary<string, string>? freeText = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(entryId);
        var client = await EnsureClientAsync(session.Project.Host.Id, cancellationToken).ConfigureAwait(false);

        var wireAnswers = answers is { Count: > 0 }
            ? answers.ToDictionary(static kv => kv.Key, static kv => new List<string>(kv.Value), StringComparer.Ordinal)
            : null;
        var wireFreeText = freeText is { Count: > 0 }
            ? freeText.ToDictionary(static kv => kv.Key, static kv => kv.Value, StringComparer.Ordinal)
            : null;

        try
        {
            await client.RespondAsync(new AcpRespondMessage
            {
                ItemId = session.Id,
                EntryId = entryId,
                Answers = wireAnswers,
                FreeText = wireFreeText,
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }

        await UiAsync(() =>
        {
            if (_conversationTracks.TryGetValue(session.Id, out var track))
            {
                for (var i = 0; i < track.RenderedEntries.Count; i++)
                {
                    if (track.RenderedEntries[i].Question is { } existing && string.Equals(existing.EntryId, entryId, StringComparison.Ordinal))
                    {
                        ReplaceRenderedEntryLocked(track, i, track.RenderedEntries[i] with
                        {
                            Question = existing with { IsResolved = true, ResolvedSummary = "Submitted" },
                        });
                    }
                }
            }
        }).ConfigureAwait(false);

        RaiseChanged();
    }

    public async Task ResolveApprovalAsync(PendingApproval approval, bool allow, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(approval);
        var client = await EnsureClientAsync(approval.Host.Id, cancellationToken).ConfigureAwait(false);

        string optionId;
        lock (_stateGate)
        {
            optionId = PickPermissionOptionIdLocked(approval.Session.Id, approval.Id, allow);
        }

        try
        {
            await client.RespondAsync(new AcpRespondMessage
            {
                ItemId = approval.Session.Id,
                EntryId = approval.Id,
                OptionId = optionId,
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }

        await UiAsync(() =>
        {
            for (var i = PendingApprovals.Count - 1; i >= 0; i--)
            {
                if (string.Equals(PendingApprovals[i].Id, approval.Id, StringComparison.Ordinal)
                    && string.Equals(PendingApprovals[i].Session.Id, approval.Session.Id, StringComparison.Ordinal))
                {
                    PendingApprovals.RemoveAt(i);
                }
            }

            approval.Session.Activity = allow ? SessionActivity.Working : SessionActivity.Idle;
            approval.Session.Summary = allow ? "Approved" : "Rejected";

            if (_conversationTracks.TryGetValue(approval.Session.Id, out var track))
            {
                for (var i = 0; i < track.RenderedEntries.Count; i++)
                {
                    if (track.RenderedEntries[i].Approval is { } existing && string.Equals(existing.Id, approval.Id, StringComparison.Ordinal))
                    {
                        ReplaceRenderedEntryLocked(track, i, track.RenderedEntries[i] with
                        {
                            Approval = existing with
                            {
                                IsResolved = true,
                                Resolution = allow ? "Approved" : "Rejected",
                            },
                        });
                    }
                }
            }
        }).ConfigureAwait(false);

        RaiseChanged();
    }

    private async Task AttachConversationCoreAsync(
        RemoteSession session,
        RemoteHostClient client,
        bool reconnect,
        CancellationToken cancellationToken)
    {
        ConversationTrack track;
        lock (_stateGate)
        {
            if (!_conversationTracks.TryGetValue(session.Id, out track!))
            {
                track = new ConversationTrack(session);
                _conversationTracks[session.Id] = track;
            }
            track.Client = client;
            track.Attaching = true;
            EnsureAcpListenerLocked(session.Project.Host.Id, client);
        }

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(CallTimeout);
            var snapshot = await client.AttachConversationAsync(session.Id, tunnelProvider: null, reconnect: reconnect, limit.Token)
                .ConfigureAwait(false);

            await UiAsync(() =>
            {
                if (_disposed || !ReferenceEquals(track.Client, client)) return;
                ApplySnapshotLocked(track, snapshot);
            }).ConfigureAwait(false);

            RaiseChanged();
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
        finally
        {
            lock (_stateGate)
            {
                track.Attaching = false;
            }
        }
    }

    private async Task ReattachHostConversationsAsync(string hostId, RemoteHostClient client, CancellationToken cancellationToken)
    {
        if (!client.SupportsAcpGui) return;

        List<RemoteSession> sessions;
        lock (_stateGate)
        {
            EnsureAcpListenerLocked(hostId, client);
            sessions =
            [
                .. _conversationTracks.Values
                    .Where(t => string.Equals(t.Session.Project.Host.Id, hostId, StringComparison.Ordinal)
                                && !ReferenceEquals(t.Client, client)
                                && !t.Attaching)
                    .Select(static t => t.Session),
            ];
        }

        foreach (var session in sessions)
        {
            try
            {
                await AttachConversationCoreAsync(session, client, reconnect: true, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }
    }

    private void EnsureAcpListenerLocked(string hostId, RemoteHostClient client)
    {
        if (_acpListeners.ContainsKey(client)) return;

        void Listener(AcpUpdateMessage update) => OnAcpUpdate(hostId, client, update);
        _acpListeners[client] = (hostId, Listener);
        client.AcpUpdated += Listener;
        _ = client.Completion.ContinueWith(_ =>
        {
            lock (_stateGate)
            {
                if (_acpListeners.Remove(client, out var entry))
                {
                    client.AcpUpdated -= entry.Listener;
                }
            }
        }, TaskScheduler.Default);
    }

    private void OnAcpUpdate(string hostId, RemoteHostClient client, AcpUpdateMessage update)
    {
        if (_disposed || string.IsNullOrWhiteSpace(update.ItemId)) return;

        // Everything runs inside the dispatched action: on a device the dispatcher posts, so nothing it sets is visible here.
        if (_dispatchToUi is { } dispatch)
        {
            dispatch(() => ApplyAcpUpdate(client, update));
            return;
        }

        ApplyAcpUpdate(client, update);
    }

    private void ApplyAcpUpdate(RemoteHostClient client, AcpUpdateMessage update)
    {
        ConversationTrack? track;
        var needsResync = false;
        var affectsOtherPages = false;

        lock (_stateGate)
        {
            if (_disposed || !_conversationTracks.TryGetValue(update.ItemId, out track)) return;
            if (!ReferenceEquals(track.Client, client)) return;

            if (update.Sequence > 0 && track.Sequence > 0 && update.Sequence <= track.Sequence)
            {
                return;
            }

            if (update.Sequence > 0 && track.Sequence > 0 && update.Sequence != track.Sequence + 1)
            {
                // Updates keep arriving while the snapshot is on its way; one request is enough.
                if (track.Attaching) return;
                needsResync = true;
            }
            else
            {
                if (update.Sequence > 0)
                {
                    track.Sequence = update.Sequence;
                }

                var activity = track.Session.Activity;
                var approvals = _pendingApprovalsRevision;
                ApplyUpdateLocked(track, update);
                affectsOtherPages = track.Session.Activity != activity || _pendingApprovalsRevision != approvals;
            }
        }

        if (needsResync)
        {
            _ = ResyncConversationAsync(track.Session, client);
        }
        else if (affectsOtherPages)
        {
            RaiseChanged();
        }
        else
        {
            PublishConversation(track);
        }
    }

    private async Task ResyncConversationAsync(RemoteSession session, RemoteHostClient client)
    {
        try
        {
            await AttachConversationCoreAsync(session, client, reconnect: false, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // The next out-of-order update or a reconnect asks again.
        }
    }

    /// <summary>Raises <see cref="ConversationChanged"/> at once, then at most once per interval, always ending with the latest text.</summary>
    private void PublishConversation(ConversationTrack track)
    {
        int delay;
        lock (_stateGate)
        {
            if (track.PublishScheduled) return;

            var now = Environment.TickCount64;
            delay = track.LastPublishedTick is { } last ? (int)Math.Max(0, ConversationPublishIntervalMs - (now - last)) : 0;
            if (delay == 0)
            {
                track.LastPublishedTick = now;
            }
            else
            {
                track.PublishScheduled = true;
            }
        }

        if (delay == 0)
        {
            ConversationChanged?.Invoke(track.Session);
            return;
        }

        _ = PublishConversationLaterAsync(track, delay);
    }

    private async Task PublishConversationLaterAsync(ConversationTrack track, int delay)
    {
        await Task.Delay(delay).ConfigureAwait(false);

        void Publish()
        {
            lock (_stateGate)
            {
                track.PublishScheduled = false;
                track.LastPublishedTick = Environment.TickCount64;
                if (_disposed) return;
            }

            ConversationChanged?.Invoke(track.Session);
        }

        if (_dispatchToUi is { } dispatch)
        {
            dispatch(Publish);
            return;
        }

        Publish();
    }

    private void ApplySnapshotLocked(ConversationTrack track, AcpSnapshotMessage snapshot)
    {
        track.Sequence = snapshot.Sequence;

        // A snapshot holds only the latest entries. Older ones the reader already loaded stay when the two still meet.
        var overlap = snapshot.Entries.Count > 0
            ? track.WireEntries.FindIndex(e => string.Equals(e.Id, snapshot.Entries[0].Id, StringComparison.Ordinal))
            : -1;
        if (overlap > 0)
        {
            track.WireEntries.RemoveRange(overlap, track.WireEntries.Count - overlap);
        }
        else
        {
            track.WireEntries.Clear();
        }

        track.PermissionOptions.Clear();
        track.WireEntries.AddRange(snapshot.Entries);
        track.Details = new ConversationDetails
        {
            Choices = MapChoices(snapshot.Composer),
            Queue = MapQueue(snapshot.QueuedPrompts),
            QueuedCount = Math.Max(snapshot.QueuedCount, snapshot.QueuedPrompts?.Count ?? 0),
            Tasks = MapTasks(snapshot.Tasks),
            HasEarlier = overlap > 0 ? track.Details.HasEarlier : snapshot.HasEarlier,
            CanAttach = track.Client?.SupportsUpload == true,
        };

        UpdateSessionStateFromAcpLocked(track.Session, snapshot.State, snapshot.StatusDetail, snapshot.ErrorText);
        RebuildRenderedEntriesLocked(track);
    }

    private void ApplyUpdateLocked(ConversationTrack track, AcpUpdateMessage update)
    {
        if (update.State is not null || update.StatusDetail is not null || update.ErrorText is not null)
        {
            UpdateSessionStateFromAcpLocked(track.Session, update.State, update.StatusDetail, update.ErrorText);
        }

        if (update.Composer is not null || update.QueuedPrompts is not null || update.QueuedCount is not null || update.Tasks is not null)
        {
            var details = track.Details;
            // Hosts that send the list send it whole; a bare count of zero empties it as well.
            var queue = update.QueuedPrompts is { } queued ? MapQueue(queued) : update.QueuedCount == 0 ? [] : details.Queue;
            track.Details = details with
            {
                Choices = update.Composer is { } composer ? MapChoices(composer) : details.Choices,
                Queue = queue,
                QueuedCount = update.QueuedCount ?? (update.QueuedPrompts is null ? details.QueuedCount : queue.Count),
                Tasks = update.Tasks is { } tasks ? MapTasks(tasks) : details.Tasks,
            };
        }

        foreach (var removedId in update.Removed)
        {
            track.WireEntries.RemoveAll(e => string.Equals(e.Id, removedId, StringComparison.Ordinal));
            track.PermissionOptions.Remove(removedId);
        }

        foreach (var upsert in update.Upserts)
        {
            var existingIndex = track.WireEntries.FindIndex(e => string.Equals(e.Id, upsert.Id, StringComparison.Ordinal));
            if (existingIndex >= 0)
            {
                track.WireEntries[existingIndex] = upsert;
            }
            else if (!string.IsNullOrEmpty(upsert.AfterId))
            {
                var afterIndex = track.WireEntries.FindIndex(e => string.Equals(e.Id, upsert.AfterId, StringComparison.Ordinal));
                if (afterIndex >= 0 && afterIndex + 1 < track.WireEntries.Count)
                {
                    track.WireEntries.Insert(afterIndex + 1, upsert);
                }
                else
                {
                    track.WireEntries.Add(upsert);
                }
            }
            else
            {
                track.WireEntries.Add(upsert);
            }
        }

        if (update.BlockDeltas is { Count: > 0 } deltas)
        {
            ApplyBlockDeltasLocked(track, deltas);
        }

        track.Session.LastActivityAt = DateTimeOffset.UtcNow;
        RebuildRenderedEntriesLocked(track);
    }

    private static void ApplyBlockDeltasLocked(ConversationTrack track, List<AcpBlockDeltaMessage> deltas)
    {
        foreach (var delta in deltas)
        {
            // Deltas change the wire entry in place, so its rendered copy is stale.
            track.RenderedCache.Remove(delta.EntryId);
            var entry = track.WireEntries.FirstOrDefault(e => string.Equals(e.Id, delta.EntryId, StringComparison.Ordinal));
            if (entry is null)
            {
                entry = new AcpEntryMessage
                {
                    Id = delta.EntryId,
                    Kind = AcpEntryKinds.Assistant,
                    Blocks = [],
                };
                track.WireEntries.Add(entry);
            }

            entry.Blocks ??= [];
            var block = entry.Blocks.FirstOrDefault(b => string.Equals(b.Id, delta.BlockId, StringComparison.Ordinal));
            if (block is null)
            {
                block = new AcpBlockMessage
                {
                    Id = delta.BlockId,
                    Kind = delta.Kind,
                    Text = delta.AppendText ?? string.Empty,
                    IsStreaming = delta.IsStreaming ?? true,
                };

                if (!string.IsNullOrEmpty(delta.AfterBlockId))
                {
                    var afterIndex = entry.Blocks.FindIndex(b => string.Equals(b.Id, delta.AfterBlockId, StringComparison.Ordinal));
                    if (afterIndex >= 0 && afterIndex + 1 < entry.Blocks.Count)
                    {
                        entry.Blocks.Insert(afterIndex + 1, block);
                    }
                    else
                    {
                        entry.Blocks.Add(block);
                    }
                }
                else
                {
                    entry.Blocks.Add(block);
                }
            }
            else
            {
                if (!string.IsNullOrEmpty(delta.AppendText))
                {
                    block.Text = (block.Text ?? string.Empty) + delta.AppendText;
                }

                if (delta.IsStreaming is { } streaming)
                {
                    block.IsStreaming = streaming;
                }
            }
        }
    }

    private static void ReplaceRenderedEntryLocked(ConversationTrack track, int index, ConversationEntry entry)
    {
        track.RenderedEntries[index] = entry;
        if (track.RenderedCache.TryGetValue(entry.Id, out var cached))
        {
            track.RenderedCache[entry.Id] = (cached.Wire, entry);
        }
    }

    private void RebuildRenderedEntriesLocked(ConversationTrack track)
    {
        track.RenderedEntries.Clear();
        track.PermissionOptions.Clear();

        var session = track.Session;
        var activeApprovalIds = new HashSet<string>(StringComparer.Ordinal);
        string? latestMarkdown = null;

        foreach (var wire in track.WireEntries)
        {
            ConversationEntry entry;
            if (track.RenderedCache.TryGetValue(wire.Id, out var cached) && ReferenceEquals(cached.Wire, wire))
            {
                entry = cached.Entry;
            }
            else
            {
                entry = RenderEntry(session, wire);
                track.RenderedCache[wire.Id] = (wire, entry);
            }

            track.RenderedEntries.Add(entry);

            if (entry.Approval is { } approval)
            {
                if (wire.Permission is { } permission)
                {
                    track.PermissionOptions[wire.Id] = permission.Options;
                }

                if (approval.IsResolved)
                {
                    RemovePendingApprovalLocked(session.Id, wire.Id);
                }
                else
                {
                    activeApprovalIds.Add(wire.Id);
                    UpsertPendingApprovalLocked(approval);
                }
            }
            else if (!entry.IsUser && entry.Question is null && !string.IsNullOrWhiteSpace(entry.Markdown))
            {
                latestMarkdown = entry.Markdown;
            }
        }

        if (latestMarkdown is not null)
        {
            session.Summary = TruncateSummary(latestMarkdown);
        }

        if (track.RenderedCache.Count > track.WireEntries.Count)
        {
            var live = track.WireEntries.Select(static e => e.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var id in track.RenderedCache.Keys.Where(id => !live.Contains(id)).ToList())
            {
                track.RenderedCache.Remove(id);
            }
        }

        // Prune resolved approvals belonging to this session that disappeared from the timeline.
        for (var i = PendingApprovals.Count - 1; i >= 0; i--)
        {
            if (string.Equals(PendingApprovals[i].Session.Id, session.Id, StringComparison.Ordinal)
                && !activeApprovalIds.Contains(PendingApprovals[i].Id))
            {
                PendingApprovals.RemoveAt(i);
                _pendingApprovalsRevision++;
            }
        }
    }

    private static ConversationEntry RenderEntry(RemoteSession session, AcpEntryMessage wire)
    {
        switch (wire.Kind)
        {
            case AcpEntryKinds.User:
                return new ConversationEntry(
                    wire.Id,
                    IsUser: true,
                    wire.Text ?? string.Empty,
                    DateTimeOffset.UtcNow)
                {
                    Attachments = wire.Attachments is { Count: > 0 } attachments ? attachments : null,
                };

            case AcpEntryKinds.Permission when wire.Permission is { } permission:
                var risk = ApprovalProtocolMetadata.ClassifyRisk(permission.Title, permission.Detail, permission.Warning);
                return new ConversationEntry(
                    wire.Id,
                    IsUser: false,
                    permission.Detail ?? permission.Title,
                    DateTimeOffset.UtcNow,
                    Approval: new PendingApproval(
                        wire.Id,
                        session.Project.Host,
                        session.Project,
                        session,
                        permission.Title,
                        permission.Detail ?? permission.Title,
                        FormatRisk(risk),
                        IsResolved: permission.IsResolved,
                        Resolution: permission.ResolvedSummary));

            case AcpEntryKinds.Question when wire.Question is { } question:
                var mappedFields = question.Fields
                    .Select(static f => new ConversationQuestionField(
                        f.Id,
                        f.Prompt,
                        f.MultiSelect,
                        f.AllowFreeText,
                        [.. f.Choices.Select(static c => new ConversationQuestionChoice(c.Id, c.Label, c.Detail))]))
                    .ToList();
                return new ConversationEntry(
                    wire.Id,
                    IsUser: false,
                    question.Title,
                    DateTimeOffset.UtcNow,
                    Question: new ConversationQuestion(
                        wire.Id,
                        question.Title,
                        mappedFields,
                        question.IsResolved,
                        question.ResolvedSummary));

            default:
                var steps = ExtractToolSteps(wire);
                return new ConversationEntry(
                    wire.Id,
                    IsUser: false,
                    ExtractAssistantMarkdown(wire),
                    DateTimeOffset.UtcNow,
                    Steps: steps.Count > 0 ? steps : null)
                {
                    Blocks = RenderBlocks(wire, steps),
                    IsStreaming = wire.IsStreaming || wire.Blocks?.Any(static b => b.IsStreaming) == true,
                    ErrorText = string.IsNullOrWhiteSpace(wire.ErrorText) ? null : wire.ErrorText,
                };
        }
    }

    private async Task RefreshPendingApprovalsForClientAsync(RemoteHost host, RemoteHostClient client, CancellationToken cancellationToken)
    {
        try
        {
            var inbox = await client.ListPendingApprovalsAsync(cancellationToken).ConfigureAwait(false);
            await UiAsync(() =>
            {
                RemoveHostApprovalsLocked(host.Id);
                foreach (var item in inbox)
                {
                    var project = host.Projects.FirstOrDefault(p => string.Equals(p.Id, item.ProjectId, StringComparison.Ordinal))
                        ?? host.Projects.FirstOrDefault();
                    if (project is null) continue;

                    var session = project.Sessions.FirstOrDefault(s => string.Equals(s.Id, item.ItemId, StringComparison.Ordinal));
                    if (session is null) continue;

                    if (!_conversationTracks.TryGetValue(session.Id, out var track))
                    {
                        track = new ConversationTrack(session) { Client = client };
                        _conversationTracks[session.Id] = track;
                    }
                    track.PermissionOptions[item.EntryId] = item.Options;

                    var risk = string.IsNullOrWhiteSpace(item.Risk)
                        ? ApprovalProtocolMetadata.ClassifyRisk(item.Title, item.Detail, item.Warning, item.Kind)
                        : item.Risk;
                    UpsertPendingApprovalLocked(new PendingApproval(
                        item.EntryId,
                        host,
                        project,
                        session,
                        item.Title,
                        item.Detail ?? item.Summary ?? item.Title,
                        FormatRisk(risk)));
                }
            }).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private string PickPermissionOptionIdLocked(string sessionId, string entryId, bool allow)
    {
        if (_conversationTracks.TryGetValue(sessionId, out var track)
            && track.PermissionOptions.TryGetValue(entryId, out var options)
            && options.Count > 0)
        {
            var preferredKind = allow ? "allow_once" : "reject_once";
            var fallbackPrefix = allow ? "allow" : "reject";
            var exact = options.FirstOrDefault(o => string.Equals(o.Detail, preferredKind, StringComparison.OrdinalIgnoreCase));
            if (exact is not null) return exact.Id;

            var prefix = options.FirstOrDefault(o =>
                (o.Detail is not null && o.Detail.StartsWith(fallbackPrefix, StringComparison.OrdinalIgnoreCase))
                || o.Id.Contains(fallbackPrefix, StringComparison.OrdinalIgnoreCase));
            if (prefix is not null) return prefix.Id;

            return allow ? options[0].Id : options[^1].Id;
        }

        return allow ? "allow_once" : "reject_once";
    }

    private void UpsertPendingApprovalLocked(PendingApproval approval)
    {
        for (var i = 0; i < PendingApprovals.Count; i++)
        {
            if (string.Equals(PendingApprovals[i].Id, approval.Id, StringComparison.Ordinal)
                && string.Equals(PendingApprovals[i].Session.Id, approval.Session.Id, StringComparison.Ordinal))
            {
                if (PendingApprovals[i] == approval) return;
                PendingApprovals[i] = approval;
                _pendingApprovalsRevision++;
                return;
            }
        }
        PendingApprovals.Add(approval);
        _pendingApprovalsRevision++;
    }

    private void RemovePendingApprovalLocked(string sessionId, string approvalId)
    {
        for (var i = PendingApprovals.Count - 1; i >= 0; i--)
        {
            if (string.Equals(PendingApprovals[i].Session.Id, sessionId, StringComparison.Ordinal)
                && string.Equals(PendingApprovals[i].Id, approvalId, StringComparison.Ordinal))
            {
                PendingApprovals.RemoveAt(i);
                _pendingApprovalsRevision++;
            }
        }
    }

    private void RemoveHostApprovalsLocked(string hostId)
    {
        for (var i = PendingApprovals.Count - 1; i >= 0; i--)
        {
            if (string.Equals(PendingApprovals[i].Host.Id, hostId, StringComparison.Ordinal))
            {
                PendingApprovals.RemoveAt(i);
            }
        }
    }

    private void RemoveConversationStateLocked(string sessionId)
    {
        _conversationTracks.Remove(sessionId);
        for (var i = PendingApprovals.Count - 1; i >= 0; i--)
        {
            if (string.Equals(PendingApprovals[i].Session.Id, sessionId, StringComparison.Ordinal))
            {
                PendingApprovals.RemoveAt(i);
            }
        }
    }

    private void DisposeConversations()
    {
        lock (_stateGate)
        {
            foreach (var (client, (_, listener)) in _acpListeners)
            {
                client.AcpUpdated -= listener;
            }
            _acpListeners.Clear();
            _conversationTracks.Clear();
        }
    }

    private static void UpdateSessionStateFromAcpLocked(RemoteSession session, string? state, string? statusDetail, string? errorText)
    {
        if (state is not null)
        {
            session.Activity = state switch
            {
                AcpStates.Working => SessionActivity.Working,
                AcpStates.Waiting => SessionActivity.Waiting,
                AcpStates.Error => SessionActivity.Error,
                _ => SessionActivity.Idle,
            };
        }

        if (!string.IsNullOrWhiteSpace(errorText))
        {
            session.Summary = errorText;
        }
        else if (!string.IsNullOrWhiteSpace(statusDetail))
        {
            session.Summary = statusDetail;
        }
    }

    private static string ExtractAssistantMarkdown(AcpEntryMessage wire)
    {
        if (wire.Blocks is { Count: > 0 } blocks)
        {
            var sb = new StringBuilder();
            foreach (var block in blocks)
            {
                if (string.Equals(block.Kind, AcpBlockKinds.Markdown, StringComparison.Ordinal)
                    && !string.IsNullOrEmpty(block.Text))
                {
                    if (sb.Length > 0) sb.Append("\n\n");
                    sb.Append(block.Text);
                }
            }
            if (sb.Length > 0) return sb.ToString();
        }

        if (!string.IsNullOrWhiteSpace(wire.Text)) return wire.Text;
        if (!string.IsNullOrWhiteSpace(wire.ErrorText)) return wire.ErrorText;
        return string.Empty;
    }

    /// <summary>The turn in the order it happened. Older hosts send no blocks: thinking, tools and plan then come before the text.</summary>
    private static List<ConversationBlock> RenderBlocks(AcpEntryMessage wire, List<ConversationStep> steps)
    {
        var result = new List<ConversationBlock>();
        var pendingTools = wire.Tools?.Select(static t => t.Id).ToList() ?? [];

        ConversationBlock StepBlock(string toolId)
        {
            pendingTools.Remove(toolId);
            return new ConversationBlock($"tool:{toolId}", ConversationBlockKind.Step, Step: steps[wire.Tools!.FindIndex(t => t.Id == toolId)]);
        }

        ConversationBlock? PlanBlock() => wire.Plan is { Count: > 0 } plan
            ? new ConversationBlock("plan", ConversationBlockKind.Plan, Plan: [.. plan.Select(static p => new ConversationPlanItem(p.Content, p.Status))])
            : null;

        if (wire.Blocks is { Count: > 0 } blocks)
        {
            foreach (var block in blocks)
            {
                switch (block.Kind)
                {
                    case AcpBlockKinds.Tool:
                        if (block.ToolId is { } toolId && pendingTools.Contains(toolId)) result.Add(StepBlock(toolId));
                        break;
                    case AcpBlockKinds.Plan:
                        if (PlanBlock() is { } plan && result.All(static b => b.Kind != ConversationBlockKind.Plan)) result.Add(plan);
                        break;
                    case AcpBlockKinds.Image:
                        var image = block.Image;
                        var caption = image?.ErrorMessage ?? image?.AltText ?? image?.Prompt ?? Path.GetFileName(image?.FilePath) ?? string.Empty;
                        result.Add(new ConversationBlock(block.Id, ConversationBlockKind.Image, caption, IsStreaming: block.IsStreaming));
                        break;
                    default:
                        if (string.IsNullOrWhiteSpace(block.Text)) break;
                        var kind = block.Kind switch
                        {
                            AcpBlockKinds.Thought => ConversationBlockKind.Thought,
                            AcpBlockKinds.Notice => ConversationBlockKind.Notice,
                            _ => ConversationBlockKind.Markdown,
                        };
                        result.Add(new ConversationBlock(block.Id, kind, block.Text, IsStreaming: block.IsStreaming));
                        break;
                }
            }

            // A tool no block mentions still ran: show it ahead of the closing text.
            var closing = result.FindLastIndex(static b => b.Kind == ConversationBlockKind.Markdown);
            var at = closing < 0 ? result.Count : closing;
            foreach (var toolId in pendingTools.ToList()) result.Insert(at++, StepBlock(toolId));

            if (result.All(static b => b.Kind != ConversationBlockKind.Markdown) && !string.IsNullOrWhiteSpace(wire.Text))
            {
                result.Add(new ConversationBlock("text", ConversationBlockKind.Markdown, wire.Text));
            }

            return result;
        }

        if (!string.IsNullOrWhiteSpace(wire.Thought)) result.Add(new ConversationBlock("thought", ConversationBlockKind.Thought, wire.Thought));
        foreach (var toolId in pendingTools.ToList()) result.Add(StepBlock(toolId));
        if (PlanBlock() is { } v1Plan) result.Add(v1Plan);
        if (!string.IsNullOrWhiteSpace(wire.Text)) result.Add(new ConversationBlock("text", ConversationBlockKind.Markdown, wire.Text, IsStreaming: wire.IsStreaming));
        return result;
    }

    private static List<ConversationOption> MapOptions(List<AcpOptionMessage>? options) =>
        options is null ? [] : [.. options.Select(static o => new ConversationOption(o.Id, string.IsNullOrWhiteSpace(o.Label) ? o.Id : o.Label, o.Detail))];

    private static ConversationChoices MapChoices(AcpComposerMessage composer) => new()
    {
        Models = MapOptions(composer.Models),
        Model = composer.Model,
        Modes = MapOptions(composer.Modes),
        Mode = composer.Mode,
        Efforts = MapOptions(composer.Efforts),
        Effort = composer.Effort,
        Permissions = MapOptions(composer.Permissions),
        Permission = composer.Permission,
        FastMode = composer.ShowFastToggle == true ? composer.FastMode == true : null,
        ThinkingEnabled = composer.ShowThinkingToggle == true ? composer.ThinkingEnabled == true : null,
        CustomOptions = composer.CustomOptions is null
            ? []
            : [.. composer.CustomOptions.Select(static o => new ConversationCustomOption(
                o.Id, o.Name, o.Description, o.IsBoolean, o.BoolValue, o.SelectedValue, MapOptions(o.Choices)))],
        Commands = composer.Commands is null ? [] : [.. composer.Commands.Select(static c => (c.Prefix ?? "/") + c.Name.TrimStart('/'))],
        SlashCommands = composer.Commands is null
            ? []
            : [.. composer.Commands.Select(static c => new ConversationSlashCommand(c.Name, c.Description, c.InputHint, c.IsSkill, c.Prefix))],
        PromptSuggestion = AcpPromptSuggestionValidation.Validate(composer.PromptSuggestion),
    };

    private static List<ConversationQueuedPrompt> MapQueue(List<AcpQueuedPromptMessage>? queued) =>
        queued is null ? [] : [.. queued.Select(static q => new ConversationQueuedPrompt(q.Id, q.Text, q.Attachments ?? []))];

    private static List<ConversationTask> MapTasks(List<AcpWorkflowTaskMessage>? tasks) =>
        tasks is null ? [] : [.. tasks.Select(static t => new ConversationTask(t.Id, t.Title, t.Status, t.ActiveForm, t.BlockedBy))];

    private static List<ConversationStep> ExtractToolSteps(AcpEntryMessage wire)
    {
        if (wire.Tools is not { Count: > 0 } tools) return [];
        var steps = new List<ConversationStep>(tools.Count);
        foreach (var tool in tools)
        {
            var verb = string.IsNullOrWhiteSpace(tool.Kind) ? "Tool" : char.ToUpperInvariant(tool.Kind[0]) + tool.Kind[1..];
            var target = !string.IsNullOrWhiteSpace(tool.Path)
                ? tool.Path
                : !string.IsNullOrWhiteSpace(tool.Command)
                    ? tool.Command
                    : tool.Title;
            var failed = string.Equals(tool.Status, "failed", StringComparison.OrdinalIgnoreCase);
            steps.Add(new ConversationStep(verb, target, failed)
            {
                Kind = tool.Kind,
                IsRunning = tool.Status is "pending" or "in_progress",
                Added = tool.Added,
                Removed = tool.Removed,
                ExitCode = tool.ExitCode,
                Output = tool.Output,
                Diff = tool.Diff,
            });
        }
        return steps;
    }

    private static string FormatRisk(string? risk) => (risk ?? "medium").ToLowerInvariant() switch
    {
        "high" => "High",
        "low" => "Low",
        _ => "Medium",
    };

    private static string TruncateSummary(string text)
    {
        var singleLine = text.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();
        return singleLine.Length <= 120 ? singleLine : singleLine[..119] + "…";
    }
}
