using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.App.Settings;
using Octopus.App.Shell;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Octopus.Platform;
using Octopus.Storage;
using Octopus.Terminal;
using TKCode.Arc;
using OnboardingStep = Octopus.Core.Settings.OnboardingStep;

namespace Octopus.App.Onboarding;

/// <summary>
/// The first-run setup guide (issue #141): project → agent (scan or install) → connection (optional provider) → first
/// session. It suggests, never gates: every step can be left, the whole guide can be skipped, and it resumes where it
/// was left. Nothing is downloaded, installed, signed in or saved without an explicit click; installs go through
/// <see cref="InstallFlow"/>, which shows the exact command and asks first.
/// </summary>
public sealed partial class OnboardingViewModel : ObservableObject, IOnboardingLauncher, IDisposable
{
    private readonly ISettingsStore _settings;
    private readonly IProjectService _projects;
    private readonly IItemOpener _opener;
    private readonly IAgentCatalog _catalog;
    private readonly IAgentScanner _scanner;
    private readonly IFileOpener _fileOpener;
    private readonly ISettingsNavigator _navigator;
    private readonly IAgentInstaller? _installer;
    private readonly IDialogService? _dialogs;
    private readonly ITerminalLaunchPlanner? _launchPlanner;
    private readonly IModelProviderService? _providers;
    private readonly Dictionary<string, (string? Error, bool NeedsAdmin)> _installState = new(StringComparer.Ordinal);
    private readonly HashSet<string> _installing = new(StringComparer.Ordinal);
    /// <summary>Install plans already found, so rebuilt rows keep their button while the plans are looked up again.</summary>
    private readonly Dictionary<string, AgentInstallPlan?> _plans = new(StringComparer.Ordinal);
    private int _planGeneration;
    private bool _scannedWhileOpen;
    private bool _disposed;

    public OnboardingViewModel(
        ISettingsStore settings,
        IProjectService projects,
        IItemOpener opener,
        IAgentCatalog catalog,
        IAgentScanner scanner,
        IFileOpener fileOpener,
        ISettingsNavigator navigator,
        IAgentInstaller? installer = null,
        IDialogService? dialogs = null,
        ITerminalLaunchPlanner? launchPlanner = null,
        IModelProviderService? providers = null)
    {
        _settings = settings;
        _projects = projects;
        _opener = opener;
        _catalog = catalog;
        _scanner = scanner;
        _fileOpener = fileOpener;
        _navigator = navigator;
        _installer = installer;
        _dialogs = dialogs;
        _launchPlanner = launchPlanner;
        _providers = providers;
        IsScanning = scanner.IsScanning;

        _scanner.Changed += OnScannerChanged;
        _catalog.Changed += OnCatalogChanged;
        _projects.Changed += OnProjectsChanged;
        _providers?.Changed += OnProvidersChanged;
        RebuildSteps();
    }

    // ───────────────────────────── State ─────────────────────────────

    [ObservableProperty]
    public partial bool IsOpen { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProjectStep), nameof(IsAgentStep), nameof(IsBackendStep), nameof(IsLaunchStep), nameof(CanGoBack), nameof(CanGoNext), nameof(ShowNextButton))]
    public partial OnboardingStep Step { get; private set; }

    public bool IsProjectStep => Step == OnboardingStep.Project;
    public bool IsAgentStep => Step == OnboardingStep.Agent;
    public bool IsBackendStep => Step == OnboardingStep.Backend;
    public bool IsLaunchStep => Step == OnboardingStep.Launch;

    public ObservableCollection<OnboardingStepChip> Steps { get; } = [];

    public bool CanGoBack => Step != OnboardingStep.Project;

    public bool ShowNextButton => Step != OnboardingStep.Launch;

    public bool CanGoNext => Step switch
    {
        OnboardingStep.Project => SelectedProject is not null,
        OnboardingStep.Agent => SelectedAgent is not null,
        OnboardingStep.Backend => !IsAddingProvider,
        _ => false,
    };

    // ───────────────────────────── Project step ─────────────────────────────

    public ObservableCollection<OnboardingProjectOption> Projects { get; } = [];

    public bool HasProjects => Projects.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoNext), nameof(ProjectName))]
    public partial string? SelectedProjectId { get; private set; }

    /// <summary>The user added a project on an SSH or remote host, which this guide does not cover.</summary>
    [ObservableProperty]
    public partial bool ShowRemoteProjectNote { get; private set; }

    private Project? SelectedProject => SelectedProjectId is { } id ? LocalProjects().FirstOrDefault(p => p.Id == id) : null;

    public string ProjectName => SelectedProject?.Name ?? "";

    [RelayCommand]
    private async Task AddProjectAsync()
    {
        var project = await _opener.PickAndAddProjectAsync();
        if (_disposed || project is null) return;
        ShowRemoteProjectNote = !IsLocal(project);
        RebuildProjects();
        if (IsLocal(project)) SelectProject(project.Id);
    }

    private void SelectProject(string id)
    {
        SelectedProjectId = id;
        foreach (var option in Projects) option.IsSelected = option.Id == id;
        Save();
    }

    // ───────────────────────────── Agent step ─────────────────────────────

    public ObservableCollection<OnboardingAgentOption> InstalledAgents { get; } = [];

    public ObservableCollection<OnboardingInstallOption> InstallableAgents { get; } = [];

    public bool HasInstalledAgents => InstalledAgents.Count > 0;

    public bool ShowNoAgentsFound => !IsScanning && InstalledAgents.Count == 0;

    public bool HasInstallableAgents => InstallableAgents.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNoAgentsFound))]
    public partial bool IsScanning { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoNext), nameof(AgentName), nameof(CanUseGui), nameof(MakeDefaultText), nameof(BackendTitle), nameof(SupportsProviders))]
    public partial string? SelectedAgentId { get; private set; }

    private AgentDefinition? SelectedAgent =>
        SelectedAgentId is { } id && _scanner.Find(id) is not null ? _catalog.Find(id) : null;

    public string AgentName => SelectedAgent?.Name ?? "";

    [RelayCommand]
    private async Task RescanAsync()
    {
        if (IsScanning) return;
        IsScanning = true;
        try
        {
            await _scanner.ScanAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A failing probe leaves the last result; the lists below show it.
        }
        finally
        {
            _scannedWhileOpen = true;
            if (!_disposed)
            {
                IsScanning = _scanner.IsScanning;
                RebuildAgents();
            }
        }
    }

    private void SelectAgent(string id)
    {
        SelectedAgentId = id;
        foreach (var option in InstalledAgents) option.IsSelected = option.Id == id;
        // A new agent: its connection and surface start from scratch.
        if (SelectedBackendRef is not null && !IsProviderCompatible(SelectedBackendRef)) SelectedBackendRef = null;
        Surface = DefaultSurfaceFor(SelectedAgent);
        Save();
    }

    internal async Task InstallAsync(OnboardingInstallOption option)
    {
        if (_installer is null || option.InstallPlan is not { } plan || !_installing.Add(option.Id)) return;
        option.Error = null;
        option.IsInstalling = true;
        var flow = new InstallFlow(_installer, _dialogs, _launchPlanner, _settings);
        AgentInstallAttempt attempt;
        try
        {
            attempt = await flow.InstallAgentAsync(option.Id, option.Name, plan, option.NeedsAdmin, _scanner, () => _disposed);
        }
        finally
        {
            _installing.Remove(option.Id);
        }
        if (_disposed) return;
        _installState[option.Id] = (attempt.Error, attempt.NeedsAdmin || option.NeedsAdmin);
        RebuildAgents();
        if (attempt.Installed)
        {
            _installState.Remove(option.Id);
            SelectAgent(option.Id);
        }
        // Rows were rebuilt; the option passed in may be stale, so update whichever row shows the agent now.
        foreach (var row in InstallableAgents.Where(r => r.Id == option.Id).Append(option))
        {
            row.IsInstalling = false;
            row.Error = attempt.Error;
            row.NeedsAdmin = attempt.NeedsAdmin || row.NeedsAdmin;
        }
    }

    private void OpenHomepage(OnboardingInstallOption option)
    {
        if (option.HasHomepage) _fileOpener.OpenUrl(option.Definition.Homepage!);
    }

    // ───────────────────────────── Backend step ─────────────────────────────

    public ObservableCollection<OnboardingProviderOption> Providers { get; } = [];

    public bool HasProviders => Providers.Count > 0;

    public bool SupportsProviders => SelectedAgent?.SupportsManagedProviders == true && _providers is not null;

    public string BackendTitle => AppLangResources.Format(AppLangResourceKind.OnboardingBackendTitle, AgentName);

    /// <summary><c>provider:&lt;id&gt;</c>, or null for the agent's own sign-in.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOwnSignInSelected), nameof(BackendLabel), nameof(ShowProjectBackendNote), nameof(ProjectBackendNote))]
    public partial string? SelectedBackendRef { get; private set; }

    public bool IsOwnSignInSelected => SelectedBackendRef is null;

    public string BackendLabel => SelectedProviderRecord() is { } provider
        ? provider.Name
        : AppLangResources.Get(AppLangResourceKind.OnboardingBackendOwn);

    [RelayCommand]
    private void SelectOwnSignIn() => SelectBackend(null);

    private void SelectBackend(string? backendRef)
    {
        SelectedBackendRef = backendRef;
        foreach (var option in Providers) option.IsSelected = option.BackendRef == backendRef;
        Save();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoNext))]
    public partial bool IsAddingProvider { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<SelectOption> ProtocolOptions { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBaseUrlEditable))]
    public partial string NewProviderProtocol { get; set; } = "";

    [ObservableProperty]
    public partial string NewProviderName { get; set; } = "";

    [ObservableProperty]
    public partial string NewProviderBaseUrl { get; set; } = "";

    [ObservableProperty]
    public partial string NewProviderApiKey { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProviderError))]
    public partial string? ProviderError { get; private set; }

    public bool HasProviderError => !string.IsNullOrEmpty(ProviderError);

    [ObservableProperty]
    public partial bool IsSavingProvider { get; private set; }

    public bool IsBaseUrlEditable => NewProviderProtocol != nameof(ProviderProtocol.GeminiOfficialKey);

    [RelayCommand]
    private void ShowAddProvider()
    {
        var protocols = SupportedProtocols(SelectedAgent);
        if (protocols.Count == 0) return;
        ProtocolOptions = [.. protocols.Select(p => new SelectOption(p.ToString(), ProviderProtocolNames.DisplayLabel(p)))];
        NewProviderProtocol = protocols[0].ToString();
        NewProviderName = "";
        NewProviderBaseUrl = "";
        NewProviderApiKey = "";
        ProviderError = null;
        IsAddingProvider = true;
    }

    [RelayCommand]
    private void CancelAddProvider()
    {
        IsAddingProvider = false;
        NewProviderApiKey = "";
        ProviderError = null;
    }

    /// <summary>Writes the provider (metadata to providers.json, the key to the secret store) only on this explicit click.</summary>
    [RelayCommand]
    private async Task SaveProviderAsync()
    {
        if (_providers is null || IsSavingProvider) return;
        if (!Enum.TryParse<ProviderProtocol>(NewProviderProtocol, out var protocol)) return;
        if (string.IsNullOrWhiteSpace(NewProviderApiKey))
        {
            ProviderError = AppLangResources.Get(AppLangResourceKind.OnboardingProviderMissingKey);
            return;
        }
        if (IsBaseUrlEditable && string.IsNullOrWhiteSpace(NewProviderBaseUrl))
        {
            ProviderError = AppLangResources.Get(AppLangResourceKind.OnboardingProviderMissingUrl);
            return;
        }

        IsSavingProvider = true;
        ProviderError = null;
        try
        {
            var record = new ModelProviderRecord
            {
                Name = string.IsNullOrWhiteSpace(NewProviderName) ? ProviderProtocolNames.DisplayLabel(protocol) : NewProviderName.Trim(),
                Protocol = protocol,
                BaseUrl = IsBaseUrlEditable ? NewProviderBaseUrl.Trim() : "",
            };
            var saved = await _providers.SaveAsync(record, NewProviderApiKey);
            if (_disposed) return;
            IsAddingProvider = false;
            NewProviderApiKey = "";
            RebuildProviders();
            SelectBackend(AgentBackendRefs.Provider(saved.Id));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ProviderError = AppLangResources.Format(AppLangResourceKind.OnboardingProviderSaveFailed, ex.Message);
        }
        finally
        {
            IsSavingProvider = false;
        }
    }

    /// <summary>The full providers page (templates, models, headers); the guide stays where it was.</summary>
    [RelayCommand]
    private void ManageProviders() => _navigator.OpenSettings("providers");

    // ───────────────────────────── Launch step ─────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGuiSelected), nameof(IsTerminalSelected))]
    public partial AgentSurface Surface { get; private set; } = AgentSurface.Terminal;

    public bool IsGuiSelected => Surface == AgentSurface.Gui;
    public bool IsTerminalSelected => Surface == AgentSurface.Terminal;
    public bool CanUseGui => SelectedAgent?.SupportsAcp == true;

    [ObservableProperty]
    public partial bool MakeDefault { get; set; }

    public string MakeDefaultText => AppLangResources.Format(AppLangResourceKind.OnboardingMakeDefault, AgentName);

    public bool ShowProjectBackendNote => SelectedProviderRecord() is not null;

    public string ProjectBackendNote => SelectedProviderRecord() is { } provider
        ? AppLangResources.Format(AppLangResourceKind.OnboardingProjectBackendNote, AgentName, provider.Name)
        : "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLaunchError))]
    public partial string? LaunchError { get; private set; }

    public bool HasLaunchError => !string.IsNullOrEmpty(LaunchError);

    [RelayCommand]
    private void SelectGui()
    {
        if (!CanUseGui) return;
        Surface = AgentSurface.Gui;
        Save();
    }

    [RelayCommand]
    private void SelectTerminal()
    {
        Surface = AgentSurface.Terminal;
        Save();
    }

    [RelayCommand]
    private void Launch()
    {
        LaunchError = null;
        if (SelectedProject is not { } project || SelectedAgent is not { } agent)
        {
            GoTo(ResolveStep());
            return;
        }
        var backendRef = SelectedProviderRecord() is not null ? SelectedBackendRef : null;
        var surface = Surface == AgentSurface.Gui && agent.SupportsAcp ? AgentSurface.Gui : AgentSurface.Terminal;

        if (_projects.Current?.Id != project.Id) _projects.SetCurrent(project.Id);
        var item = _opener.OpenAgent(agent.Id, new AgentLaunchOptions { Surface = surface, BackendRef = backendRef });
        if (item is null)
        {
            LaunchError = AppLangResources.Get(AppLangResourceKind.OnboardingLaunchFailed);
            return;
        }

        // Only after the session started: the choices the user just confirmed become defaults.
        if (backendRef is not null) _projects.SetProjectAgentBackend(project.Id, agent.Id, backendRef);
        var makeDefault = MakeDefault;
        _settings.Update(s =>
        {
            if (makeDefault) s.Agents.DefaultAgentId = agent.Id;
            s.Onboarding ??= new();
            s.Onboarding.Status = OnboardingStatus.Completed;
            s.Onboarding.UpdatedUtc = DateTimeOffset.UtcNow;
        });
        IsOpen = false;
    }

    // ───────────────────────────── Navigation ─────────────────────────────

    [RelayCommand]
    private void Next()
    {
        if (!CanGoNext) return;
        var next = Step switch
        {
            OnboardingStep.Project => OnboardingStep.Agent,
            OnboardingStep.Agent => SupportsProviders ? OnboardingStep.Backend : OnboardingStep.Launch,
            OnboardingStep.Backend => OnboardingStep.Launch,
            _ => Step,
        };
        if (Step == OnboardingStep.Agent && !SupportsProviders) SelectedBackendRef = null;
        GoTo(next);
    }

    [RelayCommand]
    private void Back()
    {
        var previous = Step switch
        {
            OnboardingStep.Launch => SupportsProviders ? OnboardingStep.Backend : OnboardingStep.Agent,
            OnboardingStep.Backend => OnboardingStep.Agent,
            OnboardingStep.Agent => OnboardingStep.Project,
            _ => Step,
        };
        GoTo(previous);
    }

    /// <summary>Closes for now; the guide opens again at the next start, where it was.</summary>
    [RelayCommand]
    private void Later()
    {
        Save();
        IsOpen = false;
    }

    /// <summary>Closes for good: the guide never opens by itself again (it stays available from the welcome page and the "+" menu).</summary>
    [RelayCommand]
    private void Skip()
    {
        _settings.Update(s =>
        {
            s.Onboarding ??= new();
            s.Onboarding.Status = OnboardingStatus.Skipped;
            s.Onboarding.UpdatedUtc = DateTimeOffset.UtcNow;
        });
        IsOpen = false;
    }

    private void GoTo(OnboardingStep step)
    {
        Step = step;
        IsAddingProvider = false;
        LaunchError = null;
        RebuildSteps();
        switch (step)
        {
            case OnboardingStep.Project:
                RebuildProjects();
                break;
            case OnboardingStep.Agent:
                RebuildAgents();
                // Looking is read-only (PATH and --version), so it runs without asking, once per opening.
                if (!_scannedWhileOpen) _ = RescanAsync();
                break;
            case OnboardingStep.Backend:
                RebuildProviders();
                break;
        }
        Save();
    }

    // ───────────────────────────── Opening and resuming ─────────────────────────────

    /// <summary>
    /// Called once the main window is up. Opens the guide on a fresh install (no project yet) or when it was left half
    /// way; someone who already has projects from before the guide existed is never interrupted.
    /// </summary>
    public void Start()
    {
        if (_disposed) return;
        var state = _settings.Current.Onboarding;
        switch (state.Status)
        {
            case OnboardingStatus.Skipped:
            case OnboardingStatus.Completed:
                return;
            case OnboardingStatus.NotStarted when _projects.Projects.Count > 0:
                _settings.Update(s =>
                {
                    s.Onboarding ??= new();
                    s.Onboarding.Status = OnboardingStatus.Completed;
                    s.Onboarding.UpdatedUtc = DateTimeOffset.UtcNow;
                });
                return;
            default:
                Open();
                return;
        }
    }

    /// <summary>Opens the guide: where it was left when in progress, else from the start with the current project chosen.</summary>
    public void Open()
    {
        if (_disposed) return;
        var state = _settings.Current.Onboarding;
        _scannedWhileOpen = false;
        if (state.Status is OnboardingStatus.InProgress)
        {
            SelectedProjectId = state.ProjectId;
            SelectedAgentId = state.AgentId;
            SelectedBackendRef = state.BackendRef;
            Surface = state.Surface ?? DefaultSurfaceFor(SelectedAgent);
        }
        else
        {
            var current = _projects.Current;
            SelectedProjectId = current is not null && IsLocal(current) ? current.Id : null;
            SelectedAgentId = _settings.Current.Agents.DefaultAgentId;
            SelectedBackendRef = null;
            Surface = DefaultSurfaceFor(SelectedAgent);
            Step = OnboardingStep.Project;
        }
        MakeDefault = false;
        ShowRemoteProjectNote = false;

        // Each saved choice is checked against what exists now: a removed project or an agent no longer found sends
        // the guide back to that step.
        if (SelectedProject is null) SelectedProjectId = null;
        if (SelectedAgent is null) SelectedAgentId = null;
        if (SelectedBackendRef is not null && SelectedProviderRecord() is null) SelectedBackendRef = null;

        var target = state.Status is OnboardingStatus.InProgress ? ResolveStep(state.Step) : OnboardingStep.Project;
        _settings.Update(s =>
        {
            s.Onboarding ??= new();
            s.Onboarding.Status = OnboardingStatus.InProgress;
        });
        IsOpen = true;
        RebuildProjects();
        GoTo(target);
    }

    /// <summary>The furthest step the saved choices still allow, no further than <paramref name="wanted"/>.</summary>
    internal OnboardingStep ResolveStep(OnboardingStep wanted = OnboardingStep.Launch)
    {
        if (wanted == OnboardingStep.Project || SelectedProject is null) return OnboardingStep.Project;
        if (wanted == OnboardingStep.Agent || SelectedAgent is null) return OnboardingStep.Agent;
        if (wanted == OnboardingStep.Backend) return SupportsProviders ? OnboardingStep.Backend : OnboardingStep.Launch;
        return OnboardingStep.Launch;
    }

    private void Save()
    {
        if (!IsOpen) return;
        var step = Step;
        var projectId = SelectedProjectId;
        var agentId = SelectedAgentId;
        var backendRef = SelectedBackendRef;
        var surface = Surface;
        _settings.Update(s =>
        {
            s.Onboarding ??= new();
            s.Onboarding.Status = OnboardingStatus.InProgress;
            s.Onboarding.Step = step;
            s.Onboarding.ProjectId = projectId;
            s.Onboarding.AgentId = agentId;
            s.Onboarding.BackendRef = backendRef;
            s.Onboarding.Surface = surface;
            s.Onboarding.UpdatedUtc = DateTimeOffset.UtcNow;
        });
    }

    // ───────────────────────────── Lists ─────────────────────────────

    private void RebuildSteps()
    {
        Steps.Clear();
        var order = new[]
        {
            (OnboardingStep.Project, AppLangResourceKind.OnboardingStepProject),
            (OnboardingStep.Agent, AppLangResourceKind.OnboardingStepAgent),
            (OnboardingStep.Backend, AppLangResourceKind.OnboardingStepBackend),
            (OnboardingStep.Launch, AppLangResourceKind.OnboardingStepLaunch),
        };
        for (var i = 0; i < order.Length; i++)
        {
            var (step, title) = order[i];
            Steps.Add(new OnboardingStepChip(step, i + 1, AppLangResources.Get(title), step == Step, step < Step));
        }
    }

    private void RebuildProjects()
    {
        Projects.Clear();
        foreach (var project in LocalProjects())
        {
            Projects.Add(new OnboardingProjectOption(project.Id, project.Name, project.Path, o => SelectProject(o.Id))
            {
                IsSelected = project.Id == SelectedProjectId,
            });
        }
        OnPropertyChanged(nameof(HasProjects));
        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(ProjectName));
    }

    private void RebuildAgents()
    {
        InstalledAgents.Clear();
        var notInstalled = new List<OnboardingInstallOption>();
        foreach (var definition in _catalog.Definitions)
        {
            if (_scanner.Find(definition.Id) is { } installation)
            {
                InstalledAgents.Add(new OnboardingAgentOption(definition, installation, o => SelectAgent(o.Id))
                {
                    IsSelected = definition.Id == SelectedAgentId,
                });
                continue;
            }
            var (error, needsAdmin) = _installState.GetValueOrDefault(definition.Id);
            notInstalled.Add(new OnboardingInstallOption(definition, InstallAsync, OpenHomepage)
            {
                InstallPlan = _plans.GetValueOrDefault(definition.Id),
                IsInstalling = _installing.Contains(definition.Id),
                Error = error,
                NeedsAdmin = needsAdmin,
            });
        }

        // A single agent found: choose it, so the shortest path is one click per step.
        if (SelectedAgent is null && InstalledAgents.Count == 1) SelectAgent(InstalledAgents[0].Id);
        if (SelectedAgent is null && SelectedAgentId is not null) SelectedAgentId = null;

        InstallableAgents.Clear();
        foreach (var option in notInstalled.OrderBy(o => o.CanInstall ? 0 : 1)) InstallableAgents.Add(option);
        _ = LoadInstallPlansAsync(notInstalled);

        OnPropertyChanged(nameof(HasInstalledAgents));
        OnPropertyChanged(nameof(ShowNoAgentsFound));
        OnPropertyChanged(nameof(HasInstallableAgents));
        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(AgentName));
        OnPropertyChanged(nameof(SupportsProviders));
        OnPropertyChanged(nameof(CanUseGui));
    }

    /// <summary>Finds, off the UI thread, which agents Octopus can install here; installable ones move to the top.</summary>
    private async Task LoadInstallPlansAsync(IReadOnlyList<OnboardingInstallOption> rows)
    {
        if (_installer is null || rows.Count == 0) return;
        var generation = ++_planGeneration;
        foreach (var row in rows)
        {
            AgentInstallPlan? plan;
            try
            {
                plan = await Task.Run(() => _installer.PlanAsync(row.Definition));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                plan = null;
            }
            if (_disposed || generation != _planGeneration) return;
            UiContext.Run(() =>
            {
                _plans[row.Id] = plan;
                row.InstallPlan = plan;
            });
        }
        UiContext.Run(() =>
        {
            if (_disposed || generation != _planGeneration) return;
            var ordered = InstallableAgents.OrderBy(r => r.CanInstall ? 0 : 1).ToList();
            if (ordered.SequenceEqual(InstallableAgents)) return;
            InstallableAgents.Clear();
            foreach (var row in ordered) InstallableAgents.Add(row);
        });
    }

    private void RebuildProviders()
    {
        Providers.Clear();
        if (SelectedAgent is { } agent && _providers is not null)
        {
            foreach (var record in _providers.ListCompatibleProviders(agent))
            {
                var option = new OnboardingProviderOption(record, o => SelectBackend(o.BackendRef));
                option.IsSelected = option.BackendRef == SelectedBackendRef;
                Providers.Add(option);
            }
        }
        if (SelectedBackendRef is not null && Providers.All(p => p.BackendRef != SelectedBackendRef)) SelectedBackendRef = null;
        OnPropertyChanged(nameof(HasProviders));
        OnPropertyChanged(nameof(BackendLabel));
    }

    // ───────────────────────────── Helpers ─────────────────────────────

    private IEnumerable<Project> LocalProjects() => _projects.Projects.Where(IsLocal);

    private static bool IsLocal(Project project) => project.SshHost is null && project.RemoteHost is null;

    private AgentSurface DefaultSurfaceFor(AgentDefinition? agent) =>
        agent?.SupportsAcp == true ? _settings.Current.Agents.DefaultSurface : AgentSurface.Terminal;

    private ModelProviderRecord? SelectedProviderRecord()
    {
        if (_providers is null || SelectedAgent is not { } agent) return null;
        if (!AgentBackendRefs.TryParseProvider(SelectedBackendRef, out var id)) return null;
        return _providers.ListCompatibleProviders(agent).FirstOrDefault(p => p.Id == id);
    }

    private bool IsProviderCompatible(string backendRef) =>
        SelectedAgent is { } agent
        && _providers is not null
        && AgentBackendRefs.TryParseProvider(backendRef, out var id)
        && _providers.ListCompatibleProviders(agent).Any(p => p.Id == id);

    private static IReadOnlyList<ProviderProtocol> SupportedProtocols(AgentDefinition? agent) =>
        agent?.ProviderSupport is { } cap
            ? [.. Enum.GetValues<ProviderProtocol>().Where(cap.SupportsProtocol)]
            : [];

    private void OnScannerChanged(object? sender, EventArgs e) => UiContext.Run(() =>
    {
        if (_disposed || !IsOpen) return;
        IsScanning = _scanner.IsScanning;
        if (!IsScanning && IsAgentStep) RebuildAgents();
    });

    private void OnCatalogChanged(object? sender, EventArgs e) => UiContext.Run(() =>
    {
        if (!_disposed && IsOpen && IsAgentStep) RebuildAgents();
    });

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e) => UiContext.Run(() =>
    {
        if (_disposed || !IsOpen || e.Kind != ProjectChangeKind.Projects) return;
        if (SelectedProjectId is not null && SelectedProject is null) SelectedProjectId = null;
        if (IsProjectStep) RebuildProjects();
    });

    private void OnProvidersChanged(object? sender, EventArgs e) => UiContext.Run(() =>
    {
        if (!_disposed && IsOpen && IsBackendStep) RebuildProviders();
    });

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _scanner.Changed -= OnScannerChanged;
        _catalog.Changed -= OnCatalogChanged;
        _projects.Changed -= OnProjectsChanged;
        _providers?.Changed -= OnProvidersChanged;
    }
}
