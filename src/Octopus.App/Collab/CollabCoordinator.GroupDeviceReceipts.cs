namespace Octopus.App.Collab;

public sealed record CollabGroupDeviceReceipt(
    string ChatId, string RoomKey, string OperationId, string TaskId, string AgentId, string Status, string? Summary);

public sealed partial class CollabCoordinator
{
    public event Action<CollabGroupDeviceReceipt>? GroupDeviceReceipt;

    // The paired host may reattach after the child finished. Use the same stored identity as the live event.
    public IReadOnlyList<CollabGroupDeviceReceipt> GetGroupDeviceReceipts(string chatId)
    {
        lock (_ledger.Gate)
        {
            return _ledger.Tasks.Values
                .Where(t => t.CallerItemId == chatId && t.GroupRoomKey is not null && t.GroupOperationId is not null)
                .Select(ToGroupReceipt).ToArray();
        }
    }

    internal IReadOnlyList<CollabGroupDeviceReceipt> GetSavedGroupDeviceReceipts()
    {
        lock (_ledger.Gate)
        {
            return _ledger.Tasks.Values.Where(t => t.GroupRoomKey is not null && t.GroupOperationId is not null)
                .Select(ToGroupReceipt).ToArray();
        }
    }

    private static CollabGroupDeviceReceipt ToGroupReceipt(CollabTaskRecord task) => new(
        task.CallerItemId, task.GroupRoomKey!, task.GroupOperationId!, task.TaskId, task.TargetAgentId,
        task.IsFinished ? task.Status.ToString().ToLowerInvariant() : "running",
        task.IsFinished ? task.ResultSummary ?? task.LatestActivity : null);

    private void TrackGroupDeviceTask(string chatId, string targetId, string taskId)
    {
        var finished = 0;
        void OnChanged(string? id)
        {
            if (id is not null && id != chatId && id != targetId) return;
            CollabGroupDeviceReceipt receipt;
            lock (_ledger.Gate)
            {
                if (!_ledger.Tasks.TryGetValue(taskId, out var task) || !task.IsFinished) return;
                receipt = ToGroupReceipt(task);
            }
            if (Interlocked.Exchange(ref finished, 1) != 0) return;
            Changed -= OnChanged;
            PublishGroupDeviceReceipt(receipt);
        }

        CollabGroupDeviceReceipt initial;
        lock (_ledger.Gate)
        {
            initial = ToGroupReceipt(_ledger.Tasks[taskId]);
        }
        Changed += OnChanged;
        if (initial.Status == "running") PublishGroupDeviceReceipt(initial);
        OnChanged(chatId);
    }

    private void PublishGroupDeviceReceipt(CollabGroupDeviceReceipt receipt)
    {
        if (GroupDeviceReceipt is not { } observers) return;
        foreach (var observer in Delegate.EnumerateInvocationList(observers))
        {
            try
            {
                observer(receipt);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                // The ledger remains queryable after a room write or a disconnected observer failed.
                System.Diagnostics.Trace.TraceWarning($"Group device receipt delivery failed ({e.GetType().Name}).");
            }
        }
    }
}
