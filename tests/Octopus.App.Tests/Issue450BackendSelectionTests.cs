using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.AgentLauncher;
using Octopus.App.Composition;
using Octopus.App.Runtime;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Security;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class Issue450BackendSelectionTests
{
    [Fact]
    public async Task StartAsync_enforces_configured_initial_model_and_effort_and_updates_effort_header()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var transport = new CodexLikeFakeTransport();
        var state = new AwAgentGuiTabState
        {
            AgentId = "codex",
            AgentName = "Codex CLI",
            WorkingDirectory = session.Paths.Root,
        };
        state.Composer.EnginePicker.SelectedEngineId = "codex";

        var prepareCalled = false;
        await using var controller = new AwAcpSessionController(state, transport)
        {
            ConfiguredBackendRef = AgentBackendRefs.Provider("hd2y-sub2api"),
            ConfiguredInitialModelId = "gpt-5.6-sol",
            ConfiguredInitialEffortId = "high",
            PrepareBackendBeforeConnectAsync = _ =>
            {
                prepareCalled = true;
                return Task.CompletedTask;
            },
        };
        controller.PrepareBackendBeforeConnectAsync = _ =>
        {
            prepareCalled = true;
            controller.AccountEnvironment = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["CODEX_HOME"] = Path.Combine(session.Paths.Root, "codex-hd2y"),
                [ProviderMaterializer.ProviderKeyEnvName] = "sk-hd2y",
            };
            controller.ForceUnsetEnvironment = ["OPENAI_API_KEY"];
            controller.BackendExtraArgs = ["--extra-flag"];
            return Task.CompletedTask;
        };

        await controller.StartAsync(cancellationToken: ct);

        Assert.True(prepareCalled);
        Assert.Equal(AgentBackendRefs.Provider("hd2y-sub2api"), controller.LaunchedBackendRef);
        Assert.NotNull(transport.LastStartRequest);
        Assert.Equal("sk-hd2y", transport.LastStartRequest!.AccountEnvironment![ProviderMaterializer.ProviderKeyEnvName]);
        Assert.Contains("OPENAI_API_KEY", transport.LastStartRequest.ForceUnsetEnvironment!);
        Assert.Contains("--extra-flag", transport.LastStartRequest.ExtraArgs!);

        Assert.Contains(transport.ConfigCalls, static c => c.ConfigId == "model" && c.Value == "gpt-5.6-sol");
        Assert.Contains(transport.ConfigCalls, static c => c.ConfigId == "reasoning_effort" && c.Value == "high");
        Assert.Equal("gpt-5.6-sol", state.Composer.SelectedModelId);
        Assert.Equal("5.6 Sol", state.Composer.SelectedModelLabel);
        Assert.Equal("5.6 Sol", state.Composer.EnginePicker.PreviewEffortModelLabel);
    }

    [Fact]
    public async Task StartAsync_surfaces_backend_preparation_error_without_spawning_transport()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var transport = new CodexLikeFakeTransport();
        var state = new AwAgentGuiTabState
        {
            AgentId = "codex",
            AgentName = "Codex CLI",
            WorkingDirectory = session.Paths.Root,
        };

        await using var controller = new AwAcpSessionController(state, transport)
        {
            ConfiguredBackendRef = AgentBackendRefs.Provider("hd2y-sub2api"),
            PrepareBackendBeforeConnectAsync = _ => throw new InvalidOperationException("Missing API key for provider hd2y-sub2api"),
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.StartAsync(cancellationToken: ct));

        Assert.Equal(0, transport.StartCount);
        Assert.Null(controller.LaunchedBackendRef);
        Assert.Contains("Missing API key", state.ErrorBanner, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OpenAgentTab_with_explicit_provider_and_model_uses_provider_env_not_cowork_and_enforces_model()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedBackendEnv();
        var transportFactory = new RecordingCodexTransportFactory();

        try
        {
            await env.ConfigureHostAsync(transportFactory, ct);
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);

            var projectDir = Path.Combine(env.Root, "repo");
            Directory.CreateDirectory(projectDir);
            await runtime.AddProjectAsync(projectDir, "Repo", activate: true, ct);

            var pane = runtime.OpenAgentTab(
                agentId: "codex",
                launch: new AgentLaunchOptions
                {
                    BackendRef = AgentBackendRefs.Provider("hd2y-sub2api"),
                    Model = "gpt-5.6-sol",
                    Effort = "high",
                });
            Assert.NotNull(pane);
            var tabId = pane!.Id;

            await WaitUntilAsync(() => transportFactory.StartRequests.Count >= 1 && transportFactory.AllConfigCalls.Any(c => c.ConfigId == "model"), ct);

            var firstStart = transportFactory.StartRequests[0];
            Assert.NotNull(firstStart.AccountEnvironment);
            Assert.Equal("sk-hd2y-secret", firstStart.AccountEnvironment![ProviderMaterializer.ProviderKeyEnvName]);
            Assert.Contains("hd2y-sub2api", firstStart.AccountEnvironment["CODEX_HOME"], StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("cowork", firstStart.AccountEnvironment["CODEX_HOME"], StringComparison.OrdinalIgnoreCase);

            Assert.Contains(transportFactory.AllConfigCalls, static c => c.ConfigId == "model" && c.Value == "gpt-5.6-sol");
            Assert.Contains(transportFactory.AllConfigCalls, static c => c.ConfigId == "reasoning_effort" && c.Value == "high");

            var state = Assert.IsType<AwAgentGuiTabView>(pane.Content).State;
            Assert.Equal(AgentBackendRefs.Provider("hd2y-sub2api"), state.Composer.RunningBackendRef);
            Assert.Equal("gpt-5.6-sol", state.Composer.SelectedModelId);
            Assert.Equal("5.6 Sol", state.Composer.EnginePicker.PreviewEffortModelLabel);
            Assert.Equal(tabId, pane.Id);
        }
        finally
        {
            AwAppHost.Reset();
        }
    }

    [Fact]
    public async Task SwitchAgentOnTab_from_cowork_to_custom_provider_and_official_default_restarts_transport_and_persists_account_default()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedBackendEnv();
        var transportFactory = new RecordingCodexTransportFactory();

        try
        {
            await env.ConfigureHostAsync(transportFactory, ct);
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);

            var projectDir = Path.Combine(env.Root, "repo");
            Directory.CreateDirectory(projectDir);
            await runtime.AddProjectAsync(projectDir, "Repo", activate: true, ct);

            // Launch Codex with no explicit BackendRef -> auto-selects CoWork (OpenAI Responses).
            var pane = runtime.OpenAgentTab(agentId: "codex");
            Assert.NotNull(pane);
            var tabId = pane!.Id;
            var state = Assert.IsType<AwAgentGuiTabView>(pane.Content).State;

            await WaitUntilAsync(() => transportFactory.StartRequests.Count == 1, ct);
            Assert.Equal("octopus-local-cowork-key", transportFactory.StartRequests[0].AccountEnvironment![ProviderMaterializer.ProviderKeyEnvName]);
            Assert.Equal(AgentBackendRefs.Provider(CoWorkProviderIds.OpenAIResponses), state.Composer.RunningBackendRef);

            // 1. Switch from CoWork to custom managed provider hd2y-sub2api with model gpt-5.6-sol.
            runtime.PreviewEngineInPicker(tabId, "codex", AgentBackendRefs.Provider("hd2y-sub2api"));
            await runtime.SwitchAgentOnTabAsync(tabId, "codex", "gpt-5.6-sol", ct);

            Assert.Equal(2, transportFactory.StartRequests.Count);
            Assert.Equal("sk-hd2y-secret", transportFactory.StartRequests[1].AccountEnvironment![ProviderMaterializer.ProviderKeyEnvName]);
            Assert.Equal(AgentBackendRefs.Provider("hd2y-sub2api"), state.Composer.RunningBackendRef);
            Assert.Equal("gpt-5.6-sol", state.Composer.SelectedModelId);

            // 2. Switch from hd2y-sub2api to "Official Default" (empty string in UI -> account:default).
            runtime.PreviewEngineInPicker(tabId, "codex", string.Empty);
            await runtime.SwitchAgentOnTabAsync(tabId, "codex", "gpt-5.4-mini", ct);

            Assert.Equal(3, transportFactory.StartRequests.Count);
            Assert.Null(transportFactory.StartRequests[2].AccountEnvironment);
            Assert.NotNull(transportFactory.StartRequests[2].ForceUnsetEnvironment);
            Assert.Contains("CODEX_HOME", transportFactory.StartRequests[2].ForceUnsetEnvironment!, StringComparer.Ordinal);
            Assert.Equal(AgentBackendRefs.Account(AgentAccountRecord.DefaultId), state.Composer.RunningBackendRef);

            var persistedItem = runtime.Projects
                .SelectMany(static p => p.Items)
                .FirstOrDefault(i => string.Equals(i.Id, tabId, StringComparison.Ordinal));
            Assert.NotNull(persistedItem?.Launch);
            Assert.Equal(AgentBackendRefs.Account(AgentAccountRecord.DefaultId), persistedItem!.Launch!.BackendRef);
        }
        finally
        {
            AwAppHost.Reset();
        }
    }

    [Fact]
    public async Task SendAgentPrompt_commits_uncommitted_same_agent_backend_preview_before_sending()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedBackendEnv();
        var transportFactory = new RecordingCodexTransportFactory();

        try
        {
            await env.ConfigureHostAsync(transportFactory, ct);
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);

            var projectDir = Path.Combine(env.Root, "repo");
            Directory.CreateDirectory(projectDir);
            await runtime.AddProjectAsync(projectDir, "Repo", activate: true, ct);

            var pane = runtime.OpenAgentTab(agentId: "codex");
            Assert.NotNull(pane);
            var tabId = pane!.Id;

            await WaitUntilAsync(() => transportFactory.StartRequests.Count == 1, ct);
            Assert.Equal("octopus-local-cowork-key", transportFactory.StartRequests[0].AccountEnvironment![ProviderMaterializer.ProviderKeyEnvName]);

            // User clicks backend pill hd2y-sub2api in EnginePicker, closes popover without clicking a model, then sends "hi".
            runtime.PreviewEngineInPicker(tabId, "codex", AgentBackendRefs.Provider("hd2y-sub2api"));

            var sent = await runtime.SendAgentPromptAsync(
                tabId,
                new AwComposerSendPayload(
                    Text: "hi",
                    Attachments: [],
                    ModeId: "default",
                    CustomAgentId: null,
                    ModelId: "gpt-5.6-sol",
                    PermissionId: "default",
                    EffortIndex: 1,
                    FastMode: false,
                    ThinkingEnabled: true),
                ct);

            Assert.True(sent);
            Assert.Equal(2, transportFactory.StartRequests.Count);
            Assert.Equal("sk-hd2y-secret", transportFactory.StartRequests[1].AccountEnvironment![ProviderMaterializer.ProviderKeyEnvName]);
            var promptRun = Assert.Single(transportFactory.PromptRuns);
            Assert.Equal("sk-hd2y-secret", promptRun.ProviderKey);
            Assert.Equal("hi", promptRun.Prompt);
        }
        finally
        {
            AwAppHost.Reset();
        }
    }

    [Fact]
    public void Composer_fires_OnSwitchAgent_after_reopening_engine_picker_when_running_backend_differs()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwComposerState
        {
            AgentId = "codex",
            AgentName = "Codex CLI",
            RunningBackendRef = AgentBackendRefs.Provider(CoWorkProviderIds.OpenAIResponses),
            SelectedModelId = "gpt-5.4-mini",
            SelectedModelLabel = "5.4 mini",
        };
        state.EnginePicker.SelectedEngineId = "codex";
        state.EnginePicker.SelectedBackendRef = AgentBackendRefs.Provider("hd2y-sub2api");
        state.EnginePicker.Backends.Add(new AwEngineBackendOption(AgentBackendRefs.Provider(CoWorkProviderIds.OpenAIResponses), "CoWork", "OpenAI Responses"));
        state.EnginePicker.Backends.Add(new AwEngineBackendOption(AgentBackendRefs.Provider("hd2y-sub2api"), "hd2y-sub2api", "OpenAI Responses"));
        state.EnginePicker.Models.Add(new AwEngineModelItem("gpt-5.4-mini", "codex", "5.4 mini", IsSelected: true));
        state.EnginePicker.Models.Add(new AwEngineModelItem("gpt-5.6-sol", "codex", "5.6 Sol"));

        (string EngineId, string? ModelId)? switched = null;
        var composer = new AwAgentComposerView
        {
            State = state,
            OnSwitchAgent = (engineId, modelId) => switched = (engineId, modelId),
        };

        using var mounted = session.MountNode(composer, new Size(760, 480));
        session.PumpFrames(2);

        // Open engine picker popover without clicking a backend pill during this open (SelectedBackendRef already differs from RunningBackendRef).
        var engineTrigger = FindByAttr(mounted.Root.RootElement, "data-slot", "composer-model-trigger")
            ?? FindByAttr(mounted.Root.RootElement, "data-action", "toggle-engine-picker");
        Assert.NotNull(engineTrigger);
        ClickElement(mounted, engineTrigger!);
        session.PumpFrames(2);

        var solRow = FindAllByAttr(mounted.Root.RootElement, "data-slot", "engine-picker-model-row")
            .FirstOrDefault(e => string.Equals(e.GetAttribute("data-model-id"), "gpt-5.6-sol", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(solRow);
        ClickElement(mounted, solRow!);
        session.PumpFrames(2);

        Assert.NotNull(switched);
        Assert.Equal("codex", switched!.Value.EngineId);
        Assert.Equal("gpt-5.6-sol", switched.Value.ModelId);
    }

    [Fact]
    public void LaunchPanel_emits_account_default_when_launching_or_pinning_with_official_default_backend()
    {
        using var session = AwTestApp.Fresh();
        var catalog = new AgentCatalog(session.Paths);
        var providerStore = new JsonProviderStore(session.Paths);
        providerStore.Update(doc => doc.Providers.Add(new ModelProviderRecord
        {
            Id = CoWorkProviderIds.OpenAIResponses,
            Name = "CoWork (OpenAI Responses)",
            Protocol = ProviderProtocol.OpenAIResponses,
            BaseUrl = "http://127.0.0.1:50101/v1",
            Enabled = true,
            Models = [new ManagedModelSpec { Id = "gpt-5.4-mini", DisplayName = "5.4 mini", Enabled = true }],
        }));

        AwAgentLaunchSpec? launched = null;
        PinnedLaunchPreset? pinned = null;
        var panel = new AwAgentLaunchPanel
        {
            SelectedAgentId = "codex",
            SelectedAgentName = "Codex CLI",
            AgentCatalog = catalog,
            ProviderStore = providerStore,
            SettingsStore = session.Settings,
            OnLaunchSpecRequested = spec => launched = spec,
            OnPinPreset = preset => pinned = preset,
        };

        using var mounted = session.MountNode(panel, new Size(460, 720));
        panel.SelectBackend(string.Empty);
        session.PumpFrames(2);

        var pinBtn = FindByAttr(mounted.Root.RootElement, "data-action", "pin-preset");
        if (pinBtn is not null)
        {
            ClickElement(mounted, pinBtn);
            session.PumpFrames(2);
            Assert.NotNull(pinned);
            Assert.Equal(AgentBackendRefs.Account(AgentAccountRecord.DefaultId), pinned!.BackendRef);
        }

        var launchBtn = FindAllByAttr(mounted.Root.RootElement, "data-action", "launch-gui").FirstOrDefault()
            ?? FindByAttr(mounted.Root.RootElement, "data-slot", "launcher-primary-cta");
        Assert.NotNull(launchBtn);
        ClickElement(mounted, launchBtn!);
        session.PumpFrames(2);

        Assert.NotNull(launched);
        Assert.Equal(AgentBackendRefs.Account(AgentAccountRecord.DefaultId), launched!.BackendRef);
    }

    private static Element? FindByAttr(Element root, string attr, string value)
    {
        if (string.Equals(root.GetAttribute(attr), value, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            var found = FindByAttr(child, attr, value);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static List<Element> FindAllByAttr(Element root, string attr, string value)
    {
        var results = new List<Element>();
        Collect(root, attr, value, results);
        return results;

        static void Collect(Element node, string a, string v, List<Element> list)
        {
            if (string.Equals(node.GetAttribute(a), v, StringComparison.Ordinal))
            {
                list.Add(node);
            }

            foreach (var child in node.Children)
            {
                Collect(child, a, v, list);
            }
        }
    }

    private static void ClickElement(AwMountedNodeHandle handle, Element element)
    {
        var rect = element.GetBoundingRect();
        Assert.True(rect.Width > 0 && rect.Height > 0, $"Expected clickable element to have positive bounds, got {rect.Width}x{rect.Height}.");
        var center = new Point((float)(rect.X + (rect.Width * 0.5)), (float)(rect.Y + (rect.Height * 0.5)));
        var down = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            pointerId: 1,
            center,
            PointerButtons.Left,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(10));
        var up = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            pointerId: 1,
            center,
            PointerButtons.Left,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(20));
        handle.Window.SendPointer(in down);
        handle.Window.SendPointer(in up);
        handle.Session.PumpFrames(2);
    }

    private static Task WaitUntilAsync(Func<bool> predicate, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (predicate())
            {
                return Task.CompletedTask;
            }

            cancellationToken.ThrowIfCancellationRequested();
            Thread.Sleep(20);
        }

        Assert.True(predicate(), "Timed out waiting for async test condition.");
        return Task.CompletedTask;
    }

    private sealed class IsolatedBackendEnv : IDisposable
    {
        public IsolatedBackendEnv()
        {
            Paths = new TempAppPaths();
            Directory.CreateDirectory(Paths.DataDirectory);
            Directory.CreateDirectory(Paths.CacheDirectory);
            Directory.CreateDirectory(Paths.Home);
        }

        public TempAppPaths Paths { get; }

        public string Root => Paths.Root;

        public async Task ConfigureHostAsync(
            RecordingCodexTransportFactory transportFactory,
            CancellationToken cancellationToken)
        {
            var secrets = new InMemorySecretStore();
            var providerStore = new JsonProviderStore(Paths);
            var providerService = new ModelProviderService(providerStore, secrets);
            var materializer = new ProviderMaterializer(Paths, Paths.Home);
            var cowork = new FakeCoWorkBridge();
            var backendResolver = new AgentBackendResolver(providerService, materializer, cowork: cowork);

            await providerService.SaveAsync(new ModelProviderRecord
            {
                Id = CoWorkProviderIds.OpenAIResponses,
                Name = "CoWork (OpenAI Responses)",
                Protocol = ProviderProtocol.OpenAIResponses,
                BaseUrl = "http://127.0.0.1:50101/v1",
                Enabled = true,
                Models =
                [
                    new ManagedModelSpec { Id = "gpt-5.4-mini", DisplayName = "5.4 mini", Enabled = true },
                    new ManagedModelSpec { Id = "gpt-5.6-sol", DisplayName = "5.6 Sol", Enabled = true },
                ],
            }, newApiKey: null, cancellationToken: cancellationToken);

            await providerService.SaveAsync(new ModelProviderRecord
            {
                Id = "hd2y-sub2api",
                Name = "hd2y-sub2api",
                Protocol = ProviderProtocol.OpenAIResponses,
                BaseUrl = "https://hd2y.example/v1",
                Enabled = true,
                Models =
                [
                    new ManagedModelSpec { Id = "gpt-5.4-mini", DisplayName = "5.4 mini", Enabled = true },
                    new ManagedModelSpec { Id = "gpt-5.6-sol", DisplayName = "5.6 Sol", Enabled = true },
                ],
            }, newApiKey: "sk-hd2y-secret", cancellationToken: cancellationToken);

            AwAppHost.Reset();
            AwAppHost.PlatformBackend = null;
            AwAppHost.ConfigureOverrides = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAppPaths>(Paths));
                services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(secrets));
                services.Replace(ServiceDescriptor.Singleton<IProviderStore>(providerStore));
                services.Replace(ServiceDescriptor.Singleton(providerService));
                services.Replace(ServiceDescriptor.Singleton(materializer));
                services.Replace(ServiceDescriptor.Singleton<ICoWorkProviderBridge>(cowork));
                services.Replace(ServiceDescriptor.Singleton<IAgentBackendResolver>(backendResolver));
                services.Replace(ServiceDescriptor.Singleton<IAwAgentTransportFactory>(transportFactory));
                services.Replace(ServiceDescriptor.Singleton(new UserHome(Paths.Home)));
                services.Replace(ServiceDescriptor.Singleton(new AgentCustomizationService(Paths.Home)));
            };
        }

        public void Dispose() => Paths.Dispose();
    }

    private sealed class FakeCoWorkBridge : ICoWorkProviderBridge
    {
        public bool IsSignedIn => true;

        public Task<CoWorkRuntimeEndpoint?> ResolveRuntimeEndpointAsync(
            ProviderProtocol protocol,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<CoWorkRuntimeEndpoint?>(new CoWorkRuntimeEndpoint("http://127.0.0.1:50101", "octopus-local-cowork-key"));
    }

    private sealed class InMemorySecretStore : ISecretStore
    {
        private readonly Dictionary<(string Service, string Key), string> _map = [];

        public bool IsAvailable => true;

        public Task<string?> GetAsync(string service, string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(_map.GetValueOrDefault((service, key)));

        public Task SetAsync(string service, string key, string secret, CancellationToken cancellationToken = default)
        {
            _map[(service, key)] = secret;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string service, string key, CancellationToken cancellationToken = default)
        {
            _map.Remove((service, key));
            return Task.CompletedTask;
        }
    }

    private sealed class CodexLikeFakeTransport : IAwAgentTransport
    {
        private readonly List<(string ConfigId, string Value)> _configCalls = [];
        private string _currentModel = "gpt-5.4-mini";
        private string _currentEffort = "low";
        private int _startCount;

        public event Action<AcpRuntimeEvent>? EventReceived;

        public bool IsConnected { get; private set; }

        public string? SessionId { get; private set; }

        public int ProtocolVersion => 1;

        public string SourceLabel => "FakeCodexAcp";

        public AcpSessionModeState? Modes => null;

        public AcpSessionModelState? Models => null;

        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => BuildConfigOptions();

        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [];

        public int StartCount => Volatile.Read(ref _startCount);

        public AwAgentTransportStartRequest? LastStartRequest { get; private set; }

        public IReadOnlyList<(string ConfigId, string Value)> ConfigCalls => _configCalls;

        public Task<AcpSessionStartResult> StartAsync(
            AwAgentTransportStartRequest request,
            AcpSessionCallbacks callbacks,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _startCount);
            LastStartRequest = request;
            SessionId = "codex-sess-" + _startCount;
            IsConnected = true;
            // Simulate codex-acp always defaulting to the first catalog entry (gpt-5.4-mini / low) on session/new.
            _currentModel = "gpt-5.4-mini";
            _currentEffort = "low";
            return Task.FromResult(new AcpSessionStartResult
            {
                Kind = "new",
                SessionId = SessionId,
                ConfigOptions = BuildConfigOptions(),
            });
        }

        public Task<AcpPromptResult> PromptAsync(
            string text,
            IReadOnlyList<AcpPromptAttachment>? attachments = null,
            Action? onPromptWritten = null,
            CancellationToken cancellationToken = default)
        {
            onPromptWritten?.Invoke();
            EventReceived?.Invoke(new AcpTextDeltaEvent("message", "ok", "m-1"));
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        }

        public Task CancelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default)
        {
            _currentModel = modelId;
            return Task.CompletedTask;
        }

        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default)
        {
            _configCalls.Add((configId, value));
            if (string.Equals(configId, "model", StringComparison.OrdinalIgnoreCase))
            {
                _currentModel = value;
            }
            else if (string.Equals(configId, "reasoning_effort", StringComparison.OrdinalIgnoreCase))
            {
                _currentEffort = value;
            }

            return Task.CompletedTask;
        }

        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            return ValueTask.CompletedTask;
        }

        private List<AcpSessionConfigOption> BuildConfigOptions() =>
        [
            new AcpSessionConfigOption
            {
                Id = "model",
                Category = "model",
                Name = "Model",
                CurrentValue = _currentModel,
                Options =
                [
                    new AcpConfigSelectOption { Value = "gpt-5.4-mini", Name = "5.4 mini" },
                    new AcpConfigSelectOption { Value = "gpt-5.6-sol", Name = "5.6 Sol" },
                ],
            },
            new AcpSessionConfigOption
            {
                Id = "reasoning_effort",
                Category = "thought_level",
                Name = "Reasoning Effort",
                CurrentValue = _currentEffort,
                Options =
                [
                    new AcpConfigSelectOption { Value = "low", Name = "Low" },
                    new AcpConfigSelectOption { Value = "high", Name = "High" },
                ],
            },
        ];
    }

    private sealed class RecordingCodexTransportFactory : IAwAgentTransportFactory
    {
        private readonly Lock _gate = new();
        private readonly List<AwAgentTransportStartRequest> _startRequests = [];
        private readonly List<(string ConfigId, string Value)> _configCalls = [];
        private readonly List<(string? ProviderKey, string Prompt)> _promptRuns = [];

        public IReadOnlyList<AwAgentTransportStartRequest> StartRequests
        {
            get
            {
                lock (_gate)
                {
                    return [.. _startRequests];
                }
            }
        }

        public IReadOnlyList<(string ConfigId, string Value)> AllConfigCalls
        {
            get
            {
                lock (_gate)
                {
                    return [.. _configCalls];
                }
            }
        }

        public IReadOnlyList<(string? ProviderKey, string Prompt)> PromptRuns
        {
            get
            {
                lock (_gate)
                {
                    return [.. _promptRuns];
                }
            }
        }

        public IAwAgentTransport Create(string agentId) => new RecordingCodexTransport(this);

        private sealed class RecordingCodexTransport(RecordingCodexTransportFactory owner) : IAwAgentTransport
        {
            private string _currentModel = "gpt-5.4-mini";
            private string _currentEffort = "low";
            private string? _providerKey;

            public event Action<AcpRuntimeEvent>? EventReceived;

            public bool IsConnected { get; private set; }

            public string? SessionId { get; private set; }

            public int ProtocolVersion => 1;

            public string SourceLabel => "RecordingCodexAcp";

            public AcpSessionModeState? Modes => null;

            public AcpSessionModelState? Models => null;

            public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => BuildConfigOptions();

            public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [];

            public Task<AcpSessionStartResult> StartAsync(
                AwAgentTransportStartRequest request,
                AcpSessionCallbacks callbacks,
                CancellationToken cancellationToken = default)
            {
                lock (owner._gate)
                {
                    owner._startRequests.Add(request);
                    SessionId = "codex-live-" + owner._startRequests.Count;
                }

                _providerKey = request.AccountEnvironment?.GetValueOrDefault(ProviderMaterializer.ProviderKeyEnvName);
                _currentModel = "gpt-5.4-mini";
                _currentEffort = "low";
                IsConnected = true;

                return Task.FromResult(new AcpSessionStartResult
                {
                    Kind = "new",
                    SessionId = SessionId,
                    ConfigOptions = BuildConfigOptions(),
                });
            }

            public Task<AcpPromptResult> PromptAsync(
                string text,
                IReadOnlyList<AcpPromptAttachment>? attachments = null,
                Action? onPromptWritten = null,
                CancellationToken cancellationToken = default)
            {
                lock (owner._gate)
                {
                    owner._promptRuns.Add((_providerKey, text));
                }

                onPromptWritten?.Invoke();
                EventReceived?.Invoke(new AcpTextDeltaEvent("message", "ok", "m-1"));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            }

            public Task CancelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default)
            {
                _currentModel = modelId;
                return Task.CompletedTask;
            }

            public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default)
            {
                lock (owner._gate)
                {
                    owner._configCalls.Add((configId, value));
                }

                if (string.Equals(configId, "model", StringComparison.OrdinalIgnoreCase))
                {
                    _currentModel = value;
                }
                else if (string.Equals(configId, "reasoning_effort", StringComparison.OrdinalIgnoreCase))
                {
                    _currentEffort = value;
                }

                return Task.CompletedTask;
            }

            public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) =>
                Task.CompletedTask;

            public ValueTask DisposeAsync()
            {
                IsConnected = false;
                return ValueTask.CompletedTask;
            }

            private List<AcpSessionConfigOption> BuildConfigOptions() =>
            [
                new AcpSessionConfigOption
                {
                    Id = "model",
                    Category = "model",
                    Name = "Model",
                    CurrentValue = _currentModel,
                    Options =
                    [
                        new AcpConfigSelectOption { Value = "gpt-5.4-mini", Name = "5.4 mini" },
                        new AcpConfigSelectOption { Value = "gpt-5.6-sol", Name = "5.6 Sol" },
                    ],
                },
                new AcpSessionConfigOption
                {
                    Id = "reasoning_effort",
                    Category = "thought_level",
                    Name = "Reasoning Effort",
                    CurrentValue = _currentEffort,
                    Options =
                    [
                        new AcpConfigSelectOption { Value = "low", Name = "Low" },
                        new AcpConfigSelectOption { Value = "high", Name = "High" },
                    ],
                },
            ];
        }
    }
}
