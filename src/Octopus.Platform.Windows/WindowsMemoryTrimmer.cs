using System.Runtime.InteropServices;

namespace Octopus.Platform.Windows;

/// <summary>
/// Advises Windows to trim the current process working set via <c>SetProcessWorkingSetSizeEx(-1, -1)</c>
/// after managed/native caches have been cleared while hidden in the system tray.
/// </summary>
public sealed class WindowsMemoryTrimmer : IMemoryTrimmer
{
    public void TrimProcessMemory()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            _ = SetProcessWorkingSetSizeEx(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1), 0);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException)
        {
            // Non-critical OS hint.
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSizeEx(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize, uint flags);
}
