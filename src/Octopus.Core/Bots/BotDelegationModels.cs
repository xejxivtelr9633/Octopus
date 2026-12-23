using System.Text.Json.Serialization;

namespace Octopus.Core.Bots;

/// <summary>Execution scope allowed or requested for a cross-host Bot task delegation.</summary>
public enum BotDelegationScope
{
    ReadOnly,
    Workspace,
    Custom,
}

/// <summary>Lifecycle state of a cross-host delegated Bot task.</summary>
public enum BotDelegationTaskStatus
{
    PendingAuthorization,
    Queued,
    Running,
    Completed,
    Failed,
    Rejected,
    Canceled,
}

/// <summary>Direction of a cross-host Bot delegation audit event.</summary>
public enum BotDelegationDirection
{
    Outbound,
    Inbound,
}

/// <summary>Immutable audit action recorded for cross-host Bot delegation events and grant changes.</summary>
public enum BotDelegationAuditAction
{
    Requested,
    Authorized,
    Rejected,
    Started,
    Completed,
    Failed,
    Canceled,
    ResultReturned,
    GrantCreated,
    GrantRevoked,
}

/// <summary>Reachability and authorization classification for a paired remote host Bot.</summary>
public enum RemoteBotDiscoveryStatus
{
    Authorized,
    Unauthorized,
    HostOffline,
    Unsupported,
}

/// <summary>
/// Explicit owner authorization rule permitting a source Bot to delegate tasks to a target Bot on another host.
/// Default policy is deny-all: delegation requires an active matching grant.
/// </summary>
public sealed class BotDelegationGrant
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary><c>"local"</c> or a paired device id.</summary>
    public string SourceHostId { get; set; } = "local";
    /// <summary>Specific source Bot id, or <c>"*"</c> only when explicitly granted by the owner.</summary>
    public string SourceBotId { get; set; } = "";
    public string TargetHostId { get; set; } = "";
    public string TargetBotId { get; set; } = "";
    public BotDelegationScope AllowedScope { get; set; } = BotDelegationScope.ReadOnly;
    public string? ScopeDescription { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? Note { get; set; }

    [JsonIgnore]
    public bool IsActive => IsActiveAt(DateTimeOffset.UtcNow);

    public bool IsActiveAt(DateTimeOffset now) =>
        RevokedAt is null && (ExpiresAt is null || ExpiresAt.Value > now);

    public bool AllowsScope(BotDelegationScope requestedScope) => (AllowedScope, requestedScope) switch
    {
        (BotDelegationScope.Workspace, BotDelegationScope.ReadOnly or BotDelegationScope.Workspace) => true,
        (BotDelegationScope.ReadOnly, BotDelegationScope.ReadOnly) => true,
        (BotDelegationScope.Custom, BotDelegationScope.Custom or BotDelegationScope.ReadOnly) => true,
        _ => false,
    };

    public bool Matches(
        string sourceHostId,
        string sourceBotId,
        string targetHostId,
        string targetBotId,
        BotDelegationScope requestedScope,
        DateTimeOffset now,
        string? localDeviceId = null)
    {
        if (!IsActiveAt(now) || !AllowsScope(requestedScope))
        {
            return false;
        }

        if (!MatchesSourceHost(SourceHostId, sourceHostId, localDeviceId))
        {
            return false;
        }

        if (!string.Equals(SourceBotId, "*", StringComparison.Ordinal)
            && !string.Equals(SourceBotId, sourceBotId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.Equals(TargetHostId, targetHostId, StringComparison.Ordinal))
        {
            return false;
        }

        return string.Equals(TargetBotId, "*", StringComparison.Ordinal)
            || string.Equals(TargetBotId, targetBotId, StringComparison.Ordinal);
    }

    private static bool MatchesSourceHost(string grantSourceHostId, string requestSourceHostId, string? localDeviceId)
    {
        if (string.Equals(grantSourceHostId, requestSourceHostId, StringComparison.Ordinal))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(localDeviceId))
        {
            if (string.Equals(grantSourceHostId, "local", StringComparison.OrdinalIgnoreCase)
                && string.Equals(requestSourceHostId, localDeviceId, StringComparison.Ordinal))
            {
                return true;
            }

            if (string.Equals(grantSourceHostId, localDeviceId, StringComparison.Ordinal)
                && string.Equals(requestSourceHostId, "local", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>Persisted state for a single cross-host delegated Bot task.</summary>
public sealed class BotDelegationTask
{
    public string TaskId { get; set; } = Guid.NewGuid().ToString("N");
    public string SourceHostId { get; set; } = "local";
    public string SourceBotId { get; set; } = "";
    public string SourceBotName { get; set; } = "";
    public string SourceChatId { get; set; } = "";
    public string TargetHostId { get; set; } = "";
    public string TargetHostName { get; set; } = "";
    public string TargetBotId { get; set; } = "";
    public string TargetBotName { get; set; } = "";
    public string? TargetChatId { get; set; }
    public string? Title { get; set; }
    public string Prompt { get; set; } = "";
    public BotDelegationScope Scope { get; set; } = BotDelegationScope.ReadOnly;
    public string? ScopeDescription { get; set; }
    public BotDelegationTaskStatus Status { get; set; } = BotDelegationTaskStatus.PendingAuthorization;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? RedactedReport { get; set; }
    public string? Error { get; set; }
    public bool AutoReturnDelivered { get; set; }
    public string? GrantId { get; set; }
}

/// <summary>Immutable audit trail record persisted on the local host for cross-host delegation activity.</summary>
public sealed record BotDelegationAuditEntry(
    string Id,
    DateTimeOffset Timestamp,
    BotDelegationDirection Direction,
    string TaskId,
    string SourceHostId,
    string SourceBotId,
    string TargetHostId,
    string TargetBotId,
    BotDelegationScope Scope,
    BotDelegationAuditAction Action,
    string? Detail = null);

/// <summary>One entry returned by bidirectional remote Bot discovery.</summary>
public sealed record RemoteBotDiscoveryItem(
    string HostId,
    string HostName,
    bool IsCloud,
    string? BotId,
    string? BotName,
    string? AgentId,
    RemoteBotDiscoveryStatus Status,
    string? Reason = null);

/// <summary>Persisted document stored in <c>bot-delegations.json</c> under the Octopus data directory.</summary>
public sealed class BotDelegationsDocument
{
    public int Version { get; set; } = 1;
    public List<BotDelegationGrant> Grants { get; set; } = [];
    public List<BotDelegationTask> Tasks { get; set; } = [];
    public List<BotDelegationAuditEntry> Audit { get; set; } = [];
}
