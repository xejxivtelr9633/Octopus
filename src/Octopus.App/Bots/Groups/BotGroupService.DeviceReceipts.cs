using Octopus.App.Collab;
using Octopus.Core.Bots;

namespace Octopus.App.Bots.Groups;

public sealed partial class BotGroupService
{
    private void OnLocalDeviceReceipt(CollabGroupDeviceReceipt receipt)
    {
        var parts = receipt.RoomKey.Split(':', 3);
        if (parts.Length != 3 || parts[0] != "bot-group") return;
        ApplyDeviceReceipt(parts[1], parts[2] == "main" ? null : parts[2], null, receipt.ChatId, receipt);
    }

    // For a paired member, the authenticated group adapter supplies the member and maps its actual chat to this
    // room's logical chat. Local coordinator events can only belong to local turns.
    internal void ApplyDeviceReceipt(string groupId, string? threadId, string? memberId, string chatId, CollabGroupDeviceReceipt receipt)
    {
        if (_disposed || receipt.RoomKey != $"bot-group:{groupId}:{threadId ?? "main"}"
            || string.IsNullOrWhiteSpace(receipt.TaskId) || string.IsNullOrWhiteSpace(receipt.OperationId)
            || receipt.Status is not ("running" or "completed" or "failed" or "cancelled")
            || FindGroup(groupId) is not { } group || (threadId is not null && !group.Threads.Any(t => t.Id == threadId)))
        {
            return;
        }

        var changed = false;
        var accepted = false;
        BotGroupTurn? published = null;
        UpdateRoomTracked(groupId, doc =>
        {
            foreach (var msg in doc.Messages)
            {
                if (msg.ThreadId != threadId) continue;
                var origin = msg.Turns.Find(t => t.OperationId == receipt.OperationId && t.ChatId == chatId
                    && (memberId is null ? t.Source?.HostId is null && receipt.ChatId == chatId : t.BotId == memberId));
                if (origin is null) continue;
                if (origin.Status is BotGroupTurnStatus.Failed or BotGroupTurnStatus.Stopped
                    || !IsTurnActive(group.GetRoomMembers(threadId), msg, origin, out _))
                {
                    return;
                }
                accepted = true;
                var tasks = origin.DeviceTasks ??= [];
                var index = tasks.FindIndex(d => d.TaskId == receipt.TaskId);
                // The first terminal report wins even if the relay replays an earlier running notification.
                if (index >= 0 && (tasks[index].Status != "running" || receipt.Status == "running")) return;
                var state = new BotGroupDeviceTask(receipt.TaskId, receipt.AgentId, receipt.Status,
                    BotGroupContextBuilder.ClipReplyForHistory(receipt.Summary));
                if (index < 0) tasks.Add(state);
                else tasks[index] = state;
                published = ProjectDeviceReceipts(msg, origin);
                changed = true;
                return;
            }
        });
        if (changed)
        {
            if (published is not null)
            {
                UpdateLatestReply(groupId, threadId, published);
                Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Groups, groupId, threadId));
            }
            Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Messages, groupId, threadId));
        }
        if (accepted && memberId is not null && receipt.Status != "running" && !_store.TryFlushRoom(groupId))
        {
            throw new IOException("The device result is still pending in the group transcript.");
        }
    }

    private static BotGroupTurn? ProjectDeviceReceipts(BotGroupMessage msg, BotGroupTurn origin)
    {
        if (origin.Status != BotGroupTurnStatus.Completed || origin.DeviceTasks is null) return null;
        var count = msg.Turns.Count;
        foreach (var child in origin.DeviceTasks)
        {
            if (child.Status == "running") continue;
            var operationId = $"device-result:{origin.OperationId}:{child.TaskId}";
            if (msg.Turns.Exists(t => t.OperationId == operationId)) continue;
            // If the agent awaited and quoted this result in its original reply, it is already visible.
            if (child.Status == "completed" && !string.IsNullOrWhiteSpace(child.Summary)
                && origin.Reply?.Contains(child.Summary, StringComparison.Ordinal) == true)
            {
                continue;
            }
            var status = child.Status switch
            {
                "completed" => BotGroupTurnStatus.Completed,
                "failed" => BotGroupTurnStatus.Failed,
                _ => BotGroupTurnStatus.Stopped,
            };
            var result = child.Summary ?? child.Status;
            msg.Turns.Add(new BotGroupTurn
            {
                OperationId = operationId,
                ChatId = origin.ChatId,
                BotId = origin.BotId,
                Source = origin.Source?.Clone(),
                BotName = origin.BotName,
                BotColor = origin.BotColor,
                BotIcon = origin.BotIcon,
                AgentId = child.AgentId,
                Status = status,
                Reply = status == BotGroupTurnStatus.Failed ? null : result,
                Error = status == BotGroupTurnStatus.Failed ? result : null,
                HandedOff = [],
                CompletedAt = DateTimeOffset.UtcNow,
            });
        }
        return msg.Turns.Count > count ? msg.Turns[^1] : null;
    }

    private void RestoreDeviceReceipts(BotGroupRoomDocument room, IEnumerable<CollabGroupDeviceReceipt> receipts)
    {
        RestoreRemoteDeviceReceipts(room);
        foreach (var receipt in receipts)
        {
            var origin = room.Messages.SelectMany(m => m.Turns).FirstOrDefault(t =>
                t.OperationId == receipt.OperationId && t.ChatId == receipt.ChatId && t.Source?.HostId is null);
            if (origin is null || origin.Status is BotGroupTurnStatus.Stopped or BotGroupTurnStatus.Failed
                || origin.DeviceTasks?.Exists(d => d.TaskId == receipt.TaskId && d.Status == receipt.Status) == true)
            {
                continue;
            }
            OnLocalDeviceReceipt(receipt);
        }
    }
}
