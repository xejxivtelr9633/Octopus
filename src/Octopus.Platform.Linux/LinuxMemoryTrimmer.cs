using System.Runtime.InteropServices;

namespace Octopus.Platform.Linux;

/// <summary>
/// Advises glibc to return free native heap pages to the kernel via <c>malloc_trim(0)</c>.
/// Safely degrades to a no-op on musl or other allocators without <c>malloc_trim</c>.
/// </summary>
public sealed class LinuxMemoryTrimmer : IMemoryTrimmer
{
    public void TrimProcessMemory()
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            _ = MallocTrim(0);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException)
        {
            // Non-critical OS hint (e.g. musl libc).
        }
    }

    [DllImport("libc", EntryPoint = "malloc_trim", ExactSpelling = true)]
    private static extern int MallocTrim(nuint pad);
}
