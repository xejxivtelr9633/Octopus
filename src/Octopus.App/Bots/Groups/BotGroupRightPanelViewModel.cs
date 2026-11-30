using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Agents;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Core.Bots;
using Octopus.App.Bots.Remote;
using TKCode.Arc;
using TKCode.Arc.Localization;

namespace Octopus.App.Bots.Groups;

public enum BotGroupRightTab
{
    Overview,
    Items
}

/// <summary>One member bot row in the Bot Group right panel.</summary>
public sealed partial class BotGroupRightMemberViewModel(
    BotDefinition bot,
    BotGroupAvatarTile avatar,
    string agentName,
    bool canRemove,
    Action<string> jumpToBot,
    Func<string, Task> removeMember,
    string hostName = "本机") : ObservableObject
{
    public string BotId { get; } = bot.Id;
    public string Name { get; } = bot.Name;
    public BotGroupAvatarTile Avatar { get; } = avatar;
    public string AgentName { get; } = agentName;
    public string HostName { get; } = hostName;
    public IBrush AgentAccent { get; } = NewBotDialogViewModel.AgentAccent(bot.AgentId);
    public bool IsPaused { get; } = bot.IsPaused;
    public bool CanRemove { get; } = canRemove;

    [RelayCommand]
    private void JumpToBot() => jumpToBot(BotId);

    [RelayCommand]
    private Task RemoveAsync() => removeMember(BotId);
}

/// <summary>One aggregated <see cref="BotWorkItem"/> card tagged with its owning member bot.</summary>
public sealed class BotGroupWorkItemCardViewModel
{
    public BotGroupWorkItemCardViewModel(
        BotDefinition bot,
        BotWorkItem item,
        Action<string, string, string?> resolve)
    {
        BotId = bot.Id;
        BotName = bot.Name;
        BotBrush = BotGroupUiHelpers.ParseBrush(bot.Color);
        ItemId = item.Id;
        NumberText = $"#{item.Number}";
        Title = item.Title;
        IsNeedsYou = item.Status == BotWorkItemStatus.NeedsYou;
        Question = item.Question;
        HasQuestion = !string.IsNullOrWhiteSpace(item.Question);
        StatusLabel = item.Status switch
        {
            BotWorkItemStatus.NeedsYou => AppLangResources.Get(AppLangResourceKind.BotStatusWorking),
            BotWorkItemStatus.Working => AppLangResources.Get(AppLangResourceKind.BotStatusWorking),
            _ => item.Status.ToString(),
        };
        Options = [.. item.Options.Select(o => new BotWorkItemOptionViewModel(o, opt => resolve(bot.Id, item.Id, opt)))];
    }

    public string BotId { get; }
    public string BotName { get; }
    public IBrush BotBrush { get; }
    public string ItemId { get; }
    public string NumberText { get; }
    public string Title { get; }
    public bool IsNeedsYou { get; }
    public string? Question { get; }
    public bool HasQuestion { get; }
    public string StatusLabel { get; }
    public IReadOnlyList<BotWorkItemOptionViewModel> Options { get; }
}

/// <summary>
/// Right panel shown in Bot mode when a Bot Group is active:
/// 2 tabs: Overview &amp; Members | Aggregated Work Items.
/// </summary>
public sealed partial class BotGroupRightPanelViewModel : ObservableObject, IDisposable
{
    private static readonly int[] DefaultHopPresets = [2, 4, 6, 8, 12, 16, 20];

    private readonly IBotGroupService _groups;
    private readonly IBotGroupBotSource _bots;
    private readonly IDialogService _dialogs;
    private readonly IAgentCatalog _catalog;
    private readonly IProjectIconStore? _icons;
    private readonly EventHandler<BotGroupChangedEventArgs> _onGroupsChanged;
    private readonly EventHandler<BotChangedEventArgs> _onBotsChanged;
    private bool _hydrating;
    private bool _disposed;
    private int _optionsVersion;
    private IReadOnlyList<BotGroupBotOption> _memberOptions = [];
    private string? _optionsGroupId;
    private string? _lastGroupId;
    private int _lastGroupRevision = -1;

    public BotGroupRightPanelViewModel(
        IBotGroupService groups,
        IBotService bots,
        IDialogService dialogs,
        IAgentCatalog catalog,
        IProjectIconStore? icons = null,
        SharedBotsViewModel? sharedBots = null)
        : this(groups, new LocalBotGroupBotSource(bots, groups, sharedBots, icons), dialogs, catalog, icons) { }

    internal BotGroupRightPanelViewModel(
        IBotGroupService groups,
        IBotGroupBotSource bots,
        IDialogService dialogs,
        IAgentCatalog catalog,
        IProjectIconStore? icons)
    {
        _groups = groups;
        _bots = bots;
        _dialogs = dialogs;
        _catalog = catalog;
        _icons = bots as IProjectIconStore ?? icons;

        _onGroupsChanged = (_, e) =>
        {
            // Right panel only displays group settings, members, and aggregated bot work items;
            // room messages and tool approvals never affect it.
            if (e.Kind is BotGroupChangeKind.Messages or BotGroupChangeKind.Approvals)
            {
                return;
            }
            UiContext.Run(() =>
            {
                if (_disposed) return;
                var current = _groups.CurrentGroup;
                if (e.Kind == BotGroupChangeKind.Groups
                    && current is not null
                    && string.Equals(current.Id, _lastGroupId, StringComparison.Ordinal)
                    && current.Revision == _lastGroupRevision)
                {
                    return;
                }
                Refresh();
                _ = RefreshMemberOptionsAsync();
            });
        };
        _onBotsChanged = (_, e) =>
        {
            if (e.Kind is BotChangeKind.Files or BotChangeKind.ActiveChat or BotChangeKind.Schedules)
            {
                return;
            }
            UiContext.Run(() =>
            {
                if (!_disposed) { Refresh(); _ = RefreshMemberOptionsAsync(); }
            });
        };

        _groups.Changed += _onGroupsChanged;
        _bots.Changed += _onBotsChanged;
        ArcLanguage.Changed += OnLanguageChanged;

        BuildStaticOptions();
        Refresh();
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e) => UiContext.Run(() =>
    {
        if (_disposed) return;
        BuildStaticOptions();
        Refresh();
    });

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _optionsVersion++;
        _groups.Changed -= _onGroupsChanged;
        _bots.Changed -= _onBotsChanged;
        ArcLanguage.Changed -= OnLanguageChanged;
    }

    public ObservableCollection<BotGroupAvatarTile> GroupAvatars { get; } = [];
    public ObservableCollection<BotGroupRightMemberViewModel> Members { get; } = [];
    public ObservableCollection<BotGroupWorkItemCardViewModel> WorkItems { get; } = [];
    public ObservableCollection<SelectOption> ReplyModeOptions { get; } = [];
    public ObservableCollection<SelectOption> DefaultBotOptions { get; } = [];
    public ObservableCollection<SelectOption> MaxHopsOptions { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TabKey), nameof(IsOverviewTab), nameof(IsItemsTab))]
    public partial BotGroupRightTab Tab { get; set; } = BotGroupRightTab.Overview;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoGroup), nameof(IsOverviewTab), nameof(IsItemsTab))]
    public partial bool HasGroup { get; private set; }

    [ObservableProperty] public partial string GroupName { get; private set; } = "";
    [ObservableProperty] public partial string MemberCountText { get; private set; } = "";
    [ObservableProperty] public partial bool HasSingleAvatar { get; private set; }
    [ObservableProperty] public partial bool HasMultiAvatar { get; private set; }
    [ObservableProperty] public partial BotGroupAvatarTile? SingleAvatar { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDefaultBotPicker))]
    public partial string SelectedReplyModeKind { get; set; } = "mentions";

    [ObservableProperty] public partial string SelectedDefaultBotId { get; set; } = "";
    [ObservableProperty] public partial string SelectedMaxHopsKey { get; set; } = BotGroupDefinition.DefaultMaxHops.ToString();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoWorkItems))]
    public partial bool HasWorkItems { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNeedsCount), nameof(NeedsCountText))]
    public partial int NeedsCount { get; private set; }

    public bool HasNoGroup => !HasGroup;
    public bool CanOperate => (_groups as IBotGroupConnectionState)?.CanOperate ?? true;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOperationError))]
    public partial string? OperationErrorText { get; private set; }
    public bool HasOperationError => !string.IsNullOrWhiteSpace(OperationErrorText);
    public bool IsOverviewTab => HasGroup && Tab == BotGroupRightTab.Overview;
    public bool IsItemsTab => HasGroup && Tab == BotGroupRightTab.Items;
    public bool HasNoWorkItems => !HasWorkItems;
    public bool HasNeedsCount => NeedsCount > 0;
    public string NeedsCountText => NeedsCount > 99 ? "99+" : NeedsCount.ToString();
    public bool ShowDefaultBotPicker => string.Equals(SelectedReplyModeKind, "bot", StringComparison.Ordinal) && DefaultBotOptions.Count > 0;

    public string TabKey
    {
        get => Tab == BotGroupRightTab.Items ? "items" : "overview";
        set => Tab = string.Equals(value, "items", StringComparison.Ordinal) ? BotGroupRightTab.Items : BotGroupRightTab.Overview;
    }

    partial void OnSelectedReplyModeKindChanged(string value)
    {
        if (_hydrating || value is not ("mentions" or "all" or "bot") || _groups.CurrentGroup is not { } group)
        {
            return;
        }
        var mode = value switch
        {
            "all" => new BotGroupReplyMode { Kind = BotGroupReplyModeKind.All },
            "bot" => new BotGroupReplyMode
            {
                Kind = BotGroupReplyModeKind.Bot,
                BotId = !string.IsNullOrWhiteSpace(SelectedDefaultBotId)
                    ? SelectedDefaultBotId
                    : group.Members.FirstOrDefault()?.BotId,
            },
            _ => new BotGroupReplyMode { Kind = BotGroupReplyModeKind.Mentions },
        };
        if (mode.Kind == group.ReplyMode.Kind && (mode.Kind != BotGroupReplyModeKind.Bot
            || string.Equals(mode.BotId, group.ReplyMode.BotId, StringComparison.Ordinal)))
        {
            return;
        }
        _ = RunCommandAsync(() => _groups.UpdateGroupAsync(new UpdateBotGroupRequest(group.Id, group.Revision, ReplyMode: mode)));
    }

    partial void OnSelectedDefaultBotIdChanged(string value)
    {
        if (_hydrating || _groups.CurrentGroup is not { } group || string.IsNullOrWhiteSpace(value))
        {
            return;
        }
        if (group.ReplyMode.Kind != BotGroupReplyModeKind.Bot
            || string.Equals(group.ReplyMode.BotId, value, StringComparison.Ordinal))
        {
            return;
        }
        _ = RunCommandAsync(() => _groups.UpdateGroupAsync(new UpdateBotGroupRequest(
            group.Id,
            group.Revision,
            ReplyMode: new BotGroupReplyMode { Kind = BotGroupReplyModeKind.Bot, BotId = value })));
    }

    partial void OnSelectedMaxHopsKeyChanged(string value)
    {
        if (_hydrating || _groups.CurrentGroup is not { } group)
        {
            return;
        }
        if (!int.TryParse(value, out var hops) || hops <= 0 || hops == group.MaxHops)
        {
            return;
        }
        _ = RunCommandAsync(() => _groups.UpdateGroupAsync(new UpdateBotGroupRequest(group.Id, group.Revision, MaxHops: Math.Clamp(hops, 1, 30))));
    }

    private void BuildStaticOptions()
    {
        ReplyModeOptions.Clear();
        ReplyModeOptions.Add(new SelectOption("mentions", AppLangResources.Get(AppLangResourceKind.BotGroupReplyModeMentions)));
        ReplyModeOptions.Add(new SelectOption("all", AppLangResources.Get(AppLangResourceKind.BotGroupReplyModeAll)));
        ReplyModeOptions.Add(new SelectOption("bot", AppLangResources.Get(AppLangResourceKind.BotGroupReplyModeBot)));

        RebuildMaxHopsOptions(_groups.CurrentGroup?.MaxHops ?? BotGroupDefinition.DefaultMaxHops);
    }

    private void RebuildMaxHopsOptions(int currentHops)
    {
        var clamped = Math.Clamp(currentHops, 1, 30);
        var values = DefaultHopPresets.ToList();
        if (!values.Contains(clamped))
        {
            values.Add(clamped);
            values.Sort();
        }
        MaxHopsOptions.Clear();
        foreach (var h in values)
        {
            MaxHopsOptions.Add(new SelectOption(h.ToString(), AppLangResources.Format(AppLangResourceKind.BotGroupHopsOption, h)));
        }
    }

    public void Refresh()
    {
        OnPropertyChanged(nameof(CanOperate));
        OperationErrorText = (_groups as IBotGroupConnectionState)?.OperationError;
        var group = _groups.CurrentGroup;
        if (_optionsGroupId != group?.Id)
        {
            _optionsGroupId = group?.Id;
            _memberOptions = [];
            _ = RefreshMemberOptionsAsync();
        }
        if (group is null)
        {
            _lastGroupId = null;
            _lastGroupRevision = -1;
            HasGroup = false;
            GroupName = "";
            MemberCountText = "";
            GroupAvatars.Clear();
            Members.Clear();
            WorkItems.Clear();
            HasWorkItems = false;
            NeedsCount = 0;
            return;
        }

        _lastGroupId = group.Id;
        _lastGroupRevision = group.Revision;

        _hydrating = true;
        try
        {
            HasGroup = true;
            GroupName = group.Name;
            MemberCountText = AppLangResources.Format(AppLangResourceKind.BotGroupMemberCount, group.Members.Count);

            Members.Clear();
            DefaultBotOptions.Clear();
            var memberBots = new List<BotDefinition>(group.Members.Count);
            var canRemove = group.Members.Count > 1;
            foreach (var member in group.Members)
            {
                var option = _memberOptions.FirstOrDefault(o => o.Bot.Id == member.BotId);
                var bot = option?.Bot ?? _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, member.BotId, StringComparison.Ordinal))
                    ?? (member.Source is { } source ? BotGroupSelectionOptions.FromReference(source)
                        : new BotDefinition { Id = member.BotId, Name = member.BotId, Color = "#9CA3AF" });
                memberBots.Add(bot);
                var imageKey = _bots is LocalBotGroupBotSource && BotGroupMemberIdentity.TryParse(bot.Id, out _, out _) ? bot.Id : bot.Image;
                var avatar = BotGroupUiHelpers.BuildBotAvatar(bot.Id, bot.Name, bot.Color, bot.Icon, imageKey, _icons);
                if (option?.AvatarImage is { } image) avatar = avatar with { AvatarImage = image };
                var agentName = option?.AgentName ?? (bot.HostDeviceKey == "local" ? _catalog.Find(bot.AgentId)?.Name : null) ?? bot.AgentId;
                var hostName = option?.HostName ?? member.Source?.HostId ?? (bot.HostDeviceKey == "local" ? "本机" : bot.HostDeviceKey);
                Members.Add(new BotGroupRightMemberViewModel(
                    bot,
                    avatar,
                    agentName,
                    canRemove,
                    JumpToBot,
                    RemoveMemberAsync,
                    hostName));
                DefaultBotOptions.Add(new SelectOption(bot.Id, $"{bot.Name} · {hostName}"));
            }
            GroupAvatars.Clear();
            foreach (var member in Members.Take(4)) GroupAvatars.Add(member.Avatar);
            HasSingleAvatar = GroupAvatars.Count == 1;
            HasMultiAvatar = GroupAvatars.Count > 1;
            SingleAvatar = GroupAvatars.FirstOrDefault();

            RebuildMaxHopsOptions(group.MaxHops);
            SelectedReplyModeKind = group.ReplyMode.Kind switch
            {
                BotGroupReplyModeKind.All => "all",
                BotGroupReplyModeKind.Bot => "bot",
                _ => "mentions",
            };
            SelectedDefaultBotId = !string.IsNullOrWhiteSpace(group.ReplyMode.BotId)
                && memberBots.Any(b => string.Equals(b.Id, group.ReplyMode.BotId, StringComparison.Ordinal))
                    ? group.ReplyMode.BotId!
                    : (memberBots.FirstOrDefault()?.Id ?? "");
            SelectedMaxHopsKey = Math.Clamp(group.MaxHops, 1, 30).ToString();

            WorkItems.Clear();
            var aggregated = memberBots
                .SelectMany(b => b.Items
                    .Where(i => i.Status != BotWorkItemStatus.Canceled)
                    .Select(i => (Bot: b, Item: i)))
                .OrderBy(pair => pair.Item.Status == BotWorkItemStatus.NeedsYou ? 0 : 1)
                .ThenByDescending(pair => pair.Item.Number)
                .ToList();

            var needs = 0;
            foreach (var (bot, item) in aggregated)
            {
                if (item.Status == BotWorkItemStatus.NeedsYou)
                {
                    needs++;
                }
                WorkItems.Add(new BotGroupWorkItemCardViewModel(
                    bot,
                    item,
                    (botId, itemId, chosen) => _bots.ResolveWorkItem(botId, itemId, chosen)));
            }
            HasWorkItems = WorkItems.Count > 0;
            NeedsCount = needs;
            OnPropertyChanged(nameof(ShowDefaultBotPicker));
        }
        finally
        {
            _hydrating = false;
        }
    }

    private void JumpToBot(string botId) => _bots.SelectBot(botId);

    private async Task RefreshMemberOptionsAsync()
    {
        var group = _groups.CurrentGroup;
        var version = ++_optionsVersion;
        if (group is null || _disposed) return;
        try
        {
            var options = await _bots.GetMemberOptionsAsync(group);
            if (_disposed || version != _optionsVersion || _groups.CurrentGroup?.Id != group.Id) return;
            _memberOptions = options;
            Refresh();
        }
        catch (Exception e)
        {
            if (!_disposed && version == _optionsVersion) OperationErrorText = e.Message;
        }
    }

    private async Task RemoveMemberAsync(string botId)
    {
        var group = _groups.CurrentGroup;
        if (group is null || group.Members.Count <= 1)
        {
            return;
        }
        var nextBotIds = group.Members
            .Select(m => m.BotId)
            .Where(id => !string.Equals(id, botId, StringComparison.Ordinal))
            .ToList();
        if (nextBotIds.Count == 0)
        {
            return;
        }
        await RunCommandAsync(() => _groups.UpdateGroupAsync(new UpdateBotGroupRequest(group.Id, group.Revision, BotIds: nextBotIds)));
    }

    [RelayCommand]
    private async Task ManageMembersAsync()
    {
        var group = _groups.CurrentGroup;
        if (group is null)
        {
            return;
        }
        await RunCommandAsync(async () =>
        {
            var options = new BotGroupSelectionOptions(await _bots.GetMemberOptionsAsync(group), group);
            var result = await _dialogs.AskEditBotGroupAsync(group, options.Bots, options);
            if (result is null)
            {
                return;
            }
            options = new BotGroupSelectionOptions(await _bots.GetMemberOptionsAsync(group), group);
            await _groups.UpdateGroupAsync(new UpdateBotGroupRequest(
                group.Id,
                group.Revision,
                result.Name,
                result.BotIds,
                result.ReplyMode,
                result.MaxHops,
                Members: options.BuildReferences(result.BotIds)));
        });
    }

    [RelayCommand]
    private async Task CreateThreadAsync()
    {
        if (_groups.CurrentGroup is not { } group)
        {
            return;
        }
        await RunCommandAsync(() => _groups.CreateThreadAsync(group.Id));
    }

    [RelayCommand]
    private async Task RenameGroupAsync()
    {
        if (_groups.CurrentGroup is not { } group)
        {
            return;
        }
        var name = await _dialogs.AskNameAsync(
            AppLangResources.Get(AppLangResourceKind.BotGroupRenameTitle),
            AppLangResources.Get(AppLangResourceKind.BotGroupDialogNameLabel),
            group.Name,
            AppLangResources.Get(AppLangResourceKind.Save));
        if (!string.IsNullOrWhiteSpace(name))
        {
            await RunCommandAsync(() => _groups.UpdateGroupAsync(new UpdateBotGroupRequest(group.Id, group.Revision, Name: name)));
        }
    }

    [RelayCommand]
    private async Task DeleteGroupAsync()
    {
        if (_groups.CurrentGroup is not { } group)
        {
            return;
        }
        var ok = await _dialogs.ConfirmAsync(
            AppLangResources.Format(AppLangResourceKind.BotGroupDeleteConfirmTitle, group.Name),
            AppLangResources.Get(AppLangResourceKind.BotGroupDeleteConfirmBody),
            AppLangResources.Get(AppLangResourceKind.BotGroupMenuDelete),
            isDanger: true);
        if (ok)
        {
            await RunCommandAsync(() => _groups.DeleteGroupAsync(group.Id));
        }
    }

    private async Task RunCommandAsync(Func<Task> action)
    {
        try
        {
            if (!CanOperate) throw new IOException("主机未连接，暂时无法操作群聊。");
            await action();
            OperationErrorText = null;
        }
        catch (Exception e) { OperationErrorText = e.Message; }
    }
}
