using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Octopus.FileSystem;

/// <summary>An inode-like local filesystem object identity. Identities are comparable only within one host run.</summary>
public readonly record struct FileSystemObjectIdentity(ulong Device, ulong Node);

/// <summary>
/// A no-follow directory handle plus bounded exact file reads beneath it. POSIX uses openat/fstat so path-component
/// swaps and leaf links are not followed; unsupported platforms produce no handle and callers must fail closed.
/// </summary>
public sealed class OwnedDirectoryReader : IDisposable
{
    private const int MacOFDirectory = 0x00100000;
    private const int MacOFNoFollow = 0x00000100;
    private const int MacOFCloexec = 0x01000000;
    private const int LinuxODirectory = 0x00010000;
    private const int LinuxONoFollow = 0x00020000;
    private const int LinuxOCloexec = 0x00080000;
    private const int MacONonblock = 0x00000004;
    private const int LinuxONonblock = 0x00000800;
    private const int LinuxAtSymlinkNoFollow = 0x00000100;
    private const int LinuxAtEmptyPath = 0x00001000;
    private const uint LinuxStatxBasicStats = 0x000007ff;
    private const uint FileTypeMask = 0xF000;
    private const uint RegularFileType = 0x8000;
    private const uint DirectoryType = 0x4000;

    private readonly SafeFileHandle _directory;
    private bool _disposed;

    private OwnedDirectoryReader(string fullPath, SafeFileHandle directory, FileSystemObjectIdentity identity)
    {
        FullPath = fullPath;
        _directory = directory;
        Identity = identity;
    }

    public string FullPath { get; }
    public FileSystemObjectIdentity Identity { get; }

    public static bool IsSupported => IntPtr.Size == 8
        && ((OperatingSystem.IsMacOS()
                && RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.X64)
            || (OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64));

    public static bool TryOpen(string fullPath, out OwnedDirectoryReader? reader, out string error)
    {
        reader = null;
        error = "verified local filesystem identity is unavailable on this platform.";
        if (!IsSupported) return false;
        if (string.IsNullOrWhiteSpace(fullPath) || fullPath.Contains('\0', StringComparison.Ordinal)) return false;
        var fd = PosixOpen(PathBytes(fullPath), DirectoryOpenFlags());
        if (fd < 0) return false;
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        if (!TryFstat(handle, out var stat) || (stat.Mode & FileTypeMask) != DirectoryType)
        {
            handle.Dispose();
            return false;
        }
        reader = new OwnedDirectoryReader(fullPath, handle, stat.Identity);
        error = "";
        return true;
    }

    public bool TryReadExactFile(IReadOnlyList<string> parts, long maxBytes, out byte[] bytes, out string error)
    {
        bytes = [];
        error = "the artifact could not be opened inside the verified workspace.";
        if (_disposed || parts.Count == 0 || parts.Any(part => part.Length == 0 || part is "." or ".."
                || part.Contains('/') || part.Contains('\\') || part.Contains('\0')
                || part.Equals(".git", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }
        var fd = OpenFileByParts(parts);
        if (fd < 0) return false;
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        try
        {
            if (!TryFstat(handle, out var before) || (before.Mode & FileTypeMask) != RegularFileType)
            {
                error = "the artifact is not a regular file inside the verified workspace.";
                return false;
            }
            if (before.Size > maxBytes)
            {
                error = $"artifact is above the {maxBytes} byte limit.";
                return false;
            }
            if (before.Size > int.MaxValue)
            {
                error = $"artifact is above the {maxBytes} byte limit.";
                return false;
            }

            var duplicateFd = PosixDup(handle.DangerousGetHandle().ToInt32());
            if (duplicateFd < 0)
            {
                error = "the artifact file handle could not be duplicated for an exact read.";
                return false;
            }
            using (var duplicateHandle = new SafeFileHandle(duplicateFd, ownsHandle: true))
            using (var stream = new FileStream(duplicateHandle, FileAccess.Read, bufferSize: 0))
            {
                var wanted = (int)before.Size;
                var readBytes = new byte[wanted];
                var read = wanted == 0 ? 0 : stream.ReadAtLeast(readBytes, wanted, throwOnEndOfStream: false);
                if (read != wanted)
                {
                    error = "the artifact changed during reading; the short read was discarded.";
                    return false;
                }
                bytes = readBytes;
            }

            if (!TryFstat(handle, out var after) || !SameStableFileState(before, after))
            {
                bytes = [];
                error = "the artifact changed during reading; the unstable read was discarded.";
                return false;
            }
            var verificationFd = OpenFileByParts(parts);
            if (verificationFd < 0)
            {
                bytes = [];
                error = "the artifact path could not be re-verified after reading.";
                return false;
            }
            using var verification = new SafeFileHandle(verificationFd, ownsHandle: true);
            if (!TryFstat(verification, out var current) || !SameStableFileState(before, current))
            {
                bytes = [];
                error = "the artifact path changed while reading; the unverified read was discarded.";
                return false;
            }
            error = "";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            bytes = [];
            error = ex.Message;
            return false;
        }
        finally
        {
            handle.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _directory.Dispose();
    }

    private int OpenFileByParts(IReadOnlyList<string> parts)
    {
        var flags = FileOpenFlags();
        var directoryFlags = DirectoryOpenFlags();
        var currentFd = _directory.DangerousGetHandle().ToInt32();
        SafeFileHandle? ownedIntermediate = null;
        try
        {
            for (var i = 0; i < parts.Count - 1; i++)
            {
                var next = PosixOpenAt(currentFd, PathBytes(parts[i]), directoryFlags);
                if (next < 0) return -1;
                ownedIntermediate?.Dispose();
                ownedIntermediate = new SafeFileHandle(next, ownsHandle: true);
                currentFd = next;
            }
            return PosixOpenAt(currentFd, PathBytes(parts[^1]), flags);
        }
        finally
        {
            ownedIntermediate?.Dispose();
        }
    }

    private static bool SameStableFileState(FileObjectStat left, FileObjectStat right) =>
        left.Identity == right.Identity
        && left.Mode == right.Mode
        && left.Size == right.Size
        && left.ModifiedSeconds == right.ModifiedSeconds
        && left.ModifiedNanoseconds == right.ModifiedNanoseconds
        && left.ChangedSeconds == right.ChangedSeconds
        && left.ChangedNanoseconds == right.ChangedNanoseconds;

    private static int DirectoryOpenFlags() => OperatingSystem.IsMacOS()
        ? MacOFDirectory | MacOFNoFollow | MacOFCloexec
        : LinuxODirectory | LinuxONoFollow | LinuxOCloexec;

    private static int FileOpenFlags() => OperatingSystem.IsMacOS()
        ? MacOFNoFollow | MacOFCloexec | MacONonblock
        : LinuxONoFollow | LinuxOCloexec | LinuxONonblock;

    private static byte[] PathBytes(string path)
    {
        var raw = Encoding.UTF8.GetBytes(path);
        var terminated = new byte[raw.Length + 1];
        Array.Copy(raw, terminated, raw.Length);
        return terminated;
    }

    private static bool TryFstat(SafeFileHandle handle, out FileObjectStat stat)
    {
        stat = default;
        var buffer = Marshal.AllocHGlobal(256);
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                if (RuntimeInformation.ProcessArchitecture is not (Architecture.Arm64 or Architecture.X64)) return false;
                var rc = RuntimeInformation.ProcessArchitecture == Architecture.X64
                    ? PosixFstatInode64(handle.DangerousGetHandle().ToInt32(), buffer)
                    : PosixFstat(handle.DangerousGetHandle().ToInt32(), buffer);
                if (rc != 0) return false;
                stat = new FileObjectStat(
                    new FileSystemObjectIdentity((uint)Marshal.ReadInt32(buffer, 0), (ulong)Marshal.ReadInt64(buffer, 8)),
                    (ushort)Marshal.ReadInt16(buffer, 4),
                    Marshal.ReadInt64(buffer, 96),
                    Marshal.ReadInt64(buffer, 48),
                    Marshal.ReadInt64(buffer, 56),
                    Marshal.ReadInt64(buffer, 64),
                    Marshal.ReadInt64(buffer, 72));
                return true;
            }
            if (OperatingSystem.IsLinux())
            {
                if (RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64)) return false;
                if (PosixStatx(handle.DangerousGetHandle().ToInt32(), [0], LinuxAtEmptyPath | LinuxAtSymlinkNoFollow, LinuxStatxBasicStats, buffer) != 0) return false;
                var device = ((ulong)(uint)Marshal.ReadInt32(buffer, 136) << 32) | (uint)Marshal.ReadInt32(buffer, 140);
                stat = new FileObjectStat(
                    new FileSystemObjectIdentity(device, (ulong)Marshal.ReadInt64(buffer, 32)),
                    (ushort)Marshal.ReadInt16(buffer, 28),
                    Marshal.ReadInt64(buffer, 40),
                    Marshal.ReadInt64(buffer, 112),
                    Marshal.ReadInt32(buffer, 120),
                    Marshal.ReadInt64(buffer, 96),
                    Marshal.ReadInt32(buffer, 104));
                return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private readonly record struct FileObjectStat(
        FileSystemObjectIdentity Identity,
        uint Mode,
        long Size,
        long ModifiedSeconds,
        long ModifiedNanoseconds,
        long ChangedSeconds,
        long ChangedNanoseconds);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int PosixOpen([In] byte[] path, int flags);

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int PosixOpenAt(int directoryFd, [In] byte[] path, int flags);

    [DllImport("libc", EntryPoint = "dup", SetLastError = true)]
    private static extern int PosixDup(int fd);

    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int PosixFstat(int fd, IntPtr statBuffer);

    [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)]
    private static extern int PosixFstatInode64(int fd, IntPtr statBuffer);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int PosixStatx(int directoryFd, [In] byte[] path, int flags, uint mask, IntPtr statxBuffer);
}
