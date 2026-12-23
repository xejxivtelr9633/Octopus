using Octopus.Core;
using Octopus.Platform;
using Octopus.Remote.Relay;
using Octopus.Storage;

namespace Octopus.Cli.Runtime;

/// <summary>
/// Pure .NET relay session access compatible with Octopus Desktop's <c>RelayAccess</c> (same keystore slot
/// <c>Octopus/remote :: relay-session</c> and fallback file <c>&lt;DataDirectory&gt;/remote/relay.session</c>).
/// </summary>
internal sealed class CliRelayAccess : IRelayGate
{
    private const string Service = "Octopus/remote";
    private const string SessionName = "relay-session";

    private readonly ISettingsStore _settings;
    private readonly string? _serverOverride;
    private readonly string? _officialUrl;
    private readonly RelaySession _session;

    public CliRelayAccess(
        ISettingsStore settings,
        ISecretStore secrets,
        IAppPaths paths,
        CliIdentityProvider identity,
        string? serverOverride = null)
    {
        _settings = settings;
        _serverOverride = string.IsNullOrWhiteSpace(serverOverride) ? null : serverOverride.Trim();
        var resolvedOfficial = ServiceEndpoints.OfficialServiceUrl ?? ServiceEndpoints.DefaultOfficialServiceUrl;
        _officialUrl = RelayAccountClient.ParseUrl(resolvedOfficial) is null ? null : resolvedOfficial.Trim();
        _session = new RelaySession(ResolveUrl, new Keystore(secrets, paths), identity.GetAsync);
        _session.Changed += () => Changed?.Invoke();
    }

    public event Action? Changed;

    public string Url => _session.Url;
    public RelayAccountInfo? Account => _session.Account;
    public bool SignInEnded => _session.SignInEnded;

    public Task LoadAsync() => _session.LoadAsync();
    public Task<bool> IsUsableAsync() => _session.IsUsableAsync();
    public Task<RelayEndpoint?> GetAsync(bool fresh = false, CancellationToken cancellationToken = default) => _session.GetAsync(fresh, cancellationToken);
    public Task<RelayDeviceLogin> BeginSignInAsync(string deviceName, CancellationToken cancellationToken = default) => _session.BeginSignInAsync(deviceName, cancellationToken);
    public Task<RelaySignInResult> CompleteSignInAsync(RelayDeviceLogin login, CancellationToken cancellationToken = default) => _session.CompleteSignInAsync(login, cancellationToken);
    public Task SignOutAsync() => _session.SignOutAsync();
    public Task KeepFreshAsync(TimeSpan period, CancellationToken cancellationToken) => _session.KeepFreshAsync(period, cancellationToken);

    public async Task SetUrlAsync(string? url)
    {
        var typed = string.IsNullOrWhiteSpace(url) ? null : url.Trim();
        var stored = typed is not null && IsOfficial(typed) ? null : typed;
        var effectiveNext = stored ?? _officialUrl;
        if (stored == _settings.Current.Remote.RelayUrl && effectiveNext == Url) return;
        if (RelayAccountClient.ParseUrl(effectiveNext) != RelayAccountClient.ParseUrl(Url))
        {
            await _session.ForgetAsync().ConfigureAwait(false);
        }
        _settings.Update(s => s.Remote.RelayUrl = stored);
        _settings.Flush();
        Changed?.Invoke();
    }

    private string? ResolveUrl()
    {
        if (!string.IsNullOrWhiteSpace(_serverOverride)) return _serverOverride;
        return string.IsNullOrWhiteSpace(_settings.Current.Remote.RelayUrl) ? _officialUrl : _settings.Current.Remote.RelayUrl;
    }

    private bool IsOfficial(string candidate) =>
        _officialUrl is not null
        && RelayAccountClient.ParseUrl(candidate) is { } parsed
        && parsed == RelayAccountClient.ParseUrl(_officialUrl);

    private sealed class Keystore(ISecretStore secrets, IAppPaths paths) : IRelaySessionStore
    {
        private string FilePath => Path.Combine(paths.DataDirectory, "remote", "relay.session");
        private static string LockFile => Path.Combine(Path.GetTempPath(), $"octopus-relay-session-{Environment.UserName}.lock");

        public async Task<string?> LoadAsync()
        {
            if (!secrets.IsAvailable)
            {
                return File.Exists(FilePath) ? await File.ReadAllTextAsync(FilePath).ConfigureAwait(false) : null;
            }
            return await secrets.GetAsync(Service, SessionName).ConfigureAwait(false);
        }

        public async Task<IDisposable> LockAsync(CancellationToken cancellationToken)
        {
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(45);
            while (true)
            {
                try
                {
                    return new FileStream(LockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException) when (DateTimeOffset.UtcNow < deadline)
                {
                    await Task.Delay(50, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return NoLock.Instance;
                }
            }
        }

        public async Task SaveAsync(string? value)
        {
            if (secrets.IsAvailable)
            {
                if (value is null) await secrets.DeleteAsync(Service, SessionName).ConfigureAwait(false);
                else await secrets.SetAsync(Service, SessionName, value).ConfigureAwait(false);
            }
            else if (value is null)
            {
                if (File.Exists(FilePath)) File.Delete(FilePath);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows())
                {
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }
                await using var stream = new FileStream(FilePath, options);
                await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(value)).ConfigureAwait(false);
            }
        }

        private sealed class NoLock : IDisposable
        {
            public static readonly NoLock Instance = new();
            public void Dispose() { }
        }
    }
}
