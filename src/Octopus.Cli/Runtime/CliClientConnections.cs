using Octopus.Remote.Client;
using Octopus.Remote.Security;
using Octopus.Storage;

namespace Octopus.Cli.Runtime;

/// <summary>
/// Device/client side of remote operation for <c>octopus hosts</c>, <c>attach</c>, and <c>exec</c>.
/// Reuses <see cref="RemoteHostConnections"/> with <c>TerminalBuild = null</c> so remote terminals stream raw VT bytes
/// straight to the local terminal stdout.
/// </summary>
internal sealed class CliClientConnections(
    CliIdentityProvider identity,
    ISettingsStore settings,
    CliRelayAccess relay)
    : RemoteHostConnections(
        identity.GetAsync,
        () => new PairedPeerStore(Path.Combine(identity.Folder, "hosts.json")),
        () => new DeviceDescription(
            string.IsNullOrWhiteSpace(settings.Current.Remote.DeviceName)
                ? $"{Environment.MachineName} (cli)"
                : settings.Current.Remote.DeviceName!.Trim(),
            DeviceKind.Desktop),
        HeadlessHostRuntime.BuildHello(),
        relay);
