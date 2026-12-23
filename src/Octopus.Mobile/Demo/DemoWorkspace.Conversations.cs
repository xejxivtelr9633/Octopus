using Octopus.Core.Agents;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;

namespace Octopus.Mobile.Demo;

// Choices, queue, history and attachments of the demo conversations, held in memory.
public sealed partial class DemoWorkspace
{
    private readonly Dictionary<string, ConversationDetails> _conversationDetails = new(StringComparer.Ordinal);

    private static readonly ConversationDetails DefaultDetails = new()
    {
        CanAttach = true,
        Choices = new ConversationChoices
        {
            Models = [new("opus", "Opus"), new("sonnet", "Sonnet"), new("haiku", "Haiku")],
            Model = "opus",
            Efforts = [new("low", "Low"), new("medium", "Medium"), new("high", "High")],
            Effort = "medium",
            Modes = [new("default", "Ask"), new("acceptEdits", "Accept edits"), new("plan", "Plan")],
            Mode = "default",
            Commands = ["/plan", "/compact", "/review", "/test", "/diff"],
            SlashCommands =
            [
                new("plan", "Switch to plan mode"),
                new("compact", "Compact conversation context"),
                new("review", "Review current diff"),
                new("test", "Run project test suite"),
                new("diff", "Inspect git diff"),
                new("tdd", "Run test-driven workflow", IsSkill: true, Prefix: "$"),
            ],
        },
    };

    internal List<ConversationMessage> SentMessages { get; } = [];
    internal List<(string Name, byte[] Data)> Uploads { get; } = [];
    internal Dictionary<string, List<ConversationEntry>> EarlierEntries { get; } = new(StringComparer.Ordinal);

    /// <summary>Makes the next send or upload fail once, as a dropped connection does.</summary>
    internal Exception? NextConversationError { get; set; }

    public ConversationDetails GetConversationDetails(RemoteSession session) =>
        _conversationDetails.GetValueOrDefault(session.Id, DefaultDetails);

    internal void SetConversationDetails(RemoteSession session, ConversationDetails details)
    {
        _conversationDetails[session.Id] = details;
        Changed?.Invoke();
    }

    public async Task<ConversationEntry> SendConversationMessageAsync(
        RemoteSession session,
        ConversationMessage message,
        CancellationToken cancellationToken = default)
    {
        ThrowPendingError();
        SentMessages.Add(message);
        var reply = await SendConversationMessageAsync(session, message.Text, cancellationToken).ConfigureAwait(false);
        if (message.Attachments is { Count: > 0 } && _conversations.TryGetValue(session.Id, out var list))
        {
            var index = list.FindLastIndex(static e => e.IsUser);
            list[index] = list[index] with { Attachments = message.Attachments };
            Changed?.Invoke();
        }

        return reply;
    }

    public Task SetConversationOptionAsync(
        RemoteSession session,
        string kind,
        string value,
        string? configId = null,
        CancellationToken cancellationToken = default)
    {
        var details = GetConversationDetails(session);
        var choices = details.Choices;
        SetConversationDetails(session, details with
        {
            Choices = kind switch
            {
                AcpOptionKinds.Model => choices with { Model = value },
                AcpOptionKinds.Mode => choices with { Mode = value },
                AcpOptionKinds.Permission => choices with { Permission = value },
                AcpOptionKinds.Effort => choices with { Effort = value },
                AcpOptionKinds.Fast => choices with { FastMode = value == "true" },
                AcpOptionKinds.Thinking => choices with { ThinkingEnabled = value == "true" },
                _ => choices,
            },
        });
        return Task.CompletedTask;
    }

    public Task ManageConversationQueueAsync(
        RemoteSession session,
        string action,
        string? promptId = null,
        CancellationToken cancellationToken = default)
    {
        var details = GetConversationDetails(session);
        var queue = details.Queue.ToList();
        var index = queue.FindIndex(q => q.Id == promptId);
        if (action == AcpQueueActions.Clear)
        {
            queue.Clear();
        }
        else if (index >= 0)
        {
            var item = queue[index];
            queue.RemoveAt(index);
            if (action == AcpQueueActions.MoveUp) queue.Insert(Math.Max(0, index - 1), item);
            else if (action == AcpQueueActions.MoveDown) queue.Insert(Math.Min(queue.Count, index + 1), item);
        }

        SetConversationDetails(session, details with { Queue = queue, QueuedCount = queue.Count });
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ConversationMentionTarget>> ListMentionTargetsAsync(RemoteSession session, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ConversationMentionTarget>>(
        [
            .. session.Project.Host.Agents.Select(static a => new ConversationMentionTarget(CollabMentionKinds.Agent, a.Id, a.Name, AgentId: a.Id)),
            .. session.Project.Sessions
                .Where(s => s.Id != session.Id && s.Kind == SessionKind.Agent)
                .Select(static s => new ConversationMentionTarget(CollabMentionKinds.Session, s.Id, s.AgentId ?? "Agent", s.Title, s.AgentId)),
        ]);

    public Task<bool> LoadEarlierConversationEntriesAsync(RemoteSession session, CancellationToken cancellationToken = default)
    {
        if (!EarlierEntries.Remove(session.Id, out var earlier) || !_conversations.TryGetValue(session.Id, out var list)) return Task.FromResult(false);
        list.InsertRange(0, earlier);
        SetConversationDetails(session, GetConversationDetails(session) with { HasEarlier = false });
        return Task.FromResult(true);
    }

    public Task<string> UploadConversationAttachmentAsync(
        RemoteSession session,
        string name,
        byte[] data,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ThrowPendingError();
        Uploads.Add((name, data));
        progress?.Report(1);
        return Task.FromResult($"/tmp/octopus/{name}");
    }

    private void ThrowPendingError()
    {
        if (NextConversationError is not { } error) return;
        NextConversationError = null;
        throw error;
    }
}
