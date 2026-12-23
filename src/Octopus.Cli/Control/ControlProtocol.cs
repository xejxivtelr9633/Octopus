using System.Security.Cryptography;
using System.Text;

namespace Octopus.Cli.Control;

internal sealed record ControlRequest(string Method, string? Arg1 = null, string? Arg2 = null, bool Flag = false);

internal sealed record ControlResponse(
    bool Ok,
    string? Error = null,
    string? Message = null,
    DaemonStatusPayload? Status = null,
    ControlPasswordResult? Password = null,
    ControlPairResult? Pair = null,
    ControlDeviceEntry[]? Devices = null);

internal sealed record DaemonStatusPayload(
    bool Running,
    int? Pid,
    string Version,
    string Target,
    string DeviceId,
    string DeviceName,
    bool SignedIn,
    string? AccountName,
    string? AccountEmail,
    string RelayUrl,
    string RelayState,
    string? RelayError,
    bool LanEnabled,
    int LanPort,
    string? ListenError,
    int SessionCount,
    int ActiveSessionCount,
    int ConnectedDevices,
    long WorkingSetBytes);

internal sealed record ControlPasswordResult(string Password);

internal sealed record ControlPairResult(string PairingLink, DateTimeOffset ExpiresAt);

internal sealed record ControlDeviceEntry(
    string DeviceId,
    string Name,
    string Kind,
    bool Connected,
    DateTimeOffset PairedAt,
    DateTimeOffset LastSeenAt);

internal static class ControlEndpoints
{
    public static string UnixSocketPath(string dataDirectory) =>
        Path.Combine(Path.GetFullPath(dataDirectory), "octopus.sock");

    public static string WindowsPipeName(string dataDirectory)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(dataDirectory).ToLowerInvariant()));
        return "octopus-ctl-" + Convert.ToHexStringLower(hash.AsSpan(0, 8));
    }
}
