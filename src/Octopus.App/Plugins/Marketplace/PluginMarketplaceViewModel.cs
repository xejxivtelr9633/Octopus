using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Plugins.Settings;
using TKCode.Arc;
using TKCode.Arc.Localization;

namespace Octopus.App.Plugins.Marketplace;

/// <summary>
/// VS Code-style Extensions sidebar + detail workspace view model hosted directly in the main shell
/// and toggled from the bottom-left rail dock (Scheme D).
/// </summary>
public sealed partial class PluginMarketplaceViewModel : ObservableObject, IDisposable
{
    public PluginMarketplaceViewModel(IServiceProvider services)
    {
        Plugins = ActivatorUtilities.CreateInstance<PluginsSettingsViewModel>(services);
        Plugins.PropertyChanged += OnPluginsPropertyChanged;
        Plugins.Builtin.CollectionChanged += OnInstalledCollectionChanged;
        Plugins.Installed.CollectionChanged += OnInstalledCollectionChanged;
        Plugins.MarketItems.CollectionChanged += OnMarketCollectionChanged;
        ArcLanguage.Changed += OnLanguageChanged;
        RebuildFilteredInstalled();
    }

    public PluginsSettingsViewModel Plugins { get; }

    public ObservableCollection<PluginRowViewModel> FilteredInstalled { get; } = [];

    [ObservableProperty]
    public partial bool IsActive { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsFilterAll),
        nameof(IsFilterInstalled),
        nameof(IsFilterMarketplace),
        nameof(ShowInstalledSection),
        nameof(ShowInstalledEmpty),
        nameof(ShowMarketplaceSection))]
    public partial string FilterMode { get; set; } = "all";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedMarketPlugin), nameof(ShowOverview), nameof(SelectedHeaderTitle))]
    public partial MarketplacePluginRowViewModel? SelectedMarketPlugin { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedInstalledPlugin), nameof(ShowInstalledPluginThemes), nameof(ShowOverview), nameof(SelectedHeaderTitle))]
    public partial PluginRowViewModel? SelectedInstalledPlugin { get; set; }

    public bool IsFilterAll => FilterMode == "all";
    public bool IsFilterInstalled => FilterMode == "installed";
    public bool IsFilterMarketplace => FilterMode == "marketplace";

    public bool ShowInstalledSection => (IsFilterAll || IsFilterInstalled) && FilteredInstalled.Count > 0;
    public bool ShowInstalledEmpty => IsFilterInstalled && FilteredInstalled.Count == 0;
    public bool ShowMarketplaceSection => IsFilterAll || IsFilterMarketplace;
    public bool HasFilteredInstalled => FilteredInstalled.Count > 0;
    public int InstalledCount => Plugins.Builtin.Count + Plugins.Installed.Count;
    public int UpgradableCount => Plugins.MarketItems.Count(m => m.CanUpgrade);
    public bool HasUpgradable => UpgradableCount > 0;
    public string UpgradableBadgeText => UpgradableCount > 99 ? "99+" : UpgradableCount.ToString();

    public bool HasSelectedMarketPlugin => SelectedMarketPlugin is not null;
    public bool HasSelectedInstalledPlugin => SelectedInstalledPlugin is not null;
    public bool ShowInstalledPluginThemes => SelectedInstalledPlugin?.ProvidesThemes == true;
    public bool ShowOverview => !HasSelectedMarketPlugin && !HasSelectedInstalledPlugin;

    public string SelectedHeaderTitle =>
        SelectedMarketPlugin?.Name
        ?? SelectedInstalledPlugin?.Name
        ?? AppLangResources.Get(AppLangResourceKind.PluginMarketplace);

    public string Title => AppLangResources.Get(AppLangResourceKind.PluginMarketplace);
    public string FilterAllLabel => PluginText.Get("全部", "All");
    public string FilterInstalledLabel => PluginText.Get("已安装", "Installed");
    public string FilterMarketplaceLabel => PluginText.Get("市场", "Market");
    public string InstalledSectionHeading => PluginText.Get($"已安装 ({FilteredInstalled.Count})", $"INSTALLED ({FilteredInstalled.Count})");
    public string MarketplaceSectionHeading => PluginText.Get($"探索市场 ({Plugins.MarketItems.Count})", $"MARKETPLACE ({Plugins.MarketItems.Count})");
    public string OverviewButtonLabel => PluginText.Get("市场概览", "Overview");
    public string BackToOverviewLabel => PluginText.Get("返回市场概览", "Back to overview");
    public string SearchPlaceholder => PluginText.Get("搜索插件、能力或作者…", "Search plugins, capabilities, authors…");
    public string InstallLocalLabel => PluginText.Get("安装本地包", "Install file");
    public string InstalledEmptyLabel => PluginText.Get("暂无已安装插件", "No installed plugins");
    public string OverviewTitle => PluginText.Get("探索 Octopus 插件市场", "Explore Octopus Extensions");
    public string OverviewSubtitle => PluginText.Get(
        "从左侧列表搜索并点击任意插件查看权限、更新日志与配置，或直接从下方精选推荐一键安装。",
        "Search and select any plugin on the left to inspect permissions, changelog and settings, or install a featured extension below.");
    public string FeaturedHeading => PluginText.Get("精选推荐", "Featured");
    public string AllMarketHeading => PluginText.Get("全部市场插件", "All Marketplace Plugins");
    public string InstalledBadgeLabel => PluginText.Get("已装", "Installed");
    public string UpgradeShortLabel => PluginText.Get("升级", "Update");
    public string InstallShortLabel => PluginText.Get("安装", "Install");
    public string ResetFiltersLabel => PluginText.Get("重置筛选", "Reset filters");
    public string CloseTooltip => PluginText.Get("关闭插件市场", "Close Plugin Marketplace");

    public ButtonVariant FilterAllVariant => IsFilterAll ? ButtonVariant.Primary : ButtonVariant.Ghost;
    public ButtonVariant FilterInstalledVariant => IsFilterInstalled ? ButtonVariant.Primary : ButtonVariant.Ghost;
    public ButtonVariant FilterMarketplaceVariant => IsFilterMarketplace ? ButtonVariant.Primary : ButtonVariant.Ghost;

    public event EventHandler? ActiveChanged;

    public void SetActive(bool active)
    {
        if (IsActive == active)
        {
            return;
        }
        IsActive = active;
        if (active)
        {
            // Trigger one-time marketplace fetch via PluginsSettingsViewModel.OnActiveTabChanged.
            Plugins.ActiveTab = "marketplace";
            RebuildFilteredInstalled();
        }
        ActiveChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Toggle() => SetActive(!IsActive);

    partial void OnFilterModeChanged(string value)
    {
        OnPropertyChanged(nameof(FilterAllVariant));
        OnPropertyChanged(nameof(FilterInstalledVariant));
        OnPropertyChanged(nameof(FilterMarketplaceVariant));
    }

    partial void OnSelectedMarketPluginChanged(MarketplacePluginRowViewModel? oldValue, MarketplacePluginRowViewModel? newValue)
    {
        if (oldValue is not null) oldValue.IsSelected = false;
        if (newValue is not null) newValue.IsSelected = true;
    }

    partial void OnSelectedInstalledPluginChanged(PluginRowViewModel? oldValue, PluginRowViewModel? newValue)
    {
        if (oldValue is not null) oldValue.IsSelected = false;
        if (newValue is not null) newValue.IsSelected = true;
    }

    [RelayCommand]
    private void SetFilter(string? mode)
    {
        if (!string.IsNullOrWhiteSpace(mode))
        {
            FilterMode = mode;
        }
    }

    [RelayCommand]
    private void SelectMarketPlugin(MarketplacePluginRowViewModel? item)
    {
        if (item is null)
        {
            return;
        }
        SelectedInstalledPlugin = null;
        SelectedMarketPlugin = item;
    }

    [RelayCommand]
    private void SelectInstalledPlugin(PluginRowViewModel? item)
    {
        if (item is null)
        {
            return;
        }
        SelectedMarketPlugin = null;
        SelectedInstalledPlugin = item;
        item.IsExpanded = true;
    }

    [RelayCommand]
    private void ShowOverviewPage()
    {
        SelectedMarketPlugin = null;
        SelectedInstalledPlugin = null;
    }

    [RelayCommand]
    private void Close() => SetActive(false);

    private void OnPluginsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PluginsSettingsViewModel.MarketQuery))
        {
            RebuildFilteredInstalled();
        }
    }

    private void OnInstalledCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        UiContext.Run(RebuildFilteredInstalled);

    private void OnMarketCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        UiContext.Run(() =>
        {
            OnPropertyChanged(nameof(MarketplaceSectionHeading));
            OnPropertyChanged(nameof(UpgradableCount));
            OnPropertyChanged(nameof(HasUpgradable));
            OnPropertyChanged(nameof(UpgradableBadgeText));
            if (SelectedMarketPlugin is { } selected
                && !Plugins.MarketItems.Any(m => string.Equals(m.Id, selected.Id, StringComparison.OrdinalIgnoreCase)))
            {
                SelectedMarketPlugin = Plugins.MarketItems.FirstOrDefault(m => string.Equals(m.Id, selected.Id, StringComparison.OrdinalIgnoreCase));
            }
        });

    private void RebuildFilteredInstalled()
    {
        var query = Plugins.MarketQuery.Trim();
        var all = Plugins.Builtin.Concat(Plugins.Installed);
        if (!string.IsNullOrWhiteSpace(query))
        {
            all = all.Where(p =>
                p.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || p.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (p.Description?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false));
        }

        var list = all.ToList();
        FilteredInstalled.Clear();
        foreach (var item in list)
        {
            FilteredInstalled.Add(item);
        }

        if (SelectedInstalledPlugin is { } selected)
        {
            SelectedInstalledPlugin = Plugins.Builtin.Concat(Plugins.Installed)
                .FirstOrDefault(p => string.Equals(p.Id, selected.Id, StringComparison.OrdinalIgnoreCase));
        }

        OnPropertyChanged(nameof(ShowInstalledSection));
        OnPropertyChanged(nameof(ShowInstalledEmpty));
        OnPropertyChanged(nameof(HasFilteredInstalled));
        OnPropertyChanged(nameof(InstalledCount));
        OnPropertyChanged(nameof(InstalledSectionHeading));
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e)
    {
        UiContext.Run(() =>
        {
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(SelectedHeaderTitle));
            OnPropertyChanged(nameof(FilterAllLabel));
            OnPropertyChanged(nameof(FilterInstalledLabel));
            OnPropertyChanged(nameof(FilterMarketplaceLabel));
            OnPropertyChanged(nameof(InstalledSectionHeading));
            OnPropertyChanged(nameof(MarketplaceSectionHeading));
            OnPropertyChanged(nameof(OverviewButtonLabel));
            OnPropertyChanged(nameof(BackToOverviewLabel));
            OnPropertyChanged(nameof(SearchPlaceholder));
            OnPropertyChanged(nameof(InstallLocalLabel));
            OnPropertyChanged(nameof(InstalledEmptyLabel));
            OnPropertyChanged(nameof(OverviewTitle));
            OnPropertyChanged(nameof(OverviewSubtitle));
            OnPropertyChanged(nameof(FeaturedHeading));
            OnPropertyChanged(nameof(AllMarketHeading));
            OnPropertyChanged(nameof(InstalledBadgeLabel));
            OnPropertyChanged(nameof(UpgradeShortLabel));
            OnPropertyChanged(nameof(InstallShortLabel));
            OnPropertyChanged(nameof(ResetFiltersLabel));
            OnPropertyChanged(nameof(CloseTooltip));
        });
    }

    public void Dispose()
    {
        Plugins.PropertyChanged -= OnPluginsPropertyChanged;
        Plugins.Builtin.CollectionChanged -= OnInstalledCollectionChanged;
        Plugins.Installed.CollectionChanged -= OnInstalledCollectionChanged;
        Plugins.MarketItems.CollectionChanged -= OnMarketCollectionChanged;
        ArcLanguage.Changed -= OnLanguageChanged;
        Plugins.Dispose();
    }
}
