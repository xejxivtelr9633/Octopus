using System.Net;
using System.Net.NetworkInformation;
using Octopus.Agents.Providers;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Remote.Client;
using Octopus.Remote.Security;
using Octopus.Runtime;
using Octopus.Storage;

namespace Octopus.App.Remote;

/// <summary>This computer's device key, shared by its two roles (a host for other devices, a device for other hosts). Made on first use.</summary>
public sealed class RemoteIdentityProvider(IAppPaths paths, ISecretStore secrets)
{
    private const string KeyService = "Octopus/remote";
    private readonly SemaphoreSlim _loading = new(1, 1);
    private DeviceIdentity? _identity;

    /// <summary>Where the paired devices and hosts are kept.</summary>
    internal string? LoadedDeviceId => _identity?.Id;
    public string Folder => paths.RemoteDirectory;

    public async Task<DeviceIdentity> GetAsync()
    {
        if (_identity is { } ready) return ready;
        await _loading.WaitAsync().ConfigureAwait(false);
        try
        {
            return _identity ??= await DeviceIdentityStore.LoadOrCreateAsync(new KeyVault(secrets), Path.Combine(Folder, "device.key")).ConfigureAwait(false);
        }
        finally
        {
            _loading.Release();
        }
    }

    /// <summary>A secret of remote operation (beside the device key): from the keystore, or from a file only this user can read where there is none.</summary>
    public async Task<string?> LoadSecretAsync(string name)
    {
        try
        {
            if (secrets.IsAvailable) return await secrets.GetAsync(KeyService, name).ConfigureAwait(false);
            var file = Path.Combine(Folder, name);
            return File.Exists(file) ? (await File.ReadAllTextAsync(file).ConfigureAwait(false)).Trim() : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    public async Task SaveSecretAsync(string name, string value)
    {
        if (secrets.IsAvailable)
        {
            await secrets.SetAsync(KeyService, name, value).ConfigureAwait(false);
            return;
        }
        Directory.CreateDirectory(Folder);
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using var stream = new FileStream(Path.Combine(Folder, name), options);
        await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(value)).ConfigureAwait(false);
    }

    private sealed class KeyVault(ISecretStore secrets) : IKeyVault
    {
        public bool IsAvailable => secrets.IsAvailable;
        public Task<string?> GetAsync(string name) => secrets.GetAsync(KeyService, name);
        public Task SetAsync(string name, string value) => secrets.SetAsync(KeyService, name, value);
    }
}

/// <summary>
/// The device side of remote operation inside the desktop app (<see cref="RemoteHostConnections"/>, shared with the
/// phone app): this computer's key from the keystore, its paired hosts beside it, its name from the settings, the
/// relay it is signed in to, and the controller-side encrypted LLM tunnel proxy handler.
/// </summary>
public sealed class RemoteClientRuntime : RemoteHostConnections
{
    private readonly RemoteIdentityProvider _localIdentity;
    private readonly ISettingsStore _settings;
    private readonly Lock _networkMonitoringGate = new();
    private SystemConnectivityMonitor? _connectivityMonitor;
    private Action<string>? _connectivityChangedHandler;
    private Action<string>? _stateChangedStartHandler;
    private long _networkChangeGeneration;
    private int _networkMonitoringDisposed;
    internal string? LocalDeviceId => _localIdentity.LoadedDeviceId;
    internal string LocalDeviceName => string.IsNullOrWhiteSpace(_settings.Current.Remote.DeviceName)
        ? Environment.MachineName
        : _settings.Current.Remote.DeviceName!.Trim();

    /// <summary>Set by <see cref="CloudAutoStartService"/> so every consumer with <see cref="RemoteClientRuntime"/> can detect Octopus Cloud without circular DI.</summary>
    internal Func<string, bool>? IsCloudHostCheck { get; set; }

    /// <summary>
    /// True when <paramref name="hostId"/> is an Octopus Cloud host (via live cloud service, <see cref="DeviceKind.Cloud"/>,
    /// or same-account auto-trust <see cref="PairedVia.Account"/> used exclusively by Cloud hosts).
    /// </summary>
    internal bool IsCloudHost(string? hostId)
    {
        if (string.IsNullOrWhiteSpace(hostId)) return false;
        if (IsCloudHostCheck?.Invoke(hostId) == true) return true;
        return Hosts.Find(hostId) is { } peer && (peer.Kind == DeviceKind.Cloud || peer.Via == PairedVia.Account);
    }

    public RemoteClientRuntime(
        RemoteIdentityProvider identity,
        ISettingsStore settings,
        RelayAccess? relay = null,
        IModelProviderService? providers = null,
        ICoWorkProviderBridge? cowork = null)
        : base(
            identity.GetAsync,
            () => new PairedPeerStore(Path.Combine(identity.Folder, "hosts.json")),
            () => new DeviceDescription(string.IsNullOrWhiteSpace(settings.Current.Remote.DeviceName) ? Environment.MachineName : settings.Current.Remote.DeviceName!.Trim(), DeviceKind.Desktop),
            RemoteHostRuntime.Hello,
            relay)
    {
        _localIdentity = identity;
        _settings = settings;
        if (providers is not null)
        {
            LlmProxy = new RemoteLlmProxyHandler(new LocalProviderTunnelResolver(providers, cowork), grantStorePath: Path.Combine(identity.Folder, "llm-grants.tsv"));
        }
    }

    // Called once by the desktop app, before connecting the current project. With no saved hosts,
    // defer OS hooks and interface enumeration until the first pairing.
    internal Task StartNetworkMonitoringAsync(SystemConnectivityMonitor monitor)
    {
        if (Volatile.Read(ref _networkMonitoringDisposed) != 0)
        {
            return Task.CompletedTask;
        }

        var networkGate = new Lock();
        Task RefreshAsync(bool cancelStuckConnecting)
        {
            if (Volatile.Read(ref _networkMonitoringDisposed) != 0)
            {
                return Task.CompletedTask;
            }

            // Serialize reads so an old snapshot cannot overwrite a newer one.
            lock (networkGate)
            {
                if (Volatile.Read(ref _networkMonitoringDisposed) != 0)
                {
                    return Task.CompletedTask;
                }

                SetLanNetworks(SelectLanNetworks(RemoteHostRuntime.ReadLanCandidates()));
            }
            return ProbeAndReconnectAsync(cancelStuckConnecting: cancelStuckConnecting);
        }

        async Task OnNetworkChangedAsync()
        {
            var generation = Interlocked.Increment(ref _networkChangeGeneration);
            try
            {
                if (Volatile.Read(ref _networkMonitoringDisposed) != 0)
                {
                    return;
                }

                // The monitor reports the leading edge of a burst. Invalidate pending upgrades now, then
                // read the settled addresses after the notifications it coalesces (e.g. DHCP renewal).
                SetLanNetworks([]);
                await Task.Delay(SystemConnectivityMonitor.CoalesceMilliseconds).ConfigureAwait(false);
                if (Volatile.Read(ref _networkMonitoringDisposed) != 0
                    || Volatile.Read(ref _networkChangeGeneration) != generation)
                {
                    return;
                }

                await RefreshAsync(cancelStuckConnecting: true).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException)
            {
                // Expected during shutdown.
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning($"RemoteClientRuntime network refresh failed: {ex.Message}");
            }
        }

        void ConnectivityHandler(string reason) => _ = OnNetworkChangedAsync();
        var start = new Lazy<Task>(() => Task.Run(async () =>
        {
            try
            {
                lock (_networkMonitoringGate)
                {
                    if (Volatile.Read(ref _networkMonitoringDisposed) != 0)
                    {
                        return;
                    }

                    _connectivityMonitor = monitor;
                    _connectivityChangedHandler = ConnectivityHandler;
                    monitor.ConnectivityChanged += ConnectivityHandler;
                }

                monitor.EnsureStarted();
                await RefreshAsync(cancelStuckConnecting: false).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException)
            {
                // Expected during shutdown.
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning($"RemoteClientRuntime network monitoring startup failed: {ex.Message}");
            }
        }));

        void StateHandler(string hostId)
        {
            if (Volatile.Read(ref _networkMonitoringDisposed) == 0)
            {
                _ = start.Value;
            }
        }

        lock (_networkMonitoringGate)
        {
            if (Volatile.Read(ref _networkMonitoringDisposed) != 0)
            {
                return Task.CompletedTask;
            }

            _stateChangedStartHandler = StateHandler;
            StateChanged += StateHandler;
        }

        return Hosts.Peers.Count == 0 ? Task.CompletedTask : start.Value;
    }

    protected override void OnDisposing()
    {
        Interlocked.Exchange(ref _networkMonitoringDisposed, 1);
        SystemConnectivityMonitor? monitor;
        Action<string>? connectivityHandler;
        Action<string>? stateHandler;
        lock (_networkMonitoringGate)
        {
            monitor = _connectivityMonitor;
            connectivityHandler = _connectivityChangedHandler;
            stateHandler = _stateChangedStartHandler;
            _connectivityMonitor = null;
            _connectivityChangedHandler = null;
            _stateChangedStartHandler = null;
        }

        if (stateHandler is not null)
        {
            StateChanged -= stateHandler;
        }

        if (monitor is not null && connectivityHandler is not null)
        {
            monitor.ConnectivityChanged -= connectivityHandler;
        }
    }

    internal static IEnumerable<(IPAddress Address, int PrefixLength)> SelectLanNetworks(IEnumerable<RemoteHostRuntime.LanCandidate> candidates) =>
        candidates.Where(c => c.InterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet
                or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.FastEthernetT)
            .Where(c => !RemoteHostRuntime.IsVirtual(c))
            .Select(c => (c.Address, c.PrefixLength));

    private sealed class LocalProviderTunnelResolver(
        IModelProviderService providers,
        ICoWorkProviderBridge? cowork) : ILlmTunnelProviderResolver
    {
        public async Task<ResolvedTunnelUpstream?> ResolveUpstreamAsync(string providerId, CancellationToken cancellationToken = default)
        {
            var provider = providers.Find(providerId);
            if (provider is null || !provider.Enabled || !provider.AllowRemoteTunnel)
            {
                return null;
            }

            string baseUrl;
            string secret;
            if (CoWorkProviderIds.IsCoWorkProvider(provider.Id))
            {
                if (cowork is null)
                {
                    return null;
                }

                // CoWork providers run through an in-process ephemeral loopback proxy whose port & key
                // change on every app launch — always resolve the live endpoint instead of the persisted URL.
                var runtime = await cowork.ResolveRuntimeEndpointAsync(provider.Protocol, cancellationToken).ConfigureAwait(false);
                if (runtime is null || string.IsNullOrWhiteSpace(runtime.BaseUrl))
                {
                    return null;
                }

                baseUrl = runtime.BaseUrl;
                secret = runtime.LocalApiKey;
            }
            else
            {
                baseUrl = provider.BaseUrl;
                secret = await providers.ReadSecretAsync(provider.Id, cancellationToken).ConfigureAwait(false) ?? "";
            }

            return new ResolvedTunnelUpstream(
                ProviderProtocolNames.ToConfigName(provider.Protocol),
                baseUrl,
                secret,
                provider.AuthEnvPreference,
                provider.Headers.Count > 0 ? provider.Headers : null,
                provider.AllowRemoteTunnel);
        }
    }
}
