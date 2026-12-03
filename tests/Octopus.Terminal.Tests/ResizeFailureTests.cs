using System.ComponentModel;
using System.Runtime.CompilerServices;
using Octopus.Core.Terminals;
using Octopus.Terminal.Avalonia;
using TKCode.Terminal.Core;
using Xunit;

namespace Octopus.Terminal.Tests;

/// <summary>
/// A pty resize that fails (on Windows ResizePseudoConsole returns ERROR_NO_DATA while conhost's pipe is closing) must
/// not escape <see cref="TerminalSession.Resize(TerminalSize)"/>: it is called from the UI layout pass, and a throw there
/// aborts layout and rendering of the whole window.
/// </summary>
[Collection(TerminalSessionCollection.Name)]
public class ResizeFailureTests
{
    private sealed class FailingResize(bool async) : ITerminalConnection, ITerminalConnectionFactory
    {
        private readonly TaskCompletionSource<TerminalExit> _exit = new();
        public int Resizes;
        public int ProcessId => 1;
        public Task<TerminalExit> Exited => _exit.Task;
        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows) => this;
        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            yield break;
        }
        public ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight)
        {
            Interlocked.Increment(ref Resizes);
            var error = new Win32Exception(232, "ResizePseudoConsole failed");
            if (async) return ValueTask.FromException(error);
            throw error;
        }
        public ValueTask SignalAsync(TerminalSignal signal) => ValueTask.CompletedTask;
        public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>(null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_pty_resize_does_not_escape(bool async)
    {
        var conn = new FailingResize(async);
        await using var session = new TerminalSession(
            new LaunchSpec("x", [], null, new Dictionary<string, string>()), conn, new TerminalSize(80, 24, 0, 0),
            TerminalPalettes.Dark, ColorScheme.Dark, 100, () => false);
        session.Start();

        Assert.True(session.Resize(new TerminalSize(100, 30, 0, 0)));
        Assert.True(session.Resize(new TerminalSize(120, 40, 0, 0)));
        Assert.True(conn.Resizes >= 2);
    }

    /// <summary>Records every size the process is told; the first <paramref name="failures"/> resizes fail.</summary>
    private sealed class SizeLog(int failures, bool async) : ITerminalConnection, ITerminalConnectionFactory
    {
        private readonly TaskCompletionSource<TerminalExit> _exit = new();
        private int _failures = failures;
        public void FailNext(int n) => _failures = n;
        public List<(int Columns, int Rows)> Told { get; } = [];
        public int ProcessId => 1;
        public Task<TerminalExit> Exited => _exit.Task;
        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows) => this;
        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            yield break;
        }
        public ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight)
        {
            lock (Told) Told.Add((columns, rows));
            if (_failures > 0)
            {
                _failures--;
                var error = new Win32Exception(5, "ResizePseudoConsole failed");
                if (async) return ValueTask.FromException(error);
                throw error;
            }
            return ValueTask.CompletedTask;
        }
        public ValueTask SignalAsync(TerminalSignal signal) => ValueTask.CompletedTask;
        public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>(null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static readonly LaunchSpec Spec = new("x", [], null, new Dictionary<string, string>());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_resize_the_process_did_not_get_is_sent_again_when_the_same_grid_is_asked_for_again(bool async)
    {
        // Start sends 80x24; the resize to 100x30 fails. The grid is 100x30 but the process still believes 80x24, and
        // every later layout pass asks for the same 100x30: it must not be skipped as "no change".
        var conn = new SizeLog(failures: 0, async);
        await using var session = new TerminalSession(Spec, conn, new TerminalSize(80, 24, 0, 0),
            TerminalPalettes.Dark, ColorScheme.Dark, 100, () => false);
        session.Start();
        conn.FailNext(1);
        Assert.True(session.Resize(new TerminalSize(100, 30, 0, 0)));
        Assert.True(Until(() => conn.Told.Count >= 2));

        Assert.True(session.Resize(new TerminalSize(100, 30, 0, 0)));
        Assert.True(Until(() => conn.Told.Count >= 3));
        Assert.Equal((100, 30), conn.Told[^1]);

        // Once the process has the size, the same grid is no longer sent.
        Assert.True(session.Resize(new TerminalSize(100, 30, 0, 0)));
        Assert.Equal(3, conn.Told.Count);
    }

    [Fact]
    public async Task The_process_gets_the_grid_as_it_is_when_it_starts_not_as_it_was_when_the_start_began()
    {
        // The launch is planned after the size was read; a layout pass in between must not be lost for the process.
        var conn = new SizeLog(failures: 0, async: false);
        TerminalSession? session = null;
        session = new TerminalSession(
            _ =>
            {
                session!.Resize(new TerminalSize(132, 43, 0, 0));
                return new TerminalLaunch(Spec);
            },
            conn, new TerminalSize(80, 24, 0, 0), TerminalPalettes.Dark, ColorScheme.Dark, 100, () => false);
        await using var _ = session;
        session.Start();

        Assert.True(Until(() => conn.Told.Count > 0));
        Assert.Equal((132, 43), conn.Told[^1]);
    }

    private static bool Until(Func<bool> done)
    {
        var end = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < end)
        {
            if (done()) return true;
            Thread.Sleep(10);
        }
        return done();
    }
}
