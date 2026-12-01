using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.Common;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Platform;

namespace Octopus.App.Settings.Agents;

/// <summary>One ACP Registry entry row shown in the discovery list.</summary>
public sealed partial class AcpRegistryEntryViewModel : ObservableObject
{
    private readonly IFileOpener _opener;
    private readonly Func<AcpRegistryEntryViewModel, Task> _addAndInstall;
    private readonly string? _targetKey;

    public AcpRegistryEntryViewModel(
        AcpRegistryAgent agent,
        string? targetKey,
        bool isAdded,
        IFileOpener opener,
        Func<AcpRegistryEntryViewModel, Task> addAndInstall)
    {
        Agent = agent;
        _targetKey = targetKey;
        _opener = opener;
        _addAndInstall = addAndInstall;
        Distribution = AcpRegistryAgentConverter.InspectDistribution(agent, targetKey);
        ProjectUrl = AcpRegistryAgentConverter.ResolveProjectUrl(agent);
        IsAdded = isAdded;
    }

    public AcpRegistryAgent Agent { get; }

    public AcpRegistryDistributionInfo Distribution { get; }

    public string Id => Agent.Id;

    public string Name => string.IsNullOrWhiteSpace(Agent.Name) ? Agent.Id : Agent.Name;

    public string Version => Agent.Version ?? "";

    public bool HasVersion => !string.IsNullOrWhiteSpace(Version);

    public string VersionBadgeText => HasVersion ? (Version.StartsWith('v') ? Version : $"v{Version}") : "";

    public string Description => Agent.Description?.Trim() ?? "";

    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);

    public bool IsCompatible => Distribution.IsCompatible;

    public AcpRegistryInstallKind InstallKind => Distribution.Kind;

    public string DistributionTypeText => Distribution.DistributionTypeLabel;

    public string RequiredRuntimeText => Distribution.RequiredRuntimeLabel;

    public string DistributionSummary => $"{AgentsRegistryStrings.DistributionLabelPrefix}{DistributionTypeText}";

    public string RuntimeSummary => $"{AgentsRegistryStrings.RuntimeLabelPrefix}{RequiredRuntimeText}";

    public string CompatibilityBadgeText => IsCompatible
        ? AgentsRegistryStrings.CompatibleBadge
        : AgentsRegistryStrings.IncompatibleBadge;

    public string? ProjectUrl { get; }

    public bool HasProjectUrl => !string.IsNullOrWhiteSpace(ProjectUrl);

    public string OpenProjectUrlTooltip => AgentsRegistryStrings.OpenProjectUrl;

    public string AddedBadgeText => AgentsRegistryStrings.AddedBadge;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionButtonText))]
    public partial bool IsAdded { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAddAndInstall), nameof(ActionButtonText))]
    public partial bool IsInstalling { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasInstallError))]
    public partial string? InstallError { get; set; }

    public bool HasInstallError => !string.IsNullOrEmpty(InstallError);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusNote))]
    public partial string? StatusNote { get; set; }

    public bool HasStatusNote => !string.IsNullOrEmpty(StatusNote);

    public bool CanAddAndInstall => IsCompatible && !IsInstalling;

    public string ActionButtonText => IsInstalling
        ? AgentsRegistryStrings.InstallingButton
        : !IsCompatible
            ? AgentsRegistryStrings.IncompatibleButton
            : IsAdded
                ? AgentsRegistryStrings.UpdateAndInstallButton
                : AgentsRegistryStrings.AddAndInstallButton;

    public string? TargetKey => _targetKey;

    public void RefreshLocalizedLabels()
    {
        OnPropertyChanged(nameof(DistributionTypeText));
        OnPropertyChanged(nameof(RequiredRuntimeText));
        OnPropertyChanged(nameof(DistributionSummary));
        OnPropertyChanged(nameof(RuntimeSummary));
        OnPropertyChanged(nameof(CompatibilityBadgeText));
        OnPropertyChanged(nameof(OpenProjectUrlTooltip));
        OnPropertyChanged(nameof(AddedBadgeText));
        OnPropertyChanged(nameof(ActionButtonText));
    }

    [RelayCommand]
    private void OpenProjectUrl()
    {
        if (HasProjectUrl)
        {
            _opener.OpenUrl(ProjectUrl!);
        }
    }

    [RelayCommand]
    private Task AddAndInstallAsync() =>
        CanAddAndInstall ? _addAndInstall(this) : Task.CompletedTask;
}

/// <summary>
/// Discovery and installation state for the official ACP Registry inside Agents settings.
/// Keeps network registry availability optional: offline or failed lookups surface a clear fallback state
/// without blocking agent launches or custom agent creation.
/// </summary>
public sealed partial class AcpRegistryBrowserViewModel : ObservableObject
{
    private readonly AcpRegistryClient? _registry;
    private readonly AcpAdapterInstaller? _adapterInstaller;
    private readonly IAgentCatalog _catalog;
    private readonly IAgentDefinitionStore? _store;
    private readonly IFileOpener _opener;
    private readonly IDialogService? _dialogs;
    private readonly IExecutableLocator? _locator;
    private readonly ILoginEnvironment? _loginEnvironment;
    private readonly Func<Task>? _onAgentAddedAsync;
    private readonly string? _targetKey;
    private List<AcpRegistryEntryViewModel> _allEntries = [];

    public AcpRegistryBrowserViewModel(
        AcpRegistryClient? registry,
        AcpAdapterInstaller? adapterInstaller,
        IAgentCatalog catalog,
        IAgentDefinitionStore? store,
        IFileOpener opener,
        IDialogService? dialogs = null,
        IExecutableLocator? locator = null,
        ILoginEnvironment? loginEnvironment = null,
        Func<Task>? onAgentAddedAsync = null,
        string? targetKeyOverride = null)
    {
        _registry = registry;
        _adapterInstaller = adapterInstaller;
        _catalog = catalog;
        _store = store;
        _opener = opener;
        _dialogs = dialogs;
        _locator = locator;
        _loginEnvironment = loginEnvironment;
        _onAgentAddedAsync = onAgentAddedAsync;
        _targetKey = targetKeyOverride ?? AcpRegistryClient.CurrentTargetKey();
    }

    public ObservableCollection<AcpRegistryEntryViewModel> FilteredEntries { get; } = [];

    public IReadOnlyList<AcpRegistryEntryViewModel> AllEntries => _allEntries;

    public string CurrentTargetKey => _targetKey ?? "unknown";

    [ObservableProperty]
    private string _searchQuery = "";

    [ObservableProperty]
    private bool _compatibleOnly = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState), nameof(CanRefresh))]
    private bool _isLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState))]
    private bool _hasLoaded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusBanner), nameof(StatusBannerTitle), nameof(StatusBannerMessage))]
    private bool _isOfflineOrUnavailable;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusBanner), nameof(StatusBannerTitle), nameof(StatusBannerMessage))]
    private bool _isUsingCachedFallback;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusBannerMessage))]
    private string? _lastError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFeedback))]
    private string? _feedbackMessage;

    public bool HasStatusBanner => IsOfflineOrUnavailable || IsUsingCachedFallback;

    public bool HasFeedback => !string.IsNullOrWhiteSpace(FeedbackMessage);

    public bool ShowEmptyState => HasLoaded && !IsLoading && FilteredEntries.Count == 0;

    public bool CanRefresh => !IsLoading;

    public string StatusBannerTitle => IsUsingCachedFallback
        ? AgentsRegistryStrings.CachedFallbackTitle
        : AgentsRegistryStrings.OfflineBannerTitle;

    public string StatusBannerMessage => IsUsingCachedFallback
        ? AgentsRegistryStrings.CachedFallbackBody(LastError)
        : AgentsRegistryStrings.OfflineBannerBody(LastError);

    public string SearchPlaceholder => AgentsRegistryStrings.SearchPlaceholder;

    public string CompatibleOnlyLabel => AgentsRegistryStrings.CompatibleOnlyLabel;

    public string RefreshText => AgentsRegistryStrings.RefreshText;

    public string LoadingText => AgentsRegistryStrings.LoadingText;

    public string EmptyText => AgentsRegistryStrings.EmptyText;

    public string SectionSubtitle => AgentsRegistryStrings.SectionSubtitle;

    partial void OnSearchQueryChanged(string value) => ApplyFilter();

    partial void OnCompatibleOnlyChanged(bool value) => ApplyFilter();

    [RelayCommand]
    public Task LoadAsync() => FetchAsync(forceRefresh: false);

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    public Task RefreshAsync() => FetchAsync(forceRefresh: true);

    public void RefreshInstalledMarkers()
    {
        foreach (var entry in _allEntries)
        {
            entry.IsAdded = IsEntryInCatalog(entry.Agent);
        }
    }

    public void RefreshLocalizedLabels()
    {
        OnPropertyChanged(nameof(SearchPlaceholder));
        OnPropertyChanged(nameof(CompatibleOnlyLabel));
        OnPropertyChanged(nameof(RefreshText));
        OnPropertyChanged(nameof(LoadingText));
        OnPropertyChanged(nameof(EmptyText));
        OnPropertyChanged(nameof(SectionSubtitle));
        OnPropertyChanged(nameof(StatusBannerTitle));
        OnPropertyChanged(nameof(StatusBannerMessage));
        foreach (var entry in _allEntries)
        {
            entry.RefreshLocalizedLabels();
        }
    }

    private async Task FetchAsync(bool forceRefresh)
    {
        if (IsLoading) return;
        IsLoading = true;
        FeedbackMessage = null;
        try
        {
            if (_registry is null)
            {
                _allEntries = [];
                IsOfflineOrUnavailable = true;
                IsUsingCachedFallback = false;
                LastError = null;
                HasLoaded = true;
                ApplyFilter();
                return;
            }

            IReadOnlyList<AcpRegistryAgent> agents;
            try
            {
                agents = forceRefresh
                    ? await _registry.RefreshAsync()
                    : await _registry.ListAsync();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _allEntries = [];
                IsOfflineOrUnavailable = true;
                IsUsingCachedFallback = false;
                LastError = ex.Message;
                HasLoaded = true;
                ApplyFilter();
                return;
            }

            IsOfflineOrUnavailable = _registry.LastFetchFailed;
            IsUsingCachedFallback = _registry.IsUsingCachedFallback;
            LastError = _registry.LastError;
            _allEntries = agents
                .Where(a => !string.IsNullOrWhiteSpace(a.Id))
                .OrderBy(a => string.IsNullOrWhiteSpace(a.Name) ? a.Id : a.Name, StringComparer.OrdinalIgnoreCase)
                .Select(a => new AcpRegistryEntryViewModel(
                    a,
                    _targetKey,
                    IsEntryInCatalog(a),
                    _opener,
                    AddAndInstallAsync))
                .ToList();
            HasLoaded = true;
            ApplyFilter();
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void ApplyFilter()
    {
        var query = SearchQuery?.Trim() ?? "";
        var filtered = _allEntries.Where(entry =>
        {
            if (CompatibleOnly && !entry.IsCompatible)
            {
                return false;
            }
            if (query.Length == 0)
            {
                return true;
            }
            return entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || entry.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
                || entry.Description.Contains(query, StringComparison.OrdinalIgnoreCase);
        });

        FilteredEntries.Clear();
        foreach (var entry in filtered)
        {
            FilteredEntries.Add(entry);
        }
        OnPropertyChanged(nameof(ShowEmptyState));
    }

    internal async Task AddAndInstallAsync(AcpRegistryEntryViewModel entry)
    {
        if (entry.IsInstalling) return;
        FeedbackMessage = null;
        entry.InstallError = null;

        if (!entry.IsCompatible)
        {
            entry.InstallError = AgentsRegistryStrings.IncompatibleError(_targetKey);
            return;
        }
        if (_store is null)
        {
            entry.InstallError = AgentsRegistryStrings.StoreUnavailableError;
            return;
        }

        var candidateId = _store.IsValidId(entry.Id) ? entry.Id.Trim() : _store.SuggestId(entry.Name);
        var existing = AcpRegistryAgentConverter.FindConflict(_catalog, entry.Agent, candidateId);
        var isUpdate = false;
        var targetId = candidateId;

        if (existing is not null)
        {
            var resolution = _dialogs is null
                ? AcpRegistryConflictResolution.Cancel
                : await _dialogs.AskAcpRegistryConflictAsync(entry.Name, candidateId, existing.Id, existing.Name);

            switch (resolution)
            {
                case AcpRegistryConflictResolution.UpdateExisting:
                    targetId = existing.Id;
                    isUpdate = true;
                    break;
                case AcpRegistryConflictResolution.SaveAsNew:
                    targetId = AcpRegistryAgentConverter.ResolveNewId(_store, _catalog, candidateId, entry.Name);
                    isUpdate = false;
                    break;
                default:
                    return;
            }
        }

        entry.IsInstalling = true;
        entry.StatusNote = null;
        try
        {
            var preliminary = AcpRegistryAgentConverter.ToAgentDefinition(entry.Agent, targetId, _targetKey);
            var adapter = preliminary.Acp!.Adapter!;
            string? installedExecutablePath = null;

            switch (entry.InstallKind)
            {
                case AcpRegistryInstallKind.Binary:
                    if (_adapterInstaller is null)
                    {
                        entry.InstallError = AgentsRegistryStrings.InstallerUnavailableError;
                        return;
                    }
                    installedExecutablePath = await _adapterInstaller.TryEnsureRegistryBinaryAsync(
                        targetId,
                        adapter,
                        msg => UiContext.Run(() => entry.StatusNote = msg));
                    if (string.IsNullOrWhiteSpace(installedExecutablePath))
                    {
                        entry.InstallError = AgentsRegistryStrings.InstallBinaryMissingError(entry.Name);
                        return;
                    }
                    break;

                case AcpRegistryInstallKind.Npx:
                    var env = await GetEnvironmentAsync();
                    var searchPath = GetPath(env);
                    var npm = FindExecutable("npm", searchPath);
                    if (!string.IsNullOrWhiteSpace(npm) && _adapterInstaller is not null)
                    {
                        installedExecutablePath = await _adapterInstaller.EnsureNpmAdapterAsync(
                            targetId,
                            adapter,
                            npm,
                            env,
                            omitOptional: false,
                            msg => UiContext.Run(() => entry.StatusNote = msg));
                    }
                    else if (string.IsNullOrWhiteSpace(FindExecutable("npx", searchPath)))
                    {
                        entry.InstallError = AgentsRegistryStrings.MissingNodeRuntimeError;
                        return;
                    }
                    break;

                case AcpRegistryInstallKind.Uvx:
                    var uvxEnv = await GetEnvironmentAsync();
                    if (string.IsNullOrWhiteSpace(FindExecutable("uvx", GetPath(uvxEnv))))
                    {
                        entry.InstallError = AgentsRegistryStrings.MissingUvxRuntimeError;
                        return;
                    }
                    break;

                default:
                    entry.InstallError = AgentsRegistryStrings.IncompatibleError(_targetKey);
                    return;
            }

            AgentDefinition finalDefinition;
            if (isUpdate && existing is not null)
            {
                finalDefinition = AcpRegistryAgentConverter.MergeIntoExisting(
                    existing,
                    entry.Agent,
                    _store,
                    _targetKey,
                    installedExecutablePath);
            }
            else
            {
                var displayName = existing is not null
                    && string.Equals(existing.Name.Trim(), entry.Name.Trim(), StringComparison.OrdinalIgnoreCase)
                    ? $"{entry.Name} ({targetId})"
                    : entry.Name;
                finalDefinition = AcpRegistryAgentConverter.ToAgentDefinition(
                    entry.Agent,
                    targetId,
                    _targetKey,
                    installedExecutablePath,
                    displayName);
            }

            _store.Save(finalDefinition);
            RefreshInstalledMarkers();
            FeedbackMessage = isUpdate
                ? AgentsRegistryStrings.UpdatedFeedback(finalDefinition.Name, finalDefinition.Id)
                : AgentsRegistryStrings.AddedFeedback(finalDefinition.Name, finalDefinition.Id);

            if (_onAgentAddedAsync is not null)
            {
                await _onAgentAddedAsync();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            entry.InstallError = ex.Message;
        }
        finally
        {
            entry.IsInstalling = false;
            entry.StatusNote = null;
        }
    }

    private bool IsEntryInCatalog(AcpRegistryAgent agent) =>
        _catalog.Definitions.Any(d =>
            string.Equals(d.Id, agent.Id, StringComparison.OrdinalIgnoreCase)
            || string.Equals(d.Acp?.Adapter?.RegistryId, agent.Id, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(agent.Name)
                && string.Equals(d.Name.Trim(), agent.Name.Trim(), StringComparison.OrdinalIgnoreCase)));

    private async Task<IReadOnlyDictionary<string, string>> GetEnvironmentAsync()
    {
        if (_loginEnvironment is not null)
        {
            return await _loginEnvironment.GetAsync();
        }
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var dict = new Dictionary<string, string>(comparer);
        if (Environment.GetEnvironmentVariable("PATH") is { Length: > 0 } path)
        {
            dict["PATH"] = path;
        }
        return dict;
    }

    private static string? GetPath(IReadOnlyDictionary<string, string> env)
    {
        foreach (var (k, v) in env)
        {
            if (string.Equals(k, "PATH", StringComparison.OrdinalIgnoreCase))
            {
                return v;
            }
        }
        return Environment.GetEnvironmentVariable("PATH");
    }

    private string? FindExecutable(string name, string? searchPath) =>
        _locator?.FindAll(name, searchPath).FirstOrDefault();
}
