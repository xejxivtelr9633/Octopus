using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using Octopus.App.Remote;
using Octopus.Core.Bots;
using Octopus.Core.Bots.Channels;
using Octopus.Platform;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;
using Octopus.Runtime;

namespace Octopus.App.Bots.Remote;

/// <summary>Snapshot of a paired remote host used during cross-host Bot discovery and delegation.</summary>
public sealed record CrossHostPeerInfo(
    string HostId,
    string HostName,
    bool IsCloud,
    bool IsConnected);

/// <summary>Transport seam over paired <see cref="RemoteHostClient"/> connections.</summary>
public interface ICrossHostBotPeer
{
    bool SupportsExecution { get; }
    Task Completion { get; }
    event Action<AcpUpdateMessage>? Updated;
    Task<IReadOnlyList<BotMessage>> ListBotsAsync(CancellationToken ct);
    Task<IReadOnlyList<AgentMessage>> ListAgentsAsync(CancellationToken ct);
    Task<BotChatMessage> CreateChatAsync(string botId, string title, CancellationToken ct);
    Task<BotChatMessage> OpenChatAsync(string botId, string chatId, CancellationToken ct);
    Task<AcpSnapshotMessage> AttachAsync(string chatId, CancellationToken ct);
    Task PromptAsync(string chatId, string text, CancellationToken ct);
    Task CancelAsync(string chatId, CancellationToken ct);
}

/// <summary>Enumerates paired remote/Cloud hosts and opens paired RPC peers for cross-host Bot delegation.</summary>
public interface ICrossHostBotTransport
{
    string? LocalDeviceId { get; }
    IReadOnlyList<CrossHostPeerInfo> ListPairedHosts();
    Task<ICrossHostBotPeer?> TryConnectAsync(string hostId, CancellationToken ct);
}

/// <summary>Structured request to delegate a task from a local Bot chat to a remote/Cloud Bot.</summary>
public sealed record CrossHostBotDelegationRequest(
    string SourceBotId,
    string SourceBotName,
    string SourceChatId,
    string TargetHostId,
    string TargetBotId,
    string Prompt,
    BotDelegationScope Scope = BotDelegationScope.ReadOnly,
    string? ScopeDescription = null,
    string? Title = null);

/// <summary>Outcome of initiating a cross-host Bot delegation.</summary>
public sealed record CrossHostBotDelegationResult(
    bool Accepted,
    string? ErrorCode,
    string? ErrorMessage,
    BotDelegationTask? Task);

/// <summary>
/// Manages cross-host Bot discovery, explicit default-deny owner authorization grants, task delegation over
/// existing paired <see cref="RemoteHostClient"/> RPCs, secret redaction, automatic report return to the
/// originating Bot chat, and immutable audit logging.
/// </summary>
public sealed class CrossHostBotDelegationService : IDisposable
{
    public const string LocalHostAlias = "local";

    public const string ErrorUnauthorized = "unauthorized";
    public const string ErrorHostOffline = "host_offline";
    public const string ErrorUnsupported = "unsupported";
    public const string ErrorTargetNotFound = "target_not_found";
    public const string ErrorTargetPaused = "target_paused";
    public const string ErrorInvalidRequest = "invalid_request";

    private readonly BotDelegationStore _store;
    private readonly ICrossHostBotTransport _transport;
    private readonly Func<BotDelegationTask, CancellationToken, Task<bool>> _autoReturn;
    private readonly TimeProvider _time;
    private readonly TimeSpan _turnTimeout;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _connectTimeout;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentDictionary<string, ActiveRun> _activeRuns = new(StringComparer.Ordinal);
    private int _disposed;

    public CrossHostBotDelegationService(
        RemoteClientRuntime remoteClient,
        IAppPaths paths,
        IBotService? bots = null,
        Func<IRuntimeSessionHost?>? sessionHost = null,
        TimeProvider? time = null)
        : this(
            new BotDelegationStore(paths, time),
            new RemoteClientCrossHostBotTransport(remoteClient),
            bots is null ? null : (task, ct) => DeliverAutoReturnAsync(bots, sessionHost, task, ct),
            time)
    {
    }

    public CrossHostBotDelegationService(
        BotDelegationStore store,
        ICrossHostBotTransport transport,
        Func<BotDelegationTask, CancellationToken, Task<bool>>? autoReturn = null,
        TimeProvider? time = null,
        TimeSpan? turnTimeout = null,
        TimeSpan? pollInterval = null,
        TimeSpan? connectTimeout = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _autoReturn = autoReturn ?? (static (_, _) => Task.FromResult(false));
        _time = time ?? TimeProvider.System;
        _turnTimeout = turnTimeout ?? TimeSpan.FromMinutes(30);
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(5);
        _connectTimeout = connectTimeout ?? TimeSpan.FromSeconds(5);
        _store.Changed += OnStoreChanged;
    }

    public event EventHandler? Changed;

    public BotDelegationStore Store => _store;

    public IReadOnlyList<CrossHostPeerInfo> ListPairedHosts() => _transport.ListPairedHosts();

    public IReadOnlyList<BotDelegationGrant> ListGrants(bool includeInactive = false) =>
        _store.ListGrants(includeInactive);

    public IReadOnlyList<BotDelegationTask> ListTasks(string? sourceBotId = null, int limit = 50) =>
        _store.ListTasks(sourceBotId, limit);

    public BotDelegationTask? GetTask(string taskId) => _store.GetTask(taskId);

    public IReadOnlyList<BotDelegationAuditEntry> ListAudit(string? taskId = null, int limit = 100) =>
        _store.ListAudit(taskId, limit);

    public BotDelegationGrant GrantAuthorization(
        string sourceHostId,
        string sourceBotId,
        string targetHostId,
        string targetBotId,
        BotDelegationScope allowedScope,
        DateTimeOffset? expiresAt = null,
        string? scopeDescription = null,
        string? note = null)
    {
        if (string.IsNullOrWhiteSpace(sourceHostId)) throw new ArgumentException("sourceHostId is required.", nameof(sourceHostId));
        if (string.IsNullOrWhiteSpace(sourceBotId)) throw new ArgumentException("sourceBotId is required.", nameof(sourceBotId));
        if (string.IsNullOrWhiteSpace(targetHostId)) throw new ArgumentException("targetHostId is required.", nameof(targetHostId));
        if (string.IsNullOrWhiteSpace(targetBotId)) throw new ArgumentException("targetBotId is required.", nameof(targetBotId));

        var now = _time.GetUtcNow();
        var grant = new BotDelegationGrant
        {
            Id = Guid.NewGuid().ToString("N"),
            SourceHostId = sourceHostId.Trim(),
            SourceBotId = sourceBotId.Trim(),
            TargetHostId = targetHostId.Trim(),
            TargetBotId = targetBotId.Trim(),
            AllowedScope = allowedScope,
            ScopeDescription = string.IsNullOrWhiteSpace(scopeDescription) ? null : scopeDescription.Trim(),
            CreatedAt = now,
            ExpiresAt = expiresAt,
            Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
        };

        var saved = _store.AddGrant(grant);
        AppendAudit(
            direction: BotDelegationDirection.Outbound,
            taskId: saved.Id,
            sourceHostId: saved.SourceHostId,
            sourceBotId: saved.SourceBotId,
            targetHostId: saved.TargetHostId,
            targetBotId: saved.TargetBotId,
            scope: saved.AllowedScope,
            action: BotDelegationAuditAction.GrantCreated,
            detail: saved.Note ?? $"Grant created for {saved.AllowedScope}.");
        return saved;
    }

    public bool RevokeAuthorization(string grantId, string? reason = null)
    {
        var revoked = _store.RevokeGrant(grantId);
        if (revoked is null)
        {
            return false;
        }

        AppendAudit(
            direction: BotDelegationDirection.Outbound,
            taskId: revoked.Id,
            sourceHostId: revoked.SourceHostId,
            sourceBotId: revoked.SourceBotId,
            targetHostId: revoked.TargetHostId,
            targetBotId: revoked.TargetBotId,
            scope: revoked.AllowedScope,
            action: BotDelegationAuditAction.GrantRevoked,
            detail: string.IsNullOrWhiteSpace(reason) ? "Owner revoked grant." : reason.Trim());
        return true;
    }

    public async Task<IReadOnlyList<RemoteBotDiscoveryItem>> DiscoverAsync(
        string sourceBotId,
        CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();
        var hosts = _transport.ListPairedHosts();
        var results = new List<RemoteBotDiscoveryItem>();

        foreach (var host in hosts)
        {
            ct.ThrowIfCancellationRequested();
            if (!host.IsConnected)
            {
                results.Add(new RemoteBotDiscoveryItem(
                    host.HostId,
                    host.HostName,
                    host.IsCloud,
                    BotId: null,
                    BotName: null,
                    AgentId: null,
                    Status: RemoteBotDiscoveryStatus.HostOffline,
                    Reason: "Host is paired but currently offline."));
                continue;
            }

            ICrossHostBotPeer? peer;
            try
            {
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(_connectTimeout);
                peer = await _transport.TryConnectAsync(host.HostId, connectCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                results.Add(new RemoteBotDiscoveryItem(
                    host.HostId,
                    host.HostName,
                    host.IsCloud,
                    BotId: null,
                    BotName: null,
                    AgentId: null,
                    Status: RemoteBotDiscoveryStatus.HostOffline,
                    Reason: $"Unable to reach host: {ex.Message}"));
                continue;
            }

            if (peer is null)
            {
                results.Add(new RemoteBotDiscoveryItem(
                    host.HostId,
                    host.HostName,
                    host.IsCloud,
                    BotId: null,
                    BotName: null,
                    AgentId: null,
                    Status: RemoteBotDiscoveryStatus.HostOffline,
                    Reason: "Host is unreachable."));
                continue;
            }

            if (!peer.SupportsExecution)
            {
                results.Add(new RemoteBotDiscoveryItem(
                    host.HostId,
                    host.HostName,
                    host.IsCloud,
                    BotId: null,
                    BotName: null,
                    AgentId: null,
                    Status: RemoteBotDiscoveryStatus.Unsupported,
                    Reason: "Host does not advertise Bots and ACP GUI support."));
                continue;
            }

            IReadOnlyList<BotMessage> bots;
            IReadOnlyList<AgentMessage> agents;
            try
            {
                using var listCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                listCts.CancelAfter(_connectTimeout);
                var botsTask = peer.ListBotsAsync(listCts.Token);
                var agentsTask = peer.ListAgentsAsync(listCts.Token);
                await Task.WhenAll(botsTask, agentsTask).ConfigureAwait(false);
                bots = botsTask.Result;
                agents = agentsTask.Result;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                results.Add(new RemoteBotDiscoveryItem(
                    host.HostId,
                    host.HostName,
                    host.IsCloud,
                    BotId: null,
                    BotName: null,
                    AgentId: null,
                    Status: RemoteBotDiscoveryStatus.HostOffline,
                    Reason: $"Failed to query remote Bots: {ex.Message}"));
                continue;
            }

            foreach (var bot in bots)
            {
                var agentSupported = agents.Count == 0
                    || agents.Any(a => string.Equals(a.Id, bot.AgentId, StringComparison.Ordinal)
                        && a.SupportsAcp
                        && string.Equals(a.DefaultSurface, ItemSurfaces.Gui, StringComparison.Ordinal));
                if (!agentSupported)
                {
                    results.Add(new RemoteBotDiscoveryItem(
                        host.HostId,
                        host.HostName,
                        host.IsCloud,
                        bot.Id,
                        bot.Name,
                        bot.AgentId,
                        RemoteBotDiscoveryStatus.Unsupported,
                        "Target Bot agent does not support ACP GUI execution."));
                    continue;
                }

                var grant = _store.FindMatchingGrant(
                    LocalHostAlias,
                    sourceBotId,
                    host.HostId,
                    bot.Id,
                    BotDelegationScope.ReadOnly,
                    now,
                    _transport.LocalDeviceId);

                results.Add(grant is not null
                    ? new RemoteBotDiscoveryItem(
                        host.HostId,
                        host.HostName,
                        host.IsCloud,
                        bot.Id,
                        bot.Name,
                        bot.AgentId,
                        RemoteBotDiscoveryStatus.Authorized,
                        $"Authorized ({grant.AllowedScope}).")
                    : new RemoteBotDiscoveryItem(
                        host.HostId,
                        host.HostName,
                        host.IsCloud,
                        bot.Id,
                        bot.Name,
                        bot.AgentId,
                        RemoteBotDiscoveryStatus.Unauthorized,
                        "No active owner delegation grant."));
            }
        }

        return results;
    }

    public async Task<CrossHostBotDelegationResult> DelegateAsync(
        CrossHostBotDelegationRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (string.IsNullOrWhiteSpace(request.SourceBotId)
            || string.IsNullOrWhiteSpace(request.SourceChatId)
            || string.IsNullOrWhiteSpace(request.TargetHostId)
            || string.IsNullOrWhiteSpace(request.TargetBotId)
            || string.IsNullOrWhiteSpace(request.Prompt))
        {
            return new CrossHostBotDelegationResult(false, ErrorInvalidRequest, "source_bot_id, source_chat_id, target_host_id, target_bot_id, and prompt are required.", null);
        }

        var now = _time.GetUtcNow();
        var taskId = $"del-{Guid.NewGuid().ToString("N")[..12]}";
        var sourceHostId = LocalHostAlias;
        var host = ResolvePairedHost(request.TargetHostId);
        var task = new BotDelegationTask
        {
            TaskId = taskId,
            SourceHostId = sourceHostId,
            SourceBotId = request.SourceBotId.Trim(),
            SourceBotName = string.IsNullOrWhiteSpace(request.SourceBotName) ? request.SourceBotId.Trim() : request.SourceBotName.Trim(),
            SourceChatId = request.SourceChatId.Trim(),
            TargetHostId = host?.HostId ?? request.TargetHostId.Trim(),
            TargetHostName = host?.HostName ?? request.TargetHostId.Trim(),
            TargetBotId = request.TargetBotId.Trim(),
            TargetBotName = request.TargetBotId.Trim(),
            Title = string.IsNullOrWhiteSpace(request.Title) ? null : request.Title.Trim(),
            Prompt = request.Prompt.Trim(),
            Scope = request.Scope,
            ScopeDescription = string.IsNullOrWhiteSpace(request.ScopeDescription) ? null : request.ScopeDescription.Trim(),
            Status = BotDelegationTaskStatus.PendingAuthorization,
            CreatedAt = now,
        };

        AppendAudit(BotDelegationDirection.Outbound, task.TaskId, task.SourceHostId, task.SourceBotId, task.TargetHostId, task.TargetBotId, task.Scope, BotDelegationAuditAction.Requested, task.Title);

        if (host is null)
        {
            return FailAndPersist(task, BotDelegationTaskStatus.Failed, ErrorHostOffline, $"Paired host '{request.TargetHostId}' was not found.", BotDelegationAuditAction.Failed);
        }

        ICrossHostBotPeer? peer;
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
            connectCts.CancelAfter(_connectTimeout);
            peer = await _transport.TryConnectAsync(host.HostId, connectCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return FailAndPersist(task, BotDelegationTaskStatus.Failed, ErrorHostOffline, $"Host '{host.HostName}' is offline: {ex.Message}", BotDelegationAuditAction.Failed);
        }

        if (peer is null)
        {
            return FailAndPersist(task, BotDelegationTaskStatus.Failed, ErrorHostOffline, $"Host '{host.HostName}' is offline or unreachable.", BotDelegationAuditAction.Failed);
        }

        if (!peer.SupportsExecution)
        {
            return FailAndPersist(task, BotDelegationTaskStatus.Rejected, ErrorUnsupported, $"Host '{host.HostName}' does not support remote Bot ACP delegation.", BotDelegationAuditAction.Rejected);
        }

        IReadOnlyList<BotMessage> remoteBots;
        IReadOnlyList<AgentMessage> remoteAgents;
        try
        {
            var botsTask = peer.ListBotsAsync(ct);
            var agentsTask = peer.ListAgentsAsync(ct);
            await Task.WhenAll(botsTask, agentsTask).ConfigureAwait(false);
            remoteBots = botsTask.Result;
            remoteAgents = agentsTask.Result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return FailAndPersist(task, BotDelegationTaskStatus.Failed, ErrorHostOffline, $"Failed to query Bots on '{host.HostName}': {ex.Message}", BotDelegationAuditAction.Failed);
        }

        var targetBot = remoteBots.FirstOrDefault(b => string.Equals(b.Id, request.TargetBotId.Trim(), StringComparison.Ordinal))
            ?? remoteBots.FirstOrDefault(b => string.Equals(b.Name.Trim(), request.TargetBotId.Trim(), StringComparison.OrdinalIgnoreCase));
        if (targetBot is null)
        {
            return FailAndPersist(task, BotDelegationTaskStatus.Failed, ErrorTargetNotFound, $"Remote Bot '{request.TargetBotId}' was not found on '{host.HostName}'.", BotDelegationAuditAction.Failed);
        }

        task.TargetBotId = targetBot.Id;
        task.TargetBotName = string.IsNullOrWhiteSpace(targetBot.Name) ? targetBot.Id : targetBot.Name;

        var agentSupported = remoteAgents.Count == 0
            || remoteAgents.Any(a => string.Equals(a.Id, targetBot.AgentId, StringComparison.Ordinal)
                && a.SupportsAcp
                && string.Equals(a.DefaultSurface, ItemSurfaces.Gui, StringComparison.Ordinal));
        if (!agentSupported)
        {
            return FailAndPersist(task, BotDelegationTaskStatus.Rejected, ErrorUnsupported, $"Target Bot '{task.TargetBotName}' agent does not support ACP GUI delegation.", BotDelegationAuditAction.Rejected);
        }

        var grant = _store.FindMatchingGrant(
            sourceHostId,
            task.SourceBotId,
            host.HostId,
            targetBot.Id,
            task.Scope,
            _time.GetUtcNow(),
            _transport.LocalDeviceId);
        if (grant is null)
        {
            return FailAndPersist(
                task,
                BotDelegationTaskStatus.Rejected,
                ErrorUnauthorized,
                $"Delegation denied: no active owner grant allows Bot '{task.SourceBotId}' to delegate '{task.Scope}' tasks to '{task.TargetBotName}' on '{host.HostName}'.",
                BotDelegationAuditAction.Rejected);
        }

        if (targetBot.IsPaused)
        {
            return FailAndPersist(task, BotDelegationTaskStatus.Failed, ErrorTargetPaused, $"Target Bot '{task.TargetBotName}' is paused.", BotDelegationAuditAction.Failed);
        }

        task.GrantId = grant.Id;
        task.Status = BotDelegationTaskStatus.Queued;
        _store.SaveTask(task);
        AppendAudit(BotDelegationDirection.Outbound, task.TaskId, task.SourceHostId, task.SourceBotId, task.TargetHostId, task.TargetBotId, task.Scope, BotDelegationAuditAction.Authorized, $"Grant {grant.Id}");

        var run = new ActiveRun(this, task, peer);
        _activeRuns[task.TaskId] = run;
        try
        {
            await run.StartAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _activeRuns.TryRemove(task.TaskId, out _);
            await run.CancelRemoteAsync().ConfigureAwait(false);
            run.Dispose();
            SettleCanceled(task, "Delegation canceled while starting.");
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _activeRuns.TryRemove(task.TaskId, out _);
            await run.CancelRemoteAsync().ConfigureAwait(false);
            run.Dispose();
            var result = FailAndPersist(task, BotDelegationTaskStatus.Failed, ErrorHostOffline, ex.Message, BotDelegationAuditAction.Failed);
            await TryAutoReturnAsync(task, CancellationToken.None).ConfigureAwait(false);
            return result;
        }

        run.Completion = ObserveRunAsync(run);
        return new CrossHostBotDelegationResult(true, null, null, _store.GetTask(task.TaskId) ?? task);
    }

    public async Task<bool> RejectTaskAsync(string taskId, string? reason = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var task = _store.GetTask(taskId);
        if (task is null || task.Status is not (BotDelegationTaskStatus.PendingAuthorization or BotDelegationTaskStatus.Queued))
        {
            return false;
        }

        if (_activeRuns.TryGetValue(taskId, out var active))
        {
            active.RequestCancel();
            await active.CancelRemoteAsync().ConfigureAwait(false);
        }

        task.Status = BotDelegationTaskStatus.Rejected;
        task.Error = ChannelSecretRedactor.Redact(string.IsNullOrWhiteSpace(reason) ? "Rejected by owner." : reason.Trim());
        task.CompletedAt = _time.GetUtcNow();
        _store.SaveTask(task);
        AppendAudit(BotDelegationDirection.Outbound, task.TaskId, task.SourceHostId, task.SourceBotId, task.TargetHostId, task.TargetBotId, task.Scope, BotDelegationAuditAction.Rejected, task.Error);
        return true;
    }

    public async Task<bool> CancelTaskAsync(string taskId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_activeRuns.TryGetValue(taskId, out var active))
        {
            active.RequestCancel();
            await active.CancelRemoteAsync().ConfigureAwait(false);
            if (active.Completion is { } completion)
            {
                try
                {
                    await completion.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    SettleCanceled(active.Task, "Canceled by caller.");
                }
            }
            else
            {
                SettleCanceled(active.Task, "Canceled by caller.");
            }

            return true;
        }

        var existing = _store.GetTask(taskId);
        if (existing is null || existing.Status is BotDelegationTaskStatus.Completed or BotDelegationTaskStatus.Failed or BotDelegationTaskStatus.Rejected or BotDelegationTaskStatus.Canceled)
        {
            return false;
        }

        SettleCanceled(existing, "Canceled by caller.");
        return true;
    }

    public async Task<BotDelegationTask?> WaitForTaskAsync(string taskId, CancellationToken ct = default)
    {
        if (_activeRuns.TryGetValue(taskId, out var active) && active.Completion is { } completion)
        {
            await completion.WaitAsync(ct).ConfigureAwait(false);
        }

        return _store.GetTask(taskId);
    }

    public static string BuildPromptEnvelope(BotDelegationTask task)
    {
        var scopeLabel = task.Scope switch
        {
            BotDelegationScope.ReadOnly => "read_only (read-only analysis/checks; do not modify files or run mutating commands)",
            BotDelegationScope.Workspace => "workspace (standard execution within this Bot's workspace under this host's local approval policy)",
            BotDelegationScope.Custom => string.IsNullOrWhiteSpace(task.ScopeDescription)
                ? "custom"
                : $"custom ({task.ScopeDescription})",
            _ => "read_only",
        };

        var sb = new StringBuilder();
        sb.AppendLine($"[Cross-Host Delegated Task {task.TaskId}]");
        sb.AppendLine($"Source Host: {task.SourceHostId}");
        sb.AppendLine($"Source Bot: {task.SourceBotName} (id={task.SourceBotId})");
        sb.AppendLine($"Scope: {scopeLabel}");
        sb.AppendLine("Policy: Execute strictly under this host's own local approval policy.");
        sb.AppendLine("Security: Keep all credentials, API keys, and tokens local. Return only a sanitized report with no secrets.");
        sb.AppendLine();
        sb.AppendLine("Task:");
        sb.Append(task.Prompt);
        return sb.ToString();
    }

    public static string BuildReturnEnvelope(BotDelegationTask task)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"[Cross-Host Delegation Result {task.TaskId}]");
        sb.AppendLine($"Target Host: {task.TargetHostName} (id={task.TargetHostId})");
        sb.AppendLine($"Target Bot: {task.TargetBotName} (id={task.TargetBotId})");
        sb.AppendLine($"Scope: {FormatScopeName(task.Scope)}");
        sb.AppendLine($"Status: {task.Status}");
        if (!string.IsNullOrWhiteSpace(task.Error))
        {
            sb.AppendLine($"Error: {task.Error}");
        }

        if (!string.IsNullOrWhiteSpace(task.RedactedReport))
        {
            sb.AppendLine();
            sb.AppendLine("Report (redacted):");
            sb.Append(task.RedactedReport);
        }

        return sb.ToString();
    }

    public static string FormatScopeName(BotDelegationScope scope) => scope switch
    {
        BotDelegationScope.ReadOnly => "read_only",
        BotDelegationScope.Workspace => "workspace",
        BotDelegationScope.Custom => "custom",
        _ => "read_only",
    };

    public static bool TryParseScope(string? raw, out BotDelegationScope scope)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            scope = BotDelegationScope.ReadOnly;
            return true;
        }

        switch (raw.Trim().ToLowerInvariant())
        {
            case "read_only" or "readonly" or "read-only":
                scope = BotDelegationScope.ReadOnly;
                return true;
            case "workspace":
                scope = BotDelegationScope.Workspace;
                return true;
            case "custom":
                scope = BotDelegationScope.Custom;
                return true;
            default:
                scope = BotDelegationScope.ReadOnly;
                return false;
        }
    }

    private async Task ObserveRunAsync(ActiveRun run)
    {
        await Task.Yield();
        try
        {
            var outcome = await run.ObserveAsync().ConfigureAwait(false);
            if (outcome.Canceled)
            {
                SettleCanceled(run.Task, outcome.Error ?? "Canceled by caller.");
                return;
            }

            if (outcome.Error is not null)
            {
                var redactedError = ChannelSecretRedactor.Redact(outcome.Error);
                run.Task.Status = BotDelegationTaskStatus.Failed;
                run.Task.Error = redactedError;
                run.Task.CompletedAt = _time.GetUtcNow();
                _store.SaveTask(run.Task);
                AppendAudit(BotDelegationDirection.Outbound, run.Task.TaskId, run.Task.SourceHostId, run.Task.SourceBotId, run.Task.TargetHostId, run.Task.TargetBotId, run.Task.Scope, BotDelegationAuditAction.Failed, redactedError);
                await TryAutoReturnAsync(run.Task, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            var redactedReport = ChannelSecretRedactor.Redact(outcome.Text);
            run.Task.Status = BotDelegationTaskStatus.Completed;
            run.Task.RedactedReport = redactedReport;
            run.Task.Error = null;
            run.Task.CompletedAt = _time.GetUtcNow();
            _store.SaveTask(run.Task);
            AppendAudit(BotDelegationDirection.Outbound, run.Task.TaskId, run.Task.SourceHostId, run.Task.SourceBotId, run.Task.TargetHostId, run.Task.TargetBotId, run.Task.Scope, BotDelegationAuditAction.Completed, $"Report length={redactedReport.Length}");
            await TryAutoReturnAsync(run.Task, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _activeRuns.TryRemove(run.Task.TaskId, out _);
            run.Dispose();
        }
    }

    private void SettleCanceled(BotDelegationTask task, string reason)
    {
        var current = _store.GetTask(task.TaskId);
        if (current is { Status: BotDelegationTaskStatus.Completed or BotDelegationTaskStatus.Canceled or BotDelegationTaskStatus.Rejected })
        {
            return;
        }

        task.Status = BotDelegationTaskStatus.Canceled;
        task.Error = ChannelSecretRedactor.Redact(reason);
        task.RedactedReport = null;
        task.AutoReturnDelivered = false;
        task.CompletedAt = _time.GetUtcNow();
        _store.SaveTask(task);
        AppendAudit(BotDelegationDirection.Outbound, task.TaskId, task.SourceHostId, task.SourceBotId, task.TargetHostId, task.TargetBotId, task.Scope, BotDelegationAuditAction.Canceled, task.Error);
    }

    private async Task TryAutoReturnAsync(BotDelegationTask task, CancellationToken ct)
    {
        if (task.Status is BotDelegationTaskStatus.Canceled or BotDelegationTaskStatus.Rejected)
        {
            return;
        }

        bool delivered;
        try
        {
            delivered = await _autoReturn(task, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            delivered = false;
            AppendAudit(BotDelegationDirection.Inbound, task.TaskId, task.SourceHostId, task.SourceBotId, task.TargetHostId, task.TargetBotId, task.Scope, BotDelegationAuditAction.Failed, $"Auto-return failed: {ChannelSecretRedactor.Redact(ex.Message)}");
            return;
        }

        if (delivered)
        {
            task.AutoReturnDelivered = true;
            _store.SaveTask(task);
            AppendAudit(BotDelegationDirection.Inbound, task.TaskId, task.SourceHostId, task.SourceBotId, task.TargetHostId, task.TargetBotId, task.Scope, BotDelegationAuditAction.ResultReturned, $"Delivered to chat {task.SourceChatId}");
        }
    }

    private CrossHostBotDelegationResult FailAndPersist(
        BotDelegationTask task,
        BotDelegationTaskStatus status,
        string errorCode,
        string message,
        BotDelegationAuditAction auditAction)
    {
        var redacted = ChannelSecretRedactor.Redact(message);
        task.Status = status;
        task.Error = redacted;
        task.CompletedAt = _time.GetUtcNow();
        _store.SaveTask(task);
        AppendAudit(BotDelegationDirection.Outbound, task.TaskId, task.SourceHostId, task.SourceBotId, task.TargetHostId, task.TargetBotId, task.Scope, auditAction, redacted);
        return new CrossHostBotDelegationResult(false, errorCode, redacted, task);
    }

    private void AppendAudit(
        BotDelegationDirection direction,
        string taskId,
        string sourceHostId,
        string sourceBotId,
        string targetHostId,
        string targetBotId,
        BotDelegationScope scope,
        BotDelegationAuditAction action,
        string? detail)
    {
        _store.AppendAudit(new BotDelegationAuditEntry(
            Id: Guid.NewGuid().ToString("N"),
            Timestamp: _time.GetUtcNow(),
            Direction: direction,
            TaskId: taskId,
            SourceHostId: sourceHostId,
            SourceBotId: sourceBotId,
            TargetHostId: targetHostId,
            TargetBotId: targetBotId,
            Scope: scope,
            Action: action,
            Detail: detail is null ? null : ChannelSecretRedactor.Redact(detail)));
    }

    private CrossHostPeerInfo? ResolvePairedHost(string hostRef)
    {
        var trimmed = hostRef.Trim();
        var peers = _transport.ListPairedHosts();
        return peers.FirstOrDefault(p => string.Equals(p.HostId, trimmed, StringComparison.Ordinal))
            ?? peers.FirstOrDefault(p => string.Equals(p.HostName.Trim(), trimmed, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<bool> DeliverAutoReturnAsync(
        IBotService bots,
        Func<IRuntimeSessionHost?>? sessionHostResolver,
        BotDelegationTask task,
        CancellationToken ct)
    {
        var host = sessionHostResolver?.Invoke();
        if (host is null)
        {
            return false;
        }

        var sourceBot = bots.FindBotByChatId(task.SourceChatId)
            ?? bots.Bots.FirstOrDefault(b => string.Equals(b.Id, task.SourceBotId, StringComparison.Ordinal));
        if (sourceBot is null)
        {
            return false;
        }

        var backingProject = bots.GetBackingProject(sourceBot);
        var item = backingProject.Items.FirstOrDefault(i => string.Equals(i.Id, task.SourceChatId, StringComparison.Ordinal));
        if (item is null)
        {
            return false;
        }

        var bridge = host.GetOrCreateCollabBridge(backingProject, item);
        if (bridge is null)
        {
            return false;
        }

        var envelope = BuildReturnEnvelope(task);
        return await bridge.DeliverCollabPromptAsync(
            envelope,
            threadId: $"cross-host-delegation:{task.TaskId}",
            taskId: task.TaskId,
            cancellationToken: ct).ConfigureAwait(false);
    }

    private void OnStoreChanged(object? sender, EventArgs e) => Changed?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _store.Changed -= OnStoreChanged;
        _lifetime.Cancel();
        foreach (var (_, run) in _activeRuns)
        {
            run.RequestCancel();
        }
        _lifetime.Dispose();
    }

    private readonly record struct RunOutcome(string? Text, string? Error, bool Canceled);

    private sealed class ActiveRun : IDisposable
    {
        private readonly CrossHostBotDelegationService _owner;
        private readonly ICrossHostBotPeer _peer;
        private readonly CancellationTokenSource _cts;
        private readonly Channel<AcpUpdateMessage> _updates = Channel.CreateBounded<AcpUpdateMessage>(new BoundedChannelOptions(512)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });
        private readonly RemoteBotTimeline _timeline = new();
        private readonly HashSet<string> _baseline = new(StringComparer.Ordinal);
        private string? _chatId;
        private string? _promptSent;
        private string? _userId;
        private string? _assistantId;
        private int _sent;
        private int _explicitCancel;
        private int _cancelRpcSent;
        private int _disposed;

        public ActiveRun(CrossHostBotDelegationService owner, BotDelegationTask task, ICrossHostBotPeer peer)
        {
            _owner = owner;
            Task = task;
            _peer = peer;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(owner._lifetime.Token);
        }

        public BotDelegationTask Task { get; }
        public Task? Completion { get; set; }

        public async Task StartAsync(CancellationToken callerCt)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, callerCt);
            var ct = linked.Token;
            var chatTitle = !string.IsNullOrWhiteSpace(Task.Title)
                ? Task.Title
                : $"Delegated from {Task.SourceBotName} ({Task.TaskId})";

            var chat = await _peer.CreateChatAsync(Task.TargetBotId, chatTitle, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(chat.Id) || !string.Equals(chat.Surface, ItemSurfaces.Gui, StringComparison.Ordinal))
            {
                throw new NotSupportedException("The target host must create a GUI agent conversation for delegated Bot tasks.");
            }

            _chatId = chat.Id;
            Task.TargetChatId = chat.Id;
            await _peer.OpenChatAsync(Task.TargetBotId, _chatId, ct).ConfigureAwait(false);
            _peer.Updated += OnUpdated;

            await RefreshAsync(ct).ConfigureAwait(false);
            while (_timeline.State == AcpStates.Connecting)
            {
                await ReadAsync(ct).ConfigureAwait(false);
            }

            _baseline.UnionWith(_timeline.Entries.Select(e => e.Id));
            _promptSent = BuildPromptEnvelope(Task);
            Interlocked.Exchange(ref _sent, 1);
            await _peer.PromptAsync(_chatId, _promptSent, ct).ConfigureAwait(false);

            Task.Status = BotDelegationTaskStatus.Running;
            Task.StartedAt = _owner._time.GetUtcNow();
            _owner._store.SaveTask(Task);
            _owner.AppendAudit(BotDelegationDirection.Outbound, Task.TaskId, Task.SourceHostId, Task.SourceBotId, Task.TargetHostId, Task.TargetBotId, Task.Scope, BotDelegationAuditAction.Started, $"Target chat {_chatId}");
        }

        public async Task<RunOutcome> ObserveAsync()
        {
            _cts.CancelAfter(_owner._turnTimeout);
            try
            {
                while (true)
                {
                    if (Evaluate() is { } immediate)
                    {
                        return immediate;
                    }

                    await ReadAsync(_cts.Token).ConfigureAwait(false);
                    if (Evaluate() is { } result)
                    {
                        return result;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                var canceled = Volatile.Read(ref _explicitCancel) != 0 || _owner._lifetime.IsCancellationRequested;
                await CancelRemoteAsync().ConfigureAwait(false);
                return canceled
                    ? new RunOutcome(null, "Canceled by caller.", true)
                    : new RunOutcome(null, "Remote delegated task timed out.", false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                await CancelRemoteAsync().ConfigureAwait(false);
                return new RunOutcome(null, ex.Message, false);
            }
        }

        public void RequestCancel()
        {
            Interlocked.Exchange(ref _explicitCancel, 1);
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public async Task CancelRemoteAsync()
        {
            if (Volatile.Read(ref _sent) == 0 || _chatId is null || _peer.Completion.IsCompleted)
            {
                return;
            }

            if (Interlocked.Exchange(ref _cancelRpcSent, 1) != 0)
            {
                return;
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                await _peer.CancelAsync(_chatId, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
        }

        private void OnUpdated(AcpUpdateMessage update)
        {
            if (string.Equals(update.ItemId, _chatId, StringComparison.Ordinal))
            {
                _updates.Writer.TryWrite(update);
            }
        }

        private async Task RefreshAsync(CancellationToken ct)
        {
            _timeline.Reset();
            while (true)
            {
                var snapshot = await _peer.AttachAsync(_chatId!, ct).ConfigureAwait(false);
                if (!string.Equals(snapshot.ItemId, _chatId, StringComparison.Ordinal))
                {
                    throw new InvalidDataException("Target host returned a snapshot for a different conversation.");
                }

                _timeline.ApplySnapshot(snapshot);
                while (_updates.Reader.TryRead(out var update))
                {
                    if (!_timeline.Apply(update))
                    {
                        break;
                    }
                }

                if (_timeline.HasSnapshot)
                {
                    return;
                }
            }
        }

        private async Task ReadAsync(CancellationToken ct)
        {
            using var poll = CancellationTokenSource.CreateLinkedTokenSource(ct);
            poll.CancelAfter(_owner._pollInterval);
            var available = _updates.Reader.WaitToReadAsync(poll.Token).AsTask();
            var finished = await System.Threading.Tasks.Task.WhenAny(available, _peer.Completion).ConfigureAwait(false);
            if (finished == _peer.Completion)
            {
                throw new IOException("The remote host disconnected before the delegated task finished.");
            }

            try
            {
                await available.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                await RefreshAsync(ct).ConfigureAwait(false);
                return;
            }

            while (_updates.Reader.TryRead(out var update))
            {
                if (!_timeline.Apply(update))
                {
                    await RefreshAsync(ct).ConfigureAwait(false);
                    break;
                }
            }
        }

        private RunOutcome? Evaluate()
        {
            if (_timeline.State == AcpStates.Error)
            {
                return new RunOutcome(null, _timeline.Error ?? "Remote delegated task failed.", false);
            }

            var fresh = _timeline.Entries.Where(e => !_baseline.Contains(e.Id)).ToList();
            if (_userId is null)
            {
                var expected = Tail(_promptSent?.Trim(), AcpLimits.TextChars);
                var user = fresh.FirstOrDefault(e => e.Kind == AcpEntryKinds.User);
                if (user is not null)
                {
                    if (!string.Equals(user.Text, expected, StringComparison.Ordinal))
                    {
                        return new RunOutcome(null, "Another prompt appeared in the delegated conversation.", false);
                    }

                    _userId = user.Id;
                }
            }

            if (_userId is null)
            {
                return null;
            }

            var userIndex = fresh.FindIndex(e => string.Equals(e.Id, _userId, StringComparison.Ordinal));
            var assistant = fresh.Skip(userIndex + 1).FirstOrDefault(e => e.Kind == AcpEntryKinds.Assistant);
            if (assistant is not null)
            {
                if (_assistantId is not null && !string.Equals(_assistantId, assistant.Id, StringComparison.Ordinal))
                {
                    return new RunOutcome(null, "The remote host replaced the active response in the delegated conversation.", false);
                }

                _assistantId = assistant.Id;
            }

            var pendingCards = _timeline.Entries.Any(e =>
                e.Permission is { IsResolved: false } || e.Question is { IsResolved: false });
            if (_timeline.State != AcpStates.Ready || assistant is null || assistant.IsStreaming || pendingCards)
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(assistant.ErrorText))
            {
                return new RunOutcome(null, assistant.ErrorText, false);
            }

            return string.IsNullOrWhiteSpace(assistant.Text)
                ? new RunOutcome(null, "The remote Bot finished without a text report.", false)
                : new RunOutcome(assistant.Text, null, false);
        }

        private static string? Tail(string? text, int max)
        {
            if (text is null || text.Length <= max)
            {
                return text;
            }

            var start = text.Length - (max - 1);
            if (char.IsLowSurrogate(text[start]))
            {
                start++;
            }

            return "…" + text[start..];
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _peer.Updated -= OnUpdated;
            _cts.Dispose();
        }
    }
}

/// <summary>Default <see cref="ICrossHostBotTransport"/> backed by <see cref="RemoteClientRuntime"/>.</summary>
internal sealed class RemoteClientCrossHostBotTransport(RemoteClientRuntime runtime) : ICrossHostBotTransport
{
    public string? LocalDeviceId => runtime.LocalDeviceId;

    public IReadOnlyList<CrossHostPeerInfo> ListPairedHosts() =>
        runtime.Hosts.Peers
            .Select(p => new CrossHostPeerInfo(
                HostId: p.Id,
                HostName: string.IsNullOrWhiteSpace(p.Name) ? p.Id : p.Name,
                IsCloud: runtime.IsCloudHost(p.Id),
                IsConnected: runtime.StateOf(p.Id) == RemoteHostState.Connected))
            .ToList();

    public async Task<ICrossHostBotPeer?> TryConnectAsync(string hostId, CancellationToken ct)
    {
        var client = await runtime.ConnectAsync(hostId).WaitAsync(ct).ConfigureAwait(false);
        return new RemoteHostCrossHostBotPeer(client);
    }

    private sealed class RemoteHostCrossHostBotPeer(RemoteHostClient client) : ICrossHostBotPeer
    {
        public bool SupportsExecution => client.SupportsBots && client.SupportsAcpGui;
        public Task Completion => client.Completion;

        public event Action<AcpUpdateMessage>? Updated
        {
            add => client.AcpUpdated += value;
            remove => client.AcpUpdated -= value;
        }

        public Task<IReadOnlyList<BotMessage>> ListBotsAsync(CancellationToken ct) => client.ListBotsAsync(ct);
        public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync(CancellationToken ct) => client.ListAgentsAsync(ct);
        public Task<BotChatMessage> CreateChatAsync(string botId, string title, CancellationToken ct) =>
            client.CreateBotChatAsync(new CreateBotChatMessage { BotId = botId, Title = title }, ct);
        public Task<BotChatMessage> OpenChatAsync(string botId, string chatId, CancellationToken ct) =>
            client.OpenBotChatAsync(botId, chatId, ct);
        public Task<AcpSnapshotMessage> AttachAsync(string chatId, CancellationToken ct) =>
            client.AttachConversationAsync(chatId, ct);
        public Task PromptAsync(string chatId, string text, CancellationToken ct) =>
            client.SendPromptAsync(chatId, text, cancellationToken: ct);
        public Task CancelAsync(string chatId, CancellationToken ct) => client.CancelTurnAsync(chatId, ct);
    }
}
