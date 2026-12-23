using System.Collections.Concurrent;
using AwA.Arc.Fonts;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text;
using AwAUI.Threading;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Composition;
using Octopus.App.Platform;
using Octopus.Core.Updates;
using Octopus.Platform;
using Octopus.Platform.Updates;
using Octopus.Plugins.Security;
using Octopus.Updates;
using Xunit;

namespace Octopus.App.Tests;

public sealed class UpdateRestartShutdownTests
{
    [Fact]
    public async Task AwAcpSessionController_synchronous_dispose_on_ui_thread_with_async_transport_does_not_deadlock()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var transport = new AsyncDisposingAgentTransport(TimeSpan.FromMilliseconds(30));
        var activity = new TrackingActivityService();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Run on a dedicated thread acting as the UI thread whose message pump is stopped during OnExit.
        var uiThread = new Thread(() =>
        {
            try
            {
                var unpumped = new UnpumpedUiDispatcher(Environment.CurrentManagedThreadId);
                var uiDispatcher = new AwUiDispatcher(unpumped);
                var state = new AwAgentGuiTabState
                {
                    AgentId = "claude",
                    AgentName = "Claude",
                    WorkingDirectory = session.Paths.Root,
                };

                var controller = new AwAcpSessionController(
                    state,
                    transport,
                    catalog: new AgentCatalog(session.Paths),
                    dispatcher: uiDispatcher,
                    activityService: activity,
                    itemId: "item-deadlock-test",
                    markdownServices: AwMarkdownServicesFactory.Shared);

                controller.StartAsync().GetAwaiter().GetResult();

                // Blocking synchronously on the UI thread while DisposeAsync resumes on a ThreadPool thread
                // previously deadlocked inside RunOnUi(ReportExit) and Bridge.Dispose() -> RunOnUiSync.
                controller.DisposeAsync().AsTask().GetAwaiter().GetResult();

                unpumped.DrainAll();
                done.TrySetResult();
            }
            catch (Exception ex)
            {
                done.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "SimulatedStoppedUiThread",
        };
        uiThread.Start();

        await done.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(transport.Disposed);
        Assert.Contains("item-deadlock-test", activity.ExitedItemIds);
    }

    [Fact]
    public async Task AwUiDispatcher_Shutdown_cancels_pending_waiters_and_runs_subsequent_invocations_inline()
    {
        var ct = TestContext.Current.CancellationToken;
        var unpumped = new UnpumpedUiDispatcher(Environment.CurrentManagedThreadId);
        var uiDispatcher = new AwUiDispatcher(unpumped);

        var queuedTask = Task.Run(() => uiDispatcher.InvokeAsync(static () => { }, ct), ct);
        await Task.Delay(30, ct);
        Assert.False(queuedTask.IsCompleted);

        uiDispatcher.Shutdown();

        Assert.True(uiDispatcher.IsShutDown);
        Assert.False(uiDispatcher.IsAttached);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await queuedTask.WaitAsync(TimeSpan.FromSeconds(2), ct));

        var ranAfterShutdown = false;
        await Task.Run(() => uiDispatcher.InvokeAsync(() => ranAfterShutdown = true, ct), ct).WaitAsync(TimeSpan.FromSeconds(2), ct);
        Assert.True(ranAfterShutdown);
    }

    [Fact]
    public async Task InstallAndRestart_requests_explicit_quit_and_OnExit_installs_update_with_active_async_agent_session()
    {
        var ct = TestContext.Current.CancellationToken;
        using var paths = new TempAppPaths();
        var updater = new ReadyUpdateServiceDouble();
        var transportFactory = new AsyncDisposingTransportFactory(TimeSpan.FromMilliseconds(30));

        try
        {
            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAppPaths>(paths));
                services.Replace(ServiceDescriptor.Singleton(new UserHome(paths.Home)));
                services.Replace(ServiceDescriptor.Singleton<IUpdateService>(updater));
                services.Replace(ServiceDescriptor.Singleton<IAwAgentTransportFactory>(transportFactory));
            };

            Exception? captured = null;
            var exitCode = await Task.Run(() =>
            {
                var platform = new HeadlessPlatform();
                using var renderer = new SoftwareRenderBackend();
                var fonts = ArcFonts.CreateFontCollection(includeSystemFonts: true);
                var textEngine = new DefaultTextEngine(fonts);

                var application = OctopusAwApplication.CreateLive(
                    platform: platform,
                    shutdownMode: ShutdownMode.OnExplicitShutdown);

                using var builder = AwAppBuilder.Create()
                    .UsePlatform(platform)
                    .UseRenderer(renderer)
                    .UseTextEngine(textEngine)
                    .UseShutdownMode(ShutdownMode.OnExplicitShutdown)
                    .ConfigureHost((host, ctx) =>
                    {
                        host.Root.UseArcFonts();
                        application.AttachPlatform(ctx.Platform, host.Root, ctx.Renderer);
                        application.ThemeService?.Attach(host.Root);

                        platform.Dispatcher.Post(() =>
                        {
                            try
                            {
                                platform.RunFrame();
                                platform.RunFrame();

                                var runtime = application.Runtime!;
                                var projectDir = Path.Combine(paths.Root, "demo-project");
                                Directory.CreateDirectory(projectDir);
                                var project = runtime.AddProjectAsync(projectDir, "Demo", activate: true).GetAwaiter().GetResult();
                                var pane = runtime.OpenAgentTab("claude");
                                Assert.NotNull(project);
                                Assert.NotNull(pane);

                                var controller = runtime.FindAgentSession(pane!.Id);
                                Assert.NotNull(controller);

                                // Open the real Settings -> About page inside OctopusAwShell and click "安装并重启".
                                runtime.OpenSettings("about");
                                for (var i = 0; i < 4; i++)
                                {
                                    platform.RunFrame();
                                }

                                var restartButton = FindByAttribute(host.Root.RootElement, "data-slot", "about-install-restart-label");
                                Assert.NotNull(restartButton);

                                var clickPoint = new Point(10, 10);
                                host.Root.Input.DispatchPointer(
                                    new RawPointerEvent(
                                        RawPointerEventType.Down,
                                        PointerType.Mouse,
                                        0,
                                        clickPoint,
                                        PointerButtons.Left,
                                        PointerButtons.Left,
                                        KeyModifiers.None,
                                        TimeSpan.Zero),
                                    restartButton);
                                host.Root.Input.DispatchPointer(
                                    new RawPointerEvent(
                                        RawPointerEventType.Up,
                                        PointerType.Mouse,
                                        0,
                                        clickPoint,
                                        PointerButtons.Left,
                                        PointerButtons.None,
                                        KeyModifiers.None,
                                        TimeSpan.FromMilliseconds(10)),
                                    restartButton);
                            }
                            catch (Exception ex)
                            {
                                captured = ex;
                                application.Lifetime?.Shutdown(1);
                            }
                        });
                    });

                return builder.RunApplication(application);
            }, ct).WaitAsync(TimeSpan.FromSeconds(10), ct);

            if (captured is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
            }

            Assert.Equal(0, exitCode);
            Assert.True(updater.RelaunchAfterInstall);
            Assert.Equal(1, updater.InstallOnExitCalls);
            Assert.False(AwAppHost.IsInitialized);
        }
        finally
        {
            AwAppHost.ConfigureOverrides = null;
            AwAppHost.Reset();
        }
    }

    private static Element? FindByAttribute(Element root, string name, string expected)
    {
        if (string.Equals(root.GetAttribute(name), expected, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindByAttribute(child, name, expected) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private sealed class UnpumpedUiDispatcher(int uiThreadId) : IDispatcher
    {
        private readonly ConcurrentQueue<Action> _queue = new();

        public bool CheckAccess() => Environment.CurrentManagedThreadId == uiThreadId;

        public void Post(Action action) => _queue.Enqueue(action);

        public void DrainAll()
        {
            while (_queue.TryDequeue(out var action))
            {
                action();
            }
        }
    }

    private sealed class AsyncDisposingTransportFactory(TimeSpan disposeDelay) : IAwAgentTransportFactory
    {
        public IAwAgentTransport Create(string agentId) => new AsyncDisposingAgentTransport(disposeDelay);
    }

    private sealed class AsyncDisposingAgentTransport(TimeSpan disposeDelay) : IAwAgentTransport
    {
        public event Action<AcpRuntimeEvent>? EventReceived
        {
            add { }
            remove { }
        }

        public bool IsConnected { get; private set; }

        public string? SessionId { get; private set; }

        public int ProtocolVersion => 2;

        public string SourceLabel => "test-async-dispose";

        public AcpSessionModeState? Modes => null;

        public AcpSessionModelState? Models => null;

        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => [];

        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [];

        public bool Disposed { get; private set; }

        public Task<AcpSessionStartResult> StartAsync(
            AwAgentTransportStartRequest request,
            AcpSessionCallbacks callbacks,
            CancellationToken cancellationToken = default)
        {
            IsConnected = true;
            SessionId = "sess-" + Guid.NewGuid().ToString("N")[..8];
            return Task.FromResult(new AcpSessionStartResult
            {
                Kind = "new",
                SessionId = SessionId,
            });
        }

        public Task<AcpPromptResult> PromptAsync(
            string text,
            IReadOnlyList<AcpPromptAttachment>? attachments = null,
            Action? onPromptWritten = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });

        public async Task CancelAsync(CancellationToken cancellationToken = default) =>
            await Task.Delay(disposeDelay, cancellationToken).ConfigureAwait(false);

        public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async ValueTask DisposeAsync()
        {
            await Task.Delay(disposeDelay).ConfigureAwait(false);
            IsConnected = false;
            Disposed = true;
        }
    }

    private sealed class TrackingActivityService : IItemActivityService
    {
        public ConcurrentBag<string> ExitedItemIds { get; } = [];

        public event EventHandler<string>? Changed
        {
            add { }
            remove { }
        }

        public ItemActivity Of(string itemId) => ItemActivity.Idle;

        public void ReportTitle(string itemId, string? rawTitle)
        {
        }

        public void ReportRemote(string itemId, ItemActivity activity)
        {
        }

        public void ReportStatus(string itemId, ItemActivity activity)
        {
        }

        public void MarkSeen(string itemId)
        {
        }

        public void ReportExit(string itemId) => ExitedItemIds.Add(itemId);
    }

    private sealed class ReadyUpdateServiceDouble : IUpdateService
    {
        private int _installOnExitCalls;

        public UpdateSnapshot Current { get; } = new()
        {
            Status = UpdateStatus.Ready,
            CurrentVersion = AppVersion.Parse("1.1.1000-preview.2"),
            Mode = UpdateMode.Auto,
            Channel = UpdateChannel.Preview,
            InstallKind = InstallKind.Installed,
            Offer = new UpdateOffer(
                AppVersion.Parse("1.1.1000-preview.3"),
                new UpdateManifest { Version = "1.1.1000-preview.3" },
                null),
        };

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public AppVersion? JustUpdatedTo => null;

        public bool RelaunchAfterInstall { get; set; }

        public int InstallOnExitCalls => Volatile.Read(ref _installOnExitCalls);

        public void Start()
        {
        }

        public Task CheckAsync(bool manual) => Task.CompletedTask;

        public Task DownloadAsync() => Task.CompletedTask;

        public void CancelDownload()
        {
        }

        public void SkipOffered()
        {
        }

        public void Defer(TimeSpan duration)
        {
        }

        public void ClearDeferral()
        {
        }

        public bool InstallOnExit()
        {
            Interlocked.Increment(ref _installOnExitCalls);
            return true;
        }
    }
}
