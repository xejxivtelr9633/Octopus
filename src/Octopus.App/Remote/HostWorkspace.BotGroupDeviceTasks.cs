using System.Security.Cryptography;
using System.Text;
using Octopus.App.Bots;
using Octopus.App.Collab;
using Octopus.Core.Bots;
using Octopus.Remote.Protocol;

namespace Octopus.App.Remote;

public sealed partial class HostWorkspace
{
    private readonly CollabCoordinator? _groupDeviceCollab;

    public bool SupportsBotGroupDeviceTasks => _bots is not null && _groupDeviceCollab is not null;

    public Task PromptBotGroupMemberAsync(string peerId, BotGroupMemberPromptMessage request, CancellationToken ct) => OnUiAsync(async () =>
    {
        var (room, operation) = GroupDeviceIdentity(peerId, request);
        var bot = RequireMemberChat(request);
        if (bot.IsPaused || string.IsNullOrWhiteSpace(request.Text))
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "The Bot must be available and the group prompt must contain text.");
        }
        var (project, item) = FindConversation(request.ChatId);
        if (project.Id != BotService.BackingProjectPrefix + bot.Id ||
            !await _conversations.DeliverGroupPromptAsync(project, item, request.Text, room, operation, ct))
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "The Bot could not accept the group turn.");
        }
    });

    public Task<BotGroupMemberReportsMessage> ReadBotGroupMemberReportsAsync(string peerId, BotGroupMemberOperationMessage request) => OnUi(() =>
    {
        var (room, operation) = GroupDeviceIdentity(peerId, request);
        RequireMemberChat(request);
        return new BotGroupMemberReportsMessage
        {
            Tasks = [.. _groupDeviceCollab!.GetGroupDeviceReceipts(request.ChatId)
                .Where(r => r.RoomKey == room && r.OperationId == operation)
                .Select(r => new BotGroupDeviceTaskMessage { TaskId = r.TaskId, AgentId = r.AgentId, Status = r.Status, Summary = r.Summary })],
        };
    });

    private BotDefinition RequireMemberChat(BotGroupMemberOperationMessage request)
    {
        var bot = _bots?.Bots.FirstOrDefault(b => b.Id == request.BotId);
        if (!SupportsBotGroupDeviceTasks || bot is null || !bot.Chats.Any(c => c.Id == request.ChatId && c.Kind == BotChatKind.Chat))
        {
            throw new RemoteException(RemoteMethods.NotFound, "No such member conversation on this host.");
        }
        return bot;
    }

    internal static string GroupDeviceTaskId(string operationId, string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(operationId + ":" + key)));

    internal static (string Room, string Operation) GroupDeviceIdentity(string peerId, BotGroupMemberOperationMessage request)
    {
        // Only the secure connection supplies peerId. The per-operation receipt key is never sent to the agent.
        string[] required = [peerId, request.BotId, request.ChatId, request.GroupId, request.OperationId];
        if (required.Any(s => string.IsNullOrWhiteSpace(s) || s.Length > 512) || request.ThreadId is { Length: 0 or > 512 } ||
            request.ReceiptKey is not { Length: 64 } || !request.ReceiptKey.All(char.IsAsciiHexDigit))
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "Invalid group operation identity.");
        }
        static string Digest(params string[] values) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(values.Select(s => $"{s.Length}:{s}")))));
        var room = "bot-group:paired-" + Digest(peerId, request.BotId, request.ChatId, request.GroupId, request.ThreadId ?? "") + ":main";
        return (room, GroupDeviceTaskId(request.OperationId, request.ReceiptKey));
    }
}
