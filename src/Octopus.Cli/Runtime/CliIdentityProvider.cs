using Octopus.Platform;
using Octopus.Remote.Security;

namespace Octopus.Cli.Runtime;

/// <summary>
/// Loads or creates this computer's ECDSA P-256 device identity and remote secrets in the exact same
/// keystore / file layout as Octopus Desktop (<c>Octopus/remote</c> &amp; <c>&lt;DataDirectory&gt;/remote/</c>).
/// </summary>
internal sealed class CliIdentityProvider(IAppPaths paths, ISecretStore secrets)
{
    private const string KeyService = "Octopus/remote";
    public const string AccessPasswordName = "access-password";

    private readonly SemaphoreSlim _loading = new(1, 1);
    private DeviceIdentity? _identity;

    public string Folder => Path.Combine(paths.DataDirectory, "remote");

    public async Task<DeviceIdentity> GetAsync()
    {
        if (_identity is { } ready) return ready;
        await _loading.WaitAsync().ConfigureAwait(false);
        try
        {
            return _identity ??= await DeviceIdentityStore.LoadOrCreateAsync(
                new KeyVault(secrets),
                Path.Combine(Folder, "device.key")).ConfigureAwait(false);
        }
        finally
        {
            _loading.Release();
        }
    }

    public async Task<string?> LoadSecretAsync(string name)
    {
        try
        {
            if (secrets.IsAvailable) return await secrets.GetAsync(KeyService, name).ConfigureAwait(false);
            var file = Path.Combine(Folder, name);
            return File.Exists(file) ? (await File.ReadAllTextAsync(file).ConfigureAwait(false)).Trim() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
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
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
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
