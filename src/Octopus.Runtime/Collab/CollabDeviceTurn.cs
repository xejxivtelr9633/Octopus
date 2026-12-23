using System.Threading.Channels;
using Octopus.App.Activity;
using Octopus.App.Bots.Remote;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;

namespace Octopus.App.Collab;

/// <summary>How a turn on another computer ended: its last answer, or why there is none.</summary>
internal sealed record CollabDeviceTurnResult(string? Answer, string? Error);

/// <summary>
/// Follows one turn of a session on another computer to its end. That agent has no way to call this computer's
/// <c>reply_thread</c>, so its answer is read from the conversation. A lost connection is picked up again: the agent keeps
/// working while this computer is asleep or offline.
/// </summary>
internal sealed class CollabDeviceTurn(
    ICollabDevices devices,
    string hostId,
    string itemId,
    IReadOnlySet<string> earlierEntries,
    Action? waitingForUser = null,
    TimeProvider? timeProvider = null)
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan FirstRetryDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromMinutes(30);

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly RemoteBotTimeline _timeline = new();
    private ItemActivity? _reported;
    private bool _saidWaiting;

    public async Task<CollabDeviceTurnResult> RunAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset? lostAt = null;
        var delay = FirstRetryDelay;
        while (true)
        {
            string error;
            try
            {
                var connection = await devices.ConnectAsync(hostId, cancellationToken).ConfigureAwait(false);
                return await FollowAsync(
                    connection,
                    () =>
                    {
                        lostAt = null;
                        delay = FirstRetryDelay;
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            catch (RemoteException e) when (e.Code == RemoteMethods.NotFound)
            {
                Report(ItemActivity.Idle);
                return new CollabDeviceTurnResult(null, $"The session was closed on {devices.HostName(hostId)} before it answered.");
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested
                && e is IOException or RemoteException or ObjectDisposedException or InvalidOperationException
                    or TimeoutException or OperationCanceledException or HandshakeException)
            {
                error = e.Message;
            }

            var now = _time.GetUtcNow();
            lostAt ??= now;
            if (now - lostAt >= GiveUpAfter)
            {
                Report(ItemActivity.Error);
                return new CollabDeviceTurnResult(
                    null, $"Lost the connection to {devices.HostName(hostId)} ({error}). The agent may still be working there; check its session.");
            }

            await Task.Delay(delay, _time, cancellationToken).ConfigureAwait(false);
            delay = delay * 2 < MaxRetryDelay ? delay * 2 : MaxRetryDelay;
        }
    }

    private async Task<CollabDeviceTurnResult> FollowAsync(ICollabDeviceConnection connection, Action attached, CancellationToken cancellationToken)
    {
        var updates = Channel.CreateUnbounded<AcpUpdateMessage>(new UnboundedChannelOptions { SingleReader = true });
        void OnUpdated(AcpUpdateMessage update)
        {
            if (update.ItemId == itemId) _ = updates.Writer.TryWrite(update);
        }

        connection.Updated += OnUpdated;
        try
        {
            await RefreshAsync().ConfigureAwait(false);
            attached();
            while (true)
            {
                if (Evaluate() is { } result) return result;
                await ReadAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            connection.Updated -= OnUpdated;
        }

        async Task RefreshAsync()
        {
            _timeline.Reset();
            do
            {
                _timeline.ApplySnapshot(await connection.AttachAsync(itemId, cancellationToken).ConfigureAwait(false));
                ApplyPending();
            }
            while (!_timeline.HasSnapshot);
        }

        bool ApplyPending()
        {
            while (updates.Reader.TryRead(out var update))
            {
                if (!_timeline.Apply(update)) return false;
            }
            return true;
        }

        async Task ReadAsync()
        {
            using var refresh = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            refresh.CancelAfter(RefreshInterval);
            var available = updates.Reader.WaitToReadAsync(refresh.Token).AsTask();
            if (await Task.WhenAny(available, connection.Completion).ConfigureAwait(false) != available)
            {
                throw new IOException("the connection was closed");
            }

            try
            {
                _ = await available.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Closing the session's tab detaches this connection from the conversation; attaching again restores its updates.
                await RefreshAsync().ConfigureAwait(false);
                return;
            }

            if (!ApplyPending()) await RefreshAsync().ConfigureAwait(false);
        }
    }

    private CollabDeviceTurnResult? Evaluate()
    {
        if (_timeline.State == AcpStates.Error)
        {
            Report(ItemActivity.Error);
            return new CollabDeviceTurnResult(null, _timeline.Error ?? "The agent failed.");
        }

        if (_timeline.State == AcpStates.Waiting
            || _timeline.Entries.Any(static e => e.Permission is { IsResolved: false } || e.Question is { IsResolved: false }))
        {
            Report(ItemActivity.Waiting);
            if (!_saidWaiting) waitingForUser?.Invoke();
            _saidWaiting = true;
            return null;
        }

        _saidWaiting = false;
        var answer = _timeline.Entries.LastOrDefault(e => !earlierEntries.Contains(e.Id) && e.Kind is AcpEntryKinds.User or AcpEntryKinds.Assistant);
        if (_timeline.State != AcpStates.Ready || _timeline.QueuedCount > 0
            || answer is not { Kind: AcpEntryKinds.Assistant, IsStreaming: false } || earlierEntries.Contains(answer.Id))
        {
            Report(ItemActivity.Working);
            return null;
        }

        var error = !string.IsNullOrWhiteSpace(answer.ErrorText) ? answer.ErrorText
            : answer.StopReason == "cancelled" ? $"The turn was stopped on {devices.HostName(hostId)}."
            : null;
        // Going from working to idle is what marks a finished turn.
        Report(error is null || answer.StopReason == "cancelled" ? ItemActivity.Idle : ItemActivity.Error);
        return error is not null
            ? new CollabDeviceTurnResult(null, error)
            : new CollabDeviceTurnResult(string.IsNullOrWhiteSpace(answer.Text) ? "(finished without a written answer; see the session)" : answer.Text.Trim(), null);
    }

    private void Report(ItemActivity activity)
    {
        if (_reported == activity) return;
        _reported = activity;
        devices.ReportActivity(itemId, activity);
    }
}
