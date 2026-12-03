using Octopus.App.Localization;
using Octopus.App.Bots.Groups;
using Octopus.Core.Bots;
using Octopus.Remote.Protocol;

namespace Octopus.App.Bots.Remote;

public sealed partial class SharedBotsViewModel
{
    internal async Task ResolveGroupMemberItemAsync(string hostId, string botId, string itemId, string? option)
    {
        try
        {
            var client = _runtime.ClientOf(hostId) ?? throw new IOException("成员所在主机未连接。");
            await client.ResolveBotItemAsync(botId, itemId, option, _refreshLifetime.Token);
            await RefreshHostAsync(hostId);
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            if (!_disposed) await ShowRemoteCreationErrorAsync(e.Message);
        }
    }

    public IReadOnlyList<BotGroupBotOption> GetLocalGroupMemberOptions(BotGroupDefinition? group = null)
    {
        var options = _bots.Bots.Select(b => new BotGroupBotOption(b, "本机")).ToList();
        foreach (var host in Hosts.Where(h => h.IsConnected))
        {
            var client = _runtime.ClientOf(host.HostId);
            foreach (var row in host.Bots)
            {
                var bot = SharedBotSnapshot.ToDefinition(host.HostId, row.Message);
                bot.Id = BotGroupMemberIdentity.Create(host.HostId, row.Id);
                var agent = _runtime.AgentsOf(host.HostId).FirstOrDefault(a => a.Id == bot.AgentId);
                var available = client?.SupportsBots == true && client.SupportsAcpGui && agent is not null && IsGuiAgent(agent);
                var reason = available ? null : client?.SupportsBots != true || !client.SupportsAcpGui
                    ? "主机尚不支持群聊所需的 Bot 图形会话，请更新主机。"
                    : "此 Bot 的 Agent 只支持终端或尚未加载；请在主机启用图形会话。";
                options.Add(new(bot, host.Name, available, reason, row.AvatarImage, agent?.Name));
            }
        }
        return new BotGroupSelectionOptions(options, group).Members.Select(option =>
            BotGroupMemberIdentity.TryParse(option.Bot.Id, out var hostId, out _)
                && Hosts.FirstOrDefault(h => h.HostId == hostId) is { } host
                    ? option with { HostName = host.Name } : option).ToArray();
    }

    public async Task NewGroupOnSelectedHostAsync()
    {
        if (SelectedRemoteHostId is not { } hostId || Hosts.FirstOrDefault(h => h.HostId == hostId) is not { } host) return;
        var client = _runtime.ClientOf(hostId);
        if (client?.SupportsBotGroups != true)
        {
            await ShowRemoteCreationErrorAsync("主机未连接或尚不支持群聊，请连接并更新主机后重试。");
            return;
        }
        IReadOnlyList<BotGroupBotOption> candidates;
        try
        {
            candidates = client.SupportsCrossHostBotGroups
                ? (await client.ListBotGroupCandidatesAsync(_refreshLifetime.Token)).Select(m => new BotGroupBotOption(new BotDefinition
                {
                    Id = m.BotId,
                    Name = m.BotName,
                    Color = m.BotColor,
                    Icon = m.BotIcon,
                    AgentId = m.AgentId,
                    HostDeviceKey = "remote:" + (m.SourceHostId ?? hostId),
                    IsPaused = m.IsPaused,
                }, m.HostName ?? host.Name)).ToArray()
                : host.Bots.Select(b => new BotGroupBotOption(SharedBotSnapshot.ToDefinition(hostId, b.Message), host.Name,
                    AvatarImage: b.AvatarImage)).ToArray();
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            if (!_disposed) await ShowRemoteCreationErrorAsync(e.Message);
            return;
        }
        if (candidates.Count == 0)
        {
            await _dialogs.ConfirmAsync(AppLangResources.Get(AppLangResourceKind.BotGroupNoBotsTitle),
                AppLangResources.Get(AppLangResourceKind.BotGroupNoBotsBody), AppLangResources.Get(AppLangResourceKind.UpdateClose));
            return;
        }
        var options = new BotGroupSelectionOptions(candidates);
        var request = await _dialogs.AskNewBotGroupAsync(options.Bots, options);
        if (request is null || _disposed) return;
        var version = _hostVersion;
        var selection = _selectionVersion;
        BotGroupMessageDto? created = null;
        try
        {
            if (!ReferenceEquals(client, _runtime.ClientOf(hostId))) throw new IOException("主机连接已变化，请重新打开创建群聊。");
            var validIds = client.SupportsCrossHostBotGroups
                ? (await client.ListBotGroupCandidatesAsync(_refreshLifetime.Token)).Select(m => m.BotId).ToHashSet(StringComparer.Ordinal)
                : host.Bots.Select(b => b.Id).ToHashSet(StringComparer.Ordinal);
            if (request.BotIds.Any(id => !validIds.Contains(id))) throw new IOException("所选 Bot 已不可用，请重新选择群成员。");
            created = await client.CreateBotGroupAsync(new CreateBotGroupMessage
            {
                Name = request.Name,
                WorkingDirectory = request.WorkingDirectory,
                BotIds = request.BotIds.ToList(),
                ReplyModeKind = request.ReplyMode.Kind.ToString().ToLowerInvariant(),
                ReplyModeBotId = request.ReplyMode.BotId,
            }, _refreshLifetime.Token);
            // Older group-capable hosts accept the original create DTO; extended settings use its existing update RPC.
            if (created.MaxHops != request.MaxHops)
            {
                created = await client.UpdateBotGroupAsync(new UpdateBotGroupMessage { GroupId = created.Id, Revision = created.Revision, MaxHops = request.MaxHops }, _refreshLifetime.Token);
            }
            await RefreshHostGroupsAsync(hostId);
            if (Current(version, selection) && SelectedRemoteHostId == hostId && Hosts.Contains(host))
            {
                // A workspace notification can supersede the refresh above. The create response is already authoritative.
                var row = host.Groups.FirstOrDefault(g => g.Id == created.Id);
                if (row is null)
                {
                    row = new SharedBotGroupRowViewModel(host, created, SelectGroup, OpenGroupRoom, CreateGroupThreadAsync)
                    {
                        HostOnline = host.IsConnected,
                    };
                    host.Groups.Add(row);
                    host.NotifyGroupsChanged();
                }
                OpenGroupRoom(row, null);
            }
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            if (_disposed) return;
            if (created is not null) await RefreshHostGroupsAsync(hostId);
            await ShowRemoteCreationErrorAsync(created is null ? e.Message : "群聊已在主机创建，但后续设置未完成：" + e.Message);
        }
    }

    public async Task ImportBotOnHostAsync(string hostId, string link)
    {
        var version = _hostVersion;
        var selection = _selectionVersion;
        var client = _runtime.ClientOf(hostId);
        if (client?.SupportsBots != true)
        {
            await ShowRemoteCreationErrorAsync("主机未连接或尚不支持 Bot 导入。");
            return;
        }
        try
        {
            var imported = await client.ImportBotAsync(link, _refreshLifetime.Token);
            if (Current(version, selection) && SelectedRemoteHostId == hostId)
            {
                SelectCreatedBot(hostId, imported);
            }
            await RefreshHostAsync(hostId);
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            if (!_disposed) await ShowRemoteCreationErrorAsync(e.Message);
        }
    }

    private Task<bool> ShowRemoteCreationErrorAsync(string message) => _dialogs.ConfirmAsync(
        AppLangResources.Get(AppLangResourceKind.BotGroupSectionGroups), message, AppLangResources.Get(AppLangResourceKind.UpdateClose));
}
