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
}
