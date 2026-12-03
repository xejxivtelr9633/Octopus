using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.Composition;
using Octopus.App.Onboarding;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;
using OnboardingStep = Octopus.Core.Settings.OnboardingStep;

namespace Octopus.App.Tests;

/// <summary>The first-run setup guide (issue #141): opening rules, the shortest path, skipping, failures and resuming.</summary>
public class OnboardingTests
{
    private const string ProjectPath = "/tmp/octopus-onboarding-test";

    // ───────────────────────────── Fakes ─────────────────────────────

    private sealed class Catalog(params AgentDefinition[] definitions) : IAgentCatalog
    {
        public IReadOnlyList<AgentDefinition> Definitions { get; } = definitions;
        public AgentDefinition? Find(string agentId) => Definitions.FirstOrDefault(d => d.Id == agentId);
        public void Reload() { }
        public event EventHandler? Changed { add { } remove { } }
    }

    /// <summary>A scanner whose result the test changes (an install "puts the agent on PATH").</summary>
    private sealed class MutableScanner(params string[] installed) : IAgentScanner
    {
        private readonly List<AgentInstallation> _installations =
            [.. installed.Select(id => new AgentInstallation { AgentId = id, Path = "/usr/local/bin/" + id, Version = "1.0.0" })];

        public int Scans { get; private set; }
        public AgentScanResult Current => new() { Installations = [.. _installations], ScannedAt = DateTimeOffset.UtcNow };
        public bool IsScanning => false;
        public event EventHandler? Changed;
        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default)
        {
            Scans++;
            Changed?.Invoke(this, EventArgs.Empty);
            return Task.FromResult(Current);
        }
        public AgentInstallation? Find(string agentId) => _installations.FirstOrDefault(i => i.AgentId == agentId);
        public void Install(string id) => _installations.Add(new AgentInstallation { AgentId = id, Path = "/usr/local/bin/" + id });
        public void Uninstall(string id) => _installations.RemoveAll(i => i.AgentId == id);
    }

    /// <summary>Records the sessions the guide starts; "Add a folder" adds a project as the real dialog would.</summary>
    private sealed class RecordingOpener(IProjectService projects) : IItemOpener
    {
        public List<(string AgentId, AgentLaunchOptions? Launch)> Agents { get; } = [];
        public bool FailNextLaunch { get; set; }
        public string? NextPickedPath { get; set; } = ProjectPath;

        public ProjectItem? OpenAgent(string agentId, AgentLaunchOptions? launch = null, string? workspaceId = null, string? workingDirectory = null, string? parentItemId = null)
        {
            if (FailNextLaunch)
            {
                FailNextLaunch = false;
                return null;
            }
            Agents.Add((agentId, launch));
            return new ProjectItem { Id = Guid.NewGuid().ToString("N"), Kind = ProjectItemKind.Agent, AgentId = agentId };
        }

        public Task<Project?> PickAndAddProjectAsync() =>
            Task.FromResult<Project?>(NextPickedPath is { } path ? projects.AddProject(path, "Demo") : null);

        public ProjectItem? OpenTerminal(string? workspaceId = null, string? workingDirectory = null) => null;
        public ProjectItem? OpenFile(string path) => null;
        public Task<ProjectItem?> OpenRemoteFileAsync(string remotePath) => Task.FromResult<ProjectItem?>(null);
        public ProjectItem? OpenView(string viewId, string title, string? state = null) => null;
        public Task<ProjectItem?> PickAndOpenFileAsync(string? workspaceId = null) => Task.FromResult<ProjectItem?>(null);
        public ProjectItem? OpenDefaultAgent(string? workspaceId = null, AgentLaunchOptions? launch = null) => null;
        public ProjectItem? OpenRunConfiguration(ProjectRunConfiguration configuration, string? workspaceId = null, IReadOnlyDictionary<string, string>? resolvedEnvironment = null) => null;
    }

    private sealed class NoFileOpener : IFileOpener
    {
        public List<string> Urls { get; } = [];
        public void Open(string path) { }
        public void Reveal(string path) { }
        public bool OpenUrl(string url) { Urls.Add(url); return true; }
    }

    /// <summary>Providers kept in memory; only what the guide uses is implemented.</summary>
    private sealed class MemoryProviders : IModelProviderService
    {
        public List<ModelProviderRecord> Records { get; } = [];
        public Dictionary<string, string> Keys { get; } = [];
        public event EventHandler? Changed;
        public IReadOnlyList<ModelProviderRecord> ListProviders() => Records;
        public IReadOnlyList<ModelProviderRecord> ListCompatibleProviders(AgentDefinition definition, bool requireRemoteTunnel = false) =>
            definition.ProviderSupport is { } cap ? [.. Records.Where(r => r.Enabled && cap.SupportsProtocol(r.Protocol))] : [];
        public ModelProviderRecord? Find(string providerId) => Records.FirstOrDefault(r => r.Id == providerId);
        public Task<ModelProviderRecord> SaveAsync(ModelProviderRecord record, string? newApiKey = null, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(record.Id)) record.Id = "p" + (Records.Count + 1);
            Records.Add(record);
            if (newApiKey is not null) Keys[record.Id] = newApiKey;
            Changed?.Invoke(this, EventArgs.Empty);
            return Task.FromResult(record);
        }
        public IReadOnlyList<PinnedLaunchPreset> ListPinnedPresets() => [];
        public Task RemoveAsync(string providerId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void SetEnabled(string providerId, bool enabled) => throw new NotSupportedException();
        public Task<bool> HasSecretAsync(string providerId, CancellationToken cancellationToken = default) => Task.FromResult(Keys.ContainsKey(providerId));
        public Task<string?> ReadSecretAsync(string providerId, CancellationToken cancellationToken = default) => Task.FromResult(Keys.GetValueOrDefault(providerId));
        public Task<ProviderTestResult> TestConnectionAsync(ModelProviderRecord record, string? overrideApiKey = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ManagedModelSpec>> FetchRemoteModelsAsync(ModelProviderRecord record, string? overrideApiKey = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public PinnedLaunchPreset PinPreset(PinnedLaunchPreset preset) => throw new NotSupportedException();
        public void UnpinPreset(string presetId) => throw new NotSupportedException();
    }

    private sealed record Host(
        OnboardingViewModel Vm,
        ISettingsStore Settings,
        IProjectService Projects,
        MutableScanner Scanner,
        RecordingOpener Opener,
        FakeAgentInstaller Installer,
        FakeDialogService Dialogs,
        MemoryProviders Providers,
        Catalog Catalog);

    private static AgentDefinition Agent(string id, bool acp = false, bool providers = false) => new()
    {
        Id = id,
        Name = id.ToUpperInvariant(),
        Homepage = "https://example.com/" + id,
        Detect = new AgentDetect
        {
            Executables = [id],
            InstallHints = [new AgentInstallHint { Kind = "npm", Command = $"npm install -g {id}" }],
        },
        Acp = acp ? new AgentAcpDefinition() : null,
        ProviderSupport = providers ? new AgentProviderCapability { Protocols = [ProviderProtocolNames.Anthropic] } : null,
    };

    private static Host Build(string[]? installed = null, params AgentDefinition[] agents)
    {
        var settings = AppHost.Get<ISettingsStore>();
        var projects = AppHost.Get<IProjectService>();
        var catalog = new Catalog(agents.Length > 0 ? agents : [Agent("alpha")]);
        var scanner = new MutableScanner(installed ?? []);
        var installer = new FakeAgentInstaller { OnInstalled = plan => scanner.Install(plan.AgentId) };
        var dialogs = new FakeDialogService();
        var opener = new RecordingOpener(projects);
        var providers = new MemoryProviders();
        return new Host(New(settings, projects, catalog, scanner, opener, installer, dialogs, providers),
            settings, projects, scanner, opener, installer, dialogs, providers, catalog);
    }

    private static OnboardingViewModel New(
        ISettingsStore settings, IProjectService projects, IAgentCatalog catalog, IAgentScanner scanner,
        IItemOpener opener, IAgentInstaller installer, IDialogService dialogs, IModelProviderService providers) =>
        new(settings, projects, opener, catalog, scanner, new NoFileOpener(), new SettingsNavigator(), installer, dialogs, null, providers);

    /// <summary>A second guide on the same stores: what the next start of the app sees.</summary>
    private static OnboardingViewModel Restart(Host host) =>
        New(host.Settings, host.Projects, host.Catalog, host.Scanner, host.Opener, host.Installer, host.Dialogs, host.Providers);

    private static async Task Settle(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(done());
    }

    // ───────────────────────────── Opening rules ─────────────────────────────

    [AvaloniaFact]
    public void FreshInstallOpensTheGuideAtTheProjectStep()
    {
        var host = Build();

        host.Vm.Start();

        Assert.True(host.Vm.IsOpen);
        Assert.Equal(OnboardingStep.Project, host.Vm.Step);
        Assert.Equal(OnboardingStatus.InProgress, host.Settings.Current.Onboarding.Status);
    }

    [AvaloniaFact]
    public void ExistingUserIsNeverInterrupted()
    {
        var host = Build();
        host.Projects.AddProject(ProjectPath, "Existing");

        host.Vm.Start();

        Assert.False(host.Vm.IsOpen);
        Assert.Equal(OnboardingStatus.Completed, host.Settings.Current.Onboarding.Status);
    }

    [AvaloniaTheory]
    [InlineData(OnboardingStatus.Skipped)]
    [InlineData(OnboardingStatus.Completed)]
    public void SkippedOrCompletedGuideDoesNotOpenByItselfButCanBeReopened(OnboardingStatus status)
    {
        var host = Build();
        host.Settings.Update(s => s.Onboarding.Status = status);

        host.Vm.Start();
        Assert.False(host.Vm.IsOpen);

        host.Vm.Open();
        Assert.True(host.Vm.IsOpen);
        Assert.Equal(OnboardingStep.Project, host.Vm.Step);
    }

    [AvaloniaFact]
    public void SkipStopsTheGuideForGoodAndLaterKeepsItInProgress()
    {
        var host = Build();
        host.Vm.Start();

        host.Vm.LaterCommand.Execute(null);
        Assert.False(host.Vm.IsOpen);
        Assert.Equal(OnboardingStatus.InProgress, host.Settings.Current.Onboarding.Status);
        var next = Restart(host);
        next.Start();
        Assert.True(next.IsOpen);

        next.SkipCommand.Execute(null);
        Assert.False(next.IsOpen);
        Assert.Equal(OnboardingStatus.Skipped, host.Settings.Current.Onboarding.Status);
        var third = Restart(host);
        third.Start();
        Assert.False(third.IsOpen);
    }

    // ───────────────────────────── Shortest path on a clean machine ─────────────────────────────

    [AvaloniaFact]
    public async Task CleanMachineInstallsAnAgentAfterConfirmingAndStartsASession()
    {
        var host = Build();
        var vm = host.Vm;
        vm.Start();

        Assert.False(vm.CanGoNext);
        await vm.AddProjectCommand.ExecuteAsync(null);
        Assert.True(vm.CanGoNext);
        vm.NextCommand.Execute(null);

        Assert.Equal(OnboardingStep.Agent, vm.Step);
        Assert.True(host.Scanner.Scans >= 1);
        Assert.False(vm.HasInstalledAgents);
        Assert.True(vm.ShowNoAgentsFound);
        Assert.False(vm.CanGoNext);
        await Settle(() => vm.InstallableAgents.Any(o => o.CanInstall));
        Assert.Empty(host.Installer.Installed);

        var option = vm.InstallableAgents.Single(o => o.Id == "alpha");
        await option.InstallCommand.ExecuteAsync(null);

        Assert.Equal(1, host.Dialogs.Asked);
        Assert.Contains("npm install -g alpha", host.Dialogs.LastDescription);
        Assert.Single(host.Installer.Installed);
        Assert.Equal("alpha", vm.SelectedAgentId);
        Assert.True(vm.CanGoNext);

        // An agent without managed-provider support goes straight to the last step.
        vm.NextCommand.Execute(null);
        Assert.Equal(OnboardingStep.Launch, vm.Step);
        vm.LaunchCommand.Execute(null);

        var (agentId, launch) = Assert.Single(host.Opener.Agents);
        Assert.Equal("alpha", agentId);
        Assert.Equal(AgentSurface.Terminal, launch!.Surface);
        Assert.Null(launch.BackendRef);
        Assert.False(vm.IsOpen);
        Assert.Equal(OnboardingStatus.Completed, host.Settings.Current.Onboarding.Status);
        Assert.Null(host.Settings.Current.Agents.DefaultAgentId);
    }

    [AvaloniaFact]
    public async Task DecliningTheInstallConfirmationRunsNothing()
    {
        var host = Build();
        host.Dialogs.Answer = false;
        host.Vm.Start();
        await host.Vm.AddProjectCommand.ExecuteAsync(null);
        host.Vm.NextCommand.Execute(null);
        await Settle(() => host.Vm.InstallableAgents.Any(o => o.CanInstall));

        await host.Vm.InstallableAgents[0].InstallCommand.ExecuteAsync(null);

        Assert.Equal(1, host.Dialogs.Asked);
        Assert.Empty(host.Installer.Installed);
        Assert.Null(host.Vm.SelectedAgentId);
        Assert.False(host.Vm.InstallableAgents[0].HasError);
    }

    [AvaloniaFact]
    public async Task FailedInstallShowsTheErrorAndOffersAdministrator()
    {
        var host = Build();
        host.Installer.Result = new AgentInstallResult(false, "npm ERR! EACCES: permission denied", NeedsAdmin: true);
        host.Vm.Start();
        await host.Vm.AddProjectCommand.ExecuteAsync(null);
        host.Vm.NextCommand.Execute(null);
        await Settle(() => host.Vm.InstallableAgents.Any(o => o.CanInstall));

        await host.Vm.InstallableAgents[0].InstallCommand.ExecuteAsync(null);

        var row = host.Vm.InstallableAgents.Single(o => o.Id == "alpha");
        Assert.True(row.HasError);
        Assert.True(row.NeedsAdmin);
        Assert.False(row.IsInstalling);
        Assert.Null(host.Vm.SelectedAgentId);
        Assert.False(host.Vm.CanGoNext);

        // Installed by hand in a terminal, then "Scan again": the guide moves on.
        host.Scanner.Install("alpha");
        await host.Vm.RescanCommand.ExecuteAsync(null);
        Assert.Equal("alpha", host.Vm.SelectedAgentId);
        Assert.True(host.Vm.CanGoNext);
    }

    // ───────────────────────────── Connection step ─────────────────────────────

    [AvaloniaFact]
    public async Task ProviderStepCanBeSkippedWithTheAgentsOwnSignIn()
    {
        var host = Build(["claude"], Agent("claude", acp: true, providers: true));
        host.Vm.Start();
        await host.Vm.AddProjectCommand.ExecuteAsync(null);
        host.Vm.NextCommand.Execute(null);
        Assert.Equal("claude", host.Vm.SelectedAgentId);

        host.Vm.NextCommand.Execute(null);
        Assert.Equal(OnboardingStep.Backend, host.Vm.Step);
        Assert.True(host.Vm.IsOwnSignInSelected);
        host.Vm.NextCommand.Execute(null);
        Assert.Equal(OnboardingStep.Launch, host.Vm.Step);
        host.Vm.LaunchCommand.Execute(null);

        var (_, launch) = Assert.Single(host.Opener.Agents);
        Assert.Null(launch!.BackendRef);
        Assert.Empty(host.Providers.Records);
        Assert.Equal(0, host.Dialogs.LoginsRun);
    }

    [AvaloniaFact]
    public async Task ProviderIsWrittenOnlyOnSaveAndUsedForTheSession()
    {
        var host = Build(["claude"], Agent("claude", acp: true, providers: true));
        var vm = host.Vm;
        vm.Start();
        await vm.AddProjectCommand.ExecuteAsync(null);
        vm.NextCommand.Execute(null);
        vm.NextCommand.Execute(null);

        vm.ShowAddProviderCommand.Execute(null);
        Assert.False(vm.CanGoNext);
        Assert.Equal(nameof(ProviderProtocol.Anthropic), vm.NewProviderProtocol);
        vm.NewProviderBaseUrl = "https://api.example.com";
        await vm.SaveProviderCommand.ExecuteAsync(null);
        Assert.True(vm.HasProviderError);
        Assert.Empty(host.Providers.Records);

        vm.NewProviderApiKey = "sk-test";
        vm.NewProviderName = "Example";
        await vm.SaveProviderCommand.ExecuteAsync(null);

        var saved = Assert.Single(host.Providers.Records);
        Assert.Equal("sk-test", host.Providers.Keys[saved.Id]);
        Assert.False(vm.IsAddingProvider);
        Assert.Equal(AgentBackendRefs.Provider(saved.Id), vm.SelectedBackendRef);

        vm.NextCommand.Execute(null);
        vm.SelectGuiCommand.Execute(null);
        vm.MakeDefault = true;
        vm.LaunchCommand.Execute(null);

        var (_, launch) = Assert.Single(host.Opener.Agents);
        Assert.Equal(AgentBackendRefs.Provider(saved.Id), launch!.BackendRef);
        Assert.Equal(AgentSurface.Gui, launch.Surface);
        Assert.Equal("claude", host.Settings.Current.Agents.DefaultAgentId);
    }

    [AvaloniaFact]
    public async Task FailedLaunchKeepsTheGuideOpenWithAnError()
    {
        var host = Build(["alpha"]);
        host.Vm.Start();
        await host.Vm.AddProjectCommand.ExecuteAsync(null);
        host.Vm.NextCommand.Execute(null);
        host.Vm.NextCommand.Execute(null);
        host.Opener.FailNextLaunch = true;

        host.Vm.LaunchCommand.Execute(null);

        Assert.True(host.Vm.IsOpen);
        Assert.True(host.Vm.HasLaunchError);
        Assert.Equal(OnboardingStatus.InProgress, host.Settings.Current.Onboarding.Status);
    }

    // ───────────────────────────── Resuming ─────────────────────────────

    [AvaloniaFact]
    public async Task QuittingHalfWayResumesAtTheSameStepWithTheSameChoices()
    {
        var host = Build(["claude"], Agent("claude", providers: true));
        host.Vm.Start();
        await host.Vm.AddProjectCommand.ExecuteAsync(null);
        host.Vm.NextCommand.Execute(null);
        host.Vm.NextCommand.Execute(null);
        Assert.Equal(OnboardingStep.Backend, host.Vm.Step);
        var projectId = host.Vm.SelectedProjectId;

        // The app quits here; the next start opens the guide again where it was.
        var next = Restart(host);
        next.Start();

        Assert.True(next.IsOpen);
        Assert.Equal(OnboardingStep.Backend, next.Step);
        Assert.Equal(projectId, next.SelectedProjectId);
        Assert.Equal("claude", next.SelectedAgentId);
    }

    [AvaloniaFact]
    public async Task ResumingGoesBackWhenAChoiceNoLongerExists()
    {
        var host = Build(["alpha"]);
        host.Vm.Start();
        await host.Vm.AddProjectCommand.ExecuteAsync(null);
        host.Vm.NextCommand.Execute(null);
        host.Vm.NextCommand.Execute(null);
        Assert.Equal(OnboardingStep.Launch, host.Vm.Step);

        // The agent was uninstalled meanwhile: back to choosing one.
        host.Scanner.Uninstall("alpha");
        var next = Restart(host);
        next.Start();
        Assert.Equal(OnboardingStep.Agent, next.Step);
        Assert.Null(next.SelectedAgentId);

        // The project was removed too: back to the first step.
        host.Projects.RemoveProject(next.SelectedProjectId!);
        var third = Restart(host);
        third.Start();
        Assert.Equal(OnboardingStep.Project, third.Step);
        Assert.Null(third.SelectedProjectId);
    }

    [AvaloniaFact]
    public async Task RemoteProjectsAreNotOfferedByTheGuide()
    {
        var host = Build();
        host.Projects.AddProject("/srv/app", "Remote", sshHost: "devbox");
        host.Settings.Update(s => s.Onboarding.Status = OnboardingStatus.InProgress);

        host.Vm.Open();
        Assert.False(host.Vm.HasProjects);
        Assert.Null(host.Vm.SelectedProjectId);

        await host.Vm.AddProjectCommand.ExecuteAsync(null);
        var only = Assert.Single(host.Vm.Projects);
        Assert.Equal(ProjectPath, only.Path);
    }

    // ───────────────────────────── View ─────────────────────────────

    /// <summary>
    /// Every step renders with its own content (catches binding and resource errors the compiler does not see).
    /// Set <c>OCTOPUS_ONBOARDING_SHOTS</c> to a folder to keep a PNG of each step.
    /// </summary>
    [AvaloniaFact]
    public async Task EveryStepRenders()
    {
        var host = Build([], Agent("claude", acp: true, providers: true), Agent("codex"));
        var vm = host.Vm;
        var view = new OnboardingView { DataContext = vm };
        var window = new Window { Width = 960, Height = 760, Content = view };
        window.Show();
        var shots = Environment.GetEnvironmentVariable("OCTOPUS_ONBOARDING_SHOTS");

        void Shot(string name)
        {
            Frames.Pump();
            Assert.True(view.IsVisible);
            if (!string.IsNullOrEmpty(shots))
            {
                Directory.CreateDirectory(shots);
                Frames.Save(window, Path.Combine(shots, name + ".png"));
            }
        }

        bool Shows(string text) => view.GetLogicalDescendants().OfType<TextBlock>()
            .Any(t => t.Text == text && t.IsEffectivelyVisible);

        vm.Start();
        Shot("1-project-empty");
        Assert.True(Shows(Octopus.App.Localization.AppLangResources.Get(Octopus.App.Localization.AppLangResourceKind.OnboardingProjectTitle)));
        await vm.AddProjectCommand.ExecuteAsync(null);
        Shot("1-project");

        vm.NextCommand.Execute(null);
        await Settle(() => vm.InstallableAgents.All(o => o.CanInstall));
        Shot("2-agent-none");
        Assert.True(Shows(Octopus.App.Localization.AppLangResources.Get(Octopus.App.Localization.AppLangResourceKind.OnboardingAgentNoneFound)));

        host.Installer.Result = new AgentInstallResult(false, "npm ERR! EACCES: permission denied", NeedsAdmin: true);
        await vm.InstallableAgents.Single(o => o.Id == "codex").InstallCommand.ExecuteAsync(null);
        host.Installer.Result = new AgentInstallResult(true, "");
        // Rows rebuilt after the failure keep their install button (plans are cached).
        Assert.True(vm.InstallableAgents.Single(o => o.Id == "claude").CanInstall);
        Assert.True(vm.InstallableAgents.Single(o => o.Id == "codex").HasError);
        Shot("2-agent-failed");
        await vm.InstallableAgents.Single(o => o.Id == "claude").InstallCommand.ExecuteAsync(null);
        Shot("2-agent-installed");
        Assert.Equal("claude", vm.SelectedAgentId);

        vm.NextCommand.Execute(null);
        Shot("3-backend");
        vm.ShowAddProviderCommand.Execute(null);
        Shot("3-backend-add");
        vm.CancelAddProviderCommand.Execute(null);

        vm.NextCommand.Execute(null);
        Shot("4-launch");
        Assert.True(Shows(vm.AgentName));

        window.Close();
    }
}
