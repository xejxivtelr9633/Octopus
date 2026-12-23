using System.Net;
using System.Net.Sockets;
using Android.Content;
using Android.Net;

namespace Octopus.Mobile.Android;

/// <summary>
/// Tracks Android Wi-Fi link properties and forwards validated RFC 1918 IPv4 subnet changes
/// to <see cref="MobileHost.UpdateWifiNetworkAsync"/> for opportunistic LAN roaming.
/// </summary>
internal sealed class WifiNetworkObserver : ConnectivityManager.NetworkCallback
{
    private readonly ConnectivityManager _manager;
    private readonly Func<Task<bool>> _ensureAccessAsync;
    private long? _networkHandle;
    private int _stopped;

    private WifiNetworkObserver(ConnectivityManager manager, Func<Task<bool>> ensureAccessAsync)
    {
        _manager = manager;
        _ensureAccessAsync = ensureAccessAsync;
    }

    public static WifiNetworkObserver? Register(Context context, Func<Task<bool>> ensureAccessAsync)
    {
        if (context.GetSystemService(Context.ConnectivityService) is not ConnectivityManager manager)
        {
            return null;
        }

        try
        {
            using var builder = new NetworkRequest.Builder();
            _ = builder.AddTransportType(TransportType.Wifi);
            using var request = builder.Build();
            if (request is null)
            {
                return null;
            }

            var observer = new WifiNetworkObserver(manager, ensureAccessAsync);
            manager.RegisterNetworkCallback(request, observer);
            MobileHost.SupportsLanRoaming = true;
            return observer;
        }
        catch (Exception error) when (error is Java.Lang.SecurityException or Java.Lang.RuntimeException)
        {
            MobileHost.Diagnostics.Warn("NETWORK", $"Wi-Fi notifications unavailable: {error.GetType().Name}");
            return null;
        }
    }

    public override void OnLinkPropertiesChanged(Network network, LinkProperties linkProperties)
    {
        if (Volatile.Read(ref _stopped) != 0)
        {
            return;
        }

        _networkHandle = network.NetworkHandle;
        foreach (var link in linkProperties.LinkAddresses ?? [])
        {
            if (IPAddress.TryParse(link.Address?.HostAddress, out var address)
                && IsPrivateIpv4(address)
                && link.PrefixLength is >= 8 and <= 30)
            {
                ForwardWifiUpdate(address, link.PrefixLength, network.NetworkHandle, _ensureAccessAsync);
                return;
            }
        }

        ForwardWifiUpdate(null, 0, 0, null);
    }

    public override void OnLost(Network network)
    {
        if (Volatile.Read(ref _stopped) != 0 || _networkHandle != network.NetworkHandle)
        {
            return;
        }

        _networkHandle = null;
        ForwardWifiUpdate(null, 0, 0, null);
    }

    public void Stop()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }

        try
        {
            _manager.UnregisterNetworkCallback(this);
        }
        catch (Exception error) when (error is Java.Lang.IllegalArgumentException or Java.Lang.RuntimeException)
        {
        }

        _networkHandle = null;
        ForwardWifiUpdate(null, 0, 0, null);
        Dispose();
    }

    internal static bool IsPrivateIpv4(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        Span<byte> bytes = stackalloc byte[4];
        if (!address.TryWriteBytes(bytes, out var written) || written != 4) return false;
        return bytes[0] == 10
            || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
            || (bytes[0] == 192 && bytes[1] == 168);
    }

    private static void ForwardWifiUpdate(
        IPAddress? address,
        int prefixLength,
        long networkHandle,
        Func<Task<bool>>? ensureAccessAsync)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await MobileHost.UpdateWifiNetworkAsync(address, prefixLength, networkHandle, ensureAccessAsync)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                MobileHost.Diagnostics.Warn("NETWORK", $"Wi-Fi LAN update failed: {ex.Message}");
            }
        });
    }
}
