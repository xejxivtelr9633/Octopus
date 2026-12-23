using System.Net;
using System.Reflection;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;

namespace Octopus.Mobile.Remote;

/// <summary>
/// Production bridge connecting AwAUI mobile hosts (Android, iOS, HarmonyOS, Desktop preview) to
/// <see cref="Octopus.Remote.Client"/>: device identity, <see cref="RelaySession"/>,
/// <see cref="RemoteHostConnections"/>, <see cref="LiveRemoteWorkspace"/>, and <see cref="IAccountSession"/>.
/// </summary>
public sealed class MobileRemoteClientBridge : IDisposable
{
    private readonly RelaySession _session;
    private readonly RemoteHostConnections _connections;
    private readonly MobileRemoteSettings _settings;
    private readonly LiveRemoteWorkspace _workspace;
    private readonly RelayMobileAccountSession _account;
    private readonly CancellationTokenSource _keepFreshCts = new();
    private readonly Lazy<Task<DeviceIdentity>> _identity;
    private bool _disposed;

    public MobileRemoteClientBridge(
        IMobileRemoteStore store,
        string deviceName,
        string? officialServer = null,
        Action<Action>? dispatchToUi = null,
        Func<Uri, CancellationToken, Task<IMessageTransport>>? dial = null,
        bool startBackgroundRefresh = true,
        bool localOnly = false)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceName);

        Directory.CreateDirectory(store.DataDirectory);

        var vault = new MobileRemoteVault(store);
        _settings = new MobileRemoteSettings(store.DataDirectory, officialServer ?? MobileRemoteBuild.ServiceUrl);
        if (localOnly)
        {
            _settings.LocalOnly = true;
        }

        _identity = new Lazy<Task<DeviceIdentity>>(() =>
            DeviceIdentityStore.LoadOrCreateAsync(vault, Path.Combine(store.DataDirectory, "device.key")));

        _session = new RelaySession(() => _settings.Server, vault, () => _identity.Value, kind: "phone");
        _connections = new RemoteHostConnections(
            () => _identity.Value,
            () => new PairedPeerStore(Path.Combine(store.DataDirectory, "hosts.json")),
            () => new DeviceDescription(deviceName, DeviceKind.Phone),
            Hello,
            _session);

        if (dial is not null)
        {
            _connections.Dial = dial;
        }

        _workspace = new LiveRemoteWorkspace(_session, _connections, _settings, dispatchToUi);
        _account = new RelayMobileAccountSession(_session, _settings, deviceName);

        if (startBackgroundRefresh)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await _session.LoadAsync().ConfigureAwait(false);
                    await _session.KeepFreshAsync(TimeSpan.FromHours(12), _keepFreshCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            });
        }
    }

    public IAccountSession Account => _account;

    public IRemoteWorkspace Workspace => _workspace;

    public LiveRemoteWorkspace LiveWorkspace => _workspace;

    public RemoteHostConnections Connections => _connections;

    public RelaySession Session => _session;

    public MobileRemoteSettings Settings => _settings;

    public bool SupportsLanRoaming
    {
        get => _workspace.SupportsLanRoaming;
        set => _workspace.SupportsLanRoaming = value;
    }

    /// <summary>Protocol capability hello advertised by the AwAUI mobile client to desktop/cloud hosts.</summary>
    public static HelloMessage Hello { get; } = new()
    {
        Protocol = RemoteProtocol.Version,
        MinProtocol = RemoteProtocol.Version,
        MaxProtocol = RemoteProtocol.LatestVersion,
        AppVersion = typeof(MobileRemoteClientBridge).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? string.Empty,
        Capabilities =
        [
            RemoteMethods.CapabilityWorkspace,
            RemoteMethods.CapabilityNativeSnapshot,
            RemoteMethods.CapabilitySizeRelease,
            RemoteMethods.CapabilityWorkspaces,
            RemoteMethods.CapabilityWorkspacesV2,
            RemoteMethods.CapabilityBrowse,
            RemoteMethods.CapabilityAcpGui,
            RemoteMethods.CapabilityAcpV2,
            RemoteMethods.CapabilityAcpMentions,
            RemoteMethods.CapabilityFiles,
            RemoteMethods.CapabilityGit,
            RemoteMethods.CapabilityUpload,
            RemoteMethods.CapabilityProtocolV2,
            RemoteMethods.CapabilityCompression,
            RemoteMethods.CapabilityFileStream,
            RemoteMethods.CapabilitySessionResume,
            RemoteMethods.CapabilityTransportQuic,
            RemoteMethods.CapabilityTransportP2p,
            RemoteMethods.CapabilityTransportMigrate,
            RemoteMethods.CapabilityProjectIcons,
            RemoteMethods.CapabilityProjectGroups,
            RemoteMethods.CapabilityBots,
            RemoteMethods.CapabilityBotGroups,
            RemoteMethods.CapabilityBotWorkItems,
            RemoteMethods.CapabilityBotChannels,
            RemoteMethods.CapabilityAcpInbox,
            RemoteMethods.CapabilityUsageSummary,
            RemoteMethods.CapabilitySshTunnels,
            RemoteMethods.CapabilityHostSettings,
            RemoteMethods.CapabilitySystemMetrics,
        ],
        TerminalBuild = typeof(Octopus.Terminal.ITerminalConnection).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
        Transport = TransportNegotiation.CreateDefault(),
    };

    /// <summary>Wires this live remote bridge into <see cref="MobileHost"/> for production mobile execution.</summary>
    public void BindToMobileHost()
    {
        MobileHost.Workspace = _workspace;
        MobileHost.Account = _account;
        MobileHost.RemoteBridge = this;
    }

    /// <summary>Reads stored relay session state from <see cref="IMobileRemoteStore"/> without network I/O.</summary>
    public Task LoadAsync(CancellationToken cancellationToken = default) =>
        _session.LoadAsync().WaitAsync(cancellationToken);

    /// <summary>Synchronous startup helper reading stored relay session state before initial page selection.</summary>
    public void Load() => Task.Run(() => _session.LoadAsync()).GetAwaiter().GetResult();

    /// <summary>Returns this phone's ECDSA P-256 device identity (loading or generating it on first call).</summary>
    public Task<DeviceIdentity> GetIdentityAsync() => _identity.Value;

    /// <summary>Returns a currently valid relay endpoint when signed in, or null.</summary>
    public Task<RelayEndpoint?> GetServerAsync(bool fresh, CancellationToken cancellationToken = default) =>
        _session.GetAsync(fresh, cancellationToken);

    /// <summary>Updates Wi-Fi subnet information for opportunistic LAN direct roaming.</summary>
    public Task SetWifiNetworkAsync(
        IPAddress? address,
        int prefixLength,
        long networkHandle = 0,
        Func<Task<bool>>? ensureAccessAsync = null) =>
        _disposed
            ? Task.CompletedTask
            : _connections.SetWifiNetworkAsync(address, prefixLength, networkHandle, ensureAccessAsync);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _keepFreshCts.Cancel();
        _keepFreshCts.Dispose();
        _account.Dispose();
        _workspace.Dispose();
        _connections.Dispose();
    }
}

/// <summary>
/// Live <see cref="IAccountSession"/> backed by <see cref="RelaySession"/> and <see cref="MobileRemoteSettings"/>.
/// </summary>
public sealed class RelayMobileAccountSession : IAccountSession, IDisposable
{
    private readonly RelaySession _session;
    private readonly MobileRemoteSettings _settings;
    private readonly string _deviceName;
    private readonly Lock _coWorkGate = new();
    private CoWorkIntegrationStatus? _cachedCoWorkStatus;
    private CoWorkTeamsInfo? _cachedCoWorkTeams;
    private CoWorkRechargeOptionsInfo? _cachedCoWorkRechargeOptions;
    private Task<CoWorkIntegrationStatus?>? _inFlightStatusTask;
    private Task<CoWorkTeamsInfo?>? _inFlightTeamsTask;
    private Task<CoWorkRechargeOptionsResult>? _inFlightOptionsTask;
    private long _coWorkCacheVersion;
    private bool _disposed;

    public RelayMobileAccountSession(RelaySession session, MobileRemoteSettings settings, string deviceName)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _deviceName = string.IsNullOrWhiteSpace(deviceName) ? "Octopus Mobile" : deviceName.Trim();
        _session.Changed += OnUnderlyingChanged;
        _settings.LocalOnlyChanged += OnUnderlyingChanged;
    }

    public bool IsSignedIn => _session.Account is not null;
    public bool IsLocalOnly => _settings.LocalOnly && !IsSignedIn;
    public string DisplayName => _session.Account?.Name ?? (IsLocalOnly ? "Local Mode" : "Guest");
    public string? Email => _session.Account?.Email;
    public string? Server => string.IsNullOrWhiteSpace(_settings.Server) ? null : _settings.Server;
    public string WalletBalanceText { get; set; } = "--";
    public CoWorkIntegrationStatus? CachedCoWorkStatus { get { lock (_coWorkGate) return _cachedCoWorkStatus; } }
    public CoWorkTeamsInfo? CachedCoWorkTeams { get { lock (_coWorkGate) return _cachedCoWorkTeams; } }
    public CoWorkRechargeOptionsInfo? CachedCoWorkRechargeOptions { get { lock (_coWorkGate) return _cachedCoWorkRechargeOptions; } }
    public bool SignInEnded => _session.SignInEnded;
    public bool IsSigningIn { get; private set; }
    public string? PendingSignInCode { get; private set; }
    public Uri? PendingSignInUri { get; private set; }
    public string? LastSignInError { get; private set; }

    public event Action? Changed;

    /// <summary>Raised during browser device-code sign-in as soon as the user code and verification URI are ready.</summary>
    public event Action<string, Uri>? SignInVerificationReady;

    public async Task SignInAsync(string? server = null, CancellationToken cancellationToken = default)
    {
        IsSigningIn = true;
        PendingSignInCode = null;
        PendingSignInUri = null;
        LastSignInError = null;
        Changed?.Invoke();

        try
        {
            if (!string.IsNullOrWhiteSpace(server))
            {
                if (RelayAccountClient.ParseUrl(server) is not { } parsed)
                {
                    throw new IOException("Invalid relay server address.");
                }

                if (parsed != RelayAccountClient.ParseUrl(_settings.Server))
                {
                    await _session.ForgetAsync().ConfigureAwait(false);
                }

                _settings.Use(server);
            }

            _settings.LocalOnly = false;
            var login = await _session.BeginSignInAsync(_deviceName, cancellationToken).ConfigureAwait(false);
            var verificationUri = login.VerificationUriComplete ?? login.VerificationUri;
            PendingSignInCode = login.UserCode;
            PendingSignInUri = verificationUri;
            SignInVerificationReady?.Invoke(login.UserCode, verificationUri);
            Changed?.Invoke();

            // Open the verification URL in the OS browser before polling so sign-in never hangs invisibly.
            MobileHost.OpenBrowser?.Invoke(verificationUri);

            var result = await _session.CompleteSignInAsync(login, cancellationToken).ConfigureAwait(false);
            if (result != RelaySignInResult.SignedIn)
            {
                throw new IOException($"Sign-in did not complete ({result}).");
            }
        }
        catch (Exception ex) when (ex is IOException or RelayException or InvalidOperationException)
        {
            LastSignInError = ex.Message;
            throw;
        }
        finally
        {
            IsSigningIn = false;
            PendingSignInCode = null;
            PendingSignInUri = null;
            Changed?.Invoke();
        }
    }

    public async Task SignInWithKeyAsync(string server, string accessKey, CancellationToken cancellationToken = default)
    {
        IsSigningIn = true;
        LastSignInError = null;
        Changed?.Invoke();

        try
        {
            if (RelayAccountClient.ParseUrl(server) is not { } parsed)
            {
                throw new IOException("Invalid relay server address.");
            }

            if (parsed != RelayAccountClient.ParseUrl(_settings.Server))
            {
                await _session.ForgetAsync().ConfigureAwait(false);
            }

            _settings.Use(server);
            _settings.LocalOnly = false;
            await _session.SignInWithKeyAsync(accessKey, _deviceName, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or RelayException or InvalidOperationException)
        {
            LastSignInError = ex.Message;
            throw;
        }
        finally
        {
            IsSigningIn = false;
            Changed?.Invoke();
        }
    }

    public Task<RelayEmailStartResult> StartEmailSignInAsync(string email, CancellationToken cancellationToken = default) =>
        _session.StartEmailSignInAsync(email, cancellationToken);

    public Task VerifyEmailSignInAsync(string email, string code, CancellationToken cancellationToken = default) =>
        _session.VerifyEmailSignInAsync(email, code, _deviceName, cancellationToken);

    public Task<RelayOAuthLogin> BeginOAuthSignInAsync(string provider, CancellationToken cancellationToken = default) =>
        _session.BeginOAuthSignInAsync(provider, _deviceName, cancellationToken);

    public Task<RelaySignInResult> CompleteOAuthSignInAsync(
        RelayOAuthLogin login,
        Task? callbackSignal = null,
        CancellationToken cancellationToken = default) =>
        _session.CompleteOAuthSignInAsync(login, callbackSignal, cancellationToken);

    public Task SignInWithAppleAsync(
        string identityToken,
        string? authorizationCode,
        string? fullName,
        CancellationToken cancellationToken = default) =>
        _session.SignInWithAppleAsync(identityToken, authorizationCode, fullName, _deviceName, cancellationToken);

    public void UseLocalOnly() => _settings.LocalOnly = true;

    public async Task SignOutAsync(CancellationToken cancellationToken = default)
    {
        _settings.LocalOnly = false;
        InvalidateCoWorkCache(clearStatus: true);
        WalletBalanceText = "--";
        await _session.SignOutAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<CoWorkIntegrationStatus?> GetCoWorkStatusAsync(CancellationToken cancellationToken = default)
    {
        Task<CoWorkIntegrationStatus?> shared;
        lock (_coWorkGate)
        {
            if (_inFlightStatusTask is { IsCompleted: false } existing)
            {
                shared = existing;
            }
            else
            {
                var version = _coWorkCacheVersion;
                shared = _inFlightStatusTask = FetchCoWorkStatusCoreAsync(version);
            }
        }

        return shared.WaitAsync(cancellationToken);
    }

    public Task<CoWorkTeamsInfo?> GetCoWorkTeamsAsync(CancellationToken cancellationToken = default)
    {
        Task<CoWorkTeamsInfo?> shared;
        lock (_coWorkGate)
        {
            if (_inFlightTeamsTask is { IsCompleted: false } existing)
            {
                shared = existing;
            }
            else
            {
                var version = _coWorkCacheVersion;
                shared = _inFlightTeamsTask = FetchCoWorkTeamsCoreAsync(version);
            }
        }

        return shared.WaitAsync(cancellationToken);
    }

    public async Task<(bool Succeeded, string? SelectedTeamId, string? SelectedTeamName, string? Error)> SelectCoWorkTeamAsync(
        string teamId,
        CancellationToken cancellationToken = default)
    {
        var endpoint = await _session.GetAsync(fresh: false, cancellationToken).ConfigureAwait(false);
        if (endpoint is null)
        {
            return (false, null, null, "not_signed_in");
        }

        var result = await RelayCoWorkClient.SelectTeamAsync(endpoint.Url, endpoint.Token, teamId, cancellationToken).ConfigureAwait(false);
        if (result.Succeeded)
        {
            InvalidateCoWorkCache(clearStatus: false);
        }

        return result;
    }

    public Task<CoWorkRechargeOptionsResult> GetCoWorkRechargeOptionsAsync(CancellationToken cancellationToken = default)
    {
        Task<CoWorkRechargeOptionsResult> shared;
        lock (_coWorkGate)
        {
            if (_inFlightOptionsTask is { IsCompleted: false } existing)
            {
                shared = existing;
            }
            else
            {
                var version = _coWorkCacheVersion;
                shared = _inFlightOptionsTask = FetchCoWorkRechargeOptionsCoreAsync(version);
            }
        }

        return shared.WaitAsync(cancellationToken);
    }

    private void InvalidateCoWorkCache(bool clearStatus)
    {
        lock (_coWorkGate)
        {
            _coWorkCacheVersion++;
            if (clearStatus)
            {
                _cachedCoWorkStatus = null;
            }

            _cachedCoWorkTeams = null;
            _cachedCoWorkRechargeOptions = null;
            _inFlightStatusTask = null;
            _inFlightTeamsTask = null;
            _inFlightOptionsTask = null;
        }
    }

    private async Task<CoWorkIntegrationStatus?> FetchCoWorkStatusCoreAsync(long version)
    {
        try
        {
            var endpoint = await _session.GetAsync(fresh: false, CancellationToken.None).ConfigureAwait(false);
            if (endpoint is null)
            {
                var applied = false;
                lock (_coWorkGate)
                {
                    if (_coWorkCacheVersion == version)
                    {
                        _cachedCoWorkStatus = null;
                        _cachedCoWorkTeams = null;
                        _cachedCoWorkRechargeOptions = null;
                        applied = true;
                    }
                }

                if (applied)
                {
                    WalletBalanceText = "--";
                    Changed?.Invoke();
                }

                return null;
            }

            var status = await RelayCoWorkClient.GetStatusAsync(endpoint.Url, endpoint.Token, CancellationToken.None).ConfigureAwait(false);
            var updated = false;
            lock (_coWorkGate)
            {
                if (_coWorkCacheVersion == version)
                {
                    var teamChanged = !string.Equals(_cachedCoWorkStatus?.SelectedTeamId, status?.SelectedTeamId, StringComparison.Ordinal);
                    _cachedCoWorkStatus = status;
                    if (teamChanged || status is not { Bound: true, Status: "active" })
                    {
                        _cachedCoWorkRechargeOptions = null;
                        if (status is not { Bound: true, Status: "active" })
                        {
                            _cachedCoWorkTeams = null;
                        }
                    }

                    updated = true;
                }
            }

            if (updated)
            {
                if (status?.Wallet is { } wallet)
                {
                    WalletBalanceText = FormatWalletCurrency(wallet.Currency, wallet.AvailableBalance);
                }

                Changed?.Invoke();
            }

            return status;
        }
        finally
        {
            lock (_coWorkGate)
            {
                if (_coWorkCacheVersion == version)
                {
                    _inFlightStatusTask = null;
                }
            }
        }
    }

    private async Task<CoWorkTeamsInfo?> FetchCoWorkTeamsCoreAsync(long version)
    {
        try
        {
            var endpoint = await _session.GetAsync(fresh: false, CancellationToken.None).ConfigureAwait(false);
            if (endpoint is null)
            {
                return null;
            }

            var teams = await RelayCoWorkClient.GetTeamsAsync(endpoint.Url, endpoint.Token, CancellationToken.None).ConfigureAwait(false);
            lock (_coWorkGate)
            {
                if (_coWorkCacheVersion == version && teams is not null)
                {
                    _cachedCoWorkTeams = teams;
                }
            }

            return teams;
        }
        finally
        {
            lock (_coWorkGate)
            {
                if (_coWorkCacheVersion == version)
                {
                    _inFlightTeamsTask = null;
                }
            }
        }
    }

    private async Task<CoWorkRechargeOptionsResult> FetchCoWorkRechargeOptionsCoreAsync(long version)
    {
        try
        {
            var endpoint = await _session.GetAsync(fresh: false, CancellationToken.None).ConfigureAwait(false);
            if (endpoint is null)
            {
                return new CoWorkRechargeOptionsResult(false, null, "not_signed_in");
            }

            var result = await RelayCoWorkClient.GetRechargeOptionsAsync(endpoint.Url, endpoint.Token, CancellationToken.None).ConfigureAwait(false);
            lock (_coWorkGate)
            {
                if (_coWorkCacheVersion == version && result.Succeeded && result.Options is not null)
                {
                    _cachedCoWorkRechargeOptions = result.Options;
                }
            }

            return result;
        }
        finally
        {
            lock (_coWorkGate)
            {
                if (_coWorkCacheVersion == version)
                {
                    _inFlightOptionsTask = null;
                }
            }
        }
    }

    public async Task<CoWorkRechargeCheckoutResult> CreateCoWorkRechargeCheckoutAsync(
        decimal amount,
        string? currency = null,
        CancellationToken cancellationToken = default)
    {
        var endpoint = await _session.GetAsync(fresh: false, cancellationToken).ConfigureAwait(false);
        return endpoint is null
            ? new CoWorkRechargeCheckoutResult(false, null, "not_signed_in")
            : await RelayCoWorkClient.CreateRechargeCheckoutAsync(endpoint.Url, endpoint.Token, amount, currency, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CoWorkRechargeOrderResult> GetCoWorkRechargeOrderAsync(
        string orderNo,
        CancellationToken cancellationToken = default)
    {
        var endpoint = await _session.GetAsync(fresh: false, cancellationToken).ConfigureAwait(false);
        return endpoint is null
            ? new CoWorkRechargeOrderResult(false, null, "not_signed_in")
            : await RelayCoWorkClient.GetRechargeOrderAsync(endpoint.Url, endpoint.Token, orderNo, cancellationToken).ConfigureAwait(false);
    }

    private static string FormatWalletCurrency(string? currency, decimal amount)
    {
        var code = string.IsNullOrWhiteSpace(currency) ? "USD" : currency.Trim().ToUpperInvariant();
        var formatted = amount.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
        return code switch
        {
            "USD" => $"${formatted}",
            "CNY" => $"¥{formatted}",
            "HKD" => $"HK${formatted}",
            "EUR" => $"€{formatted}",
            "GBP" => $"£{formatted}",
            _ => $"{formatted} {code}",
        };
    }

    private void OnUnderlyingChanged() => Changed?.Invoke();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _session.Changed -= OnUnderlyingChanged;
        _settings.LocalOnlyChanged -= OnUnderlyingChanged;
    }
}
