using AwA.Arc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.Agents.Sessions;
using Octopus.Agents.Signals;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Runtime;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Security;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class PermissionPersistenceTests
{
    [Fact]
    public async Task Composer_permission_selection_persists_to_project_item_and_restores_across_client_restart()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempAppPaths();
        var projectDir = Path.Combine(paths.Root, "repo-443-restart");
        Directory.CreateDirectory(projectDir);
        string itemId;

        // Run 1: user selects Full Access in the composer slider on an open Claude session, then exits the app.
        {
            var transports = new List<LiveAcpSessionTests.InMemoryFakeAgentTransport>();
            using var runtime = await StartRuntimeOverPathsAsync(paths, new ClaudeModesTransportFactory(transports), ct);
            await runtime.AddProjectAsync(projectDir, "repo-443-restart", activate: true, ct);

            var pane = runtime.OpenAgentTab("claude", workingDirectory: projectDir);
            Assert.NotNull(pane);
            itemId = pane.Id;

            var controller = runtime.FindAgentSession(itemId);
            Assert.NotNull(controller);
            await controller.EnsureStartedAsync(cancellationToken: ct);
            Assert.Equal("default", controller.State.Composer.SelectedPermissionId);

            // Simulate user selecting Full Access in the composer permission slider.
            controller.State.Composer.SelectPermission("bypassPermissions");

            var savedItem = runtime.ProjectService.FindItem(itemId);
            Assert.NotNull(savedItem);
            Assert.Equal(PermissionModes.Full, savedItem.Launch?.Permission);

            await runtime.ProjectService.FlushAsync();
            DisposeRuntimeHost(runtime);
        }

        // Run 2: fresh DI container + ProjectService + AwWorkbenchRuntime over the same data directory (simulated restart).
        {
            var transports = new List<LiveAcpSessionTests.InMemoryFakeAgentTransport>();
            using var runtime = await StartRuntimeOverPathsAsync(paths, new ClaudeModesTransportFactory(transports), ct);

            var restoredItem = runtime.ProjectService.FindItem(itemId);
            Assert.NotNull(restoredItem);
            Assert.Equal(PermissionModes.Full, restoredItem.Launch?.Permission);

            runtime.ProjectService.ActivateItem(itemId);
            var controller = runtime.FindAgentSession(itemId);
            Assert.NotNull(controller);
            Assert.Equal("bypassPermissions", controller.State.Composer.SelectedPermissionId);

            // Even though the ACP adapter boots in "default", startup preferences must enforce persisted Full Access.
            await controller.EnsureStartedAsync(cancellationToken: ct);
            Assert.Equal("bypassPermissions", controller.State.Composer.SelectedPermissionId);
            Assert.NotEmpty(transports);
            Assert.Equal(PermissionModes.Full, transports[0].LastStartRequest?.PermissionMode);
            Assert.Equal("bypassPermissions", transports[0].LastSetModeId);

            DisposeRuntimeHost(runtime);
        }
    }

    [Fact]
    public async Task Settings_default_permission_and_agent_profile_permission_survive_connect_and_restart()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempAppPaths();
        var projectDir = Path.Combine(paths.Root, "repo-443-settings");
        Directory.CreateDirectory(projectDir);

        // Run 1: user configures global DefaultPermission = Auto and Codex profile Permission = DontAsk in Settings.
        {
            var transports = new List<LiveAcpSessionTests.InMemoryFakeAgentTransport>();
            using var runtime = await StartRuntimeOverPathsAsync(paths, new ClaudeModesTransportFactory(transports), ct);
            await runtime.AddProjectAsync(projectDir, "repo-443-settings", activate: true, ct);
            AwAppHost.Get<ISettingsStore>().Update(s =>
            {
                s.Agents.DefaultPermission = PermissionModes.Auto;
                s.Agents.Profiles["codex"] = new AgentProfile { Permission = PermissionModes.DontAsk };
            });
            await runtime.ProjectService.FlushAsync();
            DisposeRuntimeHost(runtime);
        }

        // Run 2: simulated restart — reload settings.json and open brand-new tabs.
        {
            var transports = new List<LiveAcpSessionTests.InMemoryFakeAgentTransport>();
            using var runtime = await StartRuntimeOverPathsAsync(paths, new ClaudeModesTransportFactory(transports), ct);

            var settings = AwAppHost.Get<ISettingsStore>();
            Assert.Equal(PermissionModes.Auto, settings.Current.Agents.DefaultPermission);
            Assert.Equal(PermissionModes.DontAsk, settings.Current.Agents.ProfileOf("codex").Permission);

            // 1. New Claude tab inherits global DefaultPermission = Auto and enforces it after adapter starts on "default".
            var claudePane = runtime.OpenAgentTab("claude", workingDirectory: projectDir);
            Assert.NotNull(claudePane);
            var claudeController = runtime.FindAgentSession(claudePane.Id);
            Assert.NotNull(claudeController);
            await claudeController.EnsureStartedAsync(cancellationToken: ct);
            Assert.Equal("auto", claudeController.State.Composer.SelectedPermissionId);
            Assert.Equal("auto", claudeController.State.Composer.SelectedPermissionStop.Id);
            Assert.Equal("auto", transports[^1].LastSetModeId);

            // 2. New Codex tab inherits per-agent profile Permission = DontAsk and matches the DontAsk stop in the slider.
            var codexPane = runtime.OpenAgentTab("codex", workingDirectory: projectDir);
            Assert.NotNull(codexPane);
            var codexController = runtime.FindAgentSession(codexPane.Id);
            Assert.NotNull(codexController);
            await codexController.EnsureStartedAsync(cancellationToken: ct);
            Assert.Equal("dontAsk", codexController.State.Composer.SelectedPermissionId);
            Assert.Equal("dontAsk", codexController.State.Composer.SelectedPermissionStop.Id);

            DisposeRuntimeHost(runtime);
        }
    }

    [Fact]
    public async Task Pre_connect_permission_selection_and_idle_resume_preserve_chosen_permission()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var transports = new List<LiveAcpSessionTests.InMemoryFakeAgentTransport>();
        var factory = new ClaudeModesTransportFactory(transports);
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = session.Paths.Root,
        };

        var fakeTime = new ManualTimeProvider(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
        await using var controller = new AwAcpSessionController(
            state,
            factory,
            catalog: new AgentCatalog(session.Paths),
            timeProvider: fakeTime);

        var persistedEvents = new List<string>();
        controller.PermissionChanged += (_, mode) => persistedEvents.Add(mode);

        // Change permission BEFORE connecting (lazy connect scenario).
        state.Composer.SelectPermission("acceptEdits");
        Assert.Equal(["acceptEdits"], persistedEvents);

        // Connect: adapter boots on "default", controller must enforce "acceptEdits".
        await controller.EnsureStartedAsync(cancellationToken: ct);
        Assert.Equal("acceptEdits", state.Composer.SelectedPermissionId);
        Assert.Equal("acceptEdits", transports[0].LastSetModeId);

        // Idle suspend and resume: restarted adapter again boots on "default", controller must keep "acceptEdits".
        fakeTime.Advance(TimeSpan.FromMinutes(20));
        var suspended = await controller.TrySuspendForIdleAsync(TimeSpan.FromMinutes(10), ct);
        Assert.True(suspended);

        await controller.ResumeFromIdleAsync(ct);
        Assert.Equal(2, transports.Count);
        Assert.Equal("acceptEdits", state.Composer.SelectedPermissionId);
        Assert.Equal("acceptEdits", transports[1].LastSetModeId);
    }

    [Fact]
    public async Task Fork_session_inherits_active_permission_mode()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempAppPaths();
        var projectDir = Path.Combine(paths.Root, "repo-443-fork");
        Directory.CreateDirectory(projectDir);

        var transports = new List<LiveAcpSessionTests.InMemoryFakeAgentTransport>();
        using var runtime = await StartRuntimeOverPathsAsync(paths, new ClaudeModesTransportFactory(transports), ct);
        await runtime.AddProjectAsync(projectDir, "repo-443-fork", activate: true, ct);

        var project = runtime.ProjectService.Current;
        Assert.NotNull(project);

        var sourcePane = runtime.OpenAgentTab("claude", workingDirectory: projectDir);
        Assert.NotNull(sourcePane);
        var sourceController = runtime.FindAgentSession(sourcePane.Id);
        Assert.NotNull(sourceController);
        await sourceController.EnsureStartedAsync(cancellationToken: ct);
        sourceController.State.Composer.SelectPermission("acceptEdits");

        var sourceItem = runtime.ProjectService.FindItem(sourcePane.Id);
        Assert.NotNull(sourceItem);

        var forkedPane = runtime.ForkAgentSession(project, sourceItem, sourceController.State);
        Assert.NotNull(forkedPane);
        var forkedItem = runtime.ProjectService.FindItem(forkedPane.Id);
        Assert.NotNull(forkedItem);
        Assert.Equal(PermissionModes.AcceptEdits, forkedItem.Launch?.Permission);

        var forkedController = runtime.FindAgentSession(forkedPane.Id);
        Assert.NotNull(forkedController);
        await forkedController.EnsureStartedAsync(cancellationToken: ct);
        Assert.Equal("acceptEdits", forkedController.State.Composer.SelectedPermissionId);

        DisposeRuntimeHost(runtime);
    }

    private static async Task<AwWorkbenchRuntime> StartRuntimeOverPathsAsync(
        TempAppPaths paths,
        IAwAgentTransportFactory transportFactory,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(paths.DataDirectory);
        Directory.CreateDirectory(paths.CacheDirectory);
        Directory.CreateDirectory(paths.Home);
        AwAppHost.Reset();
        AwAppHost.PlatformBackend = null;
        AwAppHost.ConfigureOverrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IAppPaths>(paths));
            services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(paths)));
            services.Replace(ServiceDescriptor.Singleton(new UserHome(paths.Home)));
            services.Replace(ServiceDescriptor.Singleton(new AgentCustomizationService(paths.Home)));
            services.Replace(ServiceDescriptor.Singleton<IAwAgentTransportFactory>(transportFactory));
            services.Replace(ServiceDescriptor.Singleton<IAgentSessionService>(static sp => new AgentSessionService(
                sp.GetRequiredService<IAgentAccountDiscovery>(),
                [],
                [],
                sp.GetRequiredService<UserHome>().Path)));
            services.Replace(ServiceDescriptor.Singleton<IAgentAccountDiscovery>(static sp => new AgentAccountDiscovery(
                sp.GetRequiredService<ISignalHub>(),
                sp.GetRequiredService<IAgentCatalog>(),
                sp.GetRequiredService<ILoginEnvironment>(),
                sp.GetRequiredService<IAppPaths>(),
                home: sp.GetRequiredService<UserHome>().Path)));
        };

        var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
        await runtime.InitializeAsync(cancellationToken);
        return runtime;
    }

    private static void DisposeRuntimeHost(AwWorkbenchRuntime runtime)
    {
        runtime.Dispose();
        AwAppHost.Reset();
        AwAppHost.ConfigureOverrides = null;
        AppLangResources.SetLanguage("zh-CN");
        ArcThemeManager.Apply(ArcThemeState.Default);
    }

    private sealed class ClaudeModesTransportFactory(List<LiveAcpSessionTests.InMemoryFakeAgentTransport> created) : IAwAgentTransportFactory
    {
        public IAwAgentTransport Create(string agentId)
        {
            var transport = new LiveAcpSessionTests.InMemoryFakeAgentTransport
            {
                SourceLabel = $"{agentId}-acp",
                BuildModes = static () => new AcpSessionModeState
                {
                    CurrentModeId = "default",
                    AvailableModes =
                    [
                        new AcpSessionMode { Id = "default", Name = "Default" },
                        new AcpSessionMode { Id = "acceptEdits", Name = "Accept Edits" },
                        new AcpSessionMode { Id = "plan", Name = "Plan" },
                        new AcpSessionMode { Id = "auto", Name = "Auto" },
                        new AcpSessionMode { Id = "bypassPermissions", Name = "Full Access" },
                    ],
                },
            };
            created.Add(transport);
            return transport;
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow += delta;
    }
}
