using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Agents;
using Octopus.App.Bots;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Plugins;
using Octopus.App.Plugins.Marketplace;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.Core.Projects;
using Octopus.Platform;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.Sidebar;

/// <summary>One chat/session row inside a project node or the Recent section of the Codex single-column tree sidebar.</summary>
public sealed partial class CodexSessionItemViewModel : ObservableObject
{
    public CodexSessionItemViewModel(
        string projectId,
        string projectName,
        string itemId,
        string title,
        ProjectItemKind kind,
        bool isActive,
        Action<string, string> activate)
    {
        ProjectId = projectId;
        ProjectName = projectName;
        ItemId = itemId;
        Title = title;
        Kind = kind;
        IsActive = isActive;
        ActivateCommand = new RelayCommand(() => activate(ProjectId, ItemId));
    }

    public string ProjectId { get; }
    public string ProjectName { get; }
    public string ItemId { get; }
    public string Title { get; }
    public ProjectItemKind Kind { get; }
    public bool IsActive { get; }
    public LucideIconKind IconKind => Kind switch
    {
        ProjectItemKind.Terminal => LucideIconKind.Terminal,
        ProjectItemKind.File => LucideIconKind.FileText,
        ProjectItemKind.Plugin => LucideIconKind.Puzzle,
        _ => LucideIconKind.MessageSquare,
    };

    public IRelayCommand ActivateCommand { get; }
}

/// <summary>One project row with its collapsible chat children in the Codex single-column tree sidebar.</summary>
public sealed partial class CodexProjectNodeViewModel : ObservableObject
{
    private readonly Action<string> _toggleExpand;
    private readonly Action<string> _newChat;

    public CodexProjectNodeViewModel(
        Project project,
        bool isCurrent,
        bool isExpanded,
        IReadOnlyList<CodexSessionItemViewModel> sessions,
        Action<string> toggleExpand,
        Action<string> newChat)
    {
        Project = project;
        Id = project.Id;
        Name = project.Name;
        Path = project.Path;
        DisplayPath = AbbreviateHome(project.Path);
        IsCurrent = isCurrent;
        IsHidden = project.IsHidden;
        IsExpanded = isExpanded;
        ChatCount = project.Items.Count;
        ChatCountText = PluginText.Get($"{ChatCount} 次聊天", ChatCount == 1 ? "1 chat" : $"{ChatCount} chats");
        Sessions = new ObservableCollection<CodexSessionItemViewModel>(sessions);
        _toggleExpand = toggleExpand;
        _newChat = newChat;
        ToggleExpandCommand = new RelayCommand(() => _toggleExpand(Id));
        NewChatCommand = new RelayCommand(() => _newChat(Id));
    }

    public Project Project { get; }
    public string Id { get; }
    public string Name { get; }
    public string Path { get; }
    public string DisplayPath { get; }
    public bool IsCurrent { get; }
    public bool IsHidden { get; }
    public bool IsExpanded { get; }
    public int ChatCount { get; }
    public string ChatCountText { get; }
    public ObservableCollection<CodexSessionItemViewModel> Sessions { get; }
    public bool HasSessions => Sessions.Count > 0;
    public bool ShowEmptySessions => IsExpanded && Sessions.Count == 0;
    public bool ShowSessionsList => IsExpanded && Sessions.Count > 0;

    public IRelayCommand ToggleExpandCommand { get; }
    public IRelayCommand NewChatCommand { get; }

    private static string AbbreviateHome(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home) && path.StartsWith(home, StringComparison.Ordinal))
        {
            return "~" + path[home.Length..];
        }
        return path;
    }
}

/// <summary>One plugin-contributed sidebar section shown inside the customizable Codex sidebar.</summary>
public sealed partial class CodexPluginSectionViewModel : ObservableObject
{
    public CodexPluginSectionViewModel(string id, string title, string pluginName, bool isExpanded, Action<string> toggle)
    {
        Id = id;
        Title = title;
        PluginName = pluginName;
        IsExpanded = isExpanded;
        ToggleCommand = new RelayCommand(() => toggle(Id));
    }

    public string Id { get; }
    public string Title { get; }
    public string PluginName { get; }
    [ObservableProperty] public partial bool IsExpanded { get; set; }
    public IRelayCommand ToggleCommand { get; }
}

/// <summary>One ordered section slot rendered inside <see cref="CodexSidebarView"/>.</summary>
public sealed class CodexSectionSlotViewModel
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public bool IsProjects => string.Equals(Id, WorkbenchLayoutService.SectionProjects, StringComparison.Ordinal);
    public bool IsRecent => string.Equals(Id, WorkbenchLayoutService.SectionRecent, StringComparison.Ordinal);
    public bool IsBots => string.Equals(Id, WorkbenchLayoutService.SectionBots, StringComparison.Ordinal);
    public bool IsPlugin => !IsProjects && !IsRecent && !IsBots;
    public CodexPluginSectionViewModel? PluginSection { get; init; }
}

/// <summary>One action inside the Codex floating project popover card (built-in or plugin-injected).</summary>
public sealed class CodexProjectActionViewModel
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required LucideIconKind Icon { get; init; }
    public bool IsPlugin { get; init; }
    public string? PluginBadge { get; init; }
    public bool IsDestructive { get; init; }
    public bool SeparatorBefore { get; init; }
    public required IRelayCommand Command { get; init; }
}

/// <summary>
/// Codex-style single-column tree sidebar: projects with collapsible chat children, hover <c>···</c> + new-chat buttons,
/// customizable ordered sections (Projects / Recent / Bots / Plugin sections), and floating project card popover.
/// </summary>
public sealed partial class CodexSidebarViewModel : ObservableObject, IDisposable
{
    private readonly IProjectService _projects;
    private readonly WorkbenchLayoutService _layout;
    private readonly IItemOpener _opener;
    private readonly IDialogService _dialogs;
    private readonly IFileOpener _files;
    private readonly ISettingsNavigator _navigator;
    private readonly IAgentCatalog? _agents;
    private readonly IBotService? _bots;
    private readonly PluginMarketplaceViewModel? _marketplace;
    private readonly PluginMenus? _pluginMenus;
    private readonly PluginSidebarService? _pluginSidebar;

    private readonly HashSet<string> _collapsedProjects = new(StringComparer.Ordinal);
    private readonly HashSet<string> _collapsedPluginSections = new(StringComparer.Ordinal);

    public CodexSidebarViewModel(
        IProjectService projects,
        WorkbenchLayoutService layout,
        IItemOpener opener,
        IDialogService dialogs,
        IFileOpener files,
        ISettingsNavigator navigator,
        IAgentCatalog? agents = null,
        IBotService? bots = null,
        PluginMarketplaceViewModel? marketplace = null,
        PluginMenus? pluginMenus = null,
        PluginSidebarService? pluginSidebar = null)
    {
        _projects = projects;
        _layout = layout;
        _opener = opener;
        _dialogs = dialogs;
        _files = files;
        _navigator = navigator;
        _agents = agents;
        _bots = bots;
        _marketplace = marketplace;
        _pluginMenus = pluginMenus;
        _pluginSidebar = pluginSidebar;

        _projects.Changed += OnProjectsChanged;
        _layout.Changed += OnLayoutChanged;
        _bots?.Changed += OnBotsChanged;
        _pluginMenus?.Changed += OnPluginsChanged;
        _pluginSidebar?.Changed += OnPluginsChanged;

        Rebuild();
    }

    /// <summary>Raised when the floating project popover should close after an action runs.</summary>
    public event EventHandler? CloseProjectPopoverRequested;

    public ObservableCollection<CodexSectionSlotViewModel> OrderedSections { get; } = [];
    public ObservableCollection<CodexProjectNodeViewModel> VisibleProjects { get; } = [];
    public ObservableCollection<CodexProjectNodeViewModel> HiddenProjects { get; } = [];
    public ObservableCollection<CodexSessionItemViewModel> RecentSessions { get; } = [];
    public ObservableCollection<CodexProjectActionViewModel> ActiveProjectMenuActions { get; } = [];

    [ObservableProperty] public partial string SearchText { get; set; } = "";
    [ObservableProperty] public partial bool IsProjectsSectionExpanded { get; set; } = true;
    [ObservableProperty] public partial bool IsRecentSectionExpanded { get; set; } = false;
    [ObservableProperty] public partial bool IsBotsSectionExpanded { get; set; } = false;
    [ObservableProperty] public partial bool IsHiddenProjectsExpanded { get; set; } = false;

    [ObservableProperty] public partial CodexProjectNodeViewModel? PopoverProject { get; private set; }

    public bool HasHiddenProjects => HiddenProjects.Count > 0;
    public bool HasRecentSessions => RecentSessions.Count > 0;
    public bool ShowCompactFooter => !_layout.ShowActivityBar;
    public string ProjectsHeaderLabel => PluginText.Get("项目", "Projects");
    public string RecentHeaderLabel => PluginText.Get("最近", "Recent");
    public string BotsHeaderLabel => PluginText.Get("Bots 自动化", "Bots");
    public string HiddenProjectsLabel => PluginText.Get($"已隐藏项目 ({HiddenProjects.Count})", $"Hidden ({HiddenProjects.Count})");
    public string EmptyChatsLabel => PluginText.Get("暂无聊天", "No chats yet");
    public string EmptyRecentLabel => PluginText.Get("暂无最近会话", "No recent sessions");
    public string SearchPlaceholder => PluginText.Get("搜索项目或聊天…", "Search projects or chats…");
    public string OpenBotsLabel => PluginText.Get("打开 Bots 工作区", "Open Bots Workspace");
    public string MarketplaceLabel => PluginText.Get("插件市场", "Plugins");
    public string SettingsLabel => AppLangResources.Get(AppLangResourceKind.Settings);
    public string BotsSummaryText
    {
        get
        {
            var count = _bots?.Bots.Count ?? 0;
            return PluginText.Get($"{count} 个 Bot", count == 1 ? "1 Bot" : $"{count} Bots");
        }
    }

    partial void OnSearchTextChanged(string value) => Rebuild();

    [RelayCommand]
    private void ToggleProjectsSection() => IsProjectsSectionExpanded = !IsProjectsSectionExpanded;

    [RelayCommand]
    private void ToggleRecentSection() => IsRecentSectionExpanded = !IsRecentSectionExpanded;

    [RelayCommand]
    private void ToggleBotsSection() => IsBotsSectionExpanded = !IsBotsSectionExpanded;

    [RelayCommand]
    private void ToggleHiddenProjects() => IsHiddenProjectsExpanded = !IsHiddenProjectsExpanded;

    [RelayCommand]
    private Task AddProjectAsync() => _opener.PickAndAddProjectAsync();

    [RelayCommand]
    private void OpenBots()
    {
        _marketplace?.SetActive(false);
        _bots?.SetBotMode(true);
    }

    [RelayCommand]
    private void OpenMarketplace()
    {
        _bots?.SetBotMode(false);
        _marketplace?.SetActive(true);
    }

    [RelayCommand]
    private void OpenSettings() => _navigator.OpenSettings();

    [RelayCommand]
    private void UnhideProject(string projectId) => _projects.SetProjectHidden(projectId, false);

    public void PrepareProjectPopover(CodexProjectNodeViewModel node)
    {
        PopoverProject = node;
        ActiveProjectMenuActions.Clear();

        if (_layout.IsProjectMenuItemVisible(WorkbenchLayoutService.ProjectMenuEdit))
        {
            ActiveProjectMenuActions.Add(new CodexProjectActionViewModel
            {
                Id = WorkbenchLayoutService.ProjectMenuEdit,
                Title = PluginText.Get("编辑项目", "Edit Project"),
                Icon = LucideIconKind.Settings,
                Command = new AsyncRelayCommand(() => RenameProjectAsync(node.Project)),
            });
        }

        if (_layout.IsProjectMenuItemVisible(WorkbenchLayoutService.ProjectMenuOpenFolder))
        {
            ActiveProjectMenuActions.Add(new CodexProjectActionViewModel
            {
                Id = WorkbenchLayoutService.ProjectMenuOpenFolder,
                Title = AppLangResources.Get(AppLangResourceKind.RevealInFileManager),
                Icon = LucideIconKind.FolderOpen,
                Command = new RelayCommand(() =>
                {
                    CloseProjectPopoverRequested?.Invoke(this, EventArgs.Empty);
                    _files.Reveal(node.Project.Path);
                }),
            });
        }

        if (_layout.IsProjectMenuItemVisible(WorkbenchLayoutService.ProjectMenuHide))
        {
            ActiveProjectMenuActions.Add(new CodexProjectActionViewModel
            {
                Id = WorkbenchLayoutService.ProjectMenuHide,
                Title = AppLangResources.Get(node.Project.IsHidden ? AppLangResourceKind.UnhideProject : AppLangResourceKind.HideProject),
                Icon = node.Project.IsHidden ? LucideIconKind.Eye : LucideIconKind.EyeOff,
                Command = new RelayCommand(() =>
                {
                    CloseProjectPopoverRequested?.Invoke(this, EventArgs.Empty);
                    _projects.SetProjectHidden(node.Project.Id, !node.Project.IsHidden);
                }),
            });
        }

        if (_pluginMenus is not null)
        {
            var pluginEntries = _pluginMenus.GetEntries(PluginMenus.SidebarProjectContext);
            var firstPlugin = true;
            foreach (var entry in pluginEntries)
            {
                if (!_layout.IsProjectMenuItemVisible(entry.FullId)) continue;
                var captured = entry;
                ActiveProjectMenuActions.Add(new CodexProjectActionViewModel
                {
                    Id = captured.FullId,
                    Title = captured.Title,
                    Icon = Plugins.Rendering.UiIcons.Parse(captured.Icon) ?? LucideIconKind.Puzzle,
                    IsPlugin = true,
                    PluginBadge = PluginText.Get("插件", "Plugin"),
                    SeparatorBefore = firstPlugin && ActiveProjectMenuActions.Count > 0,
                    Command = new RelayCommand(() =>
                    {
                        CloseProjectPopoverRequested?.Invoke(this, EventArgs.Empty);
                        _pluginMenus.Execute(captured, node.Project);
                    }),
                });
                firstPlugin = false;
            }
        }

        if (_layout.IsProjectMenuItemVisible(WorkbenchLayoutService.ProjectMenuRemove))
        {
            ActiveProjectMenuActions.Add(new CodexProjectActionViewModel
            {
                Id = WorkbenchLayoutService.ProjectMenuRemove,
                Title = AppLangResources.Get(AppLangResourceKind.RemoveProject),
                Icon = LucideIconKind.Trash2,
                IsDestructive = true,
                SeparatorBefore = ActiveProjectMenuActions.Count > 0,
                Command = new AsyncRelayCommand(() => RemoveProjectAsync(node.Project)),
            });
        }
    }

    private async Task RenameProjectAsync(Project project)
    {
        CloseProjectPopoverRequested?.Invoke(this, EventArgs.Empty);
        var next = await _dialogs.AskNameAsync(
            AppLangResources.Get(AppLangResourceKind.RenameProject),
            PluginText.Get("项目名称", "Project Name"),
            project.Name,
            PluginText.Get("保存", "Save"));
        if (!string.IsNullOrWhiteSpace(next))
        {
            _projects.RenameProject(project.Id, next.Trim());
        }
    }

    private async Task RemoveProjectAsync(Project project)
    {
        CloseProjectPopoverRequested?.Invoke(this, EventArgs.Empty);
        var confirmed = await _dialogs.ConfirmAsync(
            AppLangResources.Format(AppLangResourceKind.RemoveProjectTitle, project.Name),
            AppLangResources.Get(AppLangResourceKind.RemoveProjectBody),
            AppLangResources.Get(AppLangResourceKind.RemoveProject),
            isDanger: true);
        if (confirmed)
        {
            _projects.RemoveProject(project.Id);
        }
    }

    private void ToggleProjectExpand(string projectId)
    {
        if (_projects.Current?.Id != projectId)
        {
            _projects.SetCurrent(projectId);
            _collapsedProjects.Remove(projectId);
        }
        else if (!_collapsedProjects.Remove(projectId))
        {
            _collapsedProjects.Add(projectId);
        }
        Rebuild();
    }

    private void LaunchNewChat(string projectId)
    {
        if (_projects.Current?.Id != projectId)
        {
            _projects.SetCurrent(projectId);
        }
        if (_opener.OpenDefaultAgent() is null)
        {
            _opener.OpenTerminal();
        }
    }

    private void ActivateSession(string projectId, string itemId)
    {
        if (_projects.Current?.Id != projectId)
        {
            _projects.SetCurrent(projectId);
        }
        _projects.ActivateItem(itemId);
    }

    private void TogglePluginSection(string sectionId)
    {
        if (!_collapsedPluginSections.Remove(sectionId))
        {
            _collapsedPluginSections.Add(sectionId);
        }
        RebuildSections();
    }

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e) => UiContext.Run(Rebuild);
    private void OnLayoutChanged(object? sender, EventArgs e) => UiContext.Run(() =>
    {
        OnPropertyChanged(nameof(ShowCompactFooter));
        RebuildSections();
    });
    private void OnBotsChanged(object? sender, BotChangedEventArgs e) => UiContext.Run(() => OnPropertyChanged(nameof(BotsSummaryText)));
    private void OnPluginsChanged(object? sender, EventArgs e) => UiContext.Run(RebuildSections);

    private void Rebuild()
    {
        var query = SearchText.Trim();
        var currentId = _projects.Current?.Id;

        VisibleProjects.Clear();
        HiddenProjects.Clear();
        RecentSessions.Clear();

        var recent = new List<CodexSessionItemViewModel>();
        foreach (var project in _projects.Projects)
        {
            var matchedProject = string.IsNullOrEmpty(query)
                || project.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || project.Path.Contains(query, StringComparison.OrdinalIgnoreCase);

            var sessions = new List<CodexSessionItemViewModel>();
            foreach (var item in project.Items)
            {
                if (!matchedProject && !item.DisplayTitle.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var isActive = string.Equals(currentId, project.Id, StringComparison.Ordinal)
                    && string.Equals(project.ActiveItemId, item.Id, StringComparison.Ordinal);
                var vm = new CodexSessionItemViewModel(project.Id, project.Name, item.Id, item.DisplayTitle, item.Kind, isActive, ActivateSession);
                sessions.Add(vm);
                if (!project.IsHidden)
                {
                    recent.Add(vm);
                }
            }

            if (!matchedProject && sessions.Count == 0) continue;

            var isCurrent = string.Equals(currentId, project.Id, StringComparison.Ordinal);
            var isExpanded = !_collapsedProjects.Contains(project.Id);
            var node = new CodexProjectNodeViewModel(project, isCurrent, isExpanded, sessions, ToggleProjectExpand, LaunchNewChat);
            if (project.IsHidden) HiddenProjects.Add(node);
            else VisibleProjects.Add(node);
        }

        foreach (var item in recent.Take(8))
        {
            RecentSessions.Add(item);
        }

        OnPropertyChanged(nameof(HasHiddenProjects));
        OnPropertyChanged(nameof(HiddenProjectsLabel));
        OnPropertyChanged(nameof(HasRecentSessions));
        OnPropertyChanged(nameof(ShowCompactFooter));
        RebuildSections();
    }

    private void RebuildSections()
    {
        OrderedSections.Clear();
        foreach (var desc in _layout.GetOrderedSections())
        {
            if (!desc.IsVisible) continue;
            CodexPluginSectionViewModel? pluginVm = null;
            if (desc.IsPlugin)
            {
                pluginVm = new CodexPluginSectionViewModel(
                    desc.Id,
                    desc.Title,
                    desc.PluginName ?? "",
                    !_collapsedPluginSections.Contains(desc.Id),
                    TogglePluginSection);
            }
            OrderedSections.Add(new CodexSectionSlotViewModel
            {
                Id = desc.Id,
                Title = desc.Title,
                PluginSection = pluginVm,
            });
        }
    }

    public void Dispose()
    {
        _projects.Changed -= OnProjectsChanged;
        _layout.Changed -= OnLayoutChanged;
        _bots?.Changed -= OnBotsChanged;
        _pluginMenus?.Changed -= OnPluginsChanged;
        _pluginSidebar?.Changed -= OnPluginsChanged;
    }
}
