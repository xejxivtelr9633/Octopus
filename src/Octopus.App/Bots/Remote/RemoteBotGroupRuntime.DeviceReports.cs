using System.Collections.Concurrent;
using Octopus.App.Bots.Groups;
using Octopus.App.Collab;
using Octopus.Remote.Protocol;

namespace Octopus.App.Bots.Remote;

public sealed partial class RemoteBotGroupRuntime
{
    private readonly ConcurrentDictionary<BotGroupRemoteOperation, byte> _reportReaders = new();

    public void ResumeDeviceReports(BotGroupRemoteOperation operation, Action<CollabGroupDeviceReceipt> apply)
    {
        if (_lifetime.IsCancellationRequested || !_reportReaders.TryAdd(operation, 0)) return;
        _ = ReadDeviceReportsAsync(operation, apply);
    }

    private async Task ReadDeviceReportsAsync(BotGroupRemoteOperation op, Action<CollabGroupDeviceReceipt> apply)
    {
        await Task.Yield(); // The group service may hold its room lock while restoring the transcript.
        var ct = _lifetime.Token;
        var observed = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var state = _store.Read(op.HostId, op.BotId, op.ChatId);
                    if (state is null || state.GroupId != op.GroupId || state.ThreadId != op.ThreadId ||
                        !state.PendingDeviceReports.TryGetValue(op.OperationId, out var key))
                    {
                        return;
                    }
                    if (!state.SettledDeviceOperations.Contains(op.OperationId))
                    {
                        await Task.Delay(_pollInterval, ct).ConfigureAwait(false);
                        continue;
                    }
                    var peer = await _connect(op.HostId, ct).ConfigureAwait(false);
                    if (peer.SupportsDeviceReports)
                    {
                        var reports = await peer.ReadDeviceReportsAsync(new BotGroupMemberOperationMessage
                        {
                            ChatId = state.ActualChatId,
                            BotId = op.BotId,
                            GroupId = op.GroupId,
                            ThreadId = op.ThreadId,
                            OperationId = op.OperationId,
                            ReceiptKey = key,
                        }, ct).ConfigureAwait(false);
                        var known = state.KnownDeviceTasks.GetValueOrDefault(op.OperationId);
                        var received = reports.Tasks.Select(task => task.TaskId).ToHashSet(StringComparer.Ordinal);
                        if (received.Count > 0 && (known is null || !received.IsSubsetOf(known)))
                        {
                            _store.RememberDeviceTasks(op, key, received);
                        }
                        var complete = known is null || known.IsSubsetOf(received);
                        foreach (var task in reports.Tasks)
                        {
                            complete &= task.Status is "completed" or "failed" or "cancelled";
                            if (observed.GetValueOrDefault(task.TaskId) == task.Status) continue;
                            apply(new CollabGroupDeviceReceipt(op.ChatId, $"bot-group:{op.GroupId}:{op.ThreadId ?? "main"}",
                                op.OperationId, task.TaskId, task.AgentId, task.Status, task.Summary));
                            observed[task.TaskId] = task.Status;
                        }
                        // Query only after the member prompt settled. Its children are now fixed.
                        // Acknowledge only after every new terminal summary has been written to the group.
                        if (complete)
                        {
                            _store.FinishDeviceReports(op, key);
                            return;
                        }
                    }
                }
                catch (Exception e) when (!ct.IsCancellationRequested && e is not OutOfMemoryException)
                {
                    // Keep the operation on disk; the same paired host may reconnect after its worker finishes.
                }
                await Task.Delay(_pollInterval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { _reportReaders.TryRemove(op, out _); }
    }
}
