using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp.Client;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Bots;
using Octopus.App.Bots.Live;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Remote;
using Octopus.App.Runtime;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Security;
using Octopus.Remote.Protocol;
using Octopus.Runtime.Headless;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Regression coverage for GitHub Issue #470: desktop GUI sessions and remote host headless conversations
/// must hand off single-writer ACP session locks cleanly in both directions without interrupting active turns.
/// </summary>
public sealed class RemoteDesktopSessionHandoffTests
{
    [Fact]
    public async Task Remote_attach_releases_idle_desktop_bot_home_chat_and_waits_for_exit_before_headless_start()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHandoffEnv();
        var writerLock = new SingleWriterLockRegistry();
        var timeline = new ConcurrentQueue<string>();
        var disposeDelay = TimeSpan.FromMilliseconds(80);
        var headlessStarted = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var desktopFactory = new SingleWriterDesktopTransportFactory(writerLock, timeline)
        {
            DefaultSessionId = "codex-thread-470",
            DisposeDelay = disposeDelay,
        };
        var headlessFactory = new SingleWriterHeadlessSessionFactory(writerLock, timeline)
        {
            OnStart = resumeId => headlessStarted.TrySetResult(resumeId),
        };

        try
        {
            env.Configure(headlessFactory, desktopFactory);
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);

            var botBridge = AwAppHost.Get<AwBotRuntimeBridge>();
            var bot = botBridge.CreateBot(new NewBotRequest("Codex Helper", "codex", "#16A34A", "blank", "Helper", Surface: "gui"));
            var homeChat = bot.Chats.First(static c => c.Kind == BotChatKind.Home);

            // Host B opens Bot Home Chat in desktop GUI and runs one turn so history exists and session is idle.
            var botService = AwAppHost.Get<IBotService>();
            var backingProject = botService.GetBackingProject(bot);
            var homeItem = backingProject.Items.First(i => i.Id == homeChat.Id);
            var tab = runtime.TabRegistry.GetOrCreate(backingProject, homeItem);
            Assert.NotNull(tab);
            var controller = runtime.FindAgentSession(homeChat.Id);
            Assert.NotNull(controller);
            WaitUntil(() => controller!.IsConnected, ct);
            Assert.Equal("codex-thread-470", controller!.SessionId);
            Assert.True(await runtime.SendAgentPromptAsync(homeChat.Id, CreateSendPayload("Hello from B"), ct));
            WaitUntil(() => !controller.IsBusy, ct);
            var messageCountBeforeHandoff = controller.State.Messages.Count;
            Assert.True(messageCountBeforeHandoff > 0);

            // Remote client A opens the same Bot Home Chat via IHostWorkspaceRuntime (HeadlessHostWorkspace).
            var workspace = AwAppHost.Get<IHostWorkspaceRuntime>();
            await workspace.OpenBotChatAsync(bot.Id, homeChat.Id);
            using var attachment = await workspace.AttachConversationAsync(homeChat.Id, _ => { });

            var resumedByHeadless = await headlessStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.Equal("codex-thread-470", resumedByHeadless);
            Assert.True(controller.IsIdleSuspended);
            Assert.False(controller.IsConnected);
            Assert.Equal("codex-thread-470", controller.ConfiguredResumeSessionId);
            Assert.Equal(messageCountBeforeHandoff, controller.State.Messages.Count);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.AgentGuiStatusRemoteHandoff), controller.State.StatusText);

            var events = timeline.ToArray();
            var desktopDisposeEnd = Array.FindIndex(events, static e => e == "desktop:dispose-end:codex-thread-470");
            var headlessStartBegin = Array.FindIndex(events, static e => e == "headless:start-begin:codex-thread-470");
            Assert.True(desktopDisposeEnd >= 0, "Expected desktop transport disposal to complete.");
            Assert.True(headlessStartBegin > desktopDisposeEnd, "Desktop transport must finish exiting before headless resumes.");
            Assert.Equal(0, writerLock.ConflictCount);
        }
        finally
        {
            AwAppHost.Reset();
        }
    }

    [Fact]
    public async Task Remote_attach_when_desktop_is_busy_does_not_interrupt_turn_and_reconnect_succeeds_once_idle()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHandoffEnv();
        var writerLock = new SingleWriterLockRegistry();
        var timeline = new ConcurrentQueue<string>();
        var turnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var headlessStarted = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var desktopFactory = new SingleWriterDesktopTransportFactory(writerLock, timeline)
        {
            DefaultSessionId = "codex-thread-busy",
            NextPromptHandler = async (_, _, token) =>
            {
                turnStarted.TrySetResult();
                await releaseTurn.Task.WaitAsync(token).ConfigureAwait(false);
                return new AcpPromptResult { StopReason = "end_turn" };
            },
        };
        var headlessFactory = new SingleWriterHeadlessSessionFactory(writerLock, timeline)
        {
            OnStart = resumeId => headlessStarted.TrySetResult(resumeId),
        };

        try
        {
            env.Configure(headlessFactory, desktopFactory);
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);

            var botBridge = AwAppHost.Get<AwBotRuntimeBridge>();
            var bot = botBridge.CreateBot(new NewBotRequest("Codex Busy", "codex", "#16A34A", "blank", "Busy", Surface: "gui"));
            var homeChat = bot.Chats.First(static c => c.Kind == BotChatKind.Home);

            var botService = AwAppHost.Get<IBotService>();
            var backingProject = botService.GetBackingProject(bot);
            var homeItem = backingProject.Items.First(i => i.Id == homeChat.Id);
            var tab = runtime.TabRegistry.GetOrCreate(backingProject, homeItem);
            Assert.NotNull(tab);
            var controller = runtime.FindAgentSession(homeChat.Id);
            Assert.NotNull(controller);
            WaitUntil(() => controller!.IsConnected, ct);

            // Start an active turn on desktop B.
            var sendTask = runtime.SendAgentPromptAsync(homeChat.Id, CreateSendPayload("Long turn"), ct);
            await turnStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            WaitUntil(() => controller!.IsBusy, ct);

            // Remote client A tries to attach while B is mid-turn: must fail cleanly with Conflict and NOT kill B.
            var workspace = AwAppHost.Get<IHostWorkspaceRuntime>();
            var ex = await Assert.ThrowsAsync<RemoteException>(() =>
                workspace.AttachConversationAsync(homeChat.Id, _ => { }));

            Assert.Equal(RemoteMethods.Conflict, ex.Code);
            Assert.Contains("active in the host desktop app", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(controller!.IsConnected);
            Assert.True(controller.IsBusy);
            Assert.False(controller.IsIdleSuspended);
            Assert.False(desktopFactory.LastTransport!.CancelCalled);
            Assert.Equal(0, headlessFactory.CreateCount);
            Assert.Null(AwAppHost.Get<HeadlessAcpManager>().Find(homeChat.Id));

            // Finish desktop turn so it becomes idle.
            releaseTurn.TrySetResult();
            Assert.True(await sendTask);
            WaitUntil(() => !controller.IsBusy, ct);

            // Now remote client A clicks Reconnect: succeeds and takes over cleanly with preserved acpSessionId.
            using var attachment = await workspace.AttachConversationAsync(
                homeChat.Id,
                _ => { },
                tunnelProvider: null,
                reconnect: true);
            var resumedSessionId = await headlessStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.Equal("codex-thread-busy", resumedSessionId);
            Assert.True(controller.IsIdleSuspended);
            Assert.False(controller.IsConnected);
            Assert.Equal(0, writerLock.ConflictCount);
        }
        finally
        {
            releaseTurn.TrySetResult();
            AwAppHost.Reset();
        }
    }

    [Fact]
    public async Task Desktop_resume_releases_idle_headless_session_and_defers_when_headless_is_busy()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHandoffEnv();
        var writerLock = new SingleWriterLockRegistry();
        var timeline = new ConcurrentQueue<string>();
        var headlessReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var headlessTurnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHeadlessTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var desktopFactory = new SingleWriterDesktopTransportFactory(writerLock, timeline)
        {
            DefaultSessionId = "codex-thread-rev",
        };
        var headlessFactory = new SingleWriterHeadlessSessionFactory(writerLock, timeline)
        {
            OnStart = _ => headlessReady.TrySetResult(),
            OnCreate = session =>
            {
                session.DisposeDelay = TimeSpan.FromMilliseconds(60);
                session.NextPromptHandler = async (_, _, token) =>
                {
                    headlessTurnStarted.TrySetResult();
                    await releaseHeadlessTurn.Task.WaitAsync(token).ConfigureAwait(false);
                    return new AcpPromptResult { StopReason = "end_turn" };
                };
            },
        };

        try
        {
            env.Configure(headlessFactory, desktopFactory);
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);

            var botBridge = AwAppHost.Get<AwBotRuntimeBridge>();
            var bot = botBridge.CreateBot(new NewBotRequest("Codex Reverse", "codex", "#16A34A", "blank", "Reverse", Surface: "gui"));
            var homeChat = bot.Chats.First(static c => c.Kind == BotChatKind.Home);

            var botService = AwAppHost.Get<IBotService>();
            var backingProject = botService.GetBackingProject(bot);
            var homeItem = backingProject.Items.First(i => i.Id == homeChat.Id);
            var tab = runtime.TabRegistry.GetOrCreate(backingProject, homeItem);
            Assert.NotNull(tab);
            var controller = runtime.FindAgentSession(homeChat.Id);
            Assert.NotNull(controller);
            WaitUntil(() => controller!.IsConnected, ct);

            // Remote takes over idle desktop session.
            var workspace = AwAppHost.Get<IHostWorkspaceRuntime>();
            using var attachment = await workspace.AttachConversationAsync(homeChat.Id, _ => { });
            await headlessReady.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            var headlessManager = AwAppHost.Get<HeadlessAcpManager>();
            WaitUntil(() => headlessManager.Find(homeChat.Id)?.IsConnected == true, ct);
            Assert.True(controller!.IsIdleSuspended);

            // Start an active turn on the remote headless conversation.
            await workspace.PromptAsync(new AcpPromptMessage { ItemId = homeChat.Id, Text = "Remote active turn" });
            await headlessTurnStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            // Desktop tries to resume while remote is busy: must defer without killing remote turn.
            var deferred = await controller.ResumeFromIdleAsync(ct);
            Assert.Null(deferred);
            Assert.True(controller.IsIdleSuspended);
            Assert.False(controller.IsConnected);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.AgentGuiErrorRemoteActive), controller.State.ErrorBanner);
            Assert.False(headlessFactory.LastSession!.CancelCalled);
            Assert.False(headlessFactory.LastSession.IsDisposed);

            // Finish remote turn so headless becomes idle (simulating post-disconnect idle host).
            releaseHeadlessTurn.TrySetResult();
            WaitUntil(() => headlessManager.Find(homeChat.Id)?.IsBusyForHandoff == false, ct);

            // Desktop resumes cleanly: idle headless conversation exits BEFORE desktop reconnects.
            var resumed = await controller.ResumeFromIdleAsync(ct);
            Assert.NotNull(resumed);
            Assert.Equal("codex-thread-rev", resumed!.SessionId);
            Assert.True(controller.IsConnected);
            Assert.False(controller.IsIdleSuspended);
            Assert.Null(headlessManager.Find(homeChat.Id));

            var events = timeline.ToArray();
            var headlessDisposeEnd = Array.FindLastIndex(events, static e => e == "headless:dispose-end:codex-thread-rev");
            var desktopSecondStart = Array.FindLastIndex(events, static e => e == "desktop:start-begin:codex-thread-rev");
            Assert.True(headlessDisposeEnd >= 0, "Expected headless transport disposal to complete.");
            Assert.True(desktopSecondStart > headlessDisposeEnd, "Headless transport must finish exiting before desktop resumes.");
            Assert.Equal(0, writerLock.ConflictCount);
        }
        finally
        {
            releaseHeadlessTurn.TrySetResult();
            AwAppHost.Reset();
        }
    }

    [Fact]
    public async Task Remote_attach_releases_idle_desktop_session_matching_acp_session_id_across_different_item_ids()
    {
        var ct = TestContext.Current.CancellationToken;
        using var env = new IsolatedHandoffEnv();
        var writerLock = new SingleWriterLockRegistry();
        var timeline = new ConcurrentQueue<string>();
        var headlessStarted = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var desktopFactory = new SingleWriterDesktopTransportFactory(writerLock, timeline)
        {
            DefaultSessionId = "shared-codex-thread",
            DisposeDelay = TimeSpan.FromMilliseconds(50),
        };
        var headlessFactory = new SingleWriterHeadlessSessionFactory(writerLock, timeline)
        {
            OnStart = resumeId => headlessStarted.TrySetResult(resumeId),
        };

        try
        {
            env.Configure(headlessFactory, desktopFactory);
            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            await runtime.InitializeAsync(ct);

            var projectDir = Path.Combine(env.Root, "shared-session-repo");
            Directory.CreateDirectory(projectDir);
            var project = await runtime.AddProjectAsync(projectDir, "Shared Repo", activate: true, ct);

            // Desktop opens item A holding "shared-codex-thread".
            var desktopPane = runtime.OpenAgentTab("codex", projectDir);
            Assert.NotNull(desktopPane);
            var desktopController = runtime.FindAgentSession(desktopPane!.Id);
            Assert.NotNull(desktopController);
            WaitUntil(() => desktopController!.IsConnected, ct);
            Assert.Equal("shared-codex-thread", desktopController!.SessionId);

            // Remote attaches a separate item B that resumes the same "shared-codex-thread".
            var remoteItem = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "codex",
                Title = "Remote Reference",
                Surface = AgentSurface.Gui,
                AcpSessionId = "shared-codex-thread",
            };
            runtime.ProjectService.AddItem(project, remoteItem);

            var workspace = AwAppHost.Get<IHostWorkspaceRuntime>();
            using var attachment = await workspace.AttachConversationAsync(remoteItem.Id, _ => { });
            var resumedId = await headlessStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

            Assert.Equal("shared-codex-thread", resumedId);
            Assert.True(desktopController.IsIdleSuspended);
            Assert.False(desktopController.IsConnected);
            Assert.Equal(0, writerLock.ConflictCount);
        }
        finally
        {
            AwAppHost.Reset();
        }
    }

    private static AwComposerSendPayload CreateSendPayload(string text) => new(
        Text: text,
        Attachments: [],
        ModeId: "default",
        CustomAgentId: null,
        ModelId: "model-a",
        PermissionId: "default",
        EffortIndex: 1,
        FastMode: false,
        ThinkingEnabled: true);

    private static void WaitUntil(Func<bool> predicate, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (predicate())
            {
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            Thread.Sleep(20);
        }

        Assert.True(predicate(), "Timed out waiting for expected handoff state.");
    }

    private sealed class SingleWriterLockRegistry
    {
        private readonly ConcurrentDictionary<string, string> _owners = new(StringComparer.Ordinal);
        private int _conflictCount;

        public int ConflictCount => Volatile.Read(ref _conflictCount);

        public void Acquire(string sessionId, string owner)
        {
            if (!_owners.TryAdd(sessionId, owner))
            {
                Interlocked.Increment(ref _conflictCount);
                throw new InvalidOperationException(
                    $"Invalid request: This Codex session is in use by another Codex client (thread {sessionId} already has an active writer)");
            }
        }

        public void Release(string sessionId, string owner)
        {
            _owners.TryRemove(new KeyValuePair<string, string>(sessionId, owner));
        }
    }

    private sealed class IsolatedHandoffEnv : IDisposable
    {
        public IsolatedHandoffEnv()
        {
            Paths = new TempAppPaths();
            Directory.CreateDirectory(Paths.DataDirectory);
            Directory.CreateDirectory(Paths.CacheDirectory);
            Directory.CreateDirectory(Paths.Home);
        }

        public TempAppPaths Paths { get; }

        public string Root => Paths.Root;

        public void Configure(
            SingleWriterHeadlessSessionFactory headlessFactory,
            SingleWriterDesktopTransportFactory desktopFactory)
        {
            AwAppHost.Reset();
            AwAppHost.PlatformBackend = null;
            AwAppHost.ConfigureOverrides = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAppPaths>(Paths));
                services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(Paths)));
                services.Replace(ServiceDescriptor.Singleton(new UserHome(Paths.Home)));
                services.Replace(ServiceDescriptor.Singleton(new AgentCustomizationService(Paths.Home)));
                services.Replace(ServiceDescriptor.Singleton<IAgentScanner>(new StubScanner(
                [
                    new AgentInstallation { AgentId = "codex", Path = "/usr/local/bin/codex", Version = "0.50.0" },
                ])));
                services.Replace(ServiceDescriptor.Singleton<IExecutableLocator, StubExecutableLocator>());
                services.Replace(ServiceDescriptor.Singleton<ILoginEnvironment, StubLoginEnvironment>());
                services.Replace(ServiceDescriptor.Singleton<IAgentBackendResolver, StubBackendResolver>());
                services.Replace(ServiceDescriptor.Singleton<IAcpSessionFactory>(headlessFactory));
                services.Replace(ServiceDescriptor.Singleton<IAwAgentTransportFactory>(desktopFactory));
            };
        }

        public void Dispose() => Paths.Dispose();
    }

    private sealed class SingleWriterDesktopTransportFactory(
        SingleWriterLockRegistry writerLock,
        ConcurrentQueue<string> timeline) : IAwAgentTransportFactory
    {
        private int _seq;

        public string DefaultSessionId { get; set; } = "codex-thread-1";

        public TimeSpan DisposeDelay { get; set; }

        public Func<string, IReadOnlyList<AcpPromptAttachment>?, CancellationToken, Task<AcpPromptResult>>? NextPromptHandler { get; set; }

        public FakeDesktopTransport? LastTransport { get; private set; }

        public IAwAgentTransport Create(string agentId)
        {
            var owner = $"desktop-{Interlocked.Increment(ref _seq)}";
            var transport = new FakeDesktopTransport(this, writerLock, timeline, owner, DefaultSessionId);
            LastTransport = transport;
            return transport;
        }

        internal sealed class FakeDesktopTransport(
            SingleWriterDesktopTransportFactory owner,
            SingleWriterLockRegistry writerLock,
            ConcurrentQueue<string> timeline,
            string ownerId,
            string defaultSessionId) : IAwAgentTransport
        {
            private bool _connected;
            private string? _sessionId;

            public event Action<AcpRuntimeEvent>? EventReceived;

            public bool IsConnected => _connected;

            public bool CancelCalled { get; private set; }

            public string? SessionId => _connected ? _sessionId : null;

            public int ProtocolVersion => 2;

            public string SourceLabel => "FakeCodexDesktopACP";

            public AcpSessionModeState? Modes => null;

            public AcpSessionModelState? Models => new()
            {
                CurrentModelId = "model-a",
                AvailableModels = [new AcpModelInfo { ModelId = "model-a", Name = "Model A" }],
            };

            public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => [];

            public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [];

            public Task<AcpSessionStartResult> StartAsync(
                AwAgentTransportStartRequest request,
                AcpSessionCallbacks callbacks,
                CancellationToken cancellationToken = default)
            {
                var sessionId = string.IsNullOrWhiteSpace(request.ResumeSessionId) ? defaultSessionId : request.ResumeSessionId;
                timeline.Enqueue($"desktop:start-begin:{sessionId}");
                writerLock.Acquire(sessionId, ownerId);
                _sessionId = sessionId;
                _connected = true;
                return Task.FromResult(new AcpSessionStartResult
                {
                    SessionId = sessionId,
                    Models = Models,
                });
            }

            public async Task<AcpPromptResult> PromptAsync(
                string text,
                IReadOnlyList<AcpPromptAttachment>? attachments = null,
                Action? onPromptWritten = null,
                CancellationToken cancellationToken = default)
            {
                onPromptWritten?.Invoke();
                var handler = owner.NextPromptHandler;
                owner.NextPromptHandler = null;
                if (handler is not null)
                {
                    return await handler(text, attachments, cancellationToken).ConfigureAwait(false);
                }

                EventReceived?.Invoke(new AcpTextDeltaEvent("message", $"Desktop reply: {text}", "dm-1"));
                return new AcpPromptResult { StopReason = "end_turn" };
            }

            public Task CancelAsync(CancellationToken cancellationToken = default)
            {
                CancelCalled = true;
                return Task.CompletedTask;
            }

            public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public async ValueTask DisposeAsync()
            {
                var sid = _sessionId;
                _connected = false;
                if (sid is not null)
                {
                    timeline.Enqueue($"desktop:dispose-begin:{sid}");
                    if (owner.DisposeDelay > TimeSpan.Zero)
                    {
                        await Task.Delay(owner.DisposeDelay).ConfigureAwait(false);
                    }

                    writerLock.Release(sid, ownerId);
                    _sessionId = null;
                    timeline.Enqueue($"desktop:dispose-end:{sid}");
                }
            }
        }
    }

    private sealed class SingleWriterHeadlessSessionFactory(
        SingleWriterLockRegistry writerLock,
        ConcurrentQueue<string> timeline) : IAcpSessionFactory
    {
        private int _seq;
        private int _createCount;

        public int CreateCount => Volatile.Read(ref _createCount);

        public Action<FakeHeadlessSession>? OnCreate { get; set; }

        public Action<string?>? OnStart { get; set; }

        public FakeHeadlessSession? LastSession { get; private set; }

        public IAcpSession Create(AcpLaunchPlan plan, AcpSessionCallbacks callbacks)
        {
            Interlocked.Increment(ref _createCount);
            var ownerId = $"headless-{Interlocked.Increment(ref _seq)}";
            var session = new FakeHeadlessSession(plan, writerLock, timeline, ownerId, OnStart);
            OnCreate?.Invoke(session);
            LastSession = session;
            return session;
        }
    }

    private sealed class FakeHeadlessSession(
        AcpLaunchPlan plan,
        SingleWriterLockRegistry writerLock,
        ConcurrentQueue<string> timeline,
        string ownerId,
        Action<string?>? onStart) : IAcpSession
    {
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string? _sessionId;

        public TimeSpan DisposeDelay { get; set; }

        public bool CancelCalled { get; private set; }

        public bool IsDisposed { get; private set; }

        public Func<string, IReadOnlyList<AcpPromptAttachment>?, CancellationToken, Task<AcpPromptResult>>? NextPromptHandler { get; set; }

        public event Action<AcpRuntimeEvent>? EventReceived;

        public bool IsConnected { get; private set; }

        public Task ProcessExited => _exited.Task;

        public string? SessionId => _sessionId;

        public AcpInitializeResult? Initialized { get; private set; }

        public AcpSessionModeState? Modes => null;

        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => [];

        public AcpSessionModelState? Models => new()
        {
            CurrentModelId = "model-a",
            AvailableModels = [new AcpModelInfo { ModelId = "model-a", Name = "Model A" }],
        };

        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [];

        public IAcpDialect Dialect => GenericAcpDialect.Instance;

        public string SourceLabel => plan.SourceLabel;

        public Task<AcpSessionStartResult> StartAsync(
            string workingDirectory,
            IReadOnlyList<string>? additionalDirectories = null,
            string? resumeSessionId = null,
            CancellationToken cancellationToken = default)
        {
            var sid = string.IsNullOrWhiteSpace(resumeSessionId) ? "headless-new-session" : resumeSessionId;
            timeline.Enqueue($"headless:start-begin:{sid}");
            writerLock.Acquire(sid, ownerId);
            _sessionId = sid;
            IsConnected = true;
            Initialized = new AcpInitializeResult();
            onStart?.Invoke(resumeSessionId);
            return Task.FromResult(new AcpSessionStartResult
            {
                Kind = string.IsNullOrWhiteSpace(resumeSessionId) ? "new" : "resume",
                SessionId = sid,
                Models = Models,
            });
        }

        public async Task<AcpPromptResult> PromptAsync(
            string text,
            IReadOnlyList<AcpPromptAttachment>? attachments = null,
            CancellationToken cancellationToken = default)
        {
            var handler = NextPromptHandler;
            NextPromptHandler = null;
            if (handler is not null)
            {
                return await handler(text, attachments, cancellationToken).ConfigureAwait(false);
            }

            EventReceived?.Invoke(new AcpTextDeltaEvent("assistant", $"Headless reply: {text}", null));
            return new AcpPromptResult { StopReason = "end_turn" };
        }

        public Task CancelAsync()
        {
            CancelCalled = true;
            return Task.CompletedTask;
        }

        public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task AuthenticateAsync(string methodId, IReadOnlyDictionary<string, string>? meta = null, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task LogoutAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<AcpSessionListResult> ListSessionsAsync(string? workingDirectory = null, string? cursor = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AcpSessionListResult());

        public Task<AcpSessionStartResult> ForkSessionAsync(string? workingDirectory = null, string? cursorId = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<AcpSessionStartResult> ForkSessionInSeparateProcessAsync(string sourceSessionId, string workingDirectory, IReadOnlyDictionary<string, string?> environmentOverrides, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task CloseSessionAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task ArchiveSessionAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public AcpTerminalSnapshot? TryGetTerminalSnapshot(string terminalId) => null;

        public string GetStderrSnapshot() => string.Empty;

        public async ValueTask DisposeAsync()
        {
            var sid = _sessionId;
            IsConnected = false;
            IsDisposed = true;
            if (sid is not null)
            {
                timeline.Enqueue($"headless:dispose-begin:{sid}");
                if (DisposeDelay > TimeSpan.Zero)
                {
                    await Task.Delay(DisposeDelay).ConfigureAwait(false);
                }

                writerLock.Release(sid, ownerId);
                _sessionId = null;
                timeline.Enqueue($"headless:dispose-end:{sid}");
            }

            _exited.TrySetResult();
        }
    }

    private sealed class StubScanner(IReadOnlyList<AgentInstallation> installs) : IAgentScanner
    {
        public AgentScanResult Current { get; } = new() { Installations = [.. installs] };

        public bool IsScanning => false;

        public event EventHandler? Changed { add { } remove { } }

        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);

        public AgentInstallation? Find(string agentId) =>
            installs.FirstOrDefault(i => string.Equals(i.AgentId, agentId, StringComparison.OrdinalIgnoreCase));
    }

    private sealed class StubExecutableLocator : IExecutableLocator
    {
        public IReadOnlyList<string> FindAll(string name, string? pathVariable) => [$"/usr/local/bin/{name}"];
    }

    private sealed class StubLoginEnvironment : ILoginEnvironment
    {
        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["PATH"] = "/usr/local/bin:/usr/bin" });
    }

    private sealed class StubBackendResolver : IAgentBackendResolver
    {
        public string? ResolvePreferredBackendRef(AgentDefinition definition, AgentProfile profile, Project? project = null) => null;

        public string? DescribeBackend(AgentDefinition definition, string? backendRef) => null;

        public string? ResolveEffectiveAccountId(AgentDefinition definition, AgentProfile profile, Project? project = null, AgentLaunchOptions? launch = null) => null;

        public Task<ResolvedAgentBackend> ResolveAsync(
            AgentDefinition definition,
            AgentProfile profile,
            Project? project = null,
            AgentLaunchOptions? launch = null,
            CancellationToken cancellationToken = default,
            string? defaultModel = null) =>
            Task.FromResult(new ResolvedAgentBackend(string.Empty, false, definition.Name, null, null, new Dictionary<string, string>(), [], null, []));
    }
}
