using System.Text.Json;
using System.Text.Json.Serialization;

namespace Octopus.Core.Bots.Channels;

public static class ChannelPermissions
{
    public const string ReadOnly = "read_only";
    public const string Ask = "ask";
    public const string Auto = "auto";

    public static string Normalize(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "read_only" or "readonly" or "plan" => ReadOnly,
            "auto" or "full" => Auto,
            _ => Ask,
        };
}

public static class ChannelGroupPolicies
{
    public const string Mention = "mention";
    public const string All = "all";
    public const string Off = "off";

    public static string Normalize(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "all" => All,
            "off" or "none" or "disabled" => Off,
            _ => Mention,
        };
}

public static class ChannelThreadScopes
{
    public const string PerThread = "per_thread";
    public const string PerGroup = "per_group";

    public static string Normalize(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "per_group" or "group" => PerGroup,
            _ => PerThread,
        };
}

public static class ChannelStreamModes
{
    public const string Auto = "auto";
    public const string Native = "native";
    public const string Draft = "draft";
    public const string Edit = "edit";
    public const string Blocks = "blocks";
    public const string Final = "final";

    public static string Normalize(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            Native => Native,
            Draft => Draft,
            Edit => Edit,
            Blocks => Blocks,
            Final => Final,
            _ => Auto,
        };
}

public static class ChannelProgressModes
{
    public const string Quiet = "quiet";
    public const string Status = "status";
    public const string Verbose = "verbose";

    public static string Normalize(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            Quiet => Quiet,
            Verbose => Verbose,
            _ => Status,
        };
}

public static class ChannelTextFormats
{
    public const string Plain = "plain";
    public const string Markdown = "markdown";
    public const string TelegramHtml = "telegram-html";
    public const string LarkMd = "lark-md";
    public const string DingTalkMd = "dingtalk-md";
    public const string WeComMd = "wecom-md";
    public const string SlackMrkdwn = "slack-mrkdwn";
    public const string Custom = "custom";

    public static string Normalize(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            Plain => Plain,
            TelegramHtml => TelegramHtml,
            LarkMd => LarkMd,
            DingTalkMd => DingTalkMd,
            WeComMd => WeComMd,
            SlackMrkdwn => SlackMrkdwn,
            Custom => Custom,
            _ => Markdown,
        };
}

public static class ChannelProactiveModes
{
    public const string Any = "any";
    public const string Window = "window";
    public const string ReplyOnly = "reply-only";
}

public static class ChannelDeliveryReceipts
{
    public const string Confirmed = "confirmed";
    public const string BestEffort = "best-effort";
}

public static class ChannelConnectionStates
{
    public const string Offline = "offline";
    public const string Connecting = "connecting";
    public const string Online = "online";
    public const string NeedsLogin = "needs_login";
    public const string Conflict = "conflict";
    public const string Error = "error";
    public const string Paused = "paused";
    public const string DeviceOffline = "device_offline";
}

/// <summary>An external messaging channel bound to a Bot (e.g. a Telegram bot or Feishu app).</summary>
public sealed class BotChannelBinding
{
    public static string NewId() => "ch_" + Guid.NewGuid().ToString("N")[..8];

    public string Id { get; set; } = NewId();
    /// <summary>Provider identifier in <c>&lt;pluginId&gt;/&lt;channelId&gt;</c> format.</summary>
    public string ProviderId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    /// <summary>Platform account identifier (e.g. bot username or Feishu app_id).</summary>
    public string? AccountId { get; set; }
    public bool Enabled { get; set; } = true;
    public ChannelAccess Access { get; set; } = new();
    public ChannelRouting Routing { get; set; } = new();
    public ChannelDelivery Delivery { get; set; } = new();
    /// <summary>Permission policy for channel-initiated turns: <c>read_only</c>, <c>ask</c>, or <c>auto</c>.</summary>
    public string Permission { get; set; } = ChannelPermissions.Ask;
    public Dictionary<string, JsonElement> Settings { get; set; } = new(StringComparer.Ordinal);
    public int DailyTurnLimit { get; set; } = 200;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>Optional cached capabilities refined by the plugin after login.</summary>
    public ChannelCapabilities? RefinedCapabilities { get; set; }
    /// <summary>Optional Bot Group id: when set, inbound channel messages route into that group room (supporting @member routing) instead of a single Bot chat.</summary>
    public string? TargetGroupId { get; set; }
    /// <summary>Opt-in webhook ingress toggle (default false per zero-knowledge relay policy).</summary>
    public bool WebhookEnabled { get; set; }
}

/// <summary>An identified external user on a messaging platform.</summary>
public sealed class ChannelIdentity
{
    public string Id { get; set; } = "";
    public string? Name { get; set; }
    public string? Handle { get; set; }
    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.UtcNow;

    [JsonIgnore]
    public string DisplayLabel =>
        !string.IsNullOrWhiteSpace(Name) ? Name!
        : !string.IsNullOrWhiteSpace(Handle) ? Handle!
        : Id;
}

/// <summary>A pending DM pairing request awaiting owner approval or code entry.</summary>
public sealed class ChannelPendingRequest
{
    public string Code { get; set; } = "";
    public ChannelIdentity Sender { get; set; } = new();
    public string? ConversationKey { get; set; }
    public string? SampleMessage { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; } = DateTimeOffset.UtcNow.AddHours(1);
}

/// <summary>Access control lists and group behavior for a channel binding.</summary>
public sealed class ChannelAccess
{
    public const int MaxPendingRequests = 3;

    public List<ChannelIdentity> Owners { get; set; } = [];
    public List<ChannelIdentity> Allowed { get; set; } = [];
    public List<string> AllowedGroups { get; set; } = [];
    /// <summary>Group handling policy: <c>mention</c>, <c>all</c>, or <c>off</c>.</summary>
    public string GroupPolicy { get; set; } = ChannelGroupPolicies.Mention;
    public List<ChannelPendingRequest> PendingRequests { get; set; } = [];

    public bool IsOwner(string? senderId) =>
        !string.IsNullOrWhiteSpace(senderId)
        && Owners.Any(o => string.Equals(o.Id, senderId.Trim(), StringComparison.Ordinal));

    public bool IsAllowed(string? senderId) =>
        IsOwner(senderId)
        || (!string.IsNullOrWhiteSpace(senderId)
            && Allowed.Any(a => string.Equals(a.Id, senderId.Trim(), StringComparison.Ordinal)));

    public bool IsGroupAllowed(string? groupKey) =>
        AllowedGroups.Count == 0
        || (!string.IsNullOrWhiteSpace(groupKey)
            && AllowedGroups.Any(g => string.Equals(g, groupKey.Trim(), StringComparison.Ordinal)));
}

/// <summary>Conversation-to-chat routing rules for a channel binding.</summary>
public sealed class ChannelRouting
{
    public bool OwnerDmToHome { get; set; } = true;
    public string ThreadScope { get; set; } = ChannelThreadScopes.PerThread;
    public int OfflineCatchUpHours { get; set; } = 2;
}

/// <summary>Outbound delivery, streaming, and progress configuration for a channel binding.</summary>
public sealed class ChannelDelivery
{
    public string StreamMode { get; set; } = ChannelStreamModes.Auto;
    public string GroupStreamMode { get; set; } = ChannelStreamModes.Auto;
    public string Progress { get; set; } = ChannelProgressModes.Status;
    public bool LongReplyAsFile { get; set; } = true;
    public bool AckReaction { get; set; } = true;
    public int MergeWindowMs { get; set; } = 1500;
    public bool SyncDesktopReplies { get; set; }
}

/// <summary>Declared capabilities of a channel provider (from plugin manifest or post-login refinement).</summary>
public sealed class ChannelCapabilities
{
    public List<string> Conversations { get; set; } = ["dm", "group"];
    public string Ingress { get; set; } = "poll";
    public ChannelTextCapabilities Text { get; set; } = new();
    public ChannelStreamingCapabilities Streaming { get; set; } = new();
    public string DeliveryReceipts { get; set; } = ChannelDeliveryReceipts.Confirmed;
    public int AckDeadlineMs { get; set; } = 3000;
    public bool Typing { get; set; }
    public bool Edit { get; set; }
    public bool Delete { get; set; }
    public bool ReplyTo { get; set; }
    public bool Reactions { get; set; }
    public ChannelButtonCapabilities Buttons { get; set; } = new();
    public ChannelMediaCapabilities Media { get; set; } = new();
    public string Voice { get; set; } = "none";
    public bool Mentions { get; set; }
    public string Proactive { get; set; } = ChannelProactiveModes.Any;
    public int ReplyWindowSec { get; set; }

    public ChannelCapabilities Clone() => new()
    {
        Conversations = [.. Conversations],
        Ingress = Ingress,
        Text = new ChannelTextCapabilities { Format = Text.Format, MaxLength = Text.MaxLength },
        Streaming = new ChannelStreamingCapabilities
        {
            Mode = Streaming.Mode,
            Update = Streaming.Update,
            MinIntervalMs = Streaming.MinIntervalMs,
            GroupMinIntervalMs = Streaming.GroupMinIntervalMs,
            MaxUpdates = Streaming.MaxUpdates,
            MaxDurationSec = Streaming.MaxDurationSec,
            IdleExpireSec = Streaming.IdleExpireSec,
        },
        DeliveryReceipts = DeliveryReceipts,
        AckDeadlineMs = AckDeadlineMs,
        Typing = Typing,
        Edit = Edit,
        Delete = Delete,
        ReplyTo = ReplyTo,
        Reactions = Reactions,
        Buttons = new ChannelButtonCapabilities { Callback = Buttons.Callback, MaxPerRow = Buttons.MaxPerRow },
        Media = new ChannelMediaCapabilities
        {
            Inbound = [.. Media.Inbound],
            Outbound = [.. Media.Outbound],
            MaxUploadBytes = Media.MaxUploadBytes,
            MaxDownloadBytes = Media.MaxDownloadBytes,
        },
        Voice = Voice,
        Mentions = Mentions,
        Proactive = Proactive,
        ReplyWindowSec = ReplyWindowSec,
    };
}

public sealed class ChannelTextCapabilities
{
    public string Format { get; set; } = ChannelTextFormats.Markdown;
    public int MaxLength { get; set; } = 4096;
}

public sealed class ChannelStreamingCapabilities
{
    /// <summary><c>native</c>, <c>draft</c>, <c>edit</c>, or <c>none</c>.</summary>
    public string Mode { get; set; } = "none";
    /// <summary><c>full</c> or <c>delta</c>.</summary>
    public string Update { get; set; } = "full";
    public int MinIntervalMs { get; set; } = 1000;
    public int GroupMinIntervalMs { get; set; } = 3000;
    public int MaxUpdates { get; set; } = 200;
    public int MaxDurationSec { get; set; } = 540;
    public int IdleExpireSec { get; set; }
}

public sealed class ChannelButtonCapabilities
{
    public bool Callback { get; set; }
    public int MaxPerRow { get; set; } = 3;
}

public sealed class ChannelMediaCapabilities
{
    public List<string> Inbound { get; set; } = [];
    public List<string> Outbound { get; set; } = [];
    public long MaxUploadBytes { get; set; }
    public long MaxDownloadBytes { get; set; }

    public bool SupportsOutboundFiles =>
        Outbound.Any(m => string.Equals(m, "file", StringComparison.OrdinalIgnoreCase));

    public bool SupportsOutboundImages =>
        Outbound.Any(m => string.Equals(m, "image", StringComparison.OrdinalIgnoreCase));
}

/// <summary>Persisted per-channel runtime state stored in <c>&lt;DataDirectory&gt;/bot-channels/&lt;bindingId&gt;.json</c>.</summary>
public sealed class BotChannelStateDocument
{
    public int Version { get; set; } = 1;
    public string BindingId { get; set; } = "";
    public List<ChannelConversation> Conversations { get; set; } = [];
    public List<ChannelDedupEntry> DedupEntries { get; set; } = [];
    public List<ChannelPendingOutbound> PendingOutbound { get; set; } = [];
    public Dictionary<string, JsonElement> PluginState { get; set; } = new(StringComparer.Ordinal);
    public List<ChannelAuditEntry> AuditLog { get; set; } = [];
    public string? DailyTurnDate { get; set; }
    public int DailyTurnCount { get; set; }

    public BotChannelStateDocument Copy() => new()
    {
        Version = Version,
        BindingId = BindingId,
        Conversations = Conversations.ConvertAll(c => c.Copy()),
        DedupEntries = DedupEntries.ConvertAll(d => new ChannelDedupEntry { Id = d.Id, SeenAt = d.SeenAt }),
        PendingOutbound = PendingOutbound.ConvertAll(p => p.Copy()),
        PluginState = new Dictionary<string, JsonElement>(PluginState, StringComparer.Ordinal),
        AuditLog = AuditLog.ConvertAll(a => a.Copy()),
        DailyTurnDate = DailyTurnDate,
        DailyTurnCount = DailyTurnCount,
    };
}

/// <summary>Mapping between an external conversation key and a Bot chat session.</summary>
public sealed class ChannelConversation
{
    public string Key { get; set; } = "";
    /// <summary><c>dm</c>, <c>group</c>, or <c>thread</c>.</summary>
    public string Type { get; set; } = "dm";
    public string Title { get; set; } = "";
    public string ChatId { get; set; } = "";
    public DateTimeOffset LastInboundAt { get; set; } = DateTimeOffset.UtcNow;

    public ChannelConversation Copy() => (ChannelConversation)MemberwiseClone();
}

/// <summary>Seen inbound message id for 24-hour / 5000-entry deduplication.</summary>
public sealed class ChannelDedupEntry
{
    public string Id { get; set; } = "";
    public DateTimeOffset SeenAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A final outbound message persisted immediately before delivery so restarts can resume it.</summary>
public sealed class ChannelPendingOutbound
{
    public string OperationId { get; set; } = "";
    public string ConversationKey { get; set; } = "";
    public string? ReplyToMessageId { get; set; }
    public string Text { get; set; } = "";
    public string? FilePath { get; set; }
    public string? FileCaption { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public int Attempts { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset? NextRetryAt { get; set; }
    public bool FailedPermanently { get; set; }

    public ChannelPendingOutbound Copy() => (ChannelPendingOutbound)MemberwiseClone();
}

/// <summary>Bounded per-channel audit log entry (500 entries max, message excerpt capped at 80 chars).</summary>
public sealed class ChannelAuditEntry
{
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
    public string Kind { get; set; } = "";
    public string Summary { get; set; } = "";
    public string? ConversationKey { get; set; }
    public string? SenderId { get; set; }
    public bool IsError { get; set; }

    public ChannelAuditEntry Copy() => (ChannelAuditEntry)MemberwiseClone();
}

/// <summary>Non-secret channel metadata included in shareable Bot snapshots (never contains credentials).</summary>
public sealed class BotShareChannelDto
{
    public string ProviderId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Permission { get; set; } = ChannelPermissions.Ask;
    public string GroupPolicy { get; set; } = ChannelGroupPolicies.Mention;
}
