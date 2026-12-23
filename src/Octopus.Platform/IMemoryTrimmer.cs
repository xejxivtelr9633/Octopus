namespace Octopus.Platform;

/// <summary>
/// Advises the operating system allocator / memory manager to release unused physical pages back to the OS
/// (e.g. after a compacting GC when the desktop window is hidden in the system tray).
/// </summary>
public interface IMemoryTrimmer
{
    /// <summary>Best-effort hint to return freed native heap / working set pages to the OS. Never throws.</summary>
    void TrimProcessMemory();
}

/// <summary>No-op memory trimmer for tests and platforms without native trimming hooks.</summary>
public sealed class NoMemoryTrimmer : IMemoryTrimmer
{
    public static NoMemoryTrimmer Instance { get; } = new();

    public void TrimProcessMemory() { }
}
