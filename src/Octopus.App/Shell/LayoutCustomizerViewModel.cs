using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Common;
using Octopus.App.Plugins;
using Octopus.Core.Settings;
using Octopus.Storage;

namespace Octopus.App.Shell;

public sealed class LayoutPresetOptionViewModel
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Description { get; init; }
    public bool IsActive { get; init; }
    public bool IsPlugin { get; init; }
    public string? PluginBadge { get; init; }
    public required IRelayCommand SelectCommand { get; init; }
}

public sealed class SidebarModeOptionViewModel
{
    public required string ModeKey { get; init; }
    public required string Title { get; init; }
    public bool IsActive { get; init; }
    public bool IsPlugin { get; init; }
    public string? PluginBadge { get; init; }
    public required IRelayCommand SelectCommand { get; init; }
}

public sealed class CustomizerSectionRowViewModel
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public bool IsVisible { get; init; }
    public bool IsPlugin { get; init; }
    public string? PluginBadge { get; init; }
    public bool CanMoveUp { get; init; }
    public bool CanMoveDown { get; init; }
    public required IRelayCommand ToggleVisibleCommand { get; init; }
    public required IRelayCommand MoveUpCommand { get; init; }
    public required IRelayCommand MoveDownCommand { get; init; }
}

public sealed class CustomizerToggleRowViewModel
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public bool IsVisible { get; init; }
    public bool IsPlugin { get; init; }
    public string? PluginBadge { get; init; }
    public required IRelayCommand ToggleCommand { get; init; }
}

/// <summary>Live workbench layout customizer: presets, slot toggles, sidebar section order, menu/status item toggles, and JSON preview.</summary>
public sealed partial class LayoutCustomizerViewModel : ObservableObject, IDisposable
{
    private readonly WorkbenchLayoutService _layout;
    private readonly ISettingsStore _settings;
    private readonly PluginSidebarService? _pluginSidebar;
    private readonly PluginMenus? _pluginMenus;
    private readonly PluginStatusBar? _pluginStatusBar;

    public LayoutCustomizerViewModel(
        WorkbenchLayoutService layout,
        ISettingsStore settings,
        PluginSidebarService? pluginSidebar = null,
        PluginMenus? pluginMenus = null,
        PluginStatusBar? pluginStatusBar = null)
    {
        _layout = layout;
        _settings = settings;
        _pluginSidebar = pluginSidebar;
        _pluginMenus = pluginMenus;
        _pluginStatusBar = pluginStatusBar;

        _layout.Changed += OnChanged;
        _settings.Changed += OnSettingsChanged;
        _pluginSidebar?.Changed += OnChanged;
        _pluginMenus?.Changed += OnChanged;
        _pluginStatusBar?.Changed += OnChanged;

        Rebuild();
    }

    public ObservableCollection<LayoutPresetOptionViewModel> Presets { get; } = [];
    public ObservableCollection<SidebarModeOptionViewModel> SidebarModes { get; } = [];
    public ObservableCollection<CustomizerSectionRowViewModel> Sections { get; } = [];
    public ObservableCollection<CustomizerToggleRowViewModel> ProjectMenuItems { get; } = [];
    public ObservableCollection<CustomizerToggleRowViewModel> StatusBarItems { get; } = [];

    [ObservableProperty] public partial bool ShowActivityBar { get; private set; }
    [ObservableProperty] public partial bool ShowPrimarySidebar { get; private set; }
    [ObservableProperty] public partial bool ShowSecondarySidebar { get; private set; }
    [ObservableProperty] public partial bool ShowStatusBar { get; private set; }
    [ObservableProperty] public partial bool IsJsonPreviewOpen { get; set; }
    [ObservableProperty] public partial string LayoutJsonPreview { get; private set; } = "";

    public string TitleLabel => PluginText.Get("工作台布局自定义", "Customize Workbench Layout");
    public string SubtitleLabel => PluginText.Get("所有更改实时生效，插件扩展也会自动接入", "Changes apply live and include plugin extensions");
    public string PresetsHeader => PluginText.Get("布局预设", "Layout Presets");
    public string SidebarModeHeader => PluginText.Get("左侧主边栏设计", "Primary Sidebar Style");
    public string SlotsHeader => PluginText.Get("槽位开关", "Workbench Slots");
    public string SectionsHeader => PluginText.Get("左侧菜单区块（显示与排序）", "Sidebar Sections & Order");
    public string ProjectMenuHeader => PluginText.Get("项目 ··· / 右键菜单项", "Project Action Menu Items");
    public string StatusBarHeader => PluginText.Get("底部状态栏条目", "Status Bar Items");
    public string ActivityBarSlotLabel => PluginText.Get("左侧图标轨 (Activity Bar)", "Activity Bar (54px Rail)");
    public string PrimarySidebarSlotLabel => PluginText.Get("左侧主边栏 (Primary Sidebar)", "Primary Sidebar");
    public string SecondarySidebarSlotLabel => PluginText.Get("右侧辅助栏 (Secondary Sidebar)", "Secondary Sidebar");
    public string StatusBarSlotLabel => PluginText.Get("底部状态栏 (Status Bar)", "Status Bar");
    public string JsonPreviewLabel => PluginText.Get("查看 layout.json 配置", "Inspect layout.json");
    public string ResetLabel => PluginText.Get("恢复默认", "Reset Default");

    [RelayCommand]
    private void ToggleActivityBar() => _layout.SetShowActivityBar(!_layout.ShowActivityBar);

    [RelayCommand]
    private void TogglePrimarySidebar() => _settings.Update(s => s.Sidebar.IsCollapsed = !s.Sidebar.IsCollapsed);

    [RelayCommand]
    private void ToggleSecondarySidebar() => _settings.Update(s => s.RightPanel.IsOpen = !s.RightPanel.IsOpen);

    [RelayCommand]
    private void ToggleStatusBar() => _layout.SetShowStatusBar(!_layout.ShowStatusBar);

    [RelayCommand]
    private void ToggleJsonPreview() => IsJsonPreviewOpen = !IsJsonPreviewOpen;

    [RelayCommand]
    private void ResetToDefault() => _layout.ResetToDefault();

    private void OnChanged(object? sender, EventArgs e) => UiContext.Run(Rebuild);
    private void OnSettingsChanged(object? sender, EventArgs e) => UiContext.Run(Rebuild);

    private void Rebuild()
    {
        ShowActivityBar = _layout.ShowActivityBar;
        ShowPrimarySidebar = !_settings.Current.Sidebar.IsCollapsed;
        ShowSecondarySidebar = _settings.Current.RightPanel.IsOpen;
        ShowStatusBar = _layout.ShowStatusBar;

        Presets.Clear();
        var currentPreset = _layout.Preset;
        foreach (var p in _layout.GetPresets())
        {
            var id = p.Id;
            Presets.Add(new LayoutPresetOptionViewModel
            {
                Id = id,
                Title = p.Title,
                Description = p.Description,
                IsActive = string.Equals(currentPreset, id, StringComparison.OrdinalIgnoreCase),
                IsPlugin = p.IsPlugin,
                PluginBadge = p.IsPlugin ? PluginText.Get("插件", "Plugin") : null,
                SelectCommand = new RelayCommand(() => _layout.ApplyPreset(id)),
            });
        }

        SidebarModes.Clear();
        var currentMode = _layout.SidebarMode;
        SidebarModes.Add(new SidebarModeOptionViewModel
        {
            ModeKey = SidebarLayoutModes.Classic,
            Title = PluginText.Get("经典会话栏", "Classic Sessions"),
            IsActive = string.Equals(currentMode, SidebarLayoutModes.Classic, StringComparison.OrdinalIgnoreCase),
            SelectCommand = new RelayCommand(() => _layout.SetSidebarMode(SidebarLayoutModes.Classic)),
        });
        SidebarModes.Add(new SidebarModeOptionViewModel
        {
            ModeKey = SidebarLayoutModes.CodexTree,
            Title = PluginText.Get("Codex 单栏树", "Codex Tree"),
            IsActive = string.Equals(currentMode, SidebarLayoutModes.CodexTree, StringComparison.OrdinalIgnoreCase),
            SelectCommand = new RelayCommand(() => _layout.SetSidebarMode(SidebarLayoutModes.CodexTree)),
        });
        if (_pluginSidebar is not null)
        {
            foreach (var layoutItem in _pluginSidebar.Layouts)
            {
                var modeKey = layoutItem.ModeKey;
                SidebarModes.Add(new SidebarModeOptionViewModel
                {
                    ModeKey = modeKey,
                    Title = layoutItem.DisplayTitle,
                    IsActive = string.Equals(currentMode, modeKey, StringComparison.Ordinal),
                    IsPlugin = true,
                    PluginBadge = PluginText.Get("插件", "Plugin"),
                    SelectCommand = new RelayCommand(() =>
                    {
                        if (layoutItem.Contribution.HideActivityBar)
                        {
                            _layout.SetShowActivityBar(false);
                        }
                        _layout.SetSidebarMode(modeKey);
                    }),
                });
            }
        }

        Sections.Clear();
        var orderedSections = _layout.GetOrderedSections();
        for (var i = 0; i < orderedSections.Count; i++)
        {
            var s = orderedSections[i];
            var id = s.Id;
            var visible = s.IsVisible;
            Sections.Add(new CustomizerSectionRowViewModel
            {
                Id = id,
                Title = s.Title,
                IsVisible = visible,
                IsPlugin = s.IsPlugin,
                PluginBadge = s.IsPlugin ? (s.PluginName ?? PluginText.Get("插件", "Plugin")) : null,
                CanMoveUp = i > 0,
                CanMoveDown = i < orderedSections.Count - 1,
                ToggleVisibleCommand = new RelayCommand(() => _layout.SetSectionVisible(id, !visible)),
                MoveUpCommand = new RelayCommand(() => _layout.MoveSection(id, -1)),
                MoveDownCommand = new RelayCommand(() => _layout.MoveSection(id, 1)),
            });
        }

        ProjectMenuItems.Clear();
        AddProjectMenuToggle(WorkbenchLayoutService.ProjectMenuEdit, PluginText.Get("编辑项目 / 重命名", "Edit / Rename Project"));
        AddProjectMenuToggle(WorkbenchLayoutService.ProjectMenuOpenFolder, PluginText.Get("在访达 / 文件管理器中显示", "Reveal in File Manager"));
        AddProjectMenuToggle(WorkbenchLayoutService.ProjectMenuGroup, PluginText.Get("移动至项目分组", "Move to Group"));
        AddProjectMenuToggle(WorkbenchLayoutService.ProjectMenuHide, PluginText.Get("隐藏 / 取消隐藏项目", "Hide / Unhide Project"));
        AddProjectMenuToggle(WorkbenchLayoutService.ProjectMenuRemove, PluginText.Get("移除项目", "Remove Project"));
        if (_pluginMenus is not null)
        {
            foreach (var entry in _pluginMenus.GetEntries(PluginMenus.SidebarProjectContext))
            {
                var id = entry.FullId;
                var visible = _layout.IsProjectMenuItemVisible(id);
                ProjectMenuItems.Add(new CustomizerToggleRowViewModel
                {
                    Id = id,
                    Title = entry.Title,
                    IsVisible = visible,
                    IsPlugin = true,
                    PluginBadge = entry.PluginName,
                    ToggleCommand = new RelayCommand(() => _layout.SetProjectMenuItemVisible(id, !visible)),
                });
            }
        }

        StatusBarItems.Clear();
        AddStatusBarToggle(WorkbenchLayoutService.StatusItemProject, PluginText.Get("设备与项目上下文", "Device & Project Context"));
        AddStatusBarToggle(WorkbenchLayoutService.StatusItemReady, PluginText.Get("当前模式状态文字", "Status Mode Label"));
        AddStatusBarToggle(WorkbenchLayoutService.StatusItemRightPanel, PluginText.Get("右侧面板按钮", "Right Panel Button"));
        AddStatusBarToggle(WorkbenchLayoutService.StatusItemSettings, PluginText.Get("设置按钮", "Settings Button"));
        if (_pluginStatusBar is not null)
        {
            foreach (var item in _pluginStatusBar.DeclaredItems)
            {
                var id = item.Id;
                var visible = _layout.IsStatusBarItemVisible(id);
                StatusBarItems.Add(new CustomizerToggleRowViewModel
                {
                    Id = id,
                    Title = item.DisplayTitle,
                    IsVisible = visible,
                    IsPlugin = true,
                    PluginBadge = item.PluginName,
                    ToggleCommand = new RelayCommand(() => _layout.SetStatusBarItemVisible(id, !visible)),
                });
            }
        }

        LayoutJsonPreview = _layout.ExportLayoutJson();
    }

    private void AddProjectMenuToggle(string id, string title)
    {
        var visible = _layout.IsProjectMenuItemVisible(id);
        ProjectMenuItems.Add(new CustomizerToggleRowViewModel
        {
            Id = id,
            Title = title,
            IsVisible = visible,
            ToggleCommand = new RelayCommand(() => _layout.SetProjectMenuItemVisible(id, !visible)),
        });
    }

    private void AddStatusBarToggle(string id, string title)
    {
        var visible = _layout.IsStatusBarItemVisible(id);
        StatusBarItems.Add(new CustomizerToggleRowViewModel
        {
            Id = id,
            Title = title,
            IsVisible = visible,
            ToggleCommand = new RelayCommand(() => _layout.SetStatusBarItemVisible(id, !visible)),
        });
    }

    public void Dispose()
    {
        _layout.Changed -= OnChanged;
        _settings.Changed -= OnSettingsChanged;
        _pluginSidebar?.Changed -= OnChanged;
        _pluginMenus?.Changed -= OnChanged;
        _pluginStatusBar?.Changed -= OnChanged;
    }
}
