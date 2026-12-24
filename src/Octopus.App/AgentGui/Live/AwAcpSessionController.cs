using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Acp.Transport;
using Octopus.Agents;
using Octopus.Agents.Mcp;
using Octopus.Agents.Sessions;
using Octopus.App.Activity;
using Octopus.App.Bots;
using Octopus.App.Collab;
using Octopus.App.Common;
using Octopus.App.Common.Icons;
using Octopus.App.Localization;
using Octopus.App.Platform;
using Octopus.App.Plugins.Live;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Settings;
using Octopus.Core.Usage;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Skills;
using Octopus.Runtime;
using Octopus.Storage;
using StreamMark.AwAUI.Extensions;

namespace Octopus.App.AgentGui.Live;

/// <summary>
/// Live ACP &amp; CLI conversation session controller for <c>Octopus.App</c>.
/// Bridges <see cref="IAwAgentTransport"/>, <see cref="IAgentCatalog"/>, <see cref="AgentCustomizationService"/>,
/// <see cref="CustomAgentPromptTracker"/>, and <see cref="AwCollabBridge"/> into <see cref="AwAgentGuiTabState"/>
/// via <see cref="AwAgentTurnBridge"/>.
/// </summary>
public sealed partial class AwAcpSessionController : ICollabSessionBridge, IAsyncDisposable
{
    private readonly IAwAgentTransportFactory _transportFactory;
    private readonly IAgentCatalog? _catalog;
    private readonly AgentCustomizationService? _customizations;
    private readonly ISettingsStore? _settings;
    private readonly AwCollabBridge? _collabBridge;
    private readonly AwUiDispatcher? _dispatcher;
    private readonly IItemActivityService? _activityService;
    private readonly TimeProvider _timeProvider;
    private readonly CustomAgentPromptTracker _customAgentPrompt = new();
    private readonly object _turnGate = new();
    private readonly object _connectGate = new();
    private readonly object _modelSyncGate = new();
    private readonly SemaphoreSlim _idleGate = new(1, 1);
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly Dictionary<string, DiscoveredCustomization> _discoveredCustomAgents = new(StringComparer.OrdinalIgnoreCase);

    private IAwAgentTransport? _transport;
    private Action<AcpRuntimeEvent>? _transportEventHandler;
    private Task<AcpSessionStartResult>? _connectTask;
    private AcpSessionStartResult? _lastStartResult;
    private CancellationTokenSource? _activeTurnCts;
    private long _activeTurnEpoch;
    private long _lastActivityUtcTicks;
    private bool _isIdleSuspended;
    private bool _keepAlivePinned;
    private bool _manualCancelRequested;
    private bool _suppressPauseQueueOnCancel;
    private long _suppressPauseQueueForEpoch;
    private bool _syncingComposerFromController;
    private IReadOnlyList<string>? _customAgentLocationsOverride;
    private string? _pendingEditedContextPreamble;
    private string? _pendingHandoffContext;
    private AwSessionTaskMemory? _taskMemory;
    private object? _memoryReminder;
    private string? _pendingInitialPrompt;
    private string? _confirmedTransportModelId;
    private string? _pendingModelId;
    private Task? _inFlightModelSwitchTask;
    private Task? _inFlightAgentSwitchTask;
    private bool _reconnectingForCustomModel;
    private int _initialPromptDispatchInFlight;
    private int _queueDraining;
    private int _historyLoadDepth;
    private volatile bool _sessionStartedWithPromptSuggestions;
    private bool _disposed;

    public AwAcpSessionController(
        AwAgentGuiTabState state,
        IAwAgentTransport transport,
        IAgentCatalog? catalog = null,
        AgentCustomizationService? customizations = null,
        ISettingsStore? settings = null,
        AwCollabBridge? collabBridge = null,
        AwUiDispatcher? dispatcher = null,
        MarkdownServices? markdownServices = null,
        TimeProvider? timeProvider = null,
        string? itemId = null,
        IItemActivityService? activityService = null,
        BotScheduleMcpServer? botScheduleMcp = null,
        Func<IReadOnlyList<AcpMcpServerConfig>>? extraMcpServersProvider = null)
        : this(
            state,
            new SingleTransportFactory(transport ?? throw new ArgumentNullException(nameof(transport))),
            catalog,
            customizations,
            settings,
            collabBridge,
            dispatcher,
            markdownServices,
            timeProvider,
            itemId,
            activityService,
            botScheduleMcp,
            extraMcpServersProvider)
    {
    }

    public AwAcpSessionController(
        AwAgentGuiTabState state,
        IAwAgentTransportFactory transportFactory,
        IAgentCatalog? catalog = null,
        AgentCustomizationService? customizations = null,
        ISettingsStore? settings = null,
        AwCollabBridge? collabBridge = null,
        AwUiDispatcher? dispatcher = null,
        MarkdownServices? markdownServices = null,
        TimeProvider? timeProvider = null,
        string? itemId = null,
        IItemActivityService? activityService = null,
        BotScheduleMcpServer? botScheduleMcp = null,
        Func<IReadOnlyList<AcpMcpServerConfig>>? extraMcpServersProvider = null)
    {
        State = state ?? throw new ArgumentNullException(nameof(state));
        _transportFactory = transportFactory ?? throw new ArgumentNullException(nameof(transportFactory));
        _catalog = catalog;
        _customizations = customizations;
        _settings = settings;
        _collabBridge = collabBridge;
        _dispatcher = dispatcher;
        _activityService = activityService;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _lastActivityUtcTicks = _timeProvider.GetUtcNow().UtcTicks;
        BotScheduleMcp = botScheduleMcp;
        ExtraMcpServersProvider = extraMcpServersProvider;
        ItemId = string.IsNullOrWhiteSpace(itemId) ? "aw-agent-" + Guid.NewGuid().ToString("N")[..8] : itemId;
        Bridge = new AwAgentTurnBridge(State, dispatcher, markdownServices, _timeProvider);
        Bridge.OnPlanCleared = () =>
        {
            if (_taskMemory is { } memory) _taskMemory = memory with { Tasks = [] };
        };
        Bridge.OnContextCompacted = () => Volatile.Write(ref _memoryReminder, new object());
        Bridge.SetAgentDefinition(_catalog?.Find(State.AgentId));
        Bridge.IsModelPinned = (engineId, modelId) =>
            _settings?.Current.Agents.IsModelPinned(engineId, modelId) == true;
        Bridge.EvaluateToolMiddlewareBeforeAsync = (toolCall, ct) =>
            PluginHost is { ToolMiddleware.HasMiddlewares: true } host
                ? host.ToolMiddleware.EvaluateBeforeAsync(
                    ItemId,
                    State.AgentId,
                    State.WorkingDirectory,
                    toolCall.Name ?? toolCall.Title,
                    toolCall.Kind,
                    toolCall.RawInput?.GetRawText(),
                    ct)
                : Task.FromResult(AwPluginToolVerdict.None);
        Bridge.OnToolMiddlewareAfter = (toolName, toolKind, succeeded, durationMs, outputSummary) =>
        {
            if (PluginHost is { ToolMiddleware.HasMiddlewares: true } host)
            {
                _ = host.ToolMiddleware.NotifyAfterAsync(
                    ItemId,
                    State.AgentId,
                    State.WorkingDirectory,
                    toolName,
                    toolKind,
                    succeeded,
                    durationMs,
                    outputSummary);
            }
        };
        Bridge.TitleUpdated += HandleBridgeTitleUpdated;
        Bridge.OnPlanRevisionFeedback = HandlePlanRevisionFeedback;
        Bridge.OnActivityChanged = activity =>
        {
            RecordActivity();
            _activityService?.ReportStatus(ItemId, activity);
        };
        if (_activityService is not null)
        {
            Bridge.OnTurnCancelledActivity = () =>
            {
                RecordActivity();
                _activityService.ReportCancelled(ItemId);
            };
        }

        SyncSettingsToComposer();
        _settings?.Changed += HandleSettingsChanged;

        State.Composer.PropertyChanged += HandleComposerPropertyChanged;
    }

    public AwAgentGuiTabState State { get; }

    public AwAgentTurnBridge Bridge { get; }

    public AwPluginRuntimeHost? PluginHost { get; init; }

    public string? ProjectId { get; init; }

    /// <summary>Usage budget circuit breaker consulted before every turn; null leaves turns ungated.</summary>
    public IUsageBudgetGuard? BudgetGuard { get; init; }

    public string ItemId { get; }

    public string AgentId => State.AgentId;

    public string DisplayTitle => string.IsNullOrWhiteSpace(State.AgentName) ? State.AgentId : State.AgentName;

    public string WorkingDirectory => State.WorkingDirectory;

    public bool IsBusy => State.IsBusy || Bridge.IsTurnActive;

    public bool IsConnected => _transport?.IsConnected ?? false;

    public string? CurrentStatusDetail => State.StatusText;

    public string? SessionId => _transport?.SessionId;

    public string? ActiveModelId => State.Composer.SelectedModelId;

    public long? CurrentSessionGeneration => Bridge.SessionGeneration;

    public bool TracksActiveTurn => true;

    public bool HasActiveTurn => Bridge.IsTurnActive;

    /// <summary>Wall-clock UTC timestamp of the last user/session activity used by <see cref="AwAcpIdleReaper"/> (#431).</summary>
    public DateTimeOffset LastActivityAt => new(Interlocked.Read(ref _lastActivityUtcTicks), TimeSpan.Zero);

    /// <summary>True after the background ACP transport was automatically disconnected due to inactivity while preserving session history (#431).</summary>
    public bool IsIdleSuspended => Volatile.Read(ref _isIdleSuspended);

    /// <summary>When true, prevents automatic idle suspension for this session (#431).</summary>
    public bool KeepAlivePinned
    {
        get => Volatile.Read(ref _keepAlivePinned);
        set => Volatile.Write(ref _keepAlivePinned, value);
    }

    /// <summary>Records wall-clock activity to reset the idle disconnect countdown (#431).</summary>
    public void RecordActivity() =>
        Interlocked.Exchange(ref _lastActivityUtcTicks, _timeProvider.GetUtcNow().UtcTicks);

    /// <summary>
    /// Returns true when the session is connected, idle, and safe to suspend without interrupting active turns,
    /// queued prompts, pending approvals/elicitations, or running background activities (#431).
    /// </summary>
    public bool CanSuspendForIdle()
    {
        if (_disposed || !IsConnected || IsIdleSuspended || KeepAlivePinned)
        {
            return false;
        }

        if (IsBusy || Bridge.IsTurnActive)
        {
            return false;
        }

        if (HasRunningActivityOrQueuedPrompts())
        {
            return false;
        }

        if (Bridge.HasPendingApprovals)
        {
            return false;
        }

        lock (_connectGate)
        {
            if (_connectTask is { IsCompleted: false })
            {
                return false;
            }
        }

        return true;
    }

    private bool HasRunningActivityOrQueuedPrompts()
    {
        try
        {
            if (State.QueuedPrompts.HasQueuedPrompts)
            {
                return true;
            }

            var tray = State.ActivityTray;
            if (!tray.HasAny)
            {
                return false;
            }

            return tray.HasRunning;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException or NullReferenceException)
        {
            // Concurrent UI mutation means this session is actively changing; conservatively defer idle suspension.
            return true;
        }
    }

    /// <summary>
    /// Suspends the underlying ACP child process when this session has been idle for at least <paramref name="idleThreshold"/>.
    /// Preserves <see cref="ConfiguredResumeSessionId"/> and all local timeline history without calling <c>session/delete</c> (#431).
    /// </summary>
    public async Task<bool> TrySuspendForIdleAsync(TimeSpan idleThreshold, CancellationToken cancellationToken = default)
    {
        if (_disposed || idleThreshold <= TimeSpan.Zero || !CanSuspendForIdle())
        {
            return false;
        }

        var elapsed = _timeProvider.GetUtcNow() - LastActivityAt;
        if (elapsed < idleThreshold)
        {
            return false;
        }

        var suspended = false;
        await _idleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed || !CanSuspendForIdle())
            {
                return false;
            }

            if (_timeProvider.GetUtcNow() - LastActivityAt < idleThreshold)
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(SessionId))
            {
                ConfiguredResumeSessionId = SessionId;
            }

            await DisposeTransportAsync().ConfigureAwait(false);
            lock (_connectGate)
            {
                _lastStartResult = null;
            }

            Volatile.Write(ref _isIdleSuspended, true);
            suspended = true;
        }
        finally
        {
            _idleGate.Release();
        }

        if (suspended)
        {
            PostOnUi(() =>
            {
                if (_disposed)
                {
                    return;
                }

                State.IsBusy = false;
                State.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusIdleSuspended);
                _activityService?.ReportStatus(ItemId, ItemActivity.Idle);
            });
        }

        return suspended;
    }

    /// <summary>
    /// Optional async hook invoked before resuming or starting a transport so a conflicting idle headless
    /// conversation for the same item or <c>acpSessionId</c> is closed and awaited first (#470).
    /// </summary>
    public Func<string, string?, CancellationToken, Task<SessionHandoffResult>>? ReleaseConflictingHostSessionAsync { get; set; }

    internal bool HasLiveTransportForSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || _disposed)
        {
            return false;
        }

        bool hasConnecting;
        lock (_connectGate)
        {
            hasConnecting = _connectTask is { IsCompleted: false };
        }

        var transport = _transport;
        if (transport is null && !hasConnecting)
        {
            return false;
        }

        return string.Equals(SessionId, sessionId, StringComparison.Ordinal)
            || string.Equals(ConfiguredResumeSessionId, sessionId, StringComparison.Ordinal);
    }

    internal bool IsBusyForHandoff()
    {
        if (_disposed)
        {
            return false;
        }

        if (IsBusy || Bridge.IsTurnActive)
        {
            return true;
        }

        if (HasRunningActivityOrQueuedPrompts())
        {
            return true;
        }

        if (Bridge.HasPendingApprovals)
        {
            return true;
        }

        lock (_connectGate)
        {
            if (_connectTask is { IsCompleted: false })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Releases the underlying ACP transport when this desktop session is idle so a remote host conversation can
    /// resume the same session id without writer-lock conflicts. Preserves timeline history and
    /// <see cref="ConfiguredResumeSessionId"/>. Returns <see cref="SessionHandoffResult.Busy"/> without interrupting
    /// active turns, queued prompts, pending approvals, or in-flight connects (#470).
    /// </summary>
    public async Task<SessionHandoffResult> TryReleaseTransportForHandoffAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return SessionHandoffResult.NotHeld;
        }

        if (IsBusyForHandoff())
        {
            return SessionHandoffResult.Busy;
        }

        if (_transport is null)
        {
            return SessionHandoffResult.NotHeld;
        }

        await _idleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return SessionHandoffResult.NotHeld;
            }

            if (IsBusyForHandoff())
            {
                return SessionHandoffResult.Busy;
            }

            if (_transport is null)
            {
                return SessionHandoffResult.NotHeld;
            }

            if (!string.IsNullOrWhiteSpace(SessionId))
            {
                ConfiguredResumeSessionId = SessionId;
            }

            await DisposeTransportAsync().ConfigureAwait(false);
            lock (_connectGate)
            {
                _lastStartResult = null;
            }

            Volatile.Write(ref _isIdleSuspended, true);
        }
        finally
        {
            _idleGate.Release();
        }

        PostOnUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            State.IsBusy = false;
            State.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusRemoteHandoff);
            _activityService?.ReportStatus(ItemId, ItemActivity.Idle);
        });

        return SessionHandoffResult.Released;
    }

    /// <summary>
    /// Wakes a hibernated ACP session by reconnecting with its preserved <see cref="ConfiguredResumeSessionId"/>
    /// while keeping the existing timeline intact without duplicate messages (#431).
    /// </summary>
    public async Task<AcpSessionStartResult?> ResumeFromIdleAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return null;
        }

        RecordActivity();
        await _idleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return null;
            }

            if (!IsIdleSuspended && IsConnected)
            {
                lock (_connectGate)
                {
                    return _lastStartResult;
                }
            }

            if (ReleaseConflictingHostSessionAsync is { } releaseConflict)
            {
                var handoff = await releaseConflict(ItemId, ConfiguredResumeSessionId ?? SessionId, cancellationToken)
                    .ConfigureAwait(false);
                if (handoff == SessionHandoffResult.Busy)
                {
                    PostOnUi(() =>
                    {
                        if (!_disposed)
                        {
                            State.ErrorBanner = AppLangResources.Get(AppLangResourceKind.AgentGuiErrorRemoteActive);
                            State.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusRemoteHandoff);
                        }
                    });
                    return null;
                }
            }

            Volatile.Write(ref _isIdleSuspended, false);
        }
        finally
        {
            _idleGate.Release();
        }

        PostOnUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            State.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusResuming);
        });

        return await EnsureStartedAsync(
            ConfiguredResumeSessionId,
            cancellationToken,
            preserveExistingTimeline: HasExistingTimelineMessages()).ConfigureAwait(false);
    }

    private bool HasExistingTimelineMessages()
    {
        try
        {
            return State.Messages.Count > 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException)
        {
            return true;
        }
    }

    /// <summary>Custom agents discovered from the configured agent file locations.</summary>
    public IReadOnlyList<DiscoveredCustomization> DiscoveredCustomAgents =>
        _discoveredCustomAgents.Values.ToList();

    /// <summary>Persisted ACP session id to resume on initial connect or reconnect.</summary>
    public string? ConfiguredResumeSessionId { get; set; }

    /// <summary>Unified backend reference configured for the next connection attempt (e.g. <c>provider:&lt;id&gt;</c> or <c>account:default</c>).</summary>
    public string? ConfiguredBackendRef { get; set; }

    /// <summary>Unified backend reference actually materialized for the currently connected transport.</summary>
    public string? LaunchedBackendRef { get; private set; }

    /// <summary>Optional account-isolation environment variables forwarded to <see cref="AcpLaunchResolver"/>.</summary>
    public IReadOnlyDictionary<string, string>? AccountEnvironment { get; set; }

    /// <summary>Optional host environment variables to unset for account isolation.</summary>
    public IReadOnlyList<string>? UnsetEnvironment { get; set; }

    /// <summary>Optional host environment variables to force-unset even if inherited or configured (e.g. default subscription account opt-out).</summary>
    public IReadOnlyList<string>? ForceUnsetEnvironment { get; set; }

    /// <summary>Optional managed provider model id prefix (e.g. <c>octopus/</c> for OpenCode/Pi/MiniMax).</summary>
    public string? ModelPrefix { get; set; }

    /// <summary>Optional managed provider extra CLI arguments forwarded to <see cref="AcpLaunchResolver"/>.</summary>
    public IReadOnlyList<string>? BackendExtraArgs { get; set; }

    /// <summary>Optional explicit initial model id from launch options or agent profile to enforce after <c>session/new</c>.</summary>
    public string? ConfiguredInitialModelId { get; set; }

    /// <summary>Optional explicit initial effort id from launch options or agent profile to enforce after <c>session/new</c>.</summary>
    public string? ConfiguredInitialEffortId { get; set; }

    /// <summary>Optional explicit initial fast mode preference to enforce after <c>session/new</c>.</summary>
    public bool? ConfiguredInitialFastMode { get; set; }

    /// <summary>Optional explicit initial permission mode from launch options to enforce after <c>session/new</c>.</summary>
    public string? ConfiguredInitialPermissionId { get; set; }

    /// <summary>
    /// Optional async hook invoked inside <see cref="StartCoreAsync"/> right before constructing the transport launch
    /// request so provider materialization and secret resolution always complete before any connect path spawns a process.
    /// </summary>
    public Func<CancellationToken, Task>? PrepareBackendBeforeConnectAsync { get; set; }

    /// <summary>Optional application data directory used when searching alternate managed account folders for local transcripts.</summary>
    public string? AppDataDirectory { get; set; }

    /// <summary>Optional user home directory override for local transcript discovery (isolated in tests).</summary>
    public string? UserHomeDirectory { get; set; }

    /// <summary>True when the session spans multiple agents (e.g. restored from a multi-agent <c>timeline.json</c> or switched in place).</summary>
    public bool HasMultiAgentHistory { get; set; }

    /// <summary>True when turns should be persisted back to <c>&lt;DataDirectory&gt;/sessions/&lt;itemId&gt;/timeline.json</c>.</summary>
    public bool PersistMultiAgentTimeline { get; set; }

    /// <summary>Optional per-session MCP server allowlist (normalized names) overriding global defaults.</summary>
    public IReadOnlyList<string>? SessionMcpServerNames { get; set; }

    /// <summary>Optional custom MCP server resolver invoked when starting an ACP session.</summary>
    public Func<string, string, IReadOnlyList<AcpMcpServerConfig>>? McpServerResolver { get; set; }

    /// <summary>Optional provider of extra session-scoped MCP servers (e.g. bot schedule/team/collab servers).</summary>
    public Func<IReadOnlyList<AcpMcpServerConfig>>? ExtraMcpServersProvider { get; set; }

    /// <summary>Optional <see cref="BotScheduleMcpServer"/> injected automatically for open Bot chats.</summary>
    public BotScheduleMcpServer? BotScheduleMcp { get; set; }

    /// <summary>
    /// Staged handoff context (<c>&lt;session_handoff&gt;</c>) injected automatically on the next prompt
    /// after switching agents or forking.
    /// </summary>
    public string? PendingHandoffContext
    {
        get => Volatile.Read(ref _pendingHandoffContext);
        set => Volatile.Write(ref _pendingHandoffContext, string.IsNullOrWhiteSpace(value) ? null : value);
    }

    /// <summary>
    /// Initial launch prompt supplied by the agent launcher (see <see cref="AgentLaunchOptions.Prompt"/>)
    /// that is dispatched automatically as soon as the ACP session finishes starting.
    /// </summary>
    public string? PendingInitialPrompt
    {
        get => Volatile.Read(ref _pendingInitialPrompt);
        set => Volatile.Write(ref _pendingInitialPrompt, string.IsNullOrWhiteSpace(value) ? null : value.Trim());
    }

    /// <summary>True while an initial launch prompt is waiting to start or currently being dispatched.</summary>
    public bool IsInitialPromptPendingOrDispatching =>
        Volatile.Read(ref _pendingInitialPrompt) is not null
        || Volatile.Read(ref _initialPromptDispatchInFlight) != 0;

    /// <summary>True while a user-requested model change has not yet been confirmed on the live transport.</summary>
    public bool HasPendingModelSwitch
    {
        get
        {
            lock (_modelSyncGate)
            {
                return !string.IsNullOrWhiteSpace(_pendingModelId)
                    || (_inFlightModelSwitchTask is { IsCompleted: false });
            }
        }
    }

    /// <summary>True while an in-place agent or backend switch is currently running on this tab.</summary>
    public bool IsAgentSwitchInFlight
    {
        get
        {
            lock (_modelSyncGate)
            {
                return _inFlightAgentSwitchTask is { IsCompleted: false };
            }
        }
    }

    /// <summary>
    /// Tracks an in-place agent/backend switch orchestrated by the workbench runtime so concurrent send and
    /// steer-while-running callers wait for the switch to finish instead of racing against the outgoing transport.
    /// </summary>
    public async Task TrackAgentSwitchAsync(Func<Task> switchAction)
    {
        ArgumentNullException.ThrowIfNull(switchAction);
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? previous;
        lock (_modelSyncGate)
        {
            previous = _inFlightAgentSwitchTask;
            _inFlightAgentSwitchTask = tcs.Task;
        }

        try
        {
            if (previous is { IsCompleted: false })
            {
                try
                {
                    await previous.ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            }

            await switchAction().ConfigureAwait(false);
        }
        finally
        {
            tcs.TrySetResult();
            lock (_modelSyncGate)
            {
                if (ReferenceEquals(_inFlightAgentSwitchTask, tcs.Task))
                {
                    _inFlightAgentSwitchTask = null;
                }
            }

            if (!_disposed && IsConnected && !IsBusy)
            {
                ScheduleQueueDrainIfReady();
            }
        }
    }

    /// <summary>Waits for any in-flight agent/backend switch to finish before interacting with the live transport.</summary>
    public async Task WaitForInFlightAgentSwitchAsync(CancellationToken cancellationToken = default)
    {
        Task? pending;
        lock (_modelSyncGate)
        {
            pending = _inFlightAgentSwitchTask;
        }

        if (pending is { IsCompleted: false })
        {
            try
            {
                await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>Raised whenever an ACP session successfully connects or reconnects.</summary>
    public event EventHandler<AcpSessionStartResult>? SessionStarted;

    /// <summary>Raised when the live ACP session reports an updated conversation title.</summary>
    public event EventHandler<string>? SessionTitleUpdated;

    /// <summary>Raised when the user selects a permission mode in the composer so the host can persist it across restarts (#443).</summary>
    public event EventHandler<string>? PermissionChanged;

    /// <summary>
    /// Ensures the underlying ACP transport is connected, coalescing concurrent startup and send callers onto a
    /// single in-flight connect task so a tab never tears down and double-starts while initial connect is running.
    /// </summary>
    public Task<AcpSessionStartResult> EnsureStartedAsync(
        string? resumeSessionId = null,
        CancellationToken cancellationToken = default) =>
        EnsureStartedAsync(resumeSessionId, cancellationToken, preserveExistingTimeline: IsIdleSuspended && State.Messages.Count > 0);

    private async Task<AcpSessionStartResult> EnsureStartedAsync(
        string? resumeSessionId,
        CancellationToken cancellationToken,
        bool preserveExistingTimeline)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Volatile.Write(ref _isIdleSuspended, false);
        RecordActivity();

        Task<AcpSessionStartResult> task;
        TaskCompletionSource<AcpSessionStartResult>? start = null;
        string? effectiveResume = null;
        lock (_connectGate)
        {
            if (_transport is { IsConnected: true } && _lastStartResult is { } cached)
            {
                return cached;
            }

            if (_connectTask is { IsCompleted: false } inFlight)
            {
                task = inFlight;
            }
            else
            {
                effectiveResume = !string.IsNullOrWhiteSpace(resumeSessionId)
                    ? resumeSessionId
                    : ConfiguredResumeSessionId;
                start = ReserveConnectLocked();
                task = start.Task;
            }
        }

        if (start is not null)
        {
            _ = CompleteStartAsync(start, effectiveResume, _lifetimeCts.Token, preserveExistingTimeline);
        }

        return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts (or reconnects) the underlying <see cref="IAwAgentTransport"/> session, wires interactive approval
    /// callbacks, populates composer options, discovers custom agents, and registers with <see cref="AwCollabBridge"/>.
    /// </summary>
    public async Task<AcpSessionStartResult> StartAsync(
        string? resumeSessionId = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        TaskCompletionSource<AcpSessionStartResult> start;
        lock (_connectGate)
        {
            start = ReserveConnectLocked();
        }

        _ = CompleteStartAsync(start, resumeSessionId, cancellationToken, preserveExistingTimeline: false);
        return await start.Task.ConfigureAwait(false);
    }

    private TaskCompletionSource<AcpSessionStartResult> ReserveConnectLocked()
    {
        var start = new TaskCompletionSource<AcpSessionStartResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _connectTask = start.Task;
        return start;
    }

    // Startup runs synchronously up to its first real await and blocks on the UI thread (RunOnUi), so it must never
    // run under _connectGate: a UI caller waiting for the gate would deadlock with a background caller holding it.
    private async Task CompleteStartAsync(
        TaskCompletionSource<AcpSessionStartResult> start,
        string? resumeSessionId,
        CancellationToken cancellationToken,
        bool preserveExistingTimeline)
    {
        try
        {
            start.TrySetResult(await StartAndTrackAsync(resumeSessionId, cancellationToken, preserveExistingTimeline).ConfigureAwait(false));
        }
        catch (OperationCanceledException e)
        {
            start.TrySetCanceled(e.CancellationToken);
        }
        catch (Exception e)
        {
            start.TrySetException(e);
        }
    }

    /// <summary>Reconnects the current ACP session (preserving the session id) to refresh live models and config options.</summary>
    public Task<AcpSessionStartResult> RefreshModelsAsync(CancellationToken cancellationToken = default) =>
        StartAsync(resumeSessionId: SessionId ?? ConfiguredResumeSessionId, cancellationToken: cancellationToken);

    /// <summary>
    /// Lists past sessions for this agent and working directory, combining live ACP <c>session/list</c> entries
    /// (when connected) with locally discovered transcripts from <see cref="IAgentSessionService"/> / local sources.
    /// </summary>
    public async Task<IReadOnlyList<AcpSessionInfo>> ListHistorySessionsAsync(
        IAgentSessionService? sessionService = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var byId = new Dictionary<string, AcpSessionInfo>(StringComparer.Ordinal);

        if (_transport is { IsConnected: true } transport)
        {
            try
            {
                var listed = await transport.ListSessionsAsync(State.WorkingDirectory, cancellationToken: cancellationToken).ConfigureAwait(false);
                foreach (var info in listed.Sessions)
                {
                    if (!string.IsNullOrWhiteSpace(info.SessionId))
                    {
                        byId[info.SessionId] = info;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
        }

        var localSessions = await ListLocalSessionsAsync(sessionService, cancellationToken).ConfigureAwait(false);
        foreach (var local in localSessions)
        {
            if (string.IsNullOrWhiteSpace(local.SessionId) || byId.ContainsKey(local.SessionId))
            {
                continue;
            }

            byId[local.SessionId] = ToSessionInfo(local);
        }

        return byId.Values
            .OrderByDescending(static s => s.UpdatedAt ?? s.CreatedAt ?? DateTimeOffset.MinValue)
            .ToList();
    }

    /// <summary>
    /// Loads a past session by <paramref name="sessionId"/>, resetting the current timeline and resuming via ACP
    /// <c>session/load</c> with automatic fallback to local transcript hydration.
    /// </summary>
    public async Task<bool> LoadHistorySessionAsync(
        string sessionId,
        IAgentSessionService? sessionService = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        if (IsBusy)
        {
            await CancelTurnAsync(cancellationToken).ConfigureAwait(false);
        }

        Interlocked.Exchange(ref _pendingInitialPrompt, null);
        BeginHistoryLoading();
        try
        {
            Bridge.ResetTimeline();
            PendingHandoffContext = null;
            _taskMemory = null;
            _memoryReminder = null;
            ConfiguredResumeSessionId = sessionId;

            try
            {
                await StartAsync(resumeSessionId: sessionId, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Even when the live CLI cannot connect, try hydrating the local transcript from disk so history is visible.
            }

            if (State.Messages.Count == 0)
            {
                await TryHydrateLocalTranscriptFallbackAsync(
                    sessionId,
                    _transport?.LaunchEnvironment,
                    replaceExisting: false,
                    sessionService: sessionService,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            return State.Messages.Count > 0 || IsConnected;
        }
        finally
        {
            EndHistoryLoading();
        }
    }

    /// <summary>
    /// Hydrates a persisted <c>timeline.json</c> snapshot immediately into <see cref="State"/> without waiting
    /// for ACP transport startup. Multi-agent timelines lock replay replacement so single-agent <c>session/load</c>
    /// replays never wipe prior agents' turns.
    /// </summary>
    public int HydrateSavedTimeline(AwSavedTimelineDocument document, bool replaceExisting = false)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (_disposed)
        {
            return 0;
        }

        var added = Bridge.HydrateSavedTimeline(document, replaceExisting);
        if (added > 0)
        {
            _taskMemory = document.TaskMemory;
            if (replaceExisting) PendingHandoffContext = null;
            _memoryReminder = new object();
            PersistMultiAgentTimeline = true;
            if (AwMultiAgentTimelineLoader.IsMultiAgentDocument(document))
            {
                HasMultiAgentHistory = true;
            }

            if (document.Entries.Count > 0
                && string.IsNullOrWhiteSpace(PendingHandoffContext)
                && document.Entries[^1] is { } lastEntry
                && string.Equals(lastEntry.Kind, "agent_switch", StringComparison.OrdinalIgnoreCase))
            {
                var handoff = BuildHandoffContext(
                    maxMessages: null,
                    fromAgentName: lastEntry.FromAgentName,
                    toAgentName: lastEntry.ToAgentName ?? State.AgentName,
                    isFork: false);
                if (!string.IsNullOrWhiteSpace(handoff))
                {
                    PendingHandoffContext = handoff;
                }
            }
        }

        return added;
    }

    /// <summary>Persists the current conversation timeline to <c>&lt;DataDirectory&gt;/sessions/&lt;itemId&gt;/timeline.json</c>.</summary>
    public async Task PersistSavedTimelineAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed
            || string.IsNullOrWhiteSpace(AppDataDirectory)
            || (!HasMultiAgentHistory && !PersistMultiAgentTimeline))
        {
            return;
        }

        AwSavedTimelineDocument? doc = null;
        RunOnUi(() =>
        {
            if (State.Messages.Count > 0)
            {
                doc = AwMultiAgentTimelineLoader.Capture(ItemId, State.Messages);
                doc.TaskMemory = _taskMemory;
                doc.MemorySessionId = SessionId;
            }
        });

        if (doc is { Entries.Count: > 0 })
        {
            await AwMultiAgentTimelineLoader.SaveAsync(AppDataDirectory, doc, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Fallback that reads locally persisted transcript turns from disk when an ACP adapter loaded or resumed an
    /// existing session without replaying prior turns (or when opening a restored tab offline).
    /// </summary>
    public async Task<int> TryHydrateLocalTranscriptFallbackAsync(
        string sessionId,
        IReadOnlyDictionary<string, string>? environment = null,
        bool replaceExisting = false,
        IAgentSessionService? sessionService = null,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(sessionId))
        {
            return 0;
        }

        if (!replaceExisting && State.Messages.Count > 0)
        {
            return 0;
        }

        BeginHistoryLoading();
        try
        {
            IReadOnlyList<SessionTurn>? turns = null;
            try
            {
                turns = await ReadLocalTranscriptTurnsAsync(sessionId, environment, sessionService, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                return 0;
            }

            if (turns is null || turns.Count == 0 || _disposed)
            {
                return 0;
            }

            return Bridge.HydrateSessionTurns(turns, replaceExisting);
        }
        finally
        {
            EndHistoryLoading();
        }
    }

    private async Task<AcpSessionStartResult> StartAndTrackAsync(
        string? resumeSessionId,
        CancellationToken cancellationToken,
        bool preserveExistingTimeline = false)
    {
        var currentTask = StartCoreAsync(resumeSessionId, cancellationToken, preserveExistingTimeline);
        try
        {
            return await currentTask.ConfigureAwait(false);
        }
        finally
        {
            lock (_connectGate)
            {
                if (_connectTask is { IsCompleted: true })
                {
                    _connectTask = null;
                }
            }
        }
    }

    private async Task<AcpSessionStartResult> StartCoreAsync(
        string? resumeSessionId,
        CancellationToken cancellationToken,
        bool preserveExistingTimeline = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_transport is null && ReleaseConflictingHostSessionAsync is { } releaseConflict)
        {
            var effectiveConflictSessionId = !string.IsNullOrWhiteSpace(resumeSessionId)
                ? resumeSessionId
                : ConfiguredResumeSessionId;
            var handoff = await releaseConflict(ItemId, effectiveConflictSessionId, cancellationToken)
                .ConfigureAwait(false);
            if (handoff == SessionHandoffResult.Busy)
            {
                var message = AppLangResources.Get(AppLangResourceKind.AgentGuiErrorRemoteActive);
                Volatile.Write(ref _isIdleSuspended, true);
                RunOnUi(() =>
                {
                    State.IsConnecting = false;
                    State.ErrorBanner = message;
                    State.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusRemoteHandoff);
                });
                throw new InvalidOperationException(message);
            }
        }

        await DisposeTransportAsync().ConfigureAwait(false);
        LaunchedBackendRef = null;
        lock (_connectGate)
        {
            _lastStartResult = null;
        }

        var definition = _catalog?.Find(State.AgentId);
        Bridge.SetAgentDefinition(definition);
        UpdateAgentMetadataOnUi(State.AgentId);
        RunOnUi(() =>
        {
            State.ErrorBanner = null;
            State.IsAuthRequired = false;
            State.IsConnecting = true;
            State.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusConnecting);
            _activityService?.ReportStatus(ItemId, ItemActivity.Working);
        });

        if (PrepareBackendBeforeConnectAsync is { } prepareBackend)
        {
            try
            {
                await prepareBackend(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                RunOnUi(() =>
                {
                    State.IsConnecting = false;
                    if (!State.IsBusy)
                    {
                        _activityService?.ReportStatus(ItemId, ItemActivity.Idle);
                    }
                });
                throw;
            }
            catch (Exception ex)
            {
                var message = FormatControllerError(ex.Message);
                RunOnUi(() =>
                {
                    State.IsConnecting = false;
                    State.AppendDiagnosticLine(message);
                    var summary = FormatErrorBannerSummary(message);
                    State.ErrorBanner = summary;
                    State.StatusText = AwAgentTurnBridge.FormatErrorStatusText(summary);
                    _activityService?.ReportStatus(ItemId, ItemActivity.Error);
                });
                throw;
            }
        }

        var transport = _transportFactory.Create(State.AgentId);
        var generation = Bridge.BeginSession(transport.ProtocolVersion, markReady: false);
        var hasReplaceablePreHydration = !preserveExistingTimeline
            && State.Messages.Count > 0
            && (Bridge.HydrationSource == AwTimelineHydrationSource.LocalTranscript
                || (Bridge.HydrationSource == AwTimelineHydrationSource.SavedMultiAgentTimeline && !HasMultiAgentHistory));
        var acceptReplay = !preserveExistingTimeline && (State.Messages.Count == 0 || hasReplaceablePreHydration);
        Bridge.BeginHistoryReplay(generation, acceptReplay, replaceExistingOnNonEmptyReplay: hasReplaceablePreHydration);

        void OnTransportEvent(AcpRuntimeEvent evt) => Bridge.EnqueueEvent(evt, generation);
        transport.EventReceived += OnTransportEvent;
        _transport = transport;
        _transportEventHandler = OnTransportEvent;

        var agentSettings = _settings?.Current.Agents;
        var enablePromptSuggestions = agentSettings?.IsPromptSuggestionsEnabled(State.AgentId) ?? true;
        _sessionStartedWithPromptSuggestions = enablePromptSuggestions;
        SyncPromptSuggestionSettingsToComposer(isConnectedOverride: false);

        var resolvedMcpServers = ResolveSessionMcpServers();
        var callbacks = new AcpSessionCallbacks
        {
            PreferredProtocolVersion = AcpProtocolConstants.DefaultPreferredProtocolVersion,
            EnableFormElicitation = agentSettings?.AcpEnableFormElicitation ?? true,
            EnableUrlElicitation = agentSettings?.AcpEnableUrlElicitation ?? true,
            EnablePromptSuggestions = enablePromptSuggestions,
            EnableClientFileSystem = agentSettings?.AcpEnableClientFileSystem ?? false,
            EnableClientTerminal = agentSettings?.AcpEnableClientTerminal ?? false,
            McpServers = resolvedMcpServers,
            AllowedFileSystemRoots = string.IsNullOrWhiteSpace(State.WorkingDirectory) ? null : [State.WorkingDirectory],
            GetActivePermissionMode = () => NormalizePermissionMode(State.Composer.SelectedPermissionId),
            AutoApproveToolCall = Bridge.AutoApproveToolCall,
            OnPermissionRequest = Bridge.HandlePermissionRequestAsync,
            OnQuestionRequest = Bridge.HandleQuestionRequestAsync,
            OnFormElicitationRequest = Bridge.HandleFormElicitationRequestAsync,
            OnUrlElicitationRequest = Bridge.HandleUrlElicitationRequestAsync,
        };

        var explicitInitialModelId = string.IsNullOrWhiteSpace(ConfiguredInitialModelId) ? null : ConfiguredInitialModelId.Trim();
        var rawInitialModelId = explicitInitialModelId
            ?? (string.IsNullOrWhiteSpace(State.Composer.SelectedModelId) ? null : State.Composer.SelectedModelId.Trim());
        var effectiveInitialModelId = ApplyModelPrefixIfNeeded(rawInitialModelId, ModelPrefix);
        var explicitInitialEffortId = string.IsNullOrWhiteSpace(ConfiguredInitialEffortId) ? null : ConfiguredInitialEffortId.Trim();
        var initialEffortId = explicitInitialEffortId ?? ResolveSelectedEffortWireValue();
        var explicitInitialFastMode = ConfiguredInitialFastMode;
        var explicitInitialPermissionId = string.IsNullOrWhiteSpace(ConfiguredInitialPermissionId) ? null : ConfiguredInitialPermissionId.Trim();
        var launchBackendRef = ConfiguredBackendRef;

        var request = new AwAgentTransportStartRequest(
            AgentId: State.AgentId,
            WorkingDirectory: State.WorkingDirectory,
            ResumeSessionId: resumeSessionId,
            PermissionMode: NormalizePermissionMode(explicitInitialPermissionId ?? State.Composer.SelectedPermissionId),
            InitialModelId: effectiveInitialModelId,
            InitialEffortId: initialEffortId,
            AccountEnvironment: AccountEnvironment,
            UnsetEnvironment: UnsetEnvironment,
            McpServers: resolvedMcpServers,
            ExtraArgs: BackendExtraArgs,
            ForceUnsetEnvironment: ForceUnsetEnvironment);

        AcpSessionStartResult started;
        try
        {
            started = await transport.StartAsync(request, callbacks, cancellationToken).ConfigureAwait(false);
        }
        catch (AcpAuthRequiredException ex)
        {
            Bridge.FinishHistoryReplay(generation, discard: true);
            await DisposeTransportAsync().ConfigureAwait(false);
            RunOnUi(() =>
            {
                State.IsConnecting = false;
                State.IsAuthRequired = true;
                State.AppendDiagnosticLine(ex.Message);
                State.ErrorBanner = FormatErrorBannerSummary(ex.Message);
                State.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiAuthRequiredTitle);
                _activityService?.ReportStatus(ItemId, ItemActivity.Waiting);
            });
            throw;
        }
        catch (OperationCanceledException)
        {
            Bridge.FinishHistoryReplay(generation, discard: true);
            await DisposeTransportAsync().ConfigureAwait(false);
            RunOnUi(() =>
            {
                State.IsConnecting = false;
                if (!State.IsBusy)
                {
                    _activityService?.ReportStatus(ItemId, ItemActivity.Idle);
                }
            });
            throw;
        }
        catch (Exception ex)
        {
            Bridge.FinishHistoryReplay(generation, discard: true);
            await DisposeTransportAsync().ConfigureAwait(false);
            var message = FormatControllerError(ex.Message);
            RunOnUi(() =>
            {
                State.IsConnecting = false;
                State.AppendDiagnosticLine(message);
                var summary = FormatErrorBannerSummary(message);
                State.ErrorBanner = summary;
                State.StatusText = AwAgentTurnBridge.FormatErrorStatusText(summary);
                _activityService?.ReportStatus(ItemId, ItemActivity.Error);
            });
            throw;
        }

        var fellBackToNew = !string.IsNullOrWhiteSpace(resumeSessionId)
            && string.Equals(started.Kind, "new", StringComparison.OrdinalIgnoreCase);
        Bridge.FinishHistoryReplay(generation, discard: fellBackToNew);
        Bridge.ApplySessionStart(started, transport.SourceLabel, transport.ProtocolVersion, transport.Initialized);
        LaunchedBackendRef = launchBackendRef;

        var confirmedModel = GetTransportReportedModelId(transport, started)
            ?? (string.IsNullOrWhiteSpace(request.InitialModelId) ? null : request.InitialModelId);
        lock (_modelSyncGate)
        {
            _confirmedTransportModelId = confirmedModel;
            if (!string.IsNullOrWhiteSpace(_pendingModelId)
                && !string.IsNullOrWhiteSpace(confirmedModel)
                && string.Equals(_pendingModelId, confirmedModel, StringComparison.OrdinalIgnoreCase))
            {
                _pendingModelId = null;
            }
        }

        await ApplyInitialLaunchPreferencesAsync(
            transport,
            started,
            explicitInitialModelId,
            effectiveInitialModelId,
            explicitInitialEffortId,
            explicitInitialFastMode,
            explicitInitialPermissionId,
            cancellationToken).ConfigureAwait(false);

        ConfiguredInitialModelId = null;
        ConfiguredInitialEffortId = null;
        ConfiguredInitialFastMode = null;
        if (!string.IsNullOrWhiteSpace(explicitInitialPermissionId))
        {
            // Keep the configured/user-selected permission across reconnects and idle resumes (#443).
            ConfiguredInitialPermissionId = NormalizePermissionMode(explicitInitialPermissionId);
        }

        SyncPromptSuggestionSettingsToComposer();
        RunOnUi(() =>
        {
            if (!State.IsBusy && !State.IsAuthRequired)
            {
                _activityService?.ReportStatus(ItemId, ItemActivity.Idle);
            }
        });

        if (!string.IsNullOrWhiteSpace(started.SessionId))
        {
            ConfiguredResumeSessionId = started.SessionId;
        }

        lock (_connectGate)
        {
            _lastStartResult = started;
        }

        Volatile.Write(ref _isIdleSuspended, false);
        RecordActivity();

        if (!string.IsNullOrWhiteSpace(resumeSessionId) && State.Messages.Count == 0)
        {
            // If session/load fell back to session/new, started.SessionId is a brand-new empty id while the
            // saved transcript on disk still lives under resumeSessionId. Always try to hydrate so restored
            // sessions never remain empty when local history exists.
            var primaryId = !fellBackToNew && !string.IsNullOrWhiteSpace(started.SessionId)
                ? started.SessionId
                : resumeSessionId;
            var hydrated = await TryHydrateLocalTranscriptFallbackAsync(
                primaryId,
                transport.LaunchEnvironment,
                replaceExisting: false,
                sessionService: null,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (hydrated == 0 && !string.Equals(primaryId, resumeSessionId, StringComparison.Ordinal))
            {
                await TryHydrateLocalTranscriptFallbackAsync(
                    resumeSessionId,
                    transport.LaunchEnvironment,
                    replaceExisting: false,
                    sessionService: null,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }

        if (!string.IsNullOrWhiteSpace(resumeSessionId))
        {
            if (_taskMemory is null && !string.IsNullOrWhiteSpace(AppDataDirectory))
            {
                var saved = await Task.Run(() => AwMultiAgentTimelineLoader.TryLoad(AppDataDirectory, ItemId, memoryOnly: true),
                    cancellationToken).ConfigureAwait(false);
                if (saved?.ItemId == ItemId && saved.MemorySessionId == resumeSessionId) _taskMemory = saved.TaskMemory;
            }

            _memoryReminder = new object();
        }

        RunOnUi(() => State.CanLogout = SupportsLogout);
        RefreshCustomAgents(_customAgentLocationsOverride);
        _collabBridge?.RegisterSession(this);
        SessionStarted?.Invoke(this, started);
        return started;
    }

    /// <summary>Sends a prompt produced by <see cref="AwAgentComposerView"/>.</summary>
    public Task<AcpPromptResult> SendPromptAsync(
        AwComposerSendPayload payload,
        IReadOnlyList<CollabMentionReference>? mentions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (!string.IsNullOrWhiteSpace(payload.CustomAgentId))
        {
            SelectCustomAgent(payload.CustomAgentId);
        }

        var promptText = payload.Text ?? string.Empty;
        if (payload.Quotes is { Count: > 0 } quotes && !AwComposerState.HasFormattedQuotePrefix(promptText))
        {
            promptText = AwComposerState.FormatQuotedPrompt(quotes, promptText);
        }

        if (State.Composer.HasQuotes)
        {
            RunOnUi(() => State.Composer.ClearQuotes());
        }

        var effectiveMentions = mentions is { Count: > 0 } ? mentions : payload.Mentions;
        return SendPromptCoreAsync(promptText, payload.Attachments, effectiveMentions, payload.Quotes, cancellationToken);
    }

    /// <summary>
    /// Edits a previously sent user message and rewinds the conversation (#215): cancels any active turn,
    /// clears queued prompts on the abandoned branch, truncates <see cref="AwAgentGuiTabState.Messages"/> at
    /// <paramref name="messageId"/>, rewinds the backend ACP session via native <c>session/fork</c> at the
    /// tracked pre-turn cursor (or starts a fresh session carrying an <c>&lt;octopus-edited-context&gt;</c>
    /// preamble of the kept prior turns), and sends the edited prompt.
    /// </summary>
    public async Task SendEditedTurnAsync(
        string messageId,
        AwComposerSendPayload payload,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        ArgumentNullException.ThrowIfNull(payload);

        // Exit edit mode immediately on submit so the composer banner never lingers while cancelling an active turn.
        RunOnUi(() => State.ClearEditingTurnState(restoreDraft: false));

        if (IsBusy)
        {
            lock (_turnGate)
            {
                _suppressPauseQueueOnCancel = true;
            }

            try
            {
                await CancelTurnAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                lock (_turnGate)
                {
                    _suppressPauseQueueOnCancel = false;
                }
            }
        }

        if (_disposed)
        {
            return;
        }

        RunOnUi(() =>
        {
            State.QueuedPrompts.Clear();
            State.ClearEditingTurnState(restoreDraft: false);
        });

        var editIndex = Bridge.TruncateTimelineAtMessage(messageId, out var priorCursorId, out var priorContextPreamble);
        if (editIndex < 0)
        {
            await SendPromptAsync(payload, payload.Mentions, cancellationToken).ConfigureAwait(false);
            return;
        }

        _taskMemory = null;
        _memoryReminder = null;
        RunOnUi(() =>
        {
            State.ActivityTray.WorkflowTasks.Clear();
            State.ActivityTray.NotifyDerivedChanged();
        });
        var hasPriorTurns = !string.IsNullOrEmpty(priorContextPreamble);
        string? forkedSessionId = null;

        if (hasPriorTurns
            && !string.IsNullOrWhiteSpace(priorCursorId)
            && _transport is { IsConnected: true, Initialized.AgentCapabilities.SessionCapabilities.SupportsFork: true } currentTransport)
        {
            try
            {
                var forked = await currentTransport.ForkSessionAsync(
                    State.WorkingDirectory,
                    cursorId: priorCursorId,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(forked.SessionId))
                {
                    forkedSessionId = forked.SessionId;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or IOException or ObjectDisposedException)
            {
                // Fall back to starting a fresh session with an <octopus-edited-context> preamble.
            }
        }

        if (!string.IsNullOrWhiteSpace(forkedSessionId))
        {
            ConfiguredResumeSessionId = forkedSessionId;
            _pendingEditedContextPreamble = null;
            await StartWithTimelinePreservationAsync(forkedSessionId, cancellationToken).ConfigureAwait(false);
            Bridge.LatestSessionCursorId = priorCursorId;
        }
        else
        {
            ConfiguredResumeSessionId = null;
            _customAgentPrompt.Reset();
            _pendingEditedContextPreamble = hasPriorTurns ? priorContextPreamble : null;
            await StartWithTimelinePreservationAsync(resumeSessionId: null, cancellationToken).ConfigureAwait(false);
            Bridge.LatestSessionCursorId = null;
        }

        if (_disposed)
        {
            return;
        }

        await SendPromptAsync(payload, payload.Mentions, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Enqueues a prompt to be sent automatically when the active turn finishes (or immediately if idle).</summary>
    public AwQueuedPromptItem EnqueuePrompt(AwComposerSendPayload payload)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(payload);

        AwQueuedPromptItem? item = null;
        RunOnUi(() =>
        {
            if (State.IsEditingTurn || State.Composer.IsEditingTurn)
            {
                State.ClearEditingTurnState(restoreDraft: false);
            }

            item = State.EnqueuePrompt(payload);
        });

        if (!IsBusy && !IsInitialPromptPendingOrDispatching && !IsAgentSwitchInFlight && !State.QueuedPrompts.IsQueuePaused)
        {
            ScheduleQueueDrainIfReady();
        }

        return item ?? new AwQueuedPromptItem(
            Id: "queued-" + Guid.NewGuid().ToString("N")[..8],
            PreviewText: AwAgentGuiTabState.BuildSingleLinePreview(payload.Text, 120),
            FullTooltip: payload.Text ?? string.Empty,
            AttachmentCount: payload.Attachments.Count,
            Payload: payload);
    }

    /// <summary>
    /// Interrupts/cancels any running turn and immediately sends the queued prompt identified by
    /// <paramref name="queuedId"/> (steer-while-running).
    /// </summary>
    public async Task SendQueuedNowAsync(string queuedId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(queuedId))
        {
            return;
        }

        AwQueuedPromptItem? queued = null;
        RunOnUi(() => queued = State.QueuedPrompts.TakeById(queuedId));
        if (queued is null)
        {
            return;
        }

        await WaitForInFlightAgentSwitchAsync(cancellationToken).ConfigureAwait(false);
        if (_disposed)
        {
            return;
        }

        if (IsBusy)
        {
            lock (_turnGate)
            {
                _suppressPauseQueueOnCancel = true;
            }

            try
            {
                await CancelTurnAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                lock (_turnGate)
                {
                    _suppressPauseQueueOnCancel = false;
                }
            }
        }

        if (_disposed)
        {
            return;
        }

        if (!IsConnected)
        {
            await EnsureStartedAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        var payload = queued.Payload ?? BuildFallbackPayload(queued);
        if (string.IsNullOrWhiteSpace(payload.Text) && payload.Attachments.Count == 0)
        {
            return;
        }

        await SendPromptAsync(payload, payload.Mentions, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Resumes a paused prompt queue and drains the next queued item if no turn is active.</summary>
    public Task ResumeQueueAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        RunOnUi(() => State.QueuedPrompts.Resume());
        if (!IsBusy && State.QueuedPrompts.QueuedPrompts.Count > 0)
        {
            return DrainQueuedPromptsAsync(cancellationToken);
        }

        return Task.CompletedTask;
    }

    /// <summary>Pauses automatic sending of queued prompts without clearing them.</summary>
    public void PauseQueue() => RunOnUi(() => State.QueuedPrompts.Pause());

    /// <summary>Removes all queued prompts.</summary>
    public void ClearQueue() => RunOnUi(() => State.QueuedPrompts.Clear());

    /// <summary>Removes a single queued prompt by id.</summary>
    public bool RemoveQueuedPrompt(string queuedId)
    {
        var removed = false;
        RunOnUi(() => removed = State.QueuedPrompts.Remove(queuedId));
        return removed;
    }

    /// <summary>
    /// Builds a concise, sanitized <c>&lt;session_handoff&gt;</c> summary from the current timeline
    /// (modeled on <c>TimelineHandoffBuilder</c>, excluding private thinking scratchpads) suitable for
    /// switching agents in place or forking a session into a new tab.
    /// </summary>
    public string BuildHandoffContext(int? maxMessages = null) =>
        BuildHandoffContext(maxMessages, fromAgentName: DisplayTitle, toAgentName: DisplayTitle, isFork: true);

    private string BuildHandoffContext(
        int? maxMessages,
        string? fromAgentName,
        string? toAgentName,
        bool isFork)
    {
        const int maxPromptChars = 12_000;
        const int maxTurnChars = 1_500;
        const int maxToolLineChars = 180;
        const int maxToolOutputChars = 400;
        const int recentToolOutputs = 6;

        List<AwTimelineMessageItem> snapshot = [];
        List<string> impactedFiles = [];
        RunOnUi(() =>
        {
            snapshot = State.Messages.ToList();
            foreach (var file in State.ImpactedFiles)
            {
                if (!string.IsNullOrWhiteSpace(file.Path))
                {
                    impactedFiles.Add(file.Path);
                }
            }
        });

        if (maxMessages is { } limit && limit > 0 && snapshot.Count > limit)
        {
            snapshot = snapshot.GetRange(snapshot.Count - limit, limit);
        }

        var blocks = new List<string>(snapshot.Count * 2);
        var changedFiles = new SortedSet<string>(impactedFiles, StringComparer.Ordinal);
        var memory = (maxMessages is null ? _taskMemory : null) ?? new AwSessionTaskMemory().Advance(snapshot, []);
        var toolBlockIndices = new List<int>();

        foreach (var msg in snapshot)
        {
            if (msg.Kind == AwTimelineItemKind.User)
            {
                var visible = msg.VisibleUserText.Trim();
                if (visible.Length == 0 && msg.Attachments.Count > 0)
                {
                    visible = $"[Attachments: {string.Join(", ", msg.Attachments.Select(static a => a.Label))}]";
                }

                if (visible.Length == 0)
                {
                    continue;
                }

                blocks.Add($"**User:**\n{TruncateHandoffText(visible, maxTurnChars)}");
            }
            else if (msg.Kind == AwTimelineItemKind.Assistant)
            {
                // Deliberately omit private ThinkingText scratchpads so model-specific reasoning does not pollute the next agent.
                foreach (var tool in msg.ToolCalls)
                {
                    if (!string.IsNullOrWhiteSpace(tool.DiffFilePath))
                    {
                        changedFiles.Add(tool.DiffFilePath.Trim());
                    }

                    var target = !string.IsNullOrWhiteSpace(tool.CommandPreview)
                        ? tool.CommandPreview
                        : (!string.IsNullOrWhiteSpace(tool.Target) ? tool.Target : tool.Title);
                    var exitSuffix = tool.ExitCode is { } code && code != 0 ? $" [exit {code}]" : string.Empty;
                    var targetPreview = TruncateHandoffText(
                        AwAgentGuiTabState.BuildSingleLinePreview(target, maxToolLineChars),
                        maxToolLineChars);
                    var line = $"- {tool.Title}: {targetPreview}{exitSuffix}";
                    if (!string.IsNullOrWhiteSpace(tool.TerminalOutput))
                    {
                        toolBlockIndices.Add(blocks.Count);
                        line += "\n```\n" + TruncateHandoffText(tool.TerminalOutput.Trim(), maxToolOutputChars) + "\n```";
                    }

                    blocks.Add(line);
                }

                var reply = (!string.IsNullOrWhiteSpace(msg.MarkdownText) ? msg.MarkdownText : msg.Text)?.Trim() ?? string.Empty;
                if (reply.Length > 0)
                {
                    var speaker = string.IsNullOrWhiteSpace(msg.AuthorName) ? "Assistant" : $"Assistant ({msg.AuthorName})";
                    blocks.Add($"**{speaker}:**\n{TruncateHandoffText(reply, maxTurnChars)}");
                }
            }
        }

        if (blocks.Count == 0 && memory.Initial is null)
        {
            return string.Empty;
        }

        if (toolBlockIndices.Count > recentToolOutputs)
        {
            var stripCount = toolBlockIndices.Count - recentToolOutputs;
            for (var i = 0; i < stripCount; i++)
            {
                var idx = toolBlockIndices[i];
                var nl = blocks[idx].IndexOf('\n');
                if (nl > 0)
                {
                    blocks[idx] = blocks[idx][..nl];
                }
            }
        }

        var fromLabel = string.IsNullOrWhiteSpace(fromAgentName) ? DisplayTitle : fromAgentName;
        var toLabel = string.IsNullOrWhiteSpace(toAgentName) ? DisplayTitle : toAgentName;
        var head = new StringBuilder();
        head.AppendLine("<session_handoff>");
        head.AppendLine(isFork
            ? $"Forked conversation handoff from {fromLabel} in `{State.WorkingDirectory}`. Continue from the context below."
            : $"Conversation handoff from {fromLabel} to {toLabel} in `{State.WorkingDirectory}`. Continue seamlessly from the context below.");

        var checkpoint = memory.Render();
        if (checkpoint.Length > 0) head.AppendLine().AppendLine(checkpoint);

        if (changedFiles.Count > 0)
        {
            head.AppendLine().AppendLine("### Changed Files");
            foreach (var file in changedFiles.Take(40))
            {
                if (head.Length + file.Length > 9_000) break;
                head.Append("- `").Append(file).AppendLine("`");
            }
        }

        const string tailText = "</session_handoff>";
        const string convHeader = "\n### Conversation\n";
        var headText = head.ToString().TrimEnd();
        var remaining = maxPromptChars - headText.Length - tailText.Length - convHeader.Length - 32;
        if (remaining <= 200)
        {
            return $"{headText}\n\n{tailText}";
        }

        var kept = new List<string>(blocks.Count);
        var used = 0;
        for (var i = blocks.Count - 1; i >= 0; i--)
        {
            var block = blocks[i];
            var cost = block.Length + 2;
            if (used + cost > remaining && kept.Count > 0)
            {
                break;
            }

            if (cost > remaining)
            {
                kept.Add(TruncateHandoffText(block, Math.Max(120, remaining - 4)));
                break;
            }

            kept.Add(block);
            used += cost;
        }

        kept.Reverse();
        var sb = new StringBuilder();
        sb.Append(headText).Append(convHeader);
        if (kept.Count < blocks.Count)
        {
            sb.AppendLine($"({blocks.Count - kept.Count} earlier items omitted)").AppendLine();
        }

        for (var i = 0; i < kept.Count; i++)
        {
            if (i > 0)
            {
                sb.AppendLine();
            }

            sb.AppendLine(kept[i]);
        }

        sb.AppendLine(tailText);
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Sends a user prompt over the active transport, applying custom agent instruction injection/change detection (#344)
    /// and <c>&lt;octopus-mentions&gt;</c> context assembly (#370/#372) to the wire prompt while keeping the visible
    /// user timeline bubble clean.
    /// </summary>
    public Task<AcpPromptResult> SendPromptAsync(
        string text,
        IReadOnlyList<AwAttachmentChip>? attachments = null,
        IReadOnlyList<CollabMentionReference>? mentions = null,
        CancellationToken cancellationToken = default) =>
        SendPromptCoreAsync(text, attachments, mentions, quotes: null, cancellationToken);

    private async Task<AcpPromptResult> SendPromptCoreAsync(
        string text,
        IReadOnlyList<AwAttachmentChip>? attachments,
        IReadOnlyList<CollabMentionReference>? mentions,
        IReadOnlyList<AwQuoteChip>? quotes,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var decision = CheckTurnBudget(isBackground: false);
        if (!decision.Allowed)
        {
            HoldPromptOverBudget(decision, text ?? string.Empty, attachments, mentions, quotes);
            return new AcpPromptResult { StopReason = "cancelled" };
        }

        return await SendPromptCoreAsync(text ?? string.Empty, attachments, mentions, quotes, decision.OverrideModelId, cancellationToken)
            .ConfigureAwait(false);
    }

    private UsageBudgetDecision CheckTurnBudget(bool isBackground) =>
        BudgetGuard?.CheckLaunch(State.AgentId, State.WorkingDirectory, isBackground, consumeOneTimeBypass: !isBackground)
        ?? UsageBudgetDecision.Permit;

    /// <summary>Keeps a prompt the budget blocked at the head of a paused queue, so nothing the user wrote is lost.</summary>
    private void HoldPromptOverBudget(
        UsageBudgetDecision decision,
        string text,
        IReadOnlyList<AwAttachmentChip>? attachments,
        IReadOnlyList<CollabMentionReference>? mentions,
        IReadOnlyList<AwQuoteChip>? quotes) =>
        RunOnUi(() =>
        {
            State.QueuedPrompts.Pause();
            State.QueuedPrompts.EnqueueFirst(new AwComposerSendPayload(
                Text: text,
                Attachments: attachments ?? [],
                ModeId: State.Composer.SelectedModeId,
                CustomAgentId: State.Composer.SelectedCustomAgentId,
                ModelId: State.Composer.SelectedModelId,
                PermissionId: State.Composer.SelectedPermissionId,
                EffortIndex: State.Composer.SelectedEffortIndex,
                FastMode: State.Composer.FastMode,
                ThinkingEnabled: State.Composer.ThinkingEnabled,
                Mentions: mentions,
                Quotes: quotes));
            State.ErrorBanner = AppLangResources.Format(AppLangResourceKind.BudgetTurnHeld, (object?)AwUsageBudgetText.Reason(decision));
        });

    private async Task ApplyBudgetFallbackModelAsync(string? modelId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(modelId)
            || string.Equals(State.Composer.SelectedModelId, modelId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            await SelectModelAsync(modelId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is AcpRpcException or InvalidOperationException or IOException)
        {
            // This agent does not offer the fallback model: the turn still runs, but the user has to know at which cost.
            // A timeline line, because starting the turn clears the banner.
            RunOnUi(() => State.Messages.Add(new AwTimelineMessageItem
            {
                Id = "msg-budget-" + Guid.NewGuid().ToString("N")[..8],
                Kind = AwTimelineItemKind.System,
                Text = AppLangResources.Format(AppLangResourceKind.BudgetFallbackUnavailable, (object?)modelId),
            }));
        }
    }

    private async Task<AcpPromptResult> SendPromptCoreAsync(
        string text,
        IReadOnlyList<AwAttachmentChip>? attachments,
        IReadOnlyList<CollabMentionReference>? mentions,
        IReadOnlyList<AwQuoteChip>? quotes,
        string? budgetModelId,
        CancellationToken cancellationToken)
    {
        RecordActivity();
        await WaitForInFlightAgentSwitchAsync(cancellationToken).ConfigureAwait(false);
        if (IsIdleSuspended || (_transport is null && !string.IsNullOrWhiteSpace(ConfiguredResumeSessionId)))
        {
            var resumed = await ResumeFromIdleAsync(cancellationToken).ConfigureAwait(false);
            if (resumed is null && IsIdleSuspended)
            {
                throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.AgentGuiErrorRemoteActive));
            }
        }

        await EnsurePendingModelAppliedAsync(cancellationToken).ConfigureAwait(false);

        var transport = _transport ?? throw new InvalidOperationException("Session has not been started.");
        await ApplyBudgetFallbackModelAsync(budgetModelId, cancellationToken).ConfigureAwait(false);

        var visibleText = text;
        RunOnUi(() => State.RecordSentPrompt(visibleText));

        var selectedCustomAgent = ResolveSelectedCustomAgent();
        CustomAgentPromptTracker.PendingPrompt? pendingAgentPrompt;
        try
        {
            pendingAgentPrompt = PrepareCustomAgentPrompt(selectedCustomAgent);
        }
        catch (InvalidDataException ex)
        {
            RunOnUi(() =>
            {
                State.Messages.Add(new AwTimelineMessageItem
                {
                    Id = "msg-error-" + Guid.NewGuid().ToString("N")[..8],
                    Kind = AwTimelineItemKind.Error,
                    Text = ex.Message,
                });
                State.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusError);
                _activityService?.ReportStatus(ItemId, ItemActivity.Error);
            });
            throw;
        }

        var wirePrompt = visibleText;
        if (mentions is { Count: > 0 } && _collabBridge is not null)
        {
            wirePrompt = _collabBridge.AppendMentionContext(ItemId, wirePrompt, mentions, linkSessions: true);
        }

        var editedContextPreamble = Interlocked.Exchange(ref _pendingEditedContextPreamble, null);
        if (!string.IsNullOrWhiteSpace(editedContextPreamble))
        {
            wirePrompt = editedContextPreamble + "\n\n" + wirePrompt;
        }

        // A compaction arriving during this prompt must survive acknowledgement of the previous reminder.
        var reminder = Volatile.Read(ref _memoryReminder);
        var handoffContext = PendingHandoffContext;
        if (reminder is not null && handoffContext is null && editedContextPreamble is null)
        {
            RunOnUi(() => _taskMemory ??= new AwSessionTaskMemory().Advance(State.Messages, State.ActivityTray.WorkflowTasks));
            var checkpoint = _taskMemory?.Render();
            if (!string.IsNullOrEmpty(checkpoint)) wirePrompt = $"<session_handoff>\n{checkpoint}\n</session_handoff>\n\n{wirePrompt}";
        }

        if (!string.IsNullOrWhiteSpace(handoffContext))
        {
            wirePrompt = handoffContext + "\n\n" + wirePrompt;
        }

        if (pendingAgentPrompt is not null)
        {
            wirePrompt = pendingAgentPrompt.Text + "\n\n" + wirePrompt;
        }

        if (PluginHost is { } pluginHost)
        {
            var intercept = await pluginHost.Composer.EvaluateWillSendPromptAsync(
                ItemId,
                State.AgentId,
                ProjectId,
                State.WorkingDirectory,
                wirePrompt,
                cancellationToken).ConfigureAwait(false);
            if (intercept.Cancelled)
            {
                var reason = string.IsNullOrWhiteSpace(intercept.CancelReason)
                    ? (AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
                        ? $"已被插件「{intercept.CancelledByPlugin ?? "Plugin"}」拦截发送。"
                        : $"Prompt send blocked by plugin \"{intercept.CancelledByPlugin ?? "Plugin"}\".")
                    : $"{intercept.CancelledByPlugin ?? "Plugin"}: {intercept.CancelReason}";
                RunOnUi(() =>
                {
                    State.Messages.Add(new AwTimelineMessageItem
                    {
                        Id = "msg-plugin-blocked-" + Guid.NewGuid().ToString("N")[..8],
                        Kind = AwTimelineItemKind.Interrupted,
                        Text = reason,
                    });
                });
                return new AcpPromptResult { StopReason = "cancelled" };
            }

            wirePrompt = intercept.Prompt;
        }

        var acpAttachments = ConvertAttachments(attachments);
        var turnStart = 0;
        RunOnUi(() =>
        {
            turnStart = State.Messages.Count;
            _taskMemory ??= new AwSessionTaskMemory().Advance(State.Messages, State.ActivityTray.WorkflowTasks);
        });
        var epoch = Bridge.BeginUserTurn(visibleText, attachments, quotes);

        CancellationTokenSource turnCts;
        lock (_turnGate)
        {
            _activeTurnCts?.Dispose();
            turnCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _activeTurnCts = turnCts;
            _activeTurnEpoch = epoch;
            _manualCancelRequested = false;
        }

        var promptWrittenConfirmed = 0;
        Action? onPromptWritten = pendingAgentPrompt is null && string.IsNullOrWhiteSpace(handoffContext)
            ? null
            : () =>
            {
                if (Interlocked.Exchange(ref promptWrittenConfirmed, 1) == 0)
                {
                    pendingAgentPrompt?.ConfirmWritten();
                    if (!string.IsNullOrWhiteSpace(handoffContext))
                    {
                        Interlocked.CompareExchange(ref _pendingHandoffContext, null, handoffContext);
                    }
                }
            };

        var completedNormally = false;
        var suppressedCancel = false;
        try
        {
            var result = await transport.PromptAsync(wirePrompt, acpAttachments, onPromptWritten, turnCts.Token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(handoffContext))
            {
                Interlocked.CompareExchange(ref _pendingHandoffContext, null, handoffContext);
            }

            Bridge.EndUserTurn(epoch, result);
            Interlocked.CompareExchange(ref _memoryReminder, null, reminder);
            RunOnUi(() => _taskMemory = (_taskMemory ?? new AwSessionTaskMemory()).Advance(
                State.Messages.Skip(turnStart), State.ActivityTray.WorkflowTasks));
            completedNormally = true;
            if (result.Usage is { TotalTokens: > 0 } turnUsage)
            {
                BudgetGuard?.ReportTurnTokens(turnUsage.TotalTokens);
            }

            if (HasMultiAgentHistory || PersistMultiAgentTimeline)
            {
                await PersistSavedTimelineAsync().ConfigureAwait(false);
            }
            else if (!string.IsNullOrWhiteSpace(AppDataDirectory) && !string.IsNullOrWhiteSpace(SessionId))
            {
                // A single-agent session must not shadow native history replay with a partial timeline.
                var checkpoint = new AwSavedTimelineDocument { ItemId = ItemId, MemorySessionId = SessionId, TaskMemory = _taskMemory };
                await AwMultiAgentTimelineLoader.SaveAsync(AppDataDirectory, checkpoint, memoryOnly: true, CancellationToken.None).ConfigureAwait(false);
            }

            return result;
        }
        catch (OperationCanceledException) when (WasManuallyCancelled() || cancellationToken.IsCancellationRequested)
        {
            Bridge.CancelUserTurn(epoch);
            suppressedCancel = ShouldSuppressQueuePauseOnCancel(epoch);
            if (!suppressedCancel)
            {
                RunOnUi(() =>
                {
                    if (State.QueuedPrompts.HasQueuedPrompts)
                    {
                        State.QueuedPrompts.Pause();
                    }
                });
            }

            throw;
        }
        catch (Exception ex)
        {
            Bridge.FailUserTurn(epoch, ex.Message);
            RunOnUi(() =>
            {
                if (State.QueuedPrompts.HasQueuedPrompts)
                {
                    State.QueuedPrompts.Pause();
                }
            });
            throw;
        }
        finally
        {
            lock (_turnGate)
            {
                if (ReferenceEquals(_activeTurnCts, turnCts))
                {
                    _activeTurnCts = null;
                    _activeTurnEpoch = 0;
                }

                if (_suppressPauseQueueForEpoch == epoch)
                {
                    _suppressPauseQueueForEpoch = 0;
                }
            }

            turnCts.Dispose();

            if ((completedNormally || suppressedCancel) && !_disposed)
            {
                var hasReadyQueued = false;
                RunOnUi(() => hasReadyQueued = !State.QueuedPrompts.IsQueuePaused && State.QueuedPrompts.QueuedPrompts.Count > 0);
                if (hasReadyQueued)
                {
                    ScheduleQueueDrainIfReady();
                }
                else if (completedNormally && HasPendingModelSwitch && IsConnected && !IsBusy)
                {
                    _ = EnsurePendingModelAppliedAsync(_lifetimeCts.Token);
                }
            }
        }
    }

    /// <summary>
    /// Consumes and sends <see cref="PendingInitialPrompt"/> once the session is connected. If another turn is
    /// already active, the prompt is enqueued so it runs immediately afterward without racing.
    /// </summary>
    public async Task<bool> TryDispatchPendingInitialPromptAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || !IsConnected)
        {
            return false;
        }

        if (Interlocked.CompareExchange(ref _initialPromptDispatchInFlight, 1, 0) != 0)
        {
            return false;
        }

        try
        {
            var prompt = Interlocked.Exchange(ref _pendingInitialPrompt, null);
            if (string.IsNullOrWhiteSpace(prompt) || _disposed || !IsConnected)
            {
                return false;
            }

            AwComposerSendPayload? payload = null;
            RunOnUi(() =>
            {
                payload = new AwComposerSendPayload(
                    Text: prompt,
                    Attachments: [],
                    ModeId: State.Composer.SelectedModeId,
                    CustomAgentId: State.Composer.SelectedCustomAgentId,
                    ModelId: State.Composer.SelectedModelId,
                    PermissionId: State.Composer.SelectedPermissionId,
                    EffortIndex: State.Composer.SelectedEffortIndex,
                    FastMode: State.Composer.FastMode,
                    ThinkingEnabled: State.Composer.ThinkingEnabled);
            });

            if (payload is null || _disposed || !IsConnected)
            {
                return false;
            }

            if (IsBusy)
            {
                EnqueuePrompt(payload);
                return true;
            }

            try
            {
                await SendPromptAsync(payload, cancellationToken: cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // SendPromptAsync already records a structured error turn via AwAgentTurnBridge.FailUserTurn.
                return false;
            }
        }
        finally
        {
            Volatile.Write(ref _initialPromptDispatchInFlight, 0);
            if (!_disposed && IsConnected && !IsBusy)
            {
                ScheduleQueueDrainIfReady();
            }
        }
    }

    /// <summary>Interrupts the running turn, cancels pending approvals, and drops late trailing events.</summary>
    public async Task CancelTurnAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Exchange(ref _pendingInitialPrompt, null);
        CancellationTokenSource? cts;
        long epoch;
        lock (_turnGate)
        {
            _manualCancelRequested = true;
            cts = _activeTurnCts;
            epoch = _activeTurnEpoch;
            if (_suppressPauseQueueOnCancel && epoch != 0)
            {
                _suppressPauseQueueForEpoch = epoch;
            }
        }

        Bridge.CancelAllPendingApprovals(AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionCancel));

        if (cts is not null)
        {
            try
            {
                await cts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
        }
        else if (Bridge.IsTurnActive)
        {
            Bridge.CancelUserTurn(epoch);
        }

        if (_transport is { } transport)
        {
            try
            {
                await transport.CancelAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
            {
            }
        }
    }

    /// <summary>Switches the active agent in place, restarting the transport and resetting custom-agent prompt state.</summary>
    public Task<AcpSessionStartResult> SwitchAgentAsync(
        string agentId,
        CancellationToken cancellationToken = default) =>
        SwitchAgentAsync(agentId, modelId: null, cancellationToken);

    /// <summary>
    /// Switches the active agent in place, restarting the transport, resetting custom-agent prompt state,
    /// recording an agent-switch divider when prior turns exist, and optionally selecting <paramref name="modelId"/>.
    /// </summary>
    public Task<AcpSessionStartResult> SwitchAgentAsync(
        string agentId,
        string? modelId,
        CancellationToken cancellationToken = default) =>
        SwitchAgentAsync(
            agentId,
            modelId,
            previousAgentNameOverride: null,
            addSwitchDivider: true,
            cancellationToken);

    internal async Task<AcpSessionStartResult> SwitchAgentAsync(
        string agentId,
        string? modelId,
        string? previousAgentNameOverride,
        bool addSwitchDivider,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);

        if (IsBusy)
        {
            lock (_turnGate)
            {
                _suppressPauseQueueOnCancel = true;
            }

            try
            {
                await CancelTurnAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                lock (_turnGate)
                {
                    _suppressPauseQueueOnCancel = false;
                }
            }
        }

        lock (_modelSyncGate)
        {
            _confirmedTransportModelId = null;
            _pendingModelId = string.IsNullOrWhiteSpace(modelId) ? null : modelId.Trim();
            _inFlightModelSwitchTask = null;
        }

        await DisposeTransportAsync().ConfigureAwait(false);
        _customAgentPrompt.Reset();
        ConfiguredResumeSessionId = null;

        var previousAgentId = State.AgentId;
        var previousAgentName = !string.IsNullOrWhiteSpace(previousAgentNameOverride)
            ? previousAgentNameOverride.Trim()
            : DisplayTitle;
        var isAgentChange = !string.Equals(previousAgentId, agentId, StringComparison.OrdinalIgnoreCase);

        UpdateAgentMetadataOnUi(agentId, modelId);

        var hasTimelineMessages = false;
        RunOnUi(() => hasTimelineMessages = State.Messages.Count > 0);

        if (hasTimelineMessages || _taskMemory?.Initial is not null)
        {
            // SwitchAgentAsync always starts a fresh ACP session (resumeSessionId: null), so stage a handoff
            // summary whenever prior turns exist—even when the runtime already pre-updated State.AgentId or
            // restarted the same agent on a different backend/account.
            var handoff = BuildHandoffContext(
                maxMessages: null,
                fromAgentName: previousAgentName,
                toAgentName: State.AgentName,
                isFork: false);
            if (!string.IsNullOrWhiteSpace(handoff))
            {
                PersistMultiAgentTimeline = true;
                PendingHandoffContext = handoff;
            }

            if (addSwitchDivider && isAgentChange)
            {
                HasMultiAgentHistory = true;
                PersistMultiAgentTimeline = true;
                RunOnUi(() =>
                {
                    State.Messages.Add(new AwTimelineMessageItem
                    {
                        Id = "msg-switch-" + Guid.NewGuid().ToString("N")[..8],
                        Kind = AwTimelineItemKind.System,
                        AgentId = State.AgentId,
                        AuthorName = State.AgentName,
                        Text = $"{previousAgentName} → {State.AgentName}",
                        TimestampText = DateTimeOffset.Now.ToString("HH:mm", CultureInfo.InvariantCulture),
                    });
                });
            }
        }

        var started = await StartAsync(resumeSessionId: null, cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(modelId))
        {
            var needsModelApply = false;
            lock (_modelSyncGate)
            {
                needsModelApply = !string.Equals(_confirmedTransportModelId, modelId, StringComparison.OrdinalIgnoreCase);
            }

            if (needsModelApply)
            {
                try
                {
                    await SelectModelAsync(modelId, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is AcpRpcException or InvalidOperationException or IOException or ObjectDisposedException)
                {
                }
            }
        }

        if (HasMultiAgentHistory || PersistMultiAgentTimeline)
        {
            await PersistSavedTimelineAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!_disposed && IsConnected && !IsBusy && !IsAgentSwitchInFlight)
        {
            ScheduleQueueDrainIfReady();
        }

        return started;
    }

    /// <summary>Switches the active model on the live transport and updates <see cref="AwComposerState"/>.</summary>
    public async Task SelectModelAsync(string modelId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);

        var normalized = modelId.Trim();
        lock (_modelSyncGate)
        {
            _pendingModelId = normalized;
        }

        if (_transport is { IsConnected: true })
        {
            await ApplyModelToTransportCoreAsync(
                normalized,
                allowReconnectOnCustomModel: !IsBusy,
                throwOnFailure: true,
                cancellationToken).ConfigureAwait(false);
        }

        SyncSelectedModelOnUi(normalized);
        SyncPromptSuggestionSettingsToComposer();
    }

    /// <summary>Switches the active ACP session mode on the live transport and updates <see cref="AwComposerState"/>.</summary>
    public async Task SelectModeAsync(string modeId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(modeId);

        if (_transport is { IsConnected: true } transport)
        {
            if (!string.IsNullOrWhiteSpace(Bridge.ModeConfigId))
            {
                await transport.SetConfigOptionAsync(Bridge.ModeConfigId, modeId, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await transport.SetModeAsync(modeId, cancellationToken).ConfigureAwait(false);
            }
        }

        RunOnUi(() =>
        {
            _syncingComposerFromController = true;
            try
            {
                State.Composer.SelectMode(modeId);
            }
            finally
            {
                _syncingComposerFromController = false;
            }
        });

        SyncPromptSuggestionSettingsToComposer();
    }

    /// <summary>Updates the active permission level and forwards supported mode/config changes to the transport.</summary>
    public async Task SelectPermissionAsync(string permissionId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(permissionId);

        var normalized = NormalizePermissionMode(permissionId);
        ConfiguredInitialPermissionId = normalized;
        var uiPerm = ToUiPermissionId(normalized);
        RunOnUi(() =>
        {
            _syncingComposerFromController = true;
            try
            {
                State.Composer.SelectPermission(uiPerm);
            }
            finally
            {
                _syncingComposerFromController = false;
            }
        });

        PermissionChanged?.Invoke(this, normalized);
        await ForwardPermissionToTransportAsync(uiPerm, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Selects or clears a custom agent file so the next prompt injects activation/deactivation instructions.</summary>
    public void SelectCustomAgent(string? customAgentId)
    {
        RunOnUi(() =>
        {
            if (string.IsNullOrWhiteSpace(customAgentId))
            {
                State.Composer.SelectMode(State.Composer.SelectedModeId);
            }
            else
            {
                State.Composer.SelectCustomAgent(customAgentId);
            }
        });
    }

    /// <summary>
    /// Rescans configured custom agent file locations via <see cref="AgentCustomizationService"/> (enforcing
    /// #344 project-local symlink and escaping directory link rejection) and refreshes <see cref="AwComposerState.CustomAgentChoices"/>.
    /// </summary>
    public IReadOnlyList<DiscoveredCustomization> RefreshCustomAgents(IReadOnlyList<string>? enabledLocations = null)
    {
        if (enabledLocations is not null)
        {
            _customAgentLocationsOverride = enabledLocations;
        }

        if (_customizations is null)
        {
            return [];
        }

        var locations = enabledLocations
            ?? _customAgentLocationsOverride
            ?? GetConfiguredAgentFileLocations();

        var discovered = _customizations.Discover(CustomizationKind.AgentFile, locations, State.WorkingDirectory);

        RunOnUi(() =>
        {
            _discoveredCustomAgents.Clear();
            State.Composer.CustomAgentChoices.Clear();

            var selectedId = State.Composer.SelectedCustomAgentId;
            foreach (var item in discovered)
            {
                _discoveredCustomAgents[item.Name] = item;
                State.Composer.CustomAgentChoices.Add(new AwChoiceItem(
                    Id: item.Name,
                    Label: item.DisplayName,
                    Description: item.Description,
                    Meta: item.Scope == SkillInstallScope.ProjectLocal ? "Project" : "User",
                    IsSelected: string.Equals(item.Name, selectedId, StringComparison.OrdinalIgnoreCase),
                    IsCustomAgent: true));
            }
        });

        return discovered;
    }

    /// <summary>Dismisses one background async task entry from <see cref="AwActivityTrayState"/>.</summary>
    public bool DismissBackgroundActivity(string id) => Bridge.DismissBackgroundActivity(id);

    /// <summary>Clears all background async task entries from <see cref="AwActivityTrayState"/>.</summary>
    public void ClearBackgroundActivities() => Bridge.ClearBackgroundActivities();

    /// <summary>
    /// Clears timeline messages, persisted <c>timeline.json</c>, and the stored resume session id, then restarts
    /// the transport with a fresh ACP session (<c>session/new</c>) so prior turns cannot replay back.
    /// </summary>
    public async Task ResetForFreshSessionAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        if (IsBusy)
        {
            await CancelTurnAsync(cancellationToken).ConfigureAwait(false);
        }

        lock (_modelSyncGate)
        {
            _confirmedTransportModelId = null;
            _pendingModelId = null;
            _inFlightModelSwitchTask = null;
        }

        await DisposeTransportAsync().ConfigureAwait(false);
        _customAgentPrompt.Reset();
        ConfiguredResumeSessionId = null;
        PendingHandoffContext = null;
        _taskMemory = null;
        _memoryReminder = null;
        Interlocked.Exchange(ref _pendingInitialPrompt, null);
        HasMultiAgentHistory = false;
        PersistMultiAgentTimeline = false;

        Bridge.ResetTimeline();
        ClearQueue();
        RunOnUi(() =>
        {
            State.Composer.ClearQuotes();
            State.ClearEditingTurnState(restoreDraft: false);
            State.ErrorBanner = null;
        });

        if (!string.IsNullOrWhiteSpace(AppDataDirectory))
        {
            try
            {
                File.Delete(AwMultiAgentTimelineLoader.MemoryPathFor(AppDataDirectory, ItemId));
                var path = AwMultiAgentTimelineLoader.FilePathFor(AppDataDirectory, ItemId);
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        try
        {
            await StartAsync(resumeSessionId: null, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Non-fatal: the timeline and resume id are already cleared; user can send a prompt or reconnect.
        }
    }

    /// <summary>Populates <see cref="AwComposerState.MentionPicker"/> via <see cref="AwCollabBridge"/>.</summary>
    public void RefreshMentionPicker(string? query = null)
    {
        if (_collabBridge is null)
        {
            return;
        }

        RunOnUi(() => _collabBridge.PopulateMentionPicker(State.Composer.MentionPicker, ItemId, query));
    }

    /// <summary>Binds UI callbacks on an <see cref="AwAgentGuiTabView"/> to this live session controller.</summary>
    public void BindToTabView(AwAgentGuiTabView tabView)
    {
        ArgumentNullException.ThrowIfNull(tabView);
        tabView.State = State;
        tabView.OnSend = payload => _ = SendPromptAsync(payload);
        tabView.OnEditTurnSubmitted = (messageId, payload) => _ = SendEditedTurnAsync(messageId, payload);
        tabView.OnEnqueuePrompt = payload => EnqueuePrompt(payload);
        tabView.OnSendQueuedNow = item =>
        {
            if (item is not null)
            {
                _ = SendQueuedNowAsync(item.Id);
            }
        };
        tabView.OnResumeQueue = () => _ = ResumeQueueAsync();
        tabView.OnClearQueue = ClearQueue;
        tabView.OnRemoveQueuedItem = id => RemoveQueuedPrompt(id);
        tabView.OnStop = () => _ = CancelTurnAsync();
        tabView.OnDismissBackgroundActivity = id => DismissBackgroundActivity(id);
        tabView.OnClearBackgroundActivities = ClearBackgroundActivities;
        tabView.OnReconnect = () => _ = RefreshModelsAsync();
        tabView.OnPromptSuggestionsGlobalChanged = SetGlobalPromptSuggestions;
        tabView.OnPromptSuggestionsAgentModeChanged = SetAgentPromptSuggestionsMode;
    }

    Task<bool> ICollabSessionBridge.DeliverCollabPromptAsync(
        string promptText,
        string? threadId,
        string? taskId,
        CancellationToken cancellationToken) =>
        DeliverCollabPromptInternalAsync(promptText, cancellationToken);

    Task ICollabSessionBridge.CancelActiveTurnAsync() => CancelTurnAsync();

    public string ReadRecentSummary(int maxTurns = 5)
    {
        if (_disposed || maxTurns <= 0)
        {
            return string.Empty;
        }

        List<AwTimelineMessageItem>? snapshot = null;
        if (_dispatcher is not null && !_dispatcher.CheckAccess() && !_dispatcher.IsShutDown)
        {
            try
            {
                RunOnUi(() => snapshot = SnapshotRecentMessages(maxTurns));
            }
            catch (OperationCanceledException)
            {
                return string.Empty;
            }
        }
        else
        {
            snapshot = SnapshotRecentMessages(maxTurns);
        }

        if (snapshot is null || snapshot.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        for (var i = snapshot.Count - 1; i >= 0; i--)
        {
            var msg = snapshot[i];
            var text = msg.EffectiveSearchableText.Trim();
            if (text.Length == 0)
            {
                continue;
            }

            var preview = text.Length > 200 ? text[..200] + "…" : text;
            sb.Append('[').Append(msg.Kind).Append("] ").Append(preview).Append('\n');
        }

        return sb.ToString().TrimEnd();
    }

    private List<AwTimelineMessageItem> SnapshotRecentMessages(int maxTurns)
    {
        var results = new List<AwTimelineMessageItem>(Math.Min(maxTurns, 16));
        try
        {
            for (var i = State.Messages.Count - 1; i >= 0 && results.Count < maxTurns; i--)
            {
                if (i >= State.Messages.Count)
                {
                    continue;
                }

                var msg = State.Messages[i];
                if (msg is null || msg.Kind is not (AwTimelineItemKind.User or AwTimelineItemKind.Assistant))
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(msg.EffectiveSearchableText))
                {
                    continue;
                }

                results.Add(msg);
            }
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidOperationException)
        {
            // Return whatever consistent tail items were captured before a concurrent mutation.
        }

        return results;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        State.Composer.PropertyChanged -= HandleComposerPropertyChanged;
        _settings?.Changed -= HandleSettingsChanged;

        Bridge.TitleUpdated -= HandleBridgeTitleUpdated;
        try
        {
            await _lifetimeCts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }

        _collabBridge?.UnregisterSession(ItemId);
        using (var cancelCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500)))
        {
            try
            {
                await CancelTurnAsync(cancelCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        await DisposeTransportAsync().ConfigureAwait(false);
        if (_activityService is not null)
        {
            PostOnUi(() => _activityService.ReportExit(ItemId));
        }

        _lifetimeCts.Dispose();
        _idleGate.Dispose();
        Bridge.Dispose();
    }

    private async Task<bool> DeliverCollabPromptInternalAsync(string promptText, CancellationToken cancellationToken)
    {
        if (_disposed || !IsConnected)
        {
            return false;
        }

        // The sending session is told the delivery failed; queueing it here would run it later without that session knowing.
        var decision = CheckTurnBudget(isBackground: true);
        if (!decision.Allowed)
        {
            RunOnUi(() => State.ErrorBanner = AwUsageBudgetText.Reason(decision));
            return false;
        }

        try
        {
            await SendPromptCoreAsync(promptText, attachments: null, mentions: null, quotes: null, decision.OverrideModelId, cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private DiscoveredCustomization? ResolveSelectedCustomAgent()
    {
        var selectedId = State.Composer.SelectedCustomAgentId;
        if (string.IsNullOrWhiteSpace(selectedId))
        {
            return null;
        }

        if (_discoveredCustomAgents.TryGetValue(selectedId, out var found))
        {
            return found;
        }

        // Rescan on demand if the selection was set before RefreshCustomAgents ran.
        RefreshCustomAgents(_customAgentLocationsOverride);
        return _discoveredCustomAgents.GetValueOrDefault(selectedId);
    }

    private CustomAgentPromptTracker.PendingPrompt? PrepareCustomAgentPrompt(DiscoveredCustomization? agent)
    {
        try
        {
            var rejectLinks = agent?.Scope == SkillInstallScope.ProjectLocal;
            return _customAgentPrompt.Prepare(
                agent?.Name,
                agent?.DisplayName,
                agent?.SourcePath,
                path => AgentCustomizationService.ReadBounded(path, rejectLinks));
        }
        catch (InvalidDataException ex) when (agent is not null)
        {
            throw new InvalidDataException(
                AppLangResources.Format(AppLangResourceKind.AgentGuiCustomAgentUnreadable, (object?)agent.DisplayName),
                ex);
        }
    }

    private IReadOnlyList<string> GetConfiguredAgentFileLocations()
    {
        if (_settings is null)
        {
            return [];
        }

        return _settings.Current.Agents.Customizations.AgentFileLocations
            .Where(static l => l.Enabled && !string.IsNullOrWhiteSpace(l.Path))
            .Select(static l => l.Path)
            .ToList();
    }

    private void UpdateAgentMetadataOnUi(string agentId, string? requestedModelId = null)
    {
        var def = _catalog?.Find(agentId);
        var resolvedId = def?.Id ?? agentId;
        var resolvedName = def?.Name ?? resolvedId;

        RunOnUi(() =>
        {
            _syncingComposerFromController = true;
            try
            {
                State.AgentId = resolvedId;
                State.AgentName = resolvedName;
                if (def is not null)
                {
                    State.AcpProtocolBadgeText = def.SupportsAcp ? "ACP" : "CLI";
                    State.SourceLabel = def.OriginName ?? (def.IsCustom ? "Custom" : "Built-in");
                }

                State.Composer.EnginePicker.SelectedEngineId = resolvedId;

                if (State.Composer.EnginePicker.Engines.Count == 0)
                {
                    State.Composer.EnginePicker.Engines.Add(new AwEngineTabItem(
                        Id: resolvedId,
                        Name: resolvedName,
                        AgentId: resolvedId,
                        IsRunning: true));
                }

                if (!string.IsNullOrWhiteSpace(requestedModelId))
                {
                    var matched = State.Composer.EnginePicker.Models.FirstOrDefault(m =>
                        string.Equals(m.EngineId, resolvedId, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(m.Id, requestedModelId, StringComparison.Ordinal));
                    State.Composer.SelectedModelId = requestedModelId;
                    State.Composer.SelectedModelLabel = matched?.Label ?? requestedModelId;
                    State.Composer.SelectedModelIconKey = matched?.ModelIconKey
                        ?? ModelIcons.KeyFor(requestedModelId)
                        ?? resolvedId;
                    State.Composer.EnginePicker.SelectModel(requestedModelId, resolvedId);
                    State.Composer.ShowModelSelector = true;
                }
                else
                {
                    State.Composer.SelectedModelIconKey = ModelIcons.KeyFor(State.Composer.SelectedModelId)
                        ?? resolvedId;
                }
            }
            finally
            {
                _syncingComposerFromController = false;
            }
        });

        SyncPromptSuggestionSettingsToComposer();
    }

    private void HandleBridgeTitleUpdated(object? sender, string title) =>
        SessionTitleUpdated?.Invoke(this, title);

    private void HandleComposerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed || _syncingComposerFromController || Bridge.IsSyncingComposer)
        {
            return;
        }

        if (e.PropertyName == nameof(AwComposerState.SelectedModelId))
        {
            if (State.Composer.IsSuppressingModelTransportSync)
            {
                return;
            }

            var modelId = State.Composer.SelectedModelId;
            if (!string.IsNullOrWhiteSpace(modelId))
            {
                var normalized = modelId.Trim();
                if (IsConnected)
                {
                    ScheduleModelSwitch(normalized, allowReconnectOnCustomModel: !IsBusy);
                }
                else
                {
                    lock (_modelSyncGate)
                    {
                        _pendingModelId = normalized;
                    }
                }
            }

            return;
        }

        if (e.PropertyName == nameof(AwComposerState.SelectedPermissionId))
        {
            var permId = State.Composer.SelectedPermissionId;
            if (!string.IsNullOrWhiteSpace(permId))
            {
                var normalized = NormalizePermissionMode(permId);
                ConfiguredInitialPermissionId = normalized;
                PermissionChanged?.Invoke(this, normalized);
                if (IsConnected)
                {
                    _ = ForwardSafelyAsync(() => ForwardPermissionToTransportAsync(permId, _lifetimeCts.Token));
                }
            }

            return;
        }

        if (!IsConnected)
        {
            return;
        }

        switch (e.PropertyName)
        {

            case nameof(AwComposerState.SelectedModeId):
                var modeId = State.Composer.SelectedModeId;
                if (!string.IsNullOrWhiteSpace(modeId))
                {
                    _ = ForwardSafelyAsync(() =>
                    {
                        var transport = _transport;
                        if (transport is not { IsConnected: true })
                        {
                            return Task.CompletedTask;
                        }

                        return !string.IsNullOrWhiteSpace(Bridge.ModeConfigId)
                            ? transport.SetConfigOptionAsync(Bridge.ModeConfigId, modeId, _lifetimeCts.Token)
                            : transport.SetModeAsync(modeId, _lifetimeCts.Token);
                    });
                }

                break;

            case nameof(AwComposerState.SelectedEffortIndex):
                if (!string.IsNullOrWhiteSpace(Bridge.EffortConfigId)
                    && ResolveSelectedEffortWireValue() is { Length: > 0 } effortValue)
                {
                    var configId = Bridge.EffortConfigId;
                    _ = ForwardSafelyAsync(() =>
                        _transport is { IsConnected: true } t
                            ? t.SetConfigOptionAsync(configId, effortValue, _lifetimeCts.Token)
                            : Task.CompletedTask);
                }

                break;

            case nameof(AwComposerState.FastMode):
                if (!string.IsNullOrWhiteSpace(Bridge.FastConfigId))
                {
                    var fastConfigId = Bridge.FastConfigId;
                    var isFast = State.Composer.FastMode;
                    _ = ForwardSafelyAsync(() =>
                    {
                        if (_transport is not { IsConnected: true } t)
                        {
                            return Task.CompletedTask;
                        }

                        return Bridge.FastConfigIsBoolean
                            ? t.SetBooleanConfigOptionAsync(fastConfigId, isFast, _lifetimeCts.Token)
                            : t.SetConfigOptionAsync(fastConfigId, isFast ? "true" : "false", _lifetimeCts.Token);
                    });
                }

                break;

            case nameof(AwComposerState.ThinkingEnabled):
                if (!string.IsNullOrWhiteSpace(Bridge.ThinkingConfigId))
                {
                    var thinkingConfigId = Bridge.ThinkingConfigId;
                    var thinking = State.Composer.ThinkingEnabled;
                    _ = ForwardSafelyAsync(() =>
                        _transport is { IsConnected: true } t
                            ? t.SetBooleanConfigOptionAsync(thinkingConfigId, thinking, _lifetimeCts.Token)
                            : Task.CompletedTask);
                }

                break;
        }
    }

    private async Task ForwardPermissionToTransportAsync(string permissionId, CancellationToken cancellationToken)
    {
        if (_transport is not { IsConnected: true } transport)
        {
            return;
        }

        var normalized = NormalizePermissionMode(permissionId);
        var def = _catalog?.Find(State.AgentId);
        var permMap = def?.Acp?.PermissionModes;
        string? mappedWireValue = null;
        if (permMap is { Count: > 0 }
            && permMap.TryGetValue(normalized, out var wire)
            && !string.IsNullOrWhiteSpace(wire))
        {
            mappedWireValue = wire;
        }
        else if (permMap is null || permMap.Count == 0)
        {
            mappedWireValue = permissionId;
        }
        else if (((string.Equals(normalized, PermissionModes.Full, StringComparison.OrdinalIgnoreCase)
                    && def?.Acp?.FullAccessArgs is { Count: > 0 })
                || string.Equals(normalized, PermissionModes.DontAsk, StringComparison.OrdinalIgnoreCase))
            && permMap.TryGetValue(PermissionModes.Default, out var nativeDefault)
            && !string.IsNullOrWhiteSpace(nativeDefault))
        {
            // Client-side Full/DontAsk handle prompts in Octopus while moving the adapter off non-default modes (e.g. plan/accept-edits).
            var reportedMode = GetReportedNativePermissionMode(transport);
            if (!string.IsNullOrWhiteSpace(reportedMode)
                && string.Equals(reportedMode, nativeDefault, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            mappedWireValue = nativeDefault;
        }

        if (string.IsNullOrWhiteSpace(mappedWireValue))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(Bridge.PermissionConfigId))
        {
            await transport.SetConfigOptionAsync(Bridge.PermissionConfigId, mappedWireValue, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (transport.Modes?.AvailableModes.Any(m => string.Equals(m.Id, mappedWireValue, StringComparison.OrdinalIgnoreCase)) == true)
        {
            await transport.SetModeAsync(mappedWireValue, cancellationToken).ConfigureAwait(false);
        }
        else if (transport.Modes?.AvailableModes.Any(m => string.Equals(m.Id, permissionId, StringComparison.Ordinal)) == true)
        {
            await transport.SetModeAsync(permissionId, cancellationToken).ConfigureAwait(false);
        }
    }

    private string? GetReportedNativePermissionMode(IAwAgentTransport transport)
    {
        if (!string.IsNullOrWhiteSpace(Bridge.PermissionConfigId))
        {
            var opt = transport.ConfigOptions.FirstOrDefault(c =>
                string.Equals(c.Id, Bridge.PermissionConfigId, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(opt?.CurrentValue))
            {
                return opt.CurrentValue;
            }

            return Bridge.GetReportedNativePermissionMode();
        }

        return !string.IsNullOrWhiteSpace(transport.Modes?.CurrentModeId)
            ? transport.Modes.CurrentModeId
            : Bridge.GetReportedNativePermissionMode();
    }

    private async Task ForwardSafelyAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is AcpRpcException or OperationCanceledException or ObjectDisposedException or InvalidOperationException or IOException)
        {
        }
    }

    private void ScheduleModelSwitch(string modelId, bool allowReconnectOnCustomModel)
    {
        Task switchTask;
        lock (_modelSyncGate)
        {
            _pendingModelId = modelId;
            switchTask = ApplyModelToTransportCoreAsync(
                modelId,
                allowReconnectOnCustomModel,
                throwOnFailure: false,
                _lifetimeCts.Token);
            _inFlightModelSwitchTask = switchTask;
        }

        _ = switchTask;
    }

    private async Task EnsurePendingModelAppliedAsync(CancellationToken cancellationToken)
    {
        if (_disposed || !IsConnected)
        {
            return;
        }

        Task? inFlight;
        lock (_modelSyncGate)
        {
            inFlight = _inFlightModelSwitchTask;
        }

        if (inFlight is { IsCompleted: false })
        {
            try
            {
                await inFlight.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
            }
        }

        if (_disposed || !IsConnected)
        {
            return;
        }

        string? targetModelId = null;
        lock (_modelSyncGate)
        {
            if (!string.IsNullOrWhiteSpace(_pendingModelId))
            {
                targetModelId = _pendingModelId;
            }
        }

        if (string.IsNullOrWhiteSpace(targetModelId))
        {
            return;
        }

        await ApplyModelToTransportCoreAsync(
            targetModelId,
            allowReconnectOnCustomModel: true,
            throwOnFailure: false,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task ApplyModelToTransportCoreAsync(
        string modelId,
        bool allowReconnectOnCustomModel,
        bool throwOnFailure,
        CancellationToken cancellationToken)
    {
        var transport = _transport;
        if (_disposed || transport is not { IsConnected: true })
        {
            return;
        }

        var transportModelId = ApplyModelPrefixIfNeeded(modelId, ModelPrefix) ?? modelId;
        var succeeded = false;
        var rejectedByAdapter = false;
        try
        {
            if (!string.IsNullOrWhiteSpace(Bridge.ModelConfigId))
            {
                await transport.SetConfigOptionAsync(Bridge.ModelConfigId, transportModelId, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await transport.SetModelAsync(transportModelId, cancellationToken).ConfigureAwait(false);
            }

            rejectedByAdapter = WasModelSwitchRejectedByAdapter(transport, transportModelId);
            succeeded = !rejectedByAdapter;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (AcpRpcException)
        {
            rejectedByAdapter = true;
            if (throwOnFailure && !(allowReconnectOnCustomModel && SupportsReconnectOnCustomModelSwitch() && !_reconnectingForCustomModel))
            {
                throw;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException or IOException)
        {
            if (throwOnFailure)
            {
                throw;
            }

            return;
        }

        if (rejectedByAdapter
            && allowReconnectOnCustomModel
            && SupportsReconnectOnCustomModelSwitch()
            && !_reconnectingForCustomModel)
        {
            await ReconnectForCustomModelAsync(modelId, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (succeeded)
        {
            lock (_modelSyncGate)
            {
                _confirmedTransportModelId = transportModelId;
                if (string.Equals(_pendingModelId, modelId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(_pendingModelId, transportModelId, StringComparison.OrdinalIgnoreCase))
                {
                    _pendingModelId = null;
                }
            }

            SyncSelectedModelOnUi(transportModelId);
            SyncPromptSuggestionSettingsToComposer();
        }
    }

    private async Task ReconnectForCustomModelAsync(string modelId, CancellationToken cancellationToken)
    {
        if (_disposed || _reconnectingForCustomModel)
        {
            return;
        }

        _reconnectingForCustomModel = true;
        try
        {
            SyncSelectedModelOnUi(modelId);
            var resumeId = SessionId ?? ConfiguredResumeSessionId;
            await StartCoreAsync(
                resumeId,
                cancellationToken,
                preserveExistingTimeline: State.Messages.Count > 0).ConfigureAwait(false);

            lock (_modelSyncGate)
            {
                _confirmedTransportModelId = modelId;
                if (string.Equals(_pendingModelId, modelId, StringComparison.OrdinalIgnoreCase))
                {
                    _pendingModelId = null;
                }
            }

            SyncSelectedModelOnUi(modelId);
            SyncPromptSuggestionSettingsToComposer();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
        }
        finally
        {
            _reconnectingForCustomModel = false;
        }
    }

    private void SyncSelectedModelOnUi(string modelId)
    {
        RunOnUi(() =>
        {
            _syncingComposerFromController = true;
            try
            {
                State.Composer.EnginePicker.SelectModel(modelId, State.AgentId);
                var matched = State.Composer.EnginePicker.Models.FirstOrDefault(m =>
                        string.Equals(m.EngineId, State.AgentId, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase))
                    ?? State.Composer.EnginePicker.Models.FirstOrDefault(m =>
                        string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase));
                State.Composer.SelectedModelId = modelId;
                State.Composer.SelectedModelLabel = matched?.Label ?? modelId;
                State.Composer.SelectedModelIconKey = matched?.ModelIconKey
                    ?? ModelIcons.KeyFor(modelId)
                    ?? State.AgentId;
                if (string.Equals(State.Composer.EnginePicker.SelectedEngineId, State.AgentId, StringComparison.OrdinalIgnoreCase))
                {
                    State.Composer.EnginePicker.PreviewEffortModelLabel = State.Composer.SelectedModelLabel;
                    State.Composer.EnginePicker.PreviewEffortModelIconKey = State.Composer.SelectedModelIconKey;
                }
            }
            finally
            {
                _syncingComposerFromController = false;
            }
        });
    }

    private static string? ApplyModelPrefixIfNeeded(string? modelId, string? prefix)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        var trimmed = modelId.Trim();
        if (string.IsNullOrWhiteSpace(prefix)
            || trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        return prefix + trimmed;
    }

    private async Task ApplyInitialLaunchPreferencesAsync(
        IAwAgentTransport transport,
        AcpSessionStartResult started,
        string? explicitInitialModelId,
        string? effectiveInitialModelId,
        string? explicitInitialEffortId,
        bool? explicitInitialFastMode,
        string? explicitInitialPermissionId,
        CancellationToken cancellationToken)
    {
        if (_disposed || !transport.IsConnected)
        {
            return;
        }

        // 1. Model: enforce the requested launch/profile model whenever the ACP adapter started on a different default
        // (e.g. codex-acp starting on the first catalog entry instead of the user's pinned model).
        if (!string.IsNullOrWhiteSpace(effectiveInitialModelId))
        {
            var reported = GetTransportReportedModelId(transport, started);
            var advertisedMatch = ResolveAdvertisedModelId(transport, started, effectiveInitialModelId, explicitInitialModelId);
            var targetModel = advertisedMatch ?? (explicitInitialModelId is not null ? effectiveInitialModelId : null);
            if (!string.IsNullOrWhiteSpace(targetModel)
                && !string.Equals(reported, targetModel, StringComparison.OrdinalIgnoreCase))
            {
                await ApplyModelToTransportCoreAsync(
                    targetModel,
                    allowReconnectOnCustomModel: false,
                    throwOnFailure: false,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        // 2. Effort: apply explicit launch/profile effort if the session started on a different default.
        if (!string.IsNullOrWhiteSpace(explicitInitialEffortId)
            && !string.IsNullOrWhiteSpace(Bridge.EffortConfigId)
            && Bridge.EffortOptionValues.Count > 0)
        {
            var targetIdx = -1;
            for (var i = 0; i < Bridge.EffortOptionValues.Count; i++)
            {
                if (string.Equals(Bridge.EffortOptionValues[i], explicitInitialEffortId, StringComparison.OrdinalIgnoreCase))
                {
                    targetIdx = i;
                    break;
                }
            }

            if (targetIdx >= 0 && targetIdx != State.Composer.SelectedEffortIndex)
            {
                var wireEffort = Bridge.EffortOptionValues[targetIdx];
                try
                {
                    await transport.SetConfigOptionAsync(Bridge.EffortConfigId, wireEffort, cancellationToken).ConfigureAwait(false);
                    RunOnUi(() =>
                    {
                        _syncingComposerFromController = true;
                        try
                        {
                            State.Composer.SelectedEffortIndex = targetIdx;
                            State.Composer.EnginePicker.EffortIndex = targetIdx;
                        }
                        finally
                        {
                            _syncingComposerFromController = false;
                        }
                    });
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is AcpRpcException or ObjectDisposedException or InvalidOperationException or IOException)
                {
                }
            }
        }

        // 3. Fast mode: apply explicit launch/profile fast mode preference.
        if (explicitInitialFastMode is { } targetFast
            && !string.IsNullOrWhiteSpace(Bridge.FastConfigId)
            && State.Composer.FastMode != targetFast)
        {
            try
            {
                if (Bridge.FastConfigIsBoolean)
                {
                    await transport.SetBooleanConfigOptionAsync(Bridge.FastConfigId, targetFast, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await transport.SetConfigOptionAsync(Bridge.FastConfigId, targetFast ? "true" : "false", cancellationToken).ConfigureAwait(false);
                }

                RunOnUi(() =>
                {
                    _syncingComposerFromController = true;
                    try
                    {
                        State.Composer.FastMode = targetFast;
                        State.Composer.EnginePicker.FastMode = targetFast;
                    }
                    finally
                    {
                        _syncingComposerFromController = false;
                    }
                });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is AcpRpcException or ObjectDisposedException or InvalidOperationException or IOException)
            {
            }
        }

        // 4. Permission: apply explicit launch/profile/default permission mode if the adapter started on a different mode.
        if (!string.IsNullOrWhiteSpace(explicitInitialPermissionId))
        {
            var targetPerm = NormalizePermissionMode(explicitInitialPermissionId);
            var currentPerm = NormalizePermissionMode(State.Composer.SelectedPermissionId);
            if (!string.Equals(targetPerm, currentPerm, StringComparison.OrdinalIgnoreCase))
            {
                var uiPerm = ToUiPermissionId(targetPerm);
                try
                {
                    await ForwardPermissionToTransportAsync(uiPerm, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is AcpRpcException or ObjectDisposedException or InvalidOperationException or IOException)
                {
                }

                RunOnUi(() =>
                {
                    _syncingComposerFromController = true;
                    try
                    {
                        State.Composer.SelectPermission(uiPerm);
                    }
                    finally
                    {
                        _syncingComposerFromController = false;
                    }
                });
            }
        }
    }

    private string? ResolveAdvertisedModelId(
        IAwAgentTransport transport,
        AcpSessionStartResult started,
        string effectiveModelId,
        string? unprefixedModelId)
    {
        var configOptions = started.ConfigOptions.Count > 0 ? started.ConfigOptions : transport.ConfigOptions;
        var modelOpt = !string.IsNullOrWhiteSpace(Bridge.ModelConfigId)
            ? configOptions.FirstOrDefault(c => string.Equals(c.Id, Bridge.ModelConfigId, StringComparison.OrdinalIgnoreCase))
            : configOptions.FirstOrDefault(c =>
                string.Equals(c.Category, "model", StringComparison.OrdinalIgnoreCase)
                || string.Equals(c.Id, "model", StringComparison.OrdinalIgnoreCase));
        if (modelOpt is { Options.Count: > 0 })
        {
            foreach (var opt in modelOpt.Options)
            {
                if (string.Equals(opt.Value, effectiveModelId, StringComparison.OrdinalIgnoreCase))
                {
                    return opt.Value;
                }
            }

            if (!string.IsNullOrWhiteSpace(unprefixedModelId))
            {
                foreach (var opt in modelOpt.Options)
                {
                    if (string.Equals(opt.Value, unprefixedModelId, StringComparison.OrdinalIgnoreCase))
                    {
                        return opt.Value;
                    }
                }
            }

            var definition = _catalog?.Find(State.AgentId);
            var dialect = AcpDialectRegistry.Shared.Resolve(definition?.Acp?.Dialect);
            var resolved = dialect.ResolveModelConfigValue(effectiveModelId, modelOpt.Options);
            if (!string.IsNullOrWhiteSpace(resolved)
                && modelOpt.Options.Any(o => string.Equals(o.Value, resolved, StringComparison.OrdinalIgnoreCase)))
            {
                return resolved;
            }
        }

        var models = started.Models ?? transport.Models;
        if (models is { AvailableModels.Count: > 0 })
        {
            foreach (var model in models.AvailableModels)
            {
                if (string.Equals(model.ModelId, effectiveModelId, StringComparison.OrdinalIgnoreCase))
                {
                    return model.ModelId;
                }
            }

            if (!string.IsNullOrWhiteSpace(unprefixedModelId))
            {
                foreach (var model in models.AvailableModels)
                {
                    if (string.Equals(model.ModelId, unprefixedModelId, StringComparison.OrdinalIgnoreCase))
                    {
                        return model.ModelId;
                    }
                }
            }
        }

        return null;
    }

    private bool SupportsReconnectOnCustomModelSwitch()
    {
        var definition = _catalog?.Find(State.AgentId);
        return definition is not null
            && AcpDialectRegistry.Shared.Resolve(definition.Acp?.Dialect).ReconnectOnCustomModelSwitch;
    }

    private bool WasModelSwitchRejectedByAdapter(IAwAgentTransport transport, string requestedModelId)
    {
        var definition = _catalog?.Find(State.AgentId);
        var dialect = AcpDialectRegistry.Shared.Resolve(definition?.Acp?.Dialect);

        var modelOpt = !string.IsNullOrWhiteSpace(Bridge.ModelConfigId)
            ? transport.ConfigOptions.FirstOrDefault(c => string.Equals(c.Id, Bridge.ModelConfigId, StringComparison.OrdinalIgnoreCase))
            : transport.ConfigOptions.FirstOrDefault(c =>
                string.Equals(c.Category, "model", StringComparison.OrdinalIgnoreCase)
                || string.Equals(c.Id, "model", StringComparison.OrdinalIgnoreCase));
        if (modelOpt is not null && !string.IsNullOrWhiteSpace(modelOpt.CurrentValue))
        {
            var aliased = dialect.ChatModelIdAliases?.GetValueOrDefault(requestedModelId) ?? requestedModelId;
            var expected = dialect.ResolveModelConfigValue(aliased, modelOpt.Options) ?? aliased;
            return !string.Equals(modelOpt.CurrentValue, requestedModelId, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(modelOpt.CurrentValue, expected, StringComparison.OrdinalIgnoreCase);
        }

        if (transport.Models is { CurrentModelId.Length: > 0 } models
            && models.AvailableModels.Count > 0
            && !models.AvailableModels.Any(m => string.Equals(m.ModelId, requestedModelId, StringComparison.OrdinalIgnoreCase)))
        {
            return !string.Equals(models.CurrentModelId, requestedModelId, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static string? GetTransportReportedModelId(IAwAgentTransport transport, AcpSessionStartResult started)
    {
        var configOptions = started.ConfigOptions.Count > 0 ? started.ConfigOptions : transport.ConfigOptions;
        var modelOpt = configOptions.FirstOrDefault(c =>
            string.Equals(c.Category, "model", StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Id, "model", StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(modelOpt?.CurrentValue))
        {
            return modelOpt.CurrentValue;
        }

        var models = started.Models ?? transport.Models;
        if (!string.IsNullOrWhiteSpace(models?.CurrentModelId))
        {
            return models.CurrentModelId;
        }

        return null;
    }

    private string? ResolveSelectedEffortWireValue()
    {
        var idx = State.Composer.SelectedEffortIndex;
        if (Bridge.EffortOptionValues.Count > 0 && idx >= 0 && idx < Bridge.EffortOptionValues.Count)
        {
            return Bridge.EffortOptionValues[idx];
        }

        var catalogEfforts = _catalog?.Find(State.AgentId)?.Capabilities.Effort?.Options;
        if (catalogEfforts is { Count: > 0 } && idx >= 0 && idx < catalogEfforts.Count)
        {
            return catalogEfforts[idx].Id;
        }

        return null;
    }

    private async Task<IReadOnlyList<AgentSessionInfo>> ListLocalSessionsAsync(
        IAgentSessionService? sessionService,
        CancellationToken cancellationToken)
    {
        var definition = _catalog?.Find(State.AgentId);
        if (sessionService is not null && definition is not null && sessionService.CanRead(definition.Id))
        {
            try
            {
                var group = await sessionService.ListAsync(definition, State.WorkingDirectory, cancellationToken).ConfigureAwait(false);
                return group.Accounts.SelectMany(static a => a.Sessions).ToList();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
        }

        var home = ResolveUserHome();
        if (string.Equals(State.AgentId, AgySessionSource.Id, StringComparison.OrdinalIgnoreCase))
        {
            var agy = new AgySessionSource();
            var dir = ResolveEnvValue(_transport?.LaunchEnvironment ?? AccountEnvironment, "ANTIGRAVITY_CLI_HOME")
                ?? ResolveEnvValue(_transport?.LaunchEnvironment ?? AccountEnvironment, "AGY_HOME")
                ?? agy.DefaultDirectory(home);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                return await agy.ListAsync(dir, State.WorkingDirectory, cancellationToken).ConfigureAwait(false);
            }
        }
        else if (string.Equals(State.AgentId, "claude", StringComparison.OrdinalIgnoreCase))
        {
            var dir = ResolveEnvValue(_transport?.LaunchEnvironment, "CLAUDE_CONFIG_DIR") ?? Path.Combine(home, ".claude");
            if (Directory.Exists(dir))
            {
                return await new ClaudeSessionSource().ListAsync(dir, State.WorkingDirectory, cancellationToken).ConfigureAwait(false);
            }
        }
        else if (string.Equals(State.AgentId, "codex", StringComparison.OrdinalIgnoreCase))
        {
            var dir = ResolveEnvValue(_transport?.LaunchEnvironment, "CODEX_HOME") ?? Path.Combine(home, ".codex");
            if (Directory.Exists(dir))
            {
                return await new CodexSessionSource().ListAsync(dir, State.WorkingDirectory, cancellationToken).ConfigureAwait(false);
            }
        }
        else if (string.Equals(State.AgentId, GrokSessionSource.Id, StringComparison.OrdinalIgnoreCase))
        {
            var dir = ResolveEnvValue(_transport?.LaunchEnvironment, "GROK_HOME") ?? Path.Combine(home, ".grok");
            if (Directory.Exists(dir))
            {
                return await new GrokSessionSource().ListAsync(dir, State.WorkingDirectory, cancellationToken).ConfigureAwait(false);
            }
        }

        return [];
    }

    private async Task<IReadOnlyList<SessionTurn>?> ReadLocalTranscriptTurnsAsync(
        string sessionId,
        IReadOnlyDictionary<string, string>? environment,
        IAgentSessionService? sessionService,
        CancellationToken cancellationToken)
    {
        var effectiveEnv = environment ?? AccountEnvironment;
        var home = ResolveUserHome();

        if (string.Equals(State.AgentId, AgySessionSource.Id, StringComparison.OrdinalIgnoreCase))
        {
            var agySource = new AgySessionSource();
            var agyDir = ResolveEnvValue(effectiveEnv, "ANTIGRAVITY_CLI_HOME")
                ?? ResolveEnvValue(effectiveEnv, "AGY_HOME")
                ?? agySource.DefaultDirectory(home);
            if (!string.IsNullOrWhiteSpace(agyDir))
            {
                var transcriptPath = Path.Combine(agyDir, "brain", sessionId, ".system_generated", "logs", "transcript.jsonl");
                if (File.Exists(transcriptPath))
                {
                    var now = DateTimeOffset.UtcNow;
                    var stub = new AgentSessionInfo(AgySessionSource.Id, agyDir, sessionId, sessionId, now, now, 0, null, null, transcriptPath, State.WorkingDirectory);
                    var transcript = await agySource.ReadAsync(stub, cancellationToken).ConfigureAwait(false);
                    return transcript.Turns;
                }
            }
        }

        if (string.Equals(State.AgentId, "codex", StringComparison.OrdinalIgnoreCase))
        {
            return await Task.Run(() =>
            {
                var codexHome = ResolveEnvValue(effectiveEnv, "CODEX_HOME") ?? Path.Combine(home, ".codex");
                var rolloutPath = CodexSessionLocator.FindRolloutFile(codexHome, sessionId);
                if (rolloutPath is null)
                {
                    var other = CodexSessionLocator.FindOtherDirectory(home, AppDataDirectory, codexHome, sessionId);
                    if (other is not null)
                    {
                        rolloutPath = CodexSessionLocator.FindRolloutFile(other, sessionId);
                    }
                }

                return rolloutPath is null ? null : CodexSessionSource.ReadTurnsFromFile(rolloutPath, cancellationToken);
            }, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(State.AgentId, "claude", StringComparison.OrdinalIgnoreCase))
        {
            return await Task.Run(() =>
            {
                var configDir = ResolveEnvValue(effectiveEnv, "CLAUDE_CONFIG_DIR");
                var effectiveDir = string.IsNullOrWhiteSpace(configDir) ? Path.Combine(home, ".claude") : configDir;
                var transcriptPath = ClaudeSessionLocator.FindTranscriptFile(effectiveDir, State.WorkingDirectory, sessionId);
                if (transcriptPath is null)
                {
                    var other = ClaudeSessionLocator.FindOtherDirectory(home, configDir, State.WorkingDirectory, sessionId, AppDataDirectory);
                    if (other is not null)
                    {
                        transcriptPath = ClaudeSessionLocator.FindTranscriptFile(other, State.WorkingDirectory, sessionId);
                    }
                }

                return transcriptPath is null ? null : ClaudeSessionSource.ReadTurnsFromFile(transcriptPath, cancellationToken);
            }, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(State.AgentId, GrokSessionSource.Id, StringComparison.OrdinalIgnoreCase))
        {
            return await Task.Run(() =>
            {
                var grokHome = ResolveEnvValue(effectiveEnv, "GROK_HOME") ?? Path.Combine(home, ".grok");
                var updatesPath = GrokSessionSource.FindUpdatesFile(grokHome, sessionId);
                return updatesPath is null ? null : GrokSessionSource.ReadTurnsFromFile(updatesPath, cancellationToken);
            }, cancellationToken).ConfigureAwait(false);
        }

        if (sessionService is not null && _catalog?.Find(State.AgentId) is { } def && sessionService.CanRead(def.Id))
        {
            var group = await sessionService.ListAsync(def, State.WorkingDirectory, cancellationToken).ConfigureAwait(false);
            var matched = group.Accounts
                .SelectMany(static a => a.Sessions)
                .FirstOrDefault(s => string.Equals(s.SessionId, sessionId, StringComparison.Ordinal));
            if (matched is not null)
            {
                var transcript = await sessionService.ReadAsync(matched, cancellationToken).ConfigureAwait(false);
                return transcript.Turns;
            }
        }

        return null;
    }

    private string ResolveUserHome() =>
        !string.IsNullOrWhiteSpace(UserHomeDirectory)
            ? UserHomeDirectory
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static string? ResolveEnvValue(IReadOnlyDictionary<string, string>? env, string key)
    {
        if (env is null || env.Count == 0)
        {
            return null;
        }

        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        foreach (var (k, v) in env)
        {
            if (comparer.Equals(k, key) && !string.IsNullOrWhiteSpace(v))
            {
                return v;
            }
        }

        return null;
    }

    internal static string NormalizePermissionMode(string? permissionId) =>
        permissionId?.Trim() switch
        {
            "bypassPermissions" or "full" => PermissionModes.Full,
            "acceptEdits" => PermissionModes.AcceptEdits,
            "dontAsk" => PermissionModes.DontAsk,
            "plan" => PermissionModes.Plan,
            "auto" => PermissionModes.Auto,
            _ => PermissionModes.Default,
        };

    internal static string ToUiPermissionId(string? permissionMode) =>
        NormalizePermissionMode(permissionMode) switch
        {
            PermissionModes.Full => "bypassPermissions",
            var mode => mode,
        };

    private bool WasManuallyCancelled()
    {
        lock (_turnGate)
        {
            return _manualCancelRequested;
        }
    }

    private bool ShouldSuppressQueuePauseOnCancel(long epoch)
    {
        lock (_turnGate)
        {
            return _suppressPauseQueueOnCancel
                || (epoch != 0 && _suppressPauseQueueForEpoch == epoch);
        }
    }

    private Task<AcpSessionStartResult> StartWithTimelinePreservationAsync(
        string? resumeSessionId,
        CancellationToken cancellationToken)
    {
        TaskCompletionSource<AcpSessionStartResult> start;
        lock (_connectGate)
        {
            start = ReserveConnectLocked();
        }

        _ = CompleteStartAsync(start, resumeSessionId, cancellationToken, preserveExistingTimeline: true);
        return start.Task;
    }

    private IReadOnlyList<AcpMcpServerConfig> ResolveSessionMcpServers()
    {
        var merged = new List<AcpMcpServerConfig>();
        var indexByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        void AddRange(IReadOnlyList<AcpMcpServerConfig>? list)
        {
            if (list is null || list.Count == 0)
            {
                return;
            }

            foreach (var cfg in list)
            {
                if (cfg is null || !cfg.Enabled || string.IsNullOrWhiteSpace(cfg.Name))
                {
                    continue;
                }

                var key = BotCatalog.NormalizeMcpServerName(cfg.Name);
                if (string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                if (indexByName.TryGetValue(key, out var existingIdx))
                {
                    merged[existingIdx] = cfg;
                }
                else
                {
                    indexByName[key] = merged.Count;
                    merged.Add(cfg);
                }
            }
        }

        if (_settings is { Current.Agents: { } agentSettings })
        {
            var legacy = McpConfigInjector.FilterLegacyAcpServers(agentSettings.AcpMcpServers, SessionMcpServerNames);
            var user = new McpConfigInjector().ResolveForAgent(
                agentSettings.McpServers,
                State.AgentId,
                State.WorkingDirectory,
                SessionMcpServerNames);
            AddRange(legacy);
            AddRange(user);
        }

        if (McpServerResolver is not null)
        {
            AddRange(McpServerResolver(State.AgentId, State.WorkingDirectory));
        }

        if (ExtraMcpServersProvider is { } extraProvider)
        {
            try
            {
                AddRange(extraProvider());
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or ObjectDisposedException)
            {
                State.AppendDiagnosticLine($"Extra MCP server provider skipped: {ex.Message}");
            }
        }

        if (BotScheduleMcp is { } botScheduleMcp)
        {
            try
            {
                botScheduleMcp.Start();
                if (botScheduleMcp.BuildAcpServerConfig(ItemId) is { } botConfig)
                {
                    AddRange([botConfig]);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or ObjectDisposedException)
            {
                State.AppendDiagnosticLine($"Bot schedule MCP server skipped: {ex.Message}");
            }
        }

        return merged;
    }

    private void HandlePlanRevisionFeedback(string feedback)
    {
        if (_disposed || string.IsNullOrWhiteSpace(feedback))
        {
            return;
        }

        var payload = new AwComposerSendPayload(
            Text: feedback,
            Attachments: [],
            ModeId: State.Composer.SelectedModeId,
            CustomAgentId: State.Composer.SelectedCustomAgentId,
            ModelId: State.Composer.SelectedModelId,
            PermissionId: State.Composer.SelectedPermissionId,
            EffortIndex: State.Composer.SelectedEffortIndex,
            FastMode: State.Composer.FastMode,
            ThinkingEnabled: State.Composer.ThinkingEnabled);

        RunOnUi(() =>
        {
            State.QueuedPrompts.Resume();
            State.EnqueuePrompt(payload);
        });

        if (!IsBusy)
        {
            ScheduleQueueDrainIfReady();
        }
    }

    private void ScheduleQueueDrainIfReady()
    {
        if (_disposed || IsBusy || IsInitialPromptPendingOrDispatching || IsAgentSwitchInFlight)
        {
            return;
        }

        var hasReadyItem = false;
        RunOnUi(() => hasReadyItem = !State.QueuedPrompts.IsQueuePaused && State.QueuedPrompts.QueuedPrompts.Count > 0);
        if (!hasReadyItem)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _queueDraining, 1, 0) != 0)
        {
            return;
        }

        _ = DrainQueuedPromptsCoreAsync(_lifetimeCts.Token);
    }

    private Task DrainQueuedPromptsAsync(CancellationToken cancellationToken)
    {
        if (_disposed || IsBusy || IsInitialPromptPendingOrDispatching || IsAgentSwitchInFlight)
        {
            return Task.CompletedTask;
        }

        if (Interlocked.CompareExchange(ref _queueDraining, 1, 0) != 0)
        {
            return Task.CompletedTask;
        }

        return DrainQueuedPromptsCoreAsync(cancellationToken);
    }

    private async Task DrainQueuedPromptsCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            await WaitForInFlightAgentSwitchAsync(cancellationToken).ConfigureAwait(false);
            while (!_disposed && !cancellationToken.IsCancellationRequested && !IsBusy && !IsAgentSwitchInFlight)
            {
                AwQueuedPromptItem? next = null;
                RunOnUi(() =>
                {
                    if (!State.QueuedPrompts.IsQueuePaused && State.QueuedPrompts.QueuedPrompts.Count > 0)
                    {
                        next = State.QueuedPrompts.DequeueFirst();
                    }
                });

                if (next is null)
                {
                    break;
                }

                var payload = next.Payload ?? BuildFallbackPayload(next);
                if (string.IsNullOrWhiteSpace(payload.Text) && payload.Attachments.Count == 0)
                {
                    continue;
                }

                if (!IsConnected)
                {
                    await EnsureStartedAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                }

                await SendPromptAsync(payload, payload.Mentions, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidOperationException or IOException)
        {
        }
        finally
        {
            Volatile.Write(ref _queueDraining, 0);
        }
    }

    private AwComposerSendPayload BuildFallbackPayload(AwQueuedPromptItem item)
    {
        var text = !string.IsNullOrWhiteSpace(item.FullTooltip) ? item.FullTooltip : item.PreviewText;
        return new AwComposerSendPayload(
            Text: text,
            Attachments: [],
            ModeId: State.Composer.SelectedModeId,
            CustomAgentId: State.Composer.SelectedCustomAgentId,
            ModelId: State.Composer.SelectedModelId,
            PermissionId: State.Composer.SelectedPermissionId,
            EffortIndex: State.Composer.SelectedEffortIndex,
            FastMode: State.Composer.FastMode,
            ThinkingEnabled: State.Composer.ThinkingEnabled);
    }

    private void HandleSettingsChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        SyncSettingsToComposer();
    }

    public void SetGlobalPromptSuggestions(bool enabled)
    {
        if (_disposed)
        {
            return;
        }

        if (_settings is not null)
        {
            if (_settings.Current.Agents.AcpEnablePromptSuggestions != enabled)
            {
                _settings.Update(s => s.Agents.AcpEnablePromptSuggestions = enabled);
            }

            SyncPromptSuggestionSettingsToComposer();
            return;
        }

        RunOnUi(() =>
        {
            State.Composer.GlobalPromptSuggestionsEnabled = enabled;
            if (string.Equals(State.Composer.PromptSuggestionsAgentMode, "follow", StringComparison.Ordinal))
            {
                State.Composer.EnablePromptSuggestions = enabled;
                if (!enabled)
                {
                    State.Composer.PromptSuggestion = null;
                }
            }
        });
    }

    public void SetAgentPromptSuggestionsMode(string mode)
    {
        if (_disposed)
        {
            return;
        }

        var normalizedMode = mode switch
        {
            "on" => "on",
            "off" => "off",
            _ => "follow",
        };
        bool? next = normalizedMode switch
        {
            "on" => true,
            "off" => false,
            _ => null,
        };

        if (_settings is not null)
        {
            var agentId = State.AgentId;
            if (!string.IsNullOrWhiteSpace(agentId))
            {
                var current = _settings.Current.Agents.ProfileOf(agentId).PromptSuggestions;
                if (current != next)
                {
                    _settings.Update(s =>
                    {
                        var profile = s.Agents.ProfileOf(agentId);
                        s.Agents.Profiles[agentId] = profile;
                        profile.PromptSuggestions = next;
                    });
                }
            }

            SyncPromptSuggestionSettingsToComposer();
            return;
        }

        RunOnUi(() =>
        {
            State.Composer.PromptSuggestionsAgentMode = normalizedMode;
            var effective = next ?? State.Composer.GlobalPromptSuggestionsEnabled;
            State.Composer.EnablePromptSuggestions = effective;
            if (!effective)
            {
                State.Composer.PromptSuggestion = null;
            }
        });
    }

    private void SyncSettingsToComposer()
    {
        if (_settings is null)
        {
            SyncPromptSuggestionSettingsToComposer();
            return;
        }

        var normalizedShortcut = ComposerSendShortcuts.Normalize(_settings.Current.ComposerSendShortcut);
        RunOnUi(() => State.Composer.SendShortcut = normalizedShortcut);
        SyncPromptSuggestionSettingsToComposer();
    }

    private void SyncPromptSuggestionSettingsToComposer(bool? isConnectedOverride = null)
    {
        var definition = _catalog?.Find(State.AgentId);
        var supportsNative = definition is null
            || AcpDialectRegistry.Shared.Resolve(definition.Acp?.Dialect).SupportsPromptSuggestions;
        var agentSettings = _settings?.Current.Agents;
        var globalEnabled = agentSettings?.AcpEnablePromptSuggestions ?? State.Composer.GlobalPromptSuggestionsEnabled;
        var agentMode = agentSettings is not null
            ? agentSettings.ProfileOf(State.AgentId).PromptSuggestions switch
            {
                true => "on",
                false => "off",
                null => "follow",
            }
            : State.Composer.PromptSuggestionsAgentMode;
        var effectiveEnabled = agentSettings?.IsPromptSuggestionsEnabled(State.AgentId)
            ?? (agentMode switch
            {
                "on" => true,
                "off" => false,
                _ => globalEnabled,
            });
        var isConnected = isConnectedOverride ?? IsConnected;
        var showReconnectHint = supportsNative
            && effectiveEnabled
            && isConnected
            && !_sessionStartedWithPromptSuggestions;

        RunOnUi(() =>
        {
            State.Composer.SupportsNativePromptSuggestions = supportsNative;
            State.Composer.GlobalPromptSuggestionsEnabled = globalEnabled;
            State.Composer.PromptSuggestionsAgentMode = agentMode;
            State.Composer.EnablePromptSuggestions = effectiveEnabled;
            State.Composer.ShowPromptSuggestionsReconnectHint = showReconnectHint;
            if (!effectiveEnabled)
            {
                State.Composer.PromptSuggestion = null;
            }
        });
    }

    private static string TruncateHandoffText(string text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars)
        {
            return text;
        }

        return maxChars > 1 ? text[..(maxChars - 1)].TrimEnd() + "…" : "…";
    }

    private async Task DisposeTransportAsync()
    {
        var transport = Interlocked.Exchange(ref _transport, null);
        var handler = Interlocked.Exchange(ref _transportEventHandler, null);
        if (transport is null)
        {
            return;
        }

        if (handler is not null)
        {
            transport.EventReceived -= handler;
        }

        await transport.DisposeAsync().ConfigureAwait(false);
    }

    private void BeginHistoryLoading()
    {
        if (Interlocked.Increment(ref _historyLoadDepth) == 1 && !_disposed)
        {
            RunOnUi(() =>
            {
                State.IsLoadingHistory = true;
                State.LoadingStatusText = AppLangResources.Get(AppLangResourceKind.SessionsLoading);
            });
        }
    }

    private void EndHistoryLoading()
    {
        if (Interlocked.Decrement(ref _historyLoadDepth) <= 0)
        {
            Interlocked.Exchange(ref _historyLoadDepth, 0);
            if (!_disposed)
            {
                RunOnUi(() =>
                {
                    State.IsLoadingHistory = false;
                    State.LoadingStatusText = string.Empty;
                });
            }
        }
    }

    private void RunOnUi(Action action)
    {
        if (_dispatcher is null || _dispatcher.CheckAccess() || _dispatcher.IsShutDown)
        {
            action();
            return;
        }

        _dispatcher.InvokeAsync(action).GetAwaiter().GetResult();
    }

    private void PostOnUi(Action action)
    {
        if (_dispatcher is null || _dispatcher.CheckAccess() || _dispatcher.IsShutDown)
        {
            action();
            return;
        }

        _dispatcher.Post(action);
    }

    private static IReadOnlyList<AcpPromptAttachment>? ConvertAttachments(IReadOnlyList<AwAttachmentChip>? chips)
    {
        if (chips is not { Count: > 0 })
        {
            return null;
        }

        var list = new List<AcpPromptAttachment>(chips.Count);
        foreach (var chip in chips)
        {
            list.Add(new AcpPromptAttachment
            {
                Kind = chip.IsImage ? "image" : "file",
                Path = chip.FullPath ?? chip.Label,
                DisplayName = chip.Label,
            });
        }

        return list;
    }

    private static string FormatControllerError(string message)
    {
        if (AcpAdapterInstaller.IsIncompatibleNativeExecutableError(message))
        {
            var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            var hint = isZh
                ? "检测到本机 Claude Code 版本过旧，与当前 ACP 适配器不兼容。请先执行 `claude update` 升级后再重试。"
                : "Your local Claude Code CLI is too old for the installed ACP adapter. Run `claude update` and try again.";
            return $"{hint}\n{message}";
        }

        return message;
    }

    internal static string FormatErrorBannerSummary(string? rawError) =>
        AwAgentTurnBridge.FormatErrorBannerSummary(rawError);

    private sealed class SingleTransportFactory(IAwAgentTransport transport) : IAwAgentTransportFactory
    {
        public IAwAgentTransport Create(string agentId) => transport;
    }
}
