using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Xunit;

namespace Octopus.App.Tests;

public sealed class ConnectGateDeadlockTests
{
    /// <summary>
    /// A background auto-connect marshals to the UI thread while starting. A UI caller that joins the same connect
    /// (sending a prompt right after opening the tab) must not wait on a lock the background caller holds.
    /// </summary>
    [Fact]
    public void EnsureStarted_from_ui_while_background_connect_starts_does_not_deadlock()
    {
        var finished = false;
        Exception? failure = null;
        var ui = new Thread(() =>
        {
            try
            {
                using var session = AwTestApp.Fresh();
                var state = new AwAgentGuiTabState { AgentId = "claude", AgentName = "Claude", WorkingDirectory = session.Paths.Root };
                var transports = new InstantTransportFactory();
                var controller = new AwAcpSessionController(
                    state,
                    transports,
                    dispatcher: session.PlatformServices.Dispatcher,
                    itemId: "gate-1");

                // Not pumping yet: the background start blocks on this thread, exactly like a busy UI thread.
                var background = Task.Run(() => controller.EnsureStartedAsync());
                Thread.Sleep(500);
                var foreground = controller.EnsureStartedAsync();

                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (!(background.IsCompleted && foreground.IsCompleted) && DateTime.UtcNow < deadline)
                {
                    session.PumpFrames(1);
                    Thread.Sleep(1);
                }

                finished = background.IsCompletedSuccessfully && foreground.IsCompletedSuccessfully && transports.Created == 1;
            }
            catch (Exception e)
            {
                failure = e;
            }
        })
        { IsBackground = true };
        ui.Start();

        Assert.True(ui.Join(TimeSpan.FromSeconds(15)), "UI thread deadlocked on the connect gate.");
        Assert.Null(failure);
        Assert.True(finished);
    }

    private sealed class InstantTransportFactory : IAwAgentTransportFactory
    {
        private int _created;

        public int Created => Volatile.Read(ref _created);

        public IAwAgentTransport Create(string agentId)
        {
            Interlocked.Increment(ref _created);
            return new InstantTransport();
        }
    }
    private sealed class InstantTransport : IAwAgentTransport
    {
        public event Action<AcpRuntimeEvent>? EventReceived
        {
            add { }
            remove { }
        }

        public bool IsConnected { get; private set; }

        public string? SessionId { get; private set; }

        public int ProtocolVersion => 1;

        public string SourceLabel => "Instant";

        public AcpSessionModeState? Modes => null;

        public AcpSessionModelState? Models => null;

        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => [];

        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [];

        public Task<AcpSessionStartResult> StartAsync(
            AwAgentTransportStartRequest request,
            AcpSessionCallbacks callbacks,
            CancellationToken cancellationToken = default)
        {
            IsConnected = true;
            SessionId = "gate-session";
            return Task.FromResult(new AcpSessionStartResult { SessionId = SessionId });
        }

        public Task<AcpPromptResult> PromptAsync(
            string text,
            IReadOnlyList<AcpPromptAttachment>? attachments = null,
            Action? onPromptWritten = null,
            CancellationToken cancellationToken = default) => Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });

        public Task CancelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
