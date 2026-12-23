using System.Diagnostics;
using System.Runtime.InteropServices;
using Octopus.Platform;

namespace Octopus.Cli.Terminal;

/// <summary>
/// Switches the current interactive TTY into raw passthrough mode for <c>octopus attach</c> and restores the
/// previous terminal attributes on disposal. Uses POSIX <c>stty raw -echo</c> (portable across macOS/Linux/arm64/x64
/// with zero struct-layout ABI drift) and Windows <c>SetConsoleMode</c> VT flags.
/// </summary>
internal sealed class ConsoleRawMode : IDisposable
{
    private readonly string? _savedUnixStty;
    private readonly nint _winInHandle;
    private readonly nint _winOutHandle;
    private readonly uint _savedWinInMode;
    private readonly uint _savedWinOutMode;
    private readonly bool _winActive;
    private bool _disposed;

    private ConsoleRawMode(string? savedUnixStty, nint winIn, nint winOut, uint savedIn, uint savedOut, bool winActive)
    {
        _savedUnixStty = savedUnixStty;
        _winInHandle = winIn;
        _winOutHandle = winOut;
        _savedWinInMode = savedIn;
        _savedWinOutMode = savedOut;
        _winActive = winActive;
    }

    public static ConsoleRawMode Enter()
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected)
        {
            return new ConsoleRawMode(null, 0, 0, 0, 0, false);
        }

        if (OperatingSystem.IsWindows())
        {
            return EnterWindows();
        }

        var saved = RunStty("-g");
        if (!string.IsNullOrWhiteSpace(saved))
        {
            _ = RunStty("raw -echo -isig");
        }
        return new ConsoleRawMode(saved?.Trim(), 0, 0, 0, 0, false);
    }

    public static (int Columns, int Rows) GetWindowSize()
    {
        try
        {
            var cols = Console.WindowWidth;
            var rows = Console.WindowHeight;
            if (cols > 0 && rows > 0) return (cols, rows);
        }
        catch
        {
        }
        return (120, 36);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_winActive && OperatingSystem.IsWindows())
        {
            SetConsoleMode(_winInHandle, _savedWinInMode);
            SetConsoleMode(_winOutHandle, _savedWinOutMode);
            return;
        }

        if (!string.IsNullOrWhiteSpace(_savedUnixStty))
        {
            _ = RunStty(_savedUnixStty);
        }
    }

    private static ConsoleRawMode EnterWindows()
    {
        const int stdInputHandle = -10;
        const int stdOutputHandle = -11;
        const uint enableProcessedInput = 0x0001;
        const uint enableLineInput = 0x0002;
        const uint enableEchoInput = 0x0004;
        const uint enableVirtualTerminalInput = 0x0200;
        const uint enableVirtualTerminalProcessing = 0x0004;

        var inHandle = GetStdHandle(stdInputHandle);
        var outHandle = GetStdHandle(stdOutputHandle);
        if (!GetConsoleMode(inHandle, out var oldIn) || !GetConsoleMode(outHandle, out var oldOut))
        {
            return new ConsoleRawMode(null, 0, 0, 0, 0, false);
        }

        var newIn = (oldIn & ~(enableLineInput | enableEchoInput | enableProcessedInput)) | enableVirtualTerminalInput;
        var newOut = oldOut | enableVirtualTerminalProcessing;
        SetConsoleMode(inHandle, newIn);
        SetConsoleMode(outHandle, newOut);
        return new ConsoleRawMode(null, inHandle, outHandle, oldIn, oldOut, true);
    }

    private static string? RunStty(string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo("/bin/sh")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add($"stty {arguments} </dev/tty");
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            using var procStreams = new ProcessStreamLease(proc);
            var output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(1000);
            return proc.ExitCode == 0 ? output : null;
        }
        catch
        {
            return null;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetConsoleMode(nint hConsoleHandle, out uint lpMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetConsoleMode(nint hConsoleHandle, uint dwMode);
}
