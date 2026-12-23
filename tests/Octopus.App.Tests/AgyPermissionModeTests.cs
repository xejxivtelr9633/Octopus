using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.Core.Agents;
using Xunit;

namespace Octopus.App.Tests;

public sealed class AgyPermissionModeTests
{
    [Fact]
    public async Task Connected_agy_session_switched_to_bypassPermissions_stays_full_across_default_echo_and_model_switch()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var transport = new EchoingAcpTransport(useConfigOptions: false);
        var state = CreateAgyState(session.Paths.Root);
        await using var controller = new AwAcpSessionController(
            state,
            transport,
            catalog: new AgentCatalog(session.Paths));

        await controller.EnsureStartedAsync(cancellationToken: ct);
        controller.Bridge.FlushPendingEvents();
        Assert.Equal("default", state.Composer.SelectedPermissionId);
        Assert.Equal(PermissionModes.Default, transport.ActiveCallbacks?.GetActivePermissionMode?.Invoke());

        // Switching to Full Access while the adapter is already on "default" must keep UI/callback on full without redundant set_mode.
        await controller.SelectPermissionAsync("bypassPermissions", ct);
        controller.Bridge.FlushPendingEvents();
        Assert.Equal("bypassPermissions", state.Composer.SelectedPermissionId);
        Assert.Equal(PermissionModes.Full, transport.ActiveCallbacks?.GetActivePermissionMode?.Invoke());
        Assert.Empty(transport.SetModeCalls);

        // An incoming modes update reporting "default" (e.g. adapter echo or reconnect) must not revert client-side full.
        transport.EmitModes("default");
        controller.Bridge.FlushPendingEvents();
        Assert.Equal("bypassPermissions", state.Composer.SelectedPermissionId);
        Assert.Equal(PermissionModes.Full, transport.ActiveCallbacks?.GetActivePermissionMode?.Invoke());

        // Switching model triggers modes/models updates reporting "default"; client-side full must still hold.
        await controller.SelectModelAsync("gemini-4-hydrogen-high", ct);
        controller.Bridge.FlushPendingEvents();
        Assert.Equal("gemini-4-hydrogen-high", transport.LastSetModelId);
        Assert.Equal("bypassPermissions", state.Composer.SelectedPermissionId);
        Assert.Equal(PermissionModes.Full, transport.ActiveCallbacks?.GetActivePermissionMode?.Invoke());
    }

    [Fact]
    public async Task Connected_agy_session_switched_from_plan_or_acceptEdits_to_bypassPermissions_moves_adapter_to_default_and_stays_full()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var transport = new EchoingAcpTransport(useConfigOptions: false);
        var state = CreateAgyState(session.Paths.Root);
        await using var controller = new AwAcpSessionController(
            state,
            transport,
            catalog: new AgentCatalog(session.Paths));

        await controller.EnsureStartedAsync(cancellationToken: ct);

        await controller.SelectPermissionAsync("plan", ct);
        controller.Bridge.FlushPendingEvents();
        Assert.Equal("plan", state.Composer.SelectedPermissionId);
        Assert.Equal(["plan"], transport.SetModeCalls);

        // Switching from plan -> bypassPermissions must move adapter out of plan to "default",
        // while ignoring the adapter's echoed "default" update.
        await controller.SelectPermissionAsync("bypassPermissions", ct);
        controller.Bridge.FlushPendingEvents();
        Assert.Equal(["plan", "default"], transport.SetModeCalls);
        Assert.Equal("bypassPermissions", state.Composer.SelectedPermissionId);
        Assert.Equal(PermissionModes.Full, transport.ActiveCallbacks?.GetActivePermissionMode?.Invoke());

        // Same when moving from acceptEdits -> bypassPermissions.
        await controller.SelectPermissionAsync("acceptEdits", ct);
        controller.Bridge.FlushPendingEvents();
        Assert.Equal("acceptEdits", state.Composer.SelectedPermissionId);

        await controller.SelectPermissionAsync("bypassPermissions", ct);
        controller.Bridge.FlushPendingEvents();
        Assert.Equal(["plan", "default", "accept-edits", "default"], transport.SetModeCalls);
        Assert.Equal("bypassPermissions", state.Composer.SelectedPermissionId);
        Assert.Equal(PermissionModes.Full, transport.ActiveCallbacks?.GetActivePermissionMode?.Invoke());
    }

    [Fact]
    public async Task Connected_agy_session_with_permission_config_option_stays_full_across_echo_and_config_updates()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var transport = new EchoingAcpTransport(useConfigOptions: true);
        var state = CreateAgyState(session.Paths.Root);
        await using var controller = new AwAcpSessionController(
            state,
            transport,
            catalog: new AgentCatalog(session.Paths));

        await controller.EnsureStartedAsync(cancellationToken: ct);
        controller.Bridge.FlushPendingEvents();
        Assert.Equal("permission", controller.Bridge.PermissionConfigId);
        Assert.Equal("default", state.Composer.SelectedPermissionId);

        await controller.SelectPermissionAsync("plan", ct);
        controller.Bridge.FlushPendingEvents();
        Assert.Equal("plan", state.Composer.SelectedPermissionId);
        Assert.Equal([("permission", "plan")], transport.SetConfigOptionCalls);

        // Switching from plan -> bypassPermissions forwards "default" to clear plan mode,
        // and the echoed configOptions update with "default" must not overwrite bypassPermissions.
        await controller.SelectPermissionAsync("bypassPermissions", ct);
        controller.Bridge.FlushPendingEvents();
        Assert.Equal([("permission", "plan"), ("permission", "default")], transport.SetConfigOptionCalls);
        Assert.Equal("bypassPermissions", state.Composer.SelectedPermissionId);
        Assert.Equal(PermissionModes.Full, transport.ActiveCallbacks?.GetActivePermissionMode?.Invoke());

        // Subsequent configOptions update (e.g. model/effort change reporting permission="default") must not revert full.
        transport.EmitConfigOptions("default");
        controller.Bridge.FlushPendingEvents();
        Assert.Equal("bypassPermissions", state.Composer.SelectedPermissionId);
        Assert.Equal(PermissionModes.Full, transport.ActiveCallbacks?.GetActivePermissionMode?.Invoke());

        await controller.SelectModelAsync("gemini-4-hydrogen-high", ct);
        controller.Bridge.FlushPendingEvents();
        Assert.Equal("bypassPermissions", state.Composer.SelectedPermissionId);
        Assert.Equal(PermissionModes.Full, transport.ActiveCallbacks?.GetActivePermissionMode?.Invoke());
    }

    [Fact]
    public async Task Starting_or_restoring_agy_session_with_full_preserves_bypassPermissions()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        // Case A: composer and configured initial permission already restored to full before connect.
        {
            var transport = new EchoingAcpTransport(useConfigOptions: false, initialMode: "default");
            var state = CreateAgyState(session.Paths.Root);
            state.Composer.SelectPermission("bypassPermissions");
            await using var controller = new AwAcpSessionController(
                state,
                transport,
                catalog: new AgentCatalog(session.Paths))
            {
                ConfiguredInitialPermissionId = PermissionModes.Full,
            };

            await controller.EnsureStartedAsync(cancellationToken: ct);
            controller.Bridge.FlushPendingEvents();
            Assert.Equal(PermissionModes.Full, transport.LastStartRequest?.PermissionMode);
            Assert.Equal("bypassPermissions", state.Composer.SelectedPermissionId);
            Assert.Equal(PermissionModes.Full, transport.ActiveCallbacks?.GetActivePermissionMode?.Invoke());
            Assert.Empty(transport.SetModeCalls);

            transport.EmitModes("default");
            controller.Bridge.FlushPendingEvents();
            Assert.Equal("bypassPermissions", state.Composer.SelectedPermissionId);
            Assert.Equal(PermissionModes.Full, transport.ActiveCallbacks?.GetActivePermissionMode?.Invoke());
        }

        // Case B: persisted ConfiguredInitialPermissionId = full while composer starts on default and adapter boots in plan.
        {
            var transport = new EchoingAcpTransport(useConfigOptions: false, initialMode: "plan");
            var state = CreateAgyState(session.Paths.Root);
            await using var controller = new AwAcpSessionController(
                state,
                transport,
                catalog: new AgentCatalog(session.Paths))
            {
                ConfiguredInitialPermissionId = PermissionModes.Full,
            };

            await controller.EnsureStartedAsync(cancellationToken: ct);
            controller.Bridge.FlushPendingEvents();
            Assert.Equal(PermissionModes.Full, transport.LastStartRequest?.PermissionMode);
            Assert.Equal(["default"], transport.SetModeCalls);
            Assert.Equal("bypassPermissions", state.Composer.SelectedPermissionId);
            Assert.Equal(PermissionModes.Full, transport.ActiveCallbacks?.GetActivePermissionMode?.Invoke());
        }
    }

    [Fact]
    public async Task Explicit_switch_from_bypassPermissions_to_plan_acceptEdits_auto_or_default_updates_normally()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var transport = new EchoingAcpTransport(useConfigOptions: false);
        var state = CreateAgyState(session.Paths.Root);
        await using var controller = new AwAcpSessionController(
            state,
            transport,
            catalog: new AgentCatalog(session.Paths));

        await controller.EnsureStartedAsync(cancellationToken: ct);
        await controller.SelectPermissionAsync("bypassPermissions", ct);
        controller.Bridge.FlushPendingEvents();
        Assert.Equal("bypassPermissions", state.Composer.SelectedPermissionId);

        await controller.SelectPermissionAsync("plan", ct);
        controller.Bridge.FlushPendingEvents();
        Assert.Equal("plan", state.Composer.SelectedPermissionId);
        Assert.Equal(PermissionModes.Plan, transport.ActiveCallbacks?.GetActivePermissionMode?.Invoke());
        Assert.Equal("plan", transport.Modes?.CurrentModeId);

        await controller.SelectPermissionAsync("bypassPermissions", ct);
        await controller.SelectPermissionAsync("acceptEdits", ct);
        controller.Bridge.FlushPendingEvents();
        Assert.Equal("acceptEdits", state.Composer.SelectedPermissionId);
        Assert.Equal(PermissionModes.AcceptEdits, transport.ActiveCallbacks?.GetActivePermissionMode?.Invoke());
        Assert.Equal("accept-edits", transport.Modes?.CurrentModeId);

        await controller.SelectPermissionAsync("bypassPermissions", ct);
        await controller.SelectPermissionAsync("auto", ct);
        controller.Bridge.FlushPendingEvents();
        Assert.Equal("auto", state.Composer.SelectedPermissionId);
        Assert.Equal(PermissionModes.Auto, transport.ActiveCallbacks?.GetActivePermissionMode?.Invoke());
        Assert.Equal("auto", transport.Modes?.CurrentModeId);

        await controller.SelectPermissionAsync("bypassPermissions", ct);
        await controller.SelectPermissionAsync("default", ct);
        controller.Bridge.FlushPendingEvents();
        Assert.Equal("default", state.Composer.SelectedPermissionId);
        Assert.Equal(PermissionModes.Default, transport.ActiveCallbacks?.GetActivePermissionMode?.Invoke());
        Assert.Equal("default", transport.Modes?.CurrentModeId);
    }

    [Fact]
    public async Task Client_side_dontAsk_survives_default_echo_and_moves_adapter_off_plan()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var transport = new EchoingAcpTransport(useConfigOptions: false);
        var state = CreateAgyState(session.Paths.Root);
        await using var controller = new AwAcpSessionController(
            state,
            transport,
            catalog: new AgentCatalog(session.Paths));

        await controller.EnsureStartedAsync(cancellationToken: ct);
        await controller.SelectPermissionAsync("plan", ct);
        controller.Bridge.FlushPendingEvents();

        await controller.SelectPermissionAsync("dontAsk", ct);
        controller.Bridge.FlushPendingEvents();
        Assert.Equal(["plan", "default"], transport.SetModeCalls);
        Assert.Equal("dontAsk", state.Composer.SelectedPermissionId);
        Assert.Equal(PermissionModes.DontAsk, transport.ActiveCallbacks?.GetActivePermissionMode?.Invoke());

        transport.EmitModes("default");
        controller.Bridge.FlushPendingEvents();
        Assert.Equal("dontAsk", state.Composer.SelectedPermissionId);
        Assert.Equal(PermissionModes.DontAsk, transport.ActiveCallbacks?.GetActivePermissionMode?.Invoke());

        await controller.SelectPermissionAsync("default", ct);
        controller.Bridge.FlushPendingEvents();
        Assert.Equal("default", state.Composer.SelectedPermissionId);
        Assert.Equal(PermissionModes.Default, transport.ActiveCallbacks?.GetActivePermissionMode?.Invoke());
    }

    [Fact]
    public async Task Composer_direct_selection_of_bypassPermissions_stays_full_on_connected_agy_session()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var transport = new EchoingAcpTransport(useConfigOptions: false, initialMode: "plan");
        var state = CreateAgyState(session.Paths.Root);
        await using var controller = new AwAcpSessionController(
            state,
            transport,
            catalog: new AgentCatalog(session.Paths));

        await controller.EnsureStartedAsync(cancellationToken: ct);
        controller.Bridge.FlushPendingEvents();
        Assert.Equal("plan", state.Composer.SelectedPermissionId);

        // Simulate user clicking Full Access in the composer slider.
        state.Composer.SelectPermission("bypassPermissions");
        WaitUntil(() => transport.SetModeCalls.Contains("default", StringComparer.Ordinal), TimeSpan.FromSeconds(2));
        controller.Bridge.FlushPendingEvents();

        Assert.Equal("bypassPermissions", state.Composer.SelectedPermissionId);
        Assert.Equal(PermissionModes.Full, transport.ActiveCallbacks?.GetActivePermissionMode?.Invoke());
        Assert.Equal(PermissionModes.Full, controller.ConfiguredInitialPermissionId);
    }

    [Fact]
    public async Task Native_full_agent_still_updates_when_adapter_reports_default()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var transport = new EchoingAcpTransport(
            useConfigOptions: false,
            availableModes:
            [
                new AcpSessionMode { Id = "default", Name = "Default" },
                new AcpSessionMode { Id = "acceptEdits", Name = "Accept Edits" },
                new AcpSessionMode { Id = "plan", Name = "Plan" },
                new AcpSessionMode { Id = "auto", Name = "Auto" },
                new AcpSessionMode { Id = "bypassPermissions", Name = "Full Access" },
            ]);
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            WorkingDirectory = session.Paths.Root,
        };
        await using var controller = new AwAcpSessionController(
            state,
            transport,
            catalog: new AgentCatalog(session.Paths));

        await controller.EnsureStartedAsync(cancellationToken: ct);
        await controller.SelectPermissionAsync("bypassPermissions", ct);
        controller.Bridge.FlushPendingEvents();
        Assert.Equal("bypassPermissions", state.Composer.SelectedPermissionId);

        // Claude maps "full" -> "bypassPermissions" natively, so an adapter-reported "default" should still update UI.
        transport.EmitModes("default");
        controller.Bridge.FlushPendingEvents();
        Assert.Equal("default", state.Composer.SelectedPermissionId);
        Assert.Equal(PermissionModes.Default, transport.ActiveCallbacks?.GetActivePermissionMode?.Invoke());
    }

    private static AwAgentGuiTabState CreateAgyState(string workingDirectory) => new()
    {
        AgentId = "agy",
        AgentName = "Antigravity CLI",
        WorkingDirectory = workingDirectory,
    };

    private static void WaitUntil(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (!predicate() && Environment.TickCount64 < deadline)
        {
            Thread.Sleep(10);
        }

        Assert.True(predicate(), "Timed out waiting for expected transport call.");
    }

    private sealed class EchoingAcpTransport(
        bool useConfigOptions,
        string initialMode = "default",
        IReadOnlyList<AcpSessionMode>? availableModes = null) : IAwAgentTransport
    {
        private readonly IReadOnlyList<AcpSessionMode> _availableModes = availableModes ??
        [
            new AcpSessionMode { Id = "default", Name = "Default" },
            new AcpSessionMode { Id = "accept-edits", Name = "Accept Edits" },
            new AcpSessionMode { Id = "auto", Name = "Auto" },
            new AcpSessionMode { Id = "plan", Name = "Plan" },
        ];

        private string _currentMode = initialMode;
        private List<AcpSessionConfigOption> _configOptions = [];

        public event Action<AcpRuntimeEvent>? EventReceived;

        public bool IsConnected { get; private set; }

        public bool IsDisposed { get; private set; }

        public string? SessionId { get; private set; }

        public int ProtocolVersion => AcpProtocolConstants.DefaultPreferredProtocolVersion;

        public string SourceLabel => "agy-acp-fake";

        public AcpSessionModeState? Modes { get; private set; }

        public AcpSessionModelState? Models { get; private set; }

        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => _configOptions;

        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [];

        public AcpInitializeResult? Initialized => null;

        public AcpSessionCallbacks? ActiveCallbacks { get; private set; }

        public AwAgentTransportStartRequest? LastStartRequest { get; private set; }

        public string? LastSetModelId { get; private set; }

        public List<string> SetModeCalls { get; } = [];

        public List<(string ConfigId, string Value)> SetConfigOptionCalls { get; } = [];

        public Task<AcpSessionStartResult> StartAsync(
            AwAgentTransportStartRequest request,
            AcpSessionCallbacks callbacks,
            CancellationToken cancellationToken = default)
        {
            ActiveCallbacks = callbacks;
            LastStartRequest = request;
            SessionId = request.ResumeSessionId ?? "agy-fake-sess";
            IsConnected = true;

            Models = new AcpSessionModelState
            {
                CurrentModelId = request.InitialModelId ?? "gemini-4-neon-high",
                AvailableModels =
                [
                    new AcpModelInfo { ModelId = "gemini-4-neon-high", Name = "Gemini 4 Neon (High)" },
                    new AcpModelInfo { ModelId = "gemini-4-hydrogen-high", Name = "Gemini 4 Hydrogen (High)" },
                ],
            };

            if (useConfigOptions)
            {
                Modes = null;
                _configOptions = BuildConfigOptions(_currentMode);
            }
            else
            {
                Modes = BuildModeState(_currentMode);
                _configOptions = [];
            }

            var started = new AcpSessionStartResult
            {
                Kind = "new",
                SessionId = SessionId,
                Modes = Modes,
                Models = Models,
                ConfigOptions = _configOptions,
            };

            // Emit an immediate connect-time update matching real agy adapter behavior.
            if (useConfigOptions)
            {
                EmitConfigOptions(_currentMode);
            }
            else
            {
                EmitModes(_currentMode);
            }

            return Task.FromResult(started);
        }

        public void EmitModes(string modeId)
        {
            _currentMode = modeId;
            Modes = BuildModeState(modeId);
            EventReceived?.Invoke(new AcpModesUpdatedEvent(Modes));
        }

        public void EmitConfigOptions(string permissionValue)
        {
            _currentMode = permissionValue;
            _configOptions = BuildConfigOptions(permissionValue);
            EventReceived?.Invoke(new AcpConfigOptionsUpdatedEvent(_configOptions));
        }

        public Task<AcpPromptResult> PromptAsync(
            string text,
            IReadOnlyList<AcpPromptAttachment>? attachments = null,
            Action? onPromptWritten = null,
            CancellationToken cancellationToken = default)
        {
            onPromptWritten?.Invoke();
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        }

        public Task CancelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default)
        {
            SetModeCalls.Add(modeId);
            EmitModes(modeId);
            return Task.CompletedTask;
        }

        public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default)
        {
            LastSetModelId = modelId;
            Models = new AcpSessionModelState
            {
                CurrentModelId = modelId,
                AvailableModels = Models?.AvailableModels ?? [],
            };
            EventReceived?.Invoke(new AcpModelsUpdatedEvent(Models));

            if (useConfigOptions)
            {
                EmitConfigOptions(_currentMode);
            }
            else
            {
                EmitModes(_currentMode);
            }

            return Task.CompletedTask;
        }

        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default)
        {
            SetConfigOptionCalls.Add((configId, value));
            if (string.Equals(configId, "permission", StringComparison.OrdinalIgnoreCase))
            {
                EmitConfigOptions(value);
            }

            return Task.CompletedTask;
        }

        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            IsDisposed = true;
            return ValueTask.CompletedTask;
        }

        private AcpSessionModeState BuildModeState(string modeId) => new()
        {
            CurrentModeId = modeId,
            AvailableModes = [.. _availableModes],
        };

        private List<AcpSessionConfigOption> BuildConfigOptions(string permissionValue) =>
        [
            new AcpSessionConfigOption
            {
                Id = "permission",
                Name = "Permission",
                Category = "_permission",
                Type = "select",
                CurrentValue = permissionValue,
                Options =
                [
                    .. _availableModes.Select(static m => new AcpConfigSelectOption
                    {
                        Value = m.Id,
                        Name = m.Name,
                    }),
                ],
            },
        ];
    }
}
