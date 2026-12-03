using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Octopus.App.Bots.Groups;

namespace Octopus.App.Bots.Remote;

/// <summary>Only dedicated chats created by this executor are eligible; titles are never used to adopt existing chats.</summary>
internal sealed class RemoteBotGroupSessionStore(string folder)
{
    // A just-disposed reader may still be finishing an atomic acknowledgement while the runtime is recreated.
    private static readonly Lock Gate = new();

    public RemoteBotGroupSessionState? Read(string hostId, string botId, string logicalChatId)
    {
        lock (Gate)
        {
            var path = FilePath(hostId, botId, logicalChatId);
            if (!File.Exists(path)) return null;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var state = JsonSerializer.Deserialize(file, RemoteBotGroupStateJsonContext.Default.RemoteBotGroupSessionState)
                ?? throw new InvalidDataException("The remote group session record is empty.");
            if (state.HostId != hostId || state.BotId != botId || state.LogicalChatId != logicalChatId || string.IsNullOrWhiteSpace(state.ActualChatId))
            {
                throw new InvalidDataException("The remote group session record does not match its member.");
            }
            return state;
        }
    }

    public void Save(RemoteBotGroupSessionState state)
    {
        lock (Gate)
        {
            Directory.CreateDirectory(folder);
            var path = FilePath(state.HostId, state.BotId, state.LogicalChatId);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(file, state, RemoteBotGroupStateJsonContext.Default.RemoteBotGroupSessionState);
                    file.Flush(flushToDisk: true);
                }
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
    }

    public string? MarkAttempted(BotGroupRemoteTurn turn, bool requestReports)
    {
        lock (Gate)
        {
            var state = Read(turn.HostId, turn.BotId, turn.ChatId) ?? throw new InvalidDataException("The dedicated member chat no longer exists.");
            state.Validate(turn);
            state.AttemptedOperations.Add(turn.OperationId);
            string? key = null;
            if (requestReports)
            {
                key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                state.PendingDeviceReports.Add(turn.OperationId, key);
            }
            Save(state);
            return key;
        }
    }

    public void ConfirmMemberTurn(BotGroupRemoteTurn turn, string key)
    {
        lock (Gate)
        {
            var state = Read(turn.HostId, turn.BotId, turn.ChatId);
            if (state?.PendingDeviceReports.GetValueOrDefault(turn.OperationId) != key) return;
            state.SettledDeviceOperations.Add(turn.OperationId);
            Save(state);
        }
    }

    public void RememberDeviceTasks(BotGroupRemoteOperation op, string key, IEnumerable<string> ids)
    {
        lock (Gate)
        {
            var state = Read(op.HostId, op.BotId, op.ChatId);
            if (state?.PendingDeviceReports.GetValueOrDefault(op.OperationId) != key) return;
            if (!state.KnownDeviceTasks.TryGetValue(op.OperationId, out var known))
            {
                state.KnownDeviceTasks[op.OperationId] = known = new(StringComparer.Ordinal);
            }
            known.UnionWith(ids);
            Save(state);
        }
    }

    public void FinishDeviceReports(BotGroupRemoteOperation op, string key)
    {
        lock (Gate)
        {
            var state = Read(op.HostId, op.BotId, op.ChatId);
            if (state?.PendingDeviceReports.GetValueOrDefault(op.OperationId) == key)
            {
                state.PendingDeviceReports.Remove(op.OperationId);
                state.KnownDeviceTasks.Remove(op.OperationId);
                state.SettledDeviceOperations.Remove(op.OperationId);
                Save(state);
            }
        }
    }

    private string FilePath(string hostId, string botId, string logicalChatId)
    {
        // Length prefixes keep arbitrary identifiers distinct and the digest keeps them out of filesystem paths.
        var key = $"{hostId.Length}:{hostId}{botId.Length}:{botId}{logicalChatId.Length}:{logicalChatId}";
        return Path.Combine(folder, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".json");
    }
}

internal sealed class RemoteBotGroupSessionState
{
    public string HostId { get; set; } = "";
    public string BotId { get; set; } = "";
    public string LogicalChatId { get; set; } = "";
    public string ActualChatId { get; set; } = "";
    public string GroupId { get; set; } = "";
    public string? ThreadId { get; set; }
    // Persist BEFORE sending. An interrupted RPC must never be retried as a new prompt after a restart.
    public HashSet<string> AttemptedOperations { get; set; } = new(StringComparer.Ordinal);

    public Dictionary<string, string> PendingDeviceReports { get; set; } = new(StringComparer.Ordinal);

    public HashSet<string> SettledDeviceOperations { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, HashSet<string>> KnownDeviceTasks { get; set; } = new(StringComparer.Ordinal);

    public void Validate(BotGroupRemoteTurn turn)
    {
        if (GroupId != turn.GroupId || ThreadId != turn.ThreadId)
        {
            throw new InvalidOperationException("This remote member session already belongs to a different group room.");
        }
        if (AttemptedOperations.Contains(turn.OperationId))
        {
            throw new InvalidOperationException("This remote group turn was already attempted. Inspect its member conversation; it will not be sent twice.");
        }
    }
}

[JsonSerializable(typeof(RemoteBotGroupSessionState))]
internal sealed partial class RemoteBotGroupStateJsonContext : JsonSerializerContext;
