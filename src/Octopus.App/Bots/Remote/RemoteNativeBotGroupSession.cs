using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Media.Imaging;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.Bots.Groups;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Projects;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;

namespace Octopus.App.Bots.Remote;

/// <summary>Scoped remote services for the original desktop group room and right-panel view models.</summary>
internal sealed class RemoteNativeBotGroupSession : IBotGroupService, IBotGroupConnectionState, IDisposable
{
    private readonly RemoteClientRuntime _runtime;
    private readonly SharedBotHostViewModel _host;
    private readonly string _groupId;
    private readonly RemoteBotGroupRoomViewModel _backend;
    private readonly RemoteGroupBotSource _bots;
    private readonly Action<string, string?> _inspect;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _disposed;
    private bool _loadingEarlier;
    private int _requestedLimit = 60;
    private string? _pendingText;
    private string? _pendingThread;
    private string? _pendingId;
    private string? _operationError;

    public RemoteNativeBotGroupSession(RemoteClientRuntime runtime, SharedBotHostViewModel host, string groupId,
        RemoteBotGroupRoomViewModel backend, IDialogService dialogs, Action<string, string?> inspect)
    {
        (_runtime, _host, _groupId, _backend, _inspect) = (runtime, host, groupId, backend, inspect);
        _bots = new RemoteGroupBotSource(runtime, host, () => _backend.Group, id => inspect(id, null), ResolveWorkItemAsync);
        var catalog = new RemoteGroupAgentCatalog(runtime, host.HostId);
        Room = new BotGroupRoomViewModel(this, _bots, dialogs, catalog, _bots);
        RightPanel = new BotGroupRightPanelViewModel(this, _bots, dialogs, catalog, _bots);
        backend.SnapshotChanged += OnSnapshot;
        backend.PropertyChanged += OnBackendChanged;
    }

    public BotGroupRoomViewModel Room { get; }
    public BotGroupRightPanelViewModel RightPanel { get; }
    public bool CanOperate => !_disposed && _runtime.StateOf(_host.HostId) == RemoteHostState.Connected
        && _runtime.ClientOf(_host.HostId)?.SupportsBotGroups == true;
    public string? OperationError => _operationError ?? (string.IsNullOrWhiteSpace(_backend.ErrorText) ? null : _backend.ErrorText);
    public IReadOnlyList<BotGroupDefinition> Groups => _host.Groups.Select(g => MapGroup(g.Message, _host.HostId)).ToArray();
    public BotGroupDefinition? CurrentGroup => !_disposed && _backend.Group?.Id == _groupId ? MapGroup(_backend.Group, _host.HostId) : null;
    public string? CurrentThreadId => _backend.ThreadId;
    public event EventHandler<BotGroupChangedEventArgs>? Changed;
    public event EventHandler<BotGroupStreamingEventArgs>? StreamingUpdated;

    private void OnSnapshot()
    {
        if (_disposed) return;
        _bots.RefreshSnapshot();
        Changed?.Invoke(this, new(BotGroupChangeKind.Messages, _groupId, CurrentThreadId));
        foreach (var turn in _backend.Entries.SelectMany(e => e.Message.Turns).Where(t => t.Status == "running"))
        {
            StreamingUpdated?.Invoke(this, new(_groupId, CurrentThreadId, turn.OperationId, turn.StreamingPreview ?? turn.Reply ?? ""));
        }
    }

    private void OnBackendChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed) return;
        if (e.PropertyName == nameof(RemoteBotGroupRoomViewModel.ThreadId))
        {
            _requestedLimit = 60;
            _pendingId = _pendingText = _pendingThread = null;
        }
        if (e.PropertyName is nameof(RemoteBotGroupRoomViewModel.IsConnected) or nameof(RemoteBotGroupRoomViewModel.ErrorText))
        {
            Changed?.Invoke(this, new(BotGroupChangeKind.Groups, _groupId, CurrentThreadId));
        }
        if (e.PropertyName == nameof(RemoteBotGroupRoomViewModel.IsBusy) && !_backend.IsBusy
            && _backend.HasEarlier && _backend.Entries.Count < _requestedLimit && !_loadingEarlier)
        {
            _ = LoadEarlierAsync();
        }
    }

    public void Load() { }
    public Task ResumePendingDeliveriesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public BotGroupDefinition? FindGroup(string groupId) => Groups.FirstOrDefault(g => g.Id == groupId);
    public BotGroupDefinition CreateGroup(CreateBotGroupRequest request) => throw new NotSupportedException("请在主机创建群聊。");
    public void SetGroupExpanded(string groupId, bool expanded) { }
    public void MarkGroupRead(string groupId) { }

    public void SelectGroup(string groupId, string? threadId = null)
    {
        if (_disposed || groupId != _groupId || _backend.Group is not { } group) return;
        _operationError = null;
        var loading = _backend.OpenAsync(_host.HostId, group, threadId);
        Changed?.Invoke(this, new(BotGroupChangeKind.Selection, groupId, threadId));
        _ = FinishSelectionAsync(loading);
    }

    private async Task FinishSelectionAsync(Task loading)
    {
        await loading;
        if (!_disposed) Changed?.Invoke(this, new(BotGroupChangeKind.Selection, _groupId, CurrentThreadId));
    }

    public BotGroupRoomPage ReadRoom(string groupId, string? threadId = null, long? beforeSequence = null, int limit = 60)
    {
        var group = CurrentGroup ?? throw new InvalidOperationException("群聊已关闭。");
        if (groupId != _groupId || threadId != CurrentThreadId) return new(group, threadId, [], [], false);
        _requestedLimit = Math.Max(_requestedLimit, limit);
        if (_backend.HasEarlier && _backend.Entries.Count < _requestedLimit && !_backend.IsBusy && !_loadingEarlier) _ = LoadEarlierAsync();
        var all = _backend.Entries.Select(e => e.Message).Where(e => beforeSequence is null || e.Sequence < beforeSequence).OrderBy(e => e.Sequence).ToList();
        var messages = all.TakeLast(Math.Max(1, limit)).Select(MapEntry).ToArray();
        return new(group, threadId, messages, GetPendingApprovals(groupId, threadId), _backend.HasEarlier || all.Count > messages.Length);
    }

    private async Task LoadEarlierAsync()
    {
        _loadingEarlier = true;
        var thread = CurrentThreadId;
        try
        {
            while (!_disposed && CurrentThreadId == thread && _backend.HasEarlier && _backend.Entries.Count < _requestedLimit)
            {
                var count = _backend.Entries.Count;
                await _backend.LoadEarlierCommand.ExecuteAsync(null);
                if (_backend.Entries.Count <= count) break;
            }
        }
        finally { _loadingEarlier = false; }
    }

    private RemoteHostClient Client()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return CanOperate && _runtime.ClientOf(_host.HostId) is { } client ? client : throw new IOException("主机未连接，暂时无法操作群聊。");
    }

    private async Task<T> RequestAsync<T>(Func<RemoteHostClient, CancellationToken, Task<T>> operation, CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, ct);
        try
        {
            var result = await operation(Client(), linked.Token);
            if (!_disposed)
            {
                _operationError = null;
                await _backend.RefreshCommand.ExecuteAsync(null);
            }
            return result;
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            if (!_disposed)
            {
                _operationError = e.Message;
                Changed?.Invoke(this, new(BotGroupChangeKind.Groups, _groupId, CurrentThreadId));
            }
            throw;
        }
    }

    private Task RequestAsync(Func<RemoteHostClient, CancellationToken, Task> operation, CancellationToken ct = default) =>
        RequestAsync(async (client, token) => { await operation(client, token); return true; }, ct);

    private void CheckGroup(string groupId)
    {
        if (groupId != _groupId) throw new InvalidOperationException("群聊不属于当前主机上下文。");
    }

    public async Task<BotGroupDefinition> UpdateGroupAsync(UpdateBotGroupRequest request, CancellationToken cancellationToken = default)
    {
        CheckGroup(request.GroupId);
        var result = await RequestAsync((client, ct) => client.UpdateBotGroupAsync(new UpdateBotGroupMessage
        {
            GroupId = request.GroupId,
            Revision = request.Revision,
            Name = request.Name,
            BotIds = request.BotIds?.ToList(),
            ReplyModeKind = request.ReplyMode?.Kind.ToString().ToLowerInvariant(),
            ReplyModeBotId = request.ReplyMode?.BotId,
            MaxHops = request.MaxHops,
            WorkingDirectory = request.WorkingDirectory,
            UpdateWorkingDirectory = request.UpdateWorkingDirectory,
        }, ct), cancellationToken);
        return MapGroup(result, _host.HostId);
    }

    public Task DeleteGroupAsync(string groupId, CancellationToken cancellationToken = default)
    {
        CheckGroup(groupId);
        return RequestAsync((client, ct) => client.DeleteBotGroupAsync(groupId, ct), cancellationToken);
    }

    public async Task<BotGroupThread> CreateThreadAsync(string groupId, CancellationToken cancellationToken = default)
    {
        CheckGroup(groupId);
        var thread = await RequestAsync((client, ct) => client.CreateBotGroupThreadAsync(groupId, ct), cancellationToken);
        if (!_disposed) SelectGroup(groupId, thread.Id);
        return MapThread(thread);
    }

    public Task DeleteThreadAsync(string groupId, string threadId, CancellationToken cancellationToken = default) =>
        Task.FromException(new NotSupportedException("当前主机协议尚不支持删除群话题，请在主机操作。"));

    public async Task<BotGroupMessage> SendMessageAsync(string groupId, int revision, string text, string? threadId = null,
        string? messageId = null, CancellationToken cancellationToken = default)
    {
        CheckGroup(groupId);
        if (_pendingText != text || _pendingThread != threadId)
        {
            (_pendingText, _pendingThread, _pendingId) = (text, threadId, Guid.NewGuid().ToString("N"));
        }
        var result = await RequestAsync((client, ct) => client.SendBotGroupMessageAsync(new BotGroupSendMessage
        {
            GroupId = groupId,
            Revision = revision,
            ThreadId = threadId,
            MessageId = messageId ?? _pendingId!,
            Text = text,
        }, ct), cancellationToken);
        _pendingId = _pendingText = _pendingThread = null;
        return MapEntry(result);
    }

    public Task StopAsync(string groupId, string? threadId = null, string? botId = null, CancellationToken cancellationToken = default)
    {
        CheckGroup(groupId);
        return RequestAsync((client, ct) => client.StopBotGroupAsync(new BotGroupStopMessage { GroupId = groupId, ThreadId = threadId, BotId = botId }, ct), cancellationToken);
    }

    public async Task StopAllRoomsAsync(string groupId, CancellationToken cancellationToken = default)
    {
        CheckGroup(groupId);
        string?[] rooms = [null, .. (CurrentGroup?.Threads.Select(t => t.Id) ?? [])];
        await RequestAsync((client, ct) => Task.WhenAll(rooms.Select(thread =>
            client.StopBotGroupAsync(new BotGroupStopMessage { GroupId = groupId, ThreadId = thread }, ct))), cancellationToken);
    }

    public Task<BotGroupDefinition> SetPermissionModeAsync(string groupId, string? permissionMode, CancellationToken cancellationToken = default) =>
        Task.FromException<BotGroupDefinition>(new NotSupportedException("Change group permissions on its owning host."));

    public IReadOnlyList<BotGroupImpactedFile> GetImpactedFiles(string groupId, string? threadId = null) => [];
    public string? ResolveHandoffContent(string groupId, BotGroupMessage message) => null;

    public async Task<bool> ContinueHandoffAsync(string groupId, string pausedMessageId, int extraHops = 3, CancellationToken cancellationToken = default)
    {
        CheckGroup(groupId);
        await RequestAsync((client, ct) => client.ContinueBotGroupHandoffAsync(new BotGroupContinueHandoffMessage { GroupId = groupId, MessageId = pausedMessageId, ExtraHops = extraHops }, ct), cancellationToken);
        return true;
    }

    public IReadOnlyList<BotGroupPendingApproval> GetPendingApprovals(string? groupId = null, string? threadId = null) =>
        _backend.Approvals.Select(a => a.Message).Where(a => (groupId is null || a.GroupId == groupId) && (threadId is null || a.ThreadId == threadId))
            .Select(a => new BotGroupPendingApproval(a.ApprovalId, a.GroupId, a.ThreadId, a.BotId, a.BotName,
                _bots.Bots.FirstOrDefault(b => b.Id == a.BotId)?.Color ?? "#5b5bd6", a.ChatId, a.Title, a.Detail, a.WarningMessage,
                a.Options.Select(o => new AcpPermissionOption { OptionId = o.Id, Name = o.Label, Kind = o.Detail ?? "allow_once" }).ToArray(),
                option => RespondApproval(a.ApprovalId, option))).ToArray();

    public bool RespondApproval(string approvalId, string? optionId)
    {
        if (!CanOperate || _backend.Approvals.All(a => a.Message.ApprovalId != approvalId)) return false;
        _ = RespondApprovalAsync(approvalId, optionId);
        return true;
    }

    private async Task RespondApprovalAsync(string id, string? option)
    {
        try { await RequestAsync((client, ct) => client.RespondBotGroupApprovalAsync(new BotGroupApprovalRespondMessage { ApprovalId = id, OptionId = option }, ct)); }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException) { }
    }

    private async Task ResolveWorkItemAsync(string botId, string itemId, string? option)
    {
        try { await RequestAsync((client, ct) => client.ResolveBotItemAsync(botId, itemId, option, ct)); }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException) { }
    }

    public string? GetStreamingPreview(string operationId) => _backend.Entries.SelectMany(e => e.Message.Turns).FirstOrDefault(t => t.OperationId == operationId)?.StreamingPreview;

    public BotGroupMemberLiveActivity? GetMemberLiveActivity(string groupId, string? threadId, string botId)
    {
        if (_disposed || groupId != _groupId || threadId != CurrentThreadId || _backend.Group is not { } group || group.Id != groupId)
            return null;

        var members = threadId is null ? group.Members : group.Threads.FirstOrDefault(t => t.Id == threadId)?.Members;
        var member = members?.FirstOrDefault(m => m.BotId == botId);
        if (member is null) return null;

        var running = _backend.Entries.Any(e => e.Message.GroupId == groupId && e.Message.ThreadId == threadId &&
            e.Message.Turns.Any(t => t.BotId == botId && t.ChatId == member.ChatId && t.Status is "queued" or "running"));
        var pending = _backend.Approvals.Any(a => a.Message.GroupId == groupId && a.Message.ThreadId == threadId &&
            a.Message.BotId == botId && a.Message.ChatId == member.ChatId);
        return new(botId, member.ChatId, running, CurrentToolTitle: null, ToolCallCount: 0, HasPendingApproval: pending);
    }

    // Group-room snapshots carry turn state and approvals; detailed ACP steps belong to the member session.
    public IReadOnlyList<BotGroupTraceStep> GetMemberTraceSteps(string groupId, string? threadId, string botId) => [];

    public int TotalPendingApprovalCount() => _backend.Approvals.Count;
    public bool HasWorkingGroups() => _backend.Group?.IsWorking == true;
    public bool IsGroupWorking(string groupId) => groupId == _groupId && HasWorkingGroups();
    public void OpenMemberSessionInspector(string botId, string chatId) { if (!_disposed) _inspect(botId, chatId); }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _backend.SnapshotChanged -= OnSnapshot;
        _backend.PropertyChanged -= OnBackendChanged;
        Room.Dispose();
        RightPanel.Dispose();
        _bots.Dispose();
        _lifetime.Dispose();
    }

    internal static BotGroupDefinition MapGroup(BotGroupMessageDto source, string hostId) => new()
    {
        Id = source.Id,
        Name = source.Name,
        HostDeviceKey = DeviceKeys.Remote(hostId),
        Revision = source.Revision,
        ReplyMode = new BotGroupReplyMode { Kind = source.ReplyModeKind switch { "all" => BotGroupReplyModeKind.All, "bot" => BotGroupReplyModeKind.Bot, _ => BotGroupReplyModeKind.Mentions }, BotId = source.ReplyModeBotId },
        MaxHops = source.MaxHops,
        WorkingDirectory = source.WorkingDirectory,
        Members = source.Members.Select(MapMember).ToList(),
        Threads = source.Threads.Select(MapThread).ToList(),
        IsUnread = source.IsUnread,
        Latest = source.LatestText is null ? null : new BotGroupLatestPreview { AuthorName = source.LatestAuthorName, Text = source.LatestText, At = source.LatestAt ?? source.CreatedAt },
        CreatedAt = source.CreatedAt,
    };

    private static BotGroupMember MapMember(BotGroupMemberDto member) => new()
    {
        BotId = member.BotId,
        ChatId = member.ChatId,
        Source = member.SourceHostId is null || member.SourceBotId is null ? null : new()
        {
            HostId = member.SourceHostId,
            BotId = member.SourceBotId,
            BotName = member.BotName,
            BotColor = member.BotColor,
            BotIcon = member.BotIcon,
            AgentId = member.AgentId,
        },
    };

    private static BotGroupThread MapThread(BotGroupThreadDto source) => new()
    {
        Id = source.Id,
        Title = source.Title,
        Members = source.Members.Select(MapMember).ToList(),
        CreatedAt = source.CreatedAt,
    };

    private BotGroupMessage MapEntry(BotGroupEntryDto source) => new()
    {
        Id = source.Id,
        GroupId = source.GroupId,
        ThreadId = source.ThreadId,
        Sequence = source.Sequence,
        IsOwner = source.IsOwner,
        AuthorBotId = source.AuthorBotId,
        AuthorBotName = source.AuthorBotName,
        Text = source.Text,
        RequesterBotName = source.RequesterBotName,
        IsMentionHandoff = source.IsMentionHandoff,
        PausedByHopLimit = source.PausedByHopLimit,
        HopDepth = source.HopDepth,
        CreatedAt = source.CreatedAt,
        Turns = source.Turns.Select(t => new BotGroupTurn
        {
            OperationId = t.OperationId,
            BotId = t.BotId,
            BotName = t.BotName,
            BotColor = t.BotColor,
            BotIcon = _bots.Bots.FirstOrDefault(b => b.Id == t.BotId)?.Icon,
            AgentId = t.AgentId,
            ChatId = t.ChatId,
            Status = t.Status switch { "running" => BotGroupTurnStatus.Running, "completed" => BotGroupTurnStatus.Completed, "stopped" => BotGroupTurnStatus.Stopped, "failed" => BotGroupTurnStatus.Failed, _ => BotGroupTurnStatus.Queued },
            Reply = t.Reply,
            Error = t.Error,
            CreatedAt = t.CreatedAt,
            CompletedAt = t.CompletedAt,
        }).ToList(),
    };
}

internal sealed class RemoteGroupBotSource : IBotGroupBotSource, IProjectIconStore, IDisposable
{
    private readonly SharedBotHostViewModel _host;
    private readonly Action<string> _select;
    private readonly Func<string, string, string?, Task> _resolve;
    private readonly List<SharedBotRowViewModel> _observed = [];
    private readonly RemoteClientRuntime _runtime;
    private readonly Func<BotGroupMessageDto?> _snapshot;
    public RemoteGroupBotSource(RemoteClientRuntime runtime, SharedBotHostViewModel host, Func<BotGroupMessageDto?> snapshot, Action<string> select, Func<string, string, string?, Task> resolve)
    {
        (_runtime, _host, _snapshot, _select, _resolve) = (runtime, host, snapshot, select, resolve);
        host.Bots.CollectionChanged += OnBotsChanged;
        Rebind();
    }
    public IReadOnlyList<BotDefinition> Bots { get; private set; } = [];
    public event EventHandler<BotChangedEventArgs>? Changed;
    private void OnBotsChanged(object? sender, NotifyCollectionChangedEventArgs e) => Rebind();
    private void OnAvatarChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SharedBotRowViewModel.AvatarImage)) Changed?.Invoke(this, new(BotChangeKind.Bots));
    }
    private void Rebind()
    {
        foreach (var row in _observed) row.PropertyChanged -= OnAvatarChanged;
        _observed.Clear();
        _observed.AddRange(_host.Bots);
        foreach (var row in _observed) row.PropertyChanged += OnAvatarChanged;
        RefreshSnapshot();
    }
    internal void RefreshSnapshot()
    {
        var group = _snapshot();
        var members = group is null ? [] : group.Members.Concat(group.Threads.SelectMany(t => t.Members)).Where(m => m.SourceHostId is not null)
            .DistinctBy(m => m.BotId).Select(FromMember).ToArray();
        Bots = _host.Bots.Select(row =>
        {
            var bot = SharedBotSnapshot.ToDefinition(_host.HostId, row.Message);
            bot.Image = row.Id;
            return bot;
        }).Concat(members).ToArray();
        Changed?.Invoke(this, new(BotChangeKind.Bots));
    }
    internal static BotDefinition FromMember(BotGroupMemberDto dto) => new()
    {
        Id = dto.BotId,
        Name = dto.BotName,
        Color = dto.BotColor,
        Icon = dto.BotIcon,
        AgentId = dto.AgentId,
        IsPaused = dto.IsPaused,
        HostDeviceKey = dto.SourceHostId is { } id ? DeviceKeys.Remote(id) : "local",
    };

    public async Task<IReadOnlyList<BotGroupBotOption>> GetMemberOptionsAsync(BotGroupDefinition? group = null, CancellationToken ct = default)
    {
        var client = _runtime.ClientOf(_host.HostId) ?? throw new IOException("请先连接群所在主机。");
        var options = new List<BotGroupBotOption>();
        if (client.SupportsCrossHostBotGroups)
        {
            foreach (var candidate in await client.ListBotGroupCandidatesAsync(ct))
            {
                options.Add(new(FromMember(candidate), candidate.HostName ?? _host.Name,
                    AvatarImage: candidate.SourceHostId is null ? Load(candidate.BotId) : null));
            }
        }
        else
        {
            options.AddRange(Bots.Select(b => new BotGroupBotOption(b, _host.Name, AvatarImage: Load(b.Id))));
        }
        return new BotGroupSelectionOptions(options, group).Members;
    }

    public void SelectBot(string botId) => _select(botId);
    public void ResolveWorkItem(string botId, string itemId, string? chosenOption) => _ = _resolve(botId, itemId, chosenOption);
    public Bitmap? Load(string? fileName) => _host.Bots.FirstOrDefault(b => b.Id == fileName)?.AvatarImage;
    public Task<string?> ImportAsync(string projectId, string sourcePath) => throw new NotSupportedException("远程群头像由主机上的 Bot 决定。");
    public void Delete(string? fileName) => throw new NotSupportedException("远程群头像由主机上的 Bot 决定。");
    public void Dispose()
    {
        _host.Bots.CollectionChanged -= OnBotsChanged;
        foreach (var row in _observed) row.PropertyChanged -= OnAvatarChanged;
    }
}

internal sealed class RemoteGroupAgentCatalog(RemoteClientRuntime runtime, string hostId) : IAgentCatalog
{
    public IReadOnlyList<AgentDefinition> Definitions => runtime.AgentsOf(hostId).Select(a => new AgentDefinition { Id = a.Id, Name = a.Name }).ToArray();
    public AgentDefinition? Find(string agentId) => Definitions.FirstOrDefault(a => a.Id == agentId);
    public void Reload() { }
    public event EventHandler? Changed { add { } remove { } }
}
