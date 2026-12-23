using Octopus.App.Common.Mentions;
using Octopus.Core.Agents;

namespace Octopus.Mobile.Workspace;

/// <summary>One value the agent offers for a setting (a model, a permission mode, an effort).</summary>
public sealed record ConversationOption(string Id, string Label, string? Detail = null);

/// <summary>A setting only this agent has: a switch, or a list to choose from.</summary>
public sealed record ConversationCustomOption(
    string Id,
    string Name,
    string? Description,
    bool IsBoolean,
    bool BoolValue,
    string? SelectedValue,
    IReadOnlyList<ConversationOption> Choices);

/// <summary>One slash command or inline skill offered by the agent.</summary>
public sealed record ConversationSlashCommand(
    string Name,
    string Description = "",
    string? InputHint = null,
    bool IsSkill = false,
    string? Prefix = null)
{
    public string EffectivePrefix => string.IsNullOrEmpty(Prefix) ? "/" : Prefix;

    public string InsertToken => Name.StartsWith('/') || Name.StartsWith('$') ? Name : EffectivePrefix + Name;
}

/// <summary>What can be chosen for the next turn, with the current values. An empty list or a null switch is not offered.</summary>
public sealed record ConversationChoices
{
    public static ConversationChoices Empty { get; } = new();

    public IReadOnlyList<ConversationOption> Models { get; init; } = [];
    public string? Model { get; init; }
    public IReadOnlyList<ConversationOption> Modes { get; init; } = [];
    public string? Mode { get; init; }
    public IReadOnlyList<ConversationOption> Efforts { get; init; } = [];
    public string? Effort { get; init; }
    public IReadOnlyList<ConversationOption> Permissions { get; init; } = [];
    public string? Permission { get; init; }
    public bool? FastMode { get; init; }
    public bool? ThinkingEnabled { get; init; }
    public IReadOnlyList<ConversationCustomOption> CustomOptions { get; init; } = [];

    /// <summary>Slash commands with their prefix, as typed.</summary>
    public IReadOnlyList<string> Commands { get; init; } = [];

    /// <summary>Structured slash commands and inline skills with descriptions and prefixes.</summary>
    public IReadOnlyList<ConversationSlashCommand> SlashCommands { get; init; } = [];
    public string? PromptSuggestion { get; init; }
}

public sealed record ConversationQueuedPrompt(string Id, string Text, IReadOnlyList<string> Attachments);

public sealed record ConversationTask(
    string Id,
    string Title,
    string Status,
    string? ActiveForm = null,
    IReadOnlyList<string>? BlockedBy = null)
{
    public bool IsInProgress => Status == "in_progress";
    public bool IsCompleted => Status == "completed";
    public bool IsFailed => Status == "failed";
}

/// <summary>
/// Everything about a conversation besides its timeline. A new instance replaces the old one only when something in it
/// changed, so a view can compare references.
/// </summary>
public sealed record ConversationDetails
{
    public static ConversationDetails Empty { get; } = new();

    public ConversationChoices Choices { get; init; } = ConversationChoices.Empty;
    public IReadOnlyList<ConversationQueuedPrompt> Queue { get; init; } = [];

    /// <summary>May exceed <see cref="Queue"/>: older hosts send only the number.</summary>
    public int QueuedCount { get; init; }
    public IReadOnlyList<ConversationTask> Tasks { get; init; } = [];

    /// <summary>The host has entries older than the first one here.</summary>
    public bool HasEarlier { get; init; }
    public bool CanAttach { get; init; }
}

/// <summary>Category filter tabs in the mobile composer's <c>@</c> mention picker.</summary>
public enum MentionCategory
{
    All = 0,
    Devices = 1,
    Agents = 2,
    Sessions = 3,
    Files = 4,
    Skills = 5,
}

/// <summary>Additional mention target kinds surfaced by the mobile composer alongside host <see cref="CollabMentionKinds"/>.</summary>
public static class MobileMentionKinds
{
    /// <summary>An agent on another paired host connected to this phone (dispatched directly by mobile when not offered by the current host).</summary>
    public const string RemoteDeviceAgent = "remote-device-agent";

    /// <summary>An existing root GUI agent session on another paired host or project (dispatched directly by mobile).</summary>
    public const string RemoteSession = "remote-session";

    /// <summary>A file inside the active session's workspace (attaches directly to pending attachments).</summary>
    public const string File = "file";

    /// <summary>True when mobile dispatches the task directly over <see cref="IRemoteWorkspace"/> instead of sending it inside <c>AcpPromptMessage.Mentions</c>.</summary>
    public static bool IsDirectDispatch(string? kind) => kind is RemoteDeviceAgent or RemoteSession;

    /// <summary>True when the target travels in <c>AcpPromptMessage.Mentions</c> to the active conversation's host coordinator.</summary>
    public static bool IsHostCollab(string? kind) => CollabMentionKinds.IsCollab(kind);
}

/// <summary>A session, agent, device, workspace file, or skill a prompt can address with <c>@</c>.</summary>
/// <param name="Kind">One of <see cref="CollabMentionKinds"/>, <see cref="MobileMentionKinds"/>, or <c>skill</c>.</param>
/// <param name="TargetId">The session's id, agent's id, device/agent id, file path, or skill name.</param>
/// <param name="Name">The main display name of the target.</param>
/// <param name="Detail">A session's title or a file's relative path.</param>
/// <param name="AgentId">The agent behind it.</param>
/// <param name="Subtitle">A second line for the list.</param>
/// <param name="Aliases">Other names people type for it.</param>
public sealed record ConversationMentionTarget(
    string Kind,
    string TargetId,
    string Name,
    string? Detail = null,
    string? AgentId = null,
    string? Subtitle = null,
    IReadOnlyList<string>? Aliases = null,
    string? HostId = null,
    string? HostName = null,
    bool HostIsCloud = false,
    RemoteProject? TargetProject = null,
    RemoteSession? TargetSession = null,
    ConversationSlashCommand? SkillCommand = null,
    string? FileRemotePath = null)
{
    public bool IsSession => Kind is CollabMentionKinds.Session or MobileMentionKinds.RemoteSession;
    public bool IsRemoteSession => Kind == MobileMentionKinds.RemoteSession;
    public bool IsDeviceAgent => Kind is CollabMentionKinds.DeviceAgent or MobileMentionKinds.RemoteDeviceAgent;
    public bool IsDirectDispatch => MobileMentionKinds.IsDirectDispatch(Kind);
    public bool IsFile => Kind == MobileMentionKinds.File;
    public bool IsSkill => Kind == MentionText.SkillKind;

    public MentionCategory Category => Kind switch
    {
        CollabMentionKinds.DeviceAgent or MobileMentionKinds.RemoteDeviceAgent => MentionCategory.Devices,
        CollabMentionKinds.Agent => MentionCategory.Agents,
        CollabMentionKinds.Session or MobileMentionKinds.RemoteSession => MentionCategory.Sessions,
        MobileMentionKinds.File => MentionCategory.Files,
        MentionText.SkillKind => MentionCategory.Skills,
        _ => MentionCategory.All,
    };
}

/// <summary>Result of a direct cross-device task dispatch triggered by an inline <c>@</c> mention.</summary>
public sealed record ConversationDispatchedTask(
    RemoteSession Session,
    string HostName,
    string TargetLabel,
    bool CreatedNewSession);

/// <param name="Text">The token exactly as it stands in the message; the host ignores a mention it cannot find there.</param>
public sealed record ConversationMention(string Kind, string TargetId, string Text, string? AgentId = null);

/// <param name="Attachments">Paths on the host, as <see cref="IRemoteWorkspace.UploadConversationAttachmentAsync"/> returned them.</param>
/// <param name="Immediate">Interrupt the running turn instead of queueing behind it.</param>
/// <param name="Mentions">Whom the text addresses; the host brings them in.</param>
public sealed record ConversationMessage(
    string Text,
    IReadOnlyList<string>? Attachments = null,
    bool Immediate = false,
    IReadOnlyList<ConversationMention>? Mentions = null);

public enum ConversationBlockKind
{
    Markdown,
    Thought,
    Step,
    Plan,
    Image,
    Notice,
}

public sealed record ConversationPlanItem(string Content, string Status);

/// <summary>One part of an assistant turn, in the order it happened.</summary>
public sealed record ConversationBlock(
    string Id,
    ConversationBlockKind Kind,
    string Text = "",
    ConversationStep? Step = null,
    IReadOnlyList<ConversationPlanItem>? Plan = null,
    bool IsStreaming = false)
{
    /// <summary>Work the agent did on the way, as opposed to what it says.</summary>
    public bool IsWork => Kind is ConversationBlockKind.Thought or ConversationBlockKind.Step or ConversationBlockKind.Plan;
}
