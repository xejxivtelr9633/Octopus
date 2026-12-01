using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Octopus.App.Localization;
using Octopus.App.Settings.About;
using Octopus.App.Settings.Agents;
using Octopus.App.Settings.Appearance;
using Octopus.App.Settings.Budget;
using Octopus.App.Settings.Experiments;
using Octopus.App.Settings.General;
using Octopus.App.Settings.Mcp;
using Octopus.App.Settings.Providers;
using Octopus.App.Settings.Sandboxes;
using Octopus.App.Settings.Shortcuts;
using Octopus.App.Settings.Skills;
using Octopus.App.Settings.Ssh;
using Octopus.App.Settings.Terminal;
using Octopus.App.Settings.Workspaces;
using Octopus.App.Shell;
using TKCode.Arc.Icons.Lucide;
using TKCode.Arc.Localization;

namespace Octopus.App.Settings;

/// <summary>The settings shell: the navigation groups and the page that is open.</summary>
public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly Dictionary<string, SettingsSectionViewModel> _sectionsByKey;

    [ObservableProperty]
    private SettingsSectionViewModel _selected;

    [ObservableProperty]
    private string _searchQuery = "";

    [ObservableProperty]
    private IReadOnlyList<SettingsSearchResult> _searchResults = [];

    public SettingsViewModel(IServiceProvider services)
    {
        Ai =
        [
            new("agents", LucideIconKind.Bot, AppLangResourceKind.SettingsNavAgents, () => ActivatorUtilities.CreateInstance<AgentsSettingsViewModel>(services)),
            new("providers", LucideIconKind.Plug, AppLangResourceKind.SettingsNavProviders, () => ActivatorUtilities.CreateInstance<ProvidersSettingsViewModel>(services)),
            new("mcp", LucideIconKind.Blocks, () => Plugins.PluginText.Get("MCP 服务", "MCP Servers"), () => ActivatorUtilities.CreateInstance<McpSettingsViewModel>(services)),
            new("skills", LucideIconKind.Sparkles, () => Plugins.PluginText.Get("技能与记忆", "Skills & Memory"), () => ActivatorUtilities.CreateInstance<SkillsSettingsViewModel>(services)),
            new("budget", LucideIconKind.ShieldAlert, () => Plugins.PluginText.Get("用量预算", "Usage Budget"), () => ActivatorUtilities.CreateInstance<BudgetSettingsViewModel>(services)),
        ];
        General =
        [
            new("general", LucideIconKind.SlidersHorizontal, AppLangResourceKind.SettingsNavGeneral, () => ActivatorUtilities.CreateInstance<GeneralSettingsViewModel>(services)),
            new("workspace-cleanup", LucideIconKind.FolderGit2, AppLangResourceKind.SettingsNavWorkspaces, () => ActivatorUtilities.CreateInstance<WorkspaceCleanupSettingsViewModel>(services)),
            new("sandboxes", LucideIconKind.Box, AppLangResourceKind.SettingsNavSandboxes, () => ActivatorUtilities.CreateInstance<SandboxesSettingsViewModel>(services)),
            new("terminal", LucideIconKind.SquareTerminal, AppLangResourceKind.SettingsNavTerminal, () => ActivatorUtilities.CreateInstance<TerminalSettingsViewModel>(services)),
            new("ssh", LucideIconKind.Server, AppLangResourceKind.SettingsNavSsh, () => ActivatorUtilities.CreateInstance<SshSettingsViewModel>(services)),
            new("account-devices", LucideIconKind.User, AppLangResourceKind.SettingsNavAccountDevices, () => ActivatorUtilities.CreateInstance<Remote.AccountDevicesSettingsViewModel>(services)),
            new("remote", LucideIconKind.MonitorSmartphone, AppLangResourceKind.SettingsNavRemote, () => ActivatorUtilities.CreateInstance<Remote.RemoteAccessSettingsViewModel>(services)),
            new("remote-hosts", LucideIconKind.Monitor, AppLangResourceKind.SettingsNavRemoteHosts, () => ActivatorUtilities.CreateInstance<Remote.RemoteHostsSettingsViewModel>(services)),
        ];
        Interface =
        [
            new("appearance", LucideIconKind.Palette, AppLangResourceKind.SettingsNavAppearance, () => ActivatorUtilities.CreateInstance<AppearanceSettingsViewModel>(services)),
            new("workbench-layout", LucideIconKind.SlidersHorizontal, () => Plugins.PluginText.Get("工作台布局", "Workbench Layout"), () => ActivatorUtilities.CreateInstance<LayoutCustomizerViewModel>(services)),
            new("shortcuts", LucideIconKind.Keyboard, AppLangResourceKind.SettingsNavShortcuts, () => ActivatorUtilities.CreateInstance<ShortcutsViewModel>(services)),
            new("plugins", LucideIconKind.Puzzle, () => Plugins.PluginText.Get("插件", "Plugins"), () => ActivatorUtilities.CreateInstance<Plugins.Settings.PluginsSettingsViewModel>(services)),
        ];
        About =
        [
            new("experiments", LucideIconKind.FlaskConical, AppLangResourceKind.SettingsNavExperiments, () => ActivatorUtilities.CreateInstance<ExperimentsSettingsViewModel>(services)),
            new("about", LucideIconKind.Info, AppLangResourceKind.SettingsNavAbout, () => ActivatorUtilities.CreateInstance<AboutSettingsViewModel>(services)),
        ];
        _sectionsByKey = All.ToDictionary(s => s.Key, StringComparer.Ordinal);
        foreach (var section in All)
        {
            section.SelectCommand = SelectCommand;
        }
        _selected = Ai[0];
        _selected.IsSelected = true;
        ArcLanguage.Changed += OnLanguageChanged;
    }

    /// <summary>Raised when a search result is clicked/activated so the view can navigate and scroll to the target option.</summary>
    public event EventHandler<SettingsSearchResult>? SearchTargetActivated;

    public bool IsSearching => !string.IsNullOrWhiteSpace(SearchQuery);

    public bool HasSearchResults => SearchResults.Count > 0;

    public bool ShowNoSearchResults => IsSearching && SearchResults.Count == 0;

    public string SearchPlaceholder => SettingsText.Get("搜索设置…", "Search settings…");

    public string SearchNoResultsTitle => SettingsText.Get("没有找到匹配的设置", "No matching settings");

    public string SearchNoResultsHint => SettingsText.Get("试试更换中英文关键词", "Try another Chinese or English keyword");

    public string SearchClearLabel => SettingsText.Get("清空搜索", "Clear search");

    public string SearchResultCountText => SettingsText.Get(
        $"{SearchResults.Count} 个匹配项",
        SearchResults.Count == 1 ? "1 match" : $"{SearchResults.Count} matches");

    public IReadOnlyList<SettingsSectionViewModel> Ai { get; }

    public IReadOnlyList<SettingsSectionViewModel> General { get; }

    public IReadOnlyList<SettingsSectionViewModel> Interface { get; }

    public IReadOnlyList<SettingsSectionViewModel> About { get; }

    public IEnumerable<SettingsSectionViewModel> All => Ai.Concat(General).Concat(Interface).Concat(About);

    /// <summary>The navigation groups in order with their headings: the sections of the settings sidebar.</summary>
    public IReadOnlyList<(AppLangResourceKind Heading, IReadOnlyList<SettingsSectionViewModel> Sections)> Groups =>
    [
        (AppLangResourceKind.SettingsGroupAi, Ai),
        (AppLangResourceKind.SettingsGroupGeneral, General),
        (AppLangResourceKind.SettingsGroupInterface, Interface),
        (AppLangResourceKind.SettingsGroupAbout, About),
    ];

    /// <summary>The open section's key, for the sidebar's selection; setting it opens that section.</summary>
    public string SelectedKey
    {
        get => Selected.Key;
        set
        {
            if (value != Selected.Key) Show(value);
        }
    }

    /// <summary>The open page's view model (the view picks the template by its type).</summary>
    public object Page => Selected.Page;

    /// <summary>Opens the section with this key; an unknown key opens the agents page.</summary>
    public void Show(string? key)
    {
        var resolved = key == "workspaces" ? "workspace-cleanup" : key;
        Selected = All.FirstOrDefault(s => s.Key == resolved) ?? Ai[0];
    }

    [RelayCommand]
    private void Select(SettingsSectionViewModel? section)
    {
        if (section is not null)
        {
            Selected = section;
        }
    }

    [RelayCommand]
    public void ClearSearch() => SearchQuery = "";

    [RelayCommand]
    public void ActivateSearchResult(SettingsSearchResult? result)
    {
        if (result is null)
        {
            return;
        }
        Show(result.SectionKey);
        SearchTargetActivated?.Invoke(this, result);
    }

    partial void OnSearchQueryChanged(string value) => UpdateSearchResults();

    private void UpdateSearchResults()
    {
        SearchResults = SettingsSearchCatalog.Search(SearchQuery, _sectionsByKey, result => ActivateSearchResult(result));
        OnPropertyChanged(nameof(IsSearching));
        OnPropertyChanged(nameof(HasSearchResults));
        OnPropertyChanged(nameof(ShowNoSearchResults));
        OnPropertyChanged(nameof(SearchResultCountText));
    }

    partial void OnSelectedChanged(SettingsSectionViewModel? oldValue, SettingsSectionViewModel newValue)
    {
        if (oldValue is not null)
        {
            oldValue.IsSelected = false;
        }
        newValue.IsSelected = true;
        OnPropertyChanged(nameof(Page));
        OnPropertyChanged(nameof(SelectedKey));
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e)
    {
        foreach (var section in All)
        {
            section.RefreshTitle();
        }
        OnPropertyChanged(nameof(SearchPlaceholder));
        OnPropertyChanged(nameof(SearchNoResultsTitle));
        OnPropertyChanged(nameof(SearchNoResultsHint));
        OnPropertyChanged(nameof(SearchClearLabel));
        if (IsSearching)
        {
            UpdateSearchResults();
        }
        else
        {
            OnPropertyChanged(nameof(SearchResultCountText));
        }
    }

    public void Dispose()
    {
        ArcLanguage.Changed -= OnLanguageChanged;
        foreach (var section in All.Where(s => s.IsPageCreated))
        {
            switch (section.Page)
            {
                case AgentsSettingsViewModel agents:
                    agents.FlushPending();
                    break;
                case WorkspaceCleanupSettingsViewModel workspaces:
                    workspaces.FlushPending();
                    break;
                case TerminalSettingsViewModel terminal:
                    terminal.FlushPending();
                    break;
            }
            section.DisposePage();
        }
    }
}
