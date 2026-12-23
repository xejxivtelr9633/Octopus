using Octopus.App.Composition;
using Octopus.App.Remote;
using Octopus.App.Sidebar;
using Octopus.Core.Bots;
using Octopus.Remote.Client;

namespace Octopus.App.Bots.Remote;

public sealed record CloudBotTarget(
    bool IsCloud,
    string HostDeviceId,
    string? MachineId,
    string? TeamId,
    bool DesktopEnabled,
    bool IsHibernated,
    string? CloudState)
{
    public static readonly CloudBotTarget NotCloud = new(false, string.Empty, null, null, false, false, null);
}

/// <summary>
/// Resolves whether a <see cref="BotDefinition"/> (or the currently active host device in the desktop shell)
/// runs on an Octopus Cloud machine (personal or team-owned), its desktop entitlement, and its live
/// <see cref="RemoteHostClient"/>.
/// </summary>
public static class CloudBotTargetResolver
{
    public static CloudBotTarget Resolve(BotDefinition? bot, AwDeviceEntry? activeDevice = null)
    {
        // 1. Check explicit remote HostDeviceKey on the BotDefinition first (shared/remote cloud bots).
        if (bot is not null && AwBotUiHelpers.IsRemote(bot))
        {
            var rawKey = bot.HostDeviceKey?.Trim() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(rawKey))
            {
                var fromBotKey = ResolveByHostKey(rawKey);
                return fromBotKey.IsCloud ? fromBotKey : CloudBotTarget.NotCloud;
            }
        }

        // 2. Check the active host device when explicitly supplied, or fall back to shell sidebar device only when bot is null.
        // Avoid reaching into ambient sidebar Cloud state when resolving a specific local bot with activeDevice == null.
        var effectiveDevice = activeDevice;
        if (effectiveDevice is null && bot is null && AwAppHost.IsInitialized)
        {
            effectiveDevice = AwAppHost.TryGetExisting<AwSidebarState>()?.CurrentDevice;
        }

        if (effectiveDevice is { Kind: AwDeviceKind.Cloud })
        {
            var fromDevice = ResolveByHostKey(effectiveDevice.Id);
            if (fromDevice.IsCloud)
            {
                return fromDevice;
            }

            if (AwAppHost.IsInitialized
                && AwAppHost.TryGetExisting<AwCloudAutoStartService>() is { } cloud
                && cloud.Machine is { } personalMachine)
            {
                var hibernated = string.Equals(personalMachine.State, "hibernated", StringComparison.OrdinalIgnoreCase);
                return new CloudBotTarget(
                    IsCloud: true,
                    HostDeviceId: personalMachine.DeviceId ?? NormalizeHostId(effectiveDevice.Id),
                    MachineId: personalMachine.Id,
                    TeamId: null,
                    DesktopEnabled: true,
                    IsHibernated: hibernated,
                    CloudState: personalMachine.State);
            }

            var state = effectiveDevice.CloudState;
            var isHibernated = string.Equals(state, "hibernated", StringComparison.OrdinalIgnoreCase)
                || effectiveDevice.Status == AwDeviceConnectionStatus.Offline;
            return new CloudBotTarget(
                IsCloud: true,
                HostDeviceId: NormalizeHostId(effectiveDevice.Id),
                MachineId: effectiveDevice.Id.StartsWith("cloud:", StringComparison.OrdinalIgnoreCase)
                    ? effectiveDevice.Id["cloud:".Length..]
                    : null,
                TeamId: null,
                DesktopEnabled: true,
                IsHibernated: isHibernated,
                CloudState: state);
        }

        return CloudBotTarget.NotCloud;
    }

    private static CloudBotTarget ResolveByHostKey(string rawKey)
    {
        var hostId = NormalizeHostId(rawKey);
        if (AwAppHost.IsInitialized)
        {
            if (AwAppHost.TryGetExisting<AwCloudAutoStartService>() is { } cloud
                && cloud.Machine is { } personalMachine
                && (cloud.IsCloudHost(hostId)
                    || (!string.IsNullOrWhiteSpace(personalMachine.DeviceId) && string.Equals(personalMachine.DeviceId, hostId, StringComparison.Ordinal))
                    || string.Equals(rawKey, $"cloud:{personalMachine.Id}", StringComparison.OrdinalIgnoreCase)))
            {
                var hibernated = string.Equals(personalMachine.State, "hibernated", StringComparison.OrdinalIgnoreCase);
                return new CloudBotTarget(
                    IsCloud: true,
                    HostDeviceId: personalMachine.DeviceId ?? hostId,
                    MachineId: personalMachine.Id,
                    TeamId: null,
                    DesktopEnabled: true,
                    IsHibernated: hibernated,
                    CloudState: personalMachine.State);
            }

            if (AwAppHost.TryGetExisting<AwTeamSyncBridge>() is { } teamSync)
            {
                foreach (var tm in teamSync.CloudMachines)
                {
                    if ((!string.IsNullOrWhiteSpace(tm.DeviceId) && string.Equals(tm.DeviceId, hostId, StringComparison.Ordinal))
                        || string.Equals(rawKey, $"cloud:{tm.Id}", StringComparison.OrdinalIgnoreCase))
                    {
                        var hibernated = string.Equals(tm.State, "hibernated", StringComparison.OrdinalIgnoreCase);
                        return new CloudBotTarget(
                            IsCloud: true,
                            HostDeviceId: tm.DeviceId ?? hostId,
                            MachineId: tm.Id,
                            TeamId: tm.TeamId,
                            DesktopEnabled: true,
                            IsHibernated: hibernated,
                            CloudState: tm.State);
                    }
                }
            }
        }

        if (rawKey.StartsWith("cloud:", StringComparison.OrdinalIgnoreCase))
        {
            return new CloudBotTarget(
                IsCloud: true,
                HostDeviceId: hostId,
                MachineId: rawKey["cloud:".Length..],
                TeamId: null,
                DesktopEnabled: true,
                IsHibernated: true,
                CloudState: "hibernated");
        }

        return CloudBotTarget.NotCloud;
    }

    public static RemoteHostClient? ResolveClient(string? hostDeviceId, Func<string?, RemoteHostClient?>? bridgeResolver = null)
    {
        if (string.IsNullOrWhiteSpace(hostDeviceId))
        {
            return null;
        }

        if (bridgeResolver?.Invoke(hostDeviceId) is { } fromBridge)
        {
            return fromBridge;
        }

        if (!AwAppHost.IsInitialized)
        {
            return null;
        }

        var runtime = AwAppHost.TryGetExisting<RemoteClientRuntime>();
        if (runtime is null)
        {
            return null;
        }

        var normalized = NormalizeHostId(hostDeviceId);
        return runtime.ClientOf(hostDeviceId) ?? runtime.ClientOf(normalized);
    }

    private static string NormalizeHostId(string hostDeviceKey)
    {
        var trimmed = hostDeviceKey.Trim();
        if (trimmed.StartsWith("remote:", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed["remote:".Length..];
        }

        if (trimmed.StartsWith("host:", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed["host:".Length..];
        }

        if (trimmed.StartsWith("cloud:", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed["cloud:".Length..];
        }

        return trimmed;
    }
}
