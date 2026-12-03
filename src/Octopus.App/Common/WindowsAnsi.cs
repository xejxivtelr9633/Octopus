using System.Runtime.InteropServices;

namespace Octopus.App.Common;

/// <summary>Decoding in the Windows ANSI code page (CP_ACP), for clipboard data a legacy program wrote in it instead of UTF-8.</summary>
internal static unsafe partial class WindowsAnsi
{
    private const uint CpAcp = 0;

    /// <summary>The text of <paramref name="bytes"/> in the system's ANSI code page; null off Windows or when the system refuses.</summary>
    public static string? TryDecode(ReadOnlySpan<byte> bytes)
    {
        if (!OperatingSystem.IsWindows() || bytes.IsEmpty) return null;
        try
        {
            fixed (byte* source = bytes)
            {
                var length = MultiByteToWideChar(CpAcp, 0, source, bytes.Length, null, 0);
                if (length <= 0) return null;
                var chars = new char[length];
                fixed (char* target = chars)
                {
                    return MultiByteToWideChar(CpAcp, 0, source, bytes.Length, target, length) == length ? new string(chars) : null;
                }
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    [LibraryImport("kernel32.dll")]
    private static partial int MultiByteToWideChar(uint codePage, uint flags, byte* multiByteStr, int multiByteLength, char* wideCharStr, int wideCharLength);
}
