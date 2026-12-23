using System.Runtime.InteropServices;

namespace Octopus.Platform.MacOS;

/// <summary>
/// Advises libmalloc on macOS to purge freed pages across all malloc zones back to the kernel via
/// <c>malloc_zone_pressure_relief(NULL, 0)</c>.
/// </summary>
public sealed class MacMemoryTrimmer : IMemoryTrimmer
{
    private const string LibSystem = "/usr/lib/libSystem.B.dylib";

    public void TrimProcessMemory()
    {
        if (!OperatingSystem.IsMacOS()) return;
        try
        {
            _ = MallocZonePressureRelief(IntPtr.Zero, 0);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException)
        {
            // Non-critical OS hint.
        }
    }

    [DllImport(LibSystem, EntryPoint = "malloc_zone_pressure_relief", ExactSpelling = true)]
    private static extern nuint MallocZonePressureRelief(IntPtr zone, nuint goal);
}
