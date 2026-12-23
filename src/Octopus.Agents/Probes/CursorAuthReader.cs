using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Octopus.Platform;

namespace Octopus.Agents.Probes;

internal enum CursorAuthReadStatus { Missing, Error, Ok, EncryptedDesktopUnsupported }
internal enum CursorAuthSource { Keychain, Cli, Desktop }
internal enum CursorAuthPlatform { MacOS, Windows, Linux }

internal sealed record CursorAuthSession(
    CursorSessionToken Token,
    CursorAuthSource Source,
    string? MembershipType = null,
    string? SubscriptionStatus = null);

internal sealed record CursorAuthReadResult(CursorAuthReadStatus Status, CursorAuthSession? Session, string? Message)
{
    public static CursorAuthReadResult MissingResult() => new(CursorAuthReadStatus.Missing, null, null);
    public static CursorAuthReadResult ErrorResult(string message) => new(CursorAuthReadStatus.Error, null, message);
    public static CursorAuthReadResult OkResult(CursorAuthSession session) => new(CursorAuthReadStatus.Ok, session, null);
}

internal interface ICursorAuthReader
{
    Task<CursorAuthReadResult> ReadAsync(IReadOnlyDictionary<string, string> environment, CancellationToken cancellationToken = default);
}

internal sealed record CursorAuthReaderOptions
{
    public CursorAuthPlatform? Platform { get; init; }
    public string? CliAuthPath { get; init; }
    public string? DesktopStateDbPath { get; init; }
}

internal sealed class CursorAuthReader : ICursorAuthReader
{
    private const string KeychainService = "cursor-access-token";
    private const string KeychainAccount = "cursor-user";
    private const string SafeStoragePrefix = "cursor-safe-storage:v1:";
    private const string KeychainError = "Unable to read the Cursor login from the macOS Keychain";
    private const string KeyringError = "Unable to read the Cursor login from the Linux keyring";
    private const string LockedKeyringError = "The Cursor login in the Linux keyring is locked or access was not granted";
    private const string CliReadError = "Unable to read the Cursor CLI auth file";
    private const string CliInvalidError = "Cursor CLI auth file is invalid";
    private const string DpapiError = "Unable to decrypt the Cursor CLI login";
    private const string IdeKeyError = "Unable to read the Cursor IDE encryption key";

    private readonly IProcessRunner _processes;
    private readonly CursorAuthReaderOptions _options;

    public CursorAuthReader(IProcessRunner? processes = null, CursorAuthReaderOptions? options = null)
    {
        _processes = processes ?? new ProcessRunner();
        _options = options ?? new CursorAuthReaderOptions();
    }

    public async Task<CursorAuthReadResult> ReadAsync(IReadOnlyDictionary<string, string> environment, CancellationToken cancellationToken = default)
    {
        var platform = _options.Platform ?? CurrentPlatform();
        var cliAuthPath = _options.CliAuthPath ?? DefaultCliAuthPath(platform, environment);
        var desktopDbPath = _options.DesktopStateDbPath ?? DefaultDesktopStateDbPath(platform, environment);
        var errors = new List<string>();
        CursorAuthSession? expired = null;

        CursorAuthSession? LiveOrExpired(string? raw, CursorAuthSource source, string? membershipType = null, string? subscriptionStatus = null)
        {
            var token = CursorSessionToken.Parse(raw);
            if (token is null) return null;
            var session = new CursorAuthSession(token, source, membershipType, subscriptionStatus);
            if (!token.IsExpired(DateTimeOffset.UtcNow)) return session;
            expired ??= session;
            return null;
        }

        var cliFile = ReadCliFileToken(cliAuthPath);
        if (platform == CursorAuthPlatform.MacOS)
        {
            var keychain = await ReadMacKeychainAsync(environment, cancellationToken).ConfigureAwait(false);
            if (keychain.Status == TokenReadStatus.Error && keychain.Message is { } error) errors.Add(error);
            if (keychain.Status == TokenReadStatus.Ok && LiveOrExpired(keychain.Token, CursorAuthSource.Keychain) is { } keychainSession) return CursorAuthReadResult.OkResult(keychainSession);
        }
        else if (platform == CursorAuthPlatform.Linux && cliFile.Status == TokenReadStatus.InKeyring)
        {
            var keyring = await ReadLinuxKeyringAsync(environment, cancellationToken).ConfigureAwait(false);
            if (keyring.Status == TokenReadStatus.Error && keyring.Message is { } error) errors.Add(error);
            if (keyring.Status == TokenReadStatus.Ok && LiveOrExpired(keyring.Token, CursorAuthSource.Keychain) is { } keyringSession) return CursorAuthReadResult.OkResult(keyringSession);
        }

        var cliRead = cliFile;
        if (platform == CursorAuthPlatform.Windows && cliFile.Status == TokenReadStatus.InKeyring)
        {
            cliRead = ReadWindowsDpapiToken(cliAuthPath);
        }
        if (cliRead.Status == TokenReadStatus.Error && cliRead.Message is { } cliError) errors.Add(cliError);
        if (cliRead.Status == TokenReadStatus.Ok && LiveOrExpired(cliRead.Token, CursorAuthSource.Cli) is { } cliSession) return CursorAuthReadResult.OkResult(cliSession);

        var desktop = await ReadDesktopRowsAsync(desktopDbPath, cancellationToken).ConfigureAwait(false);
        if (desktop.AccessToken is { Length: > 0 } storedToken)
        {
            var isEncrypted = storedToken.StartsWith(SafeStoragePrefix, StringComparison.Ordinal);
            if (isEncrypted && platform != CursorAuthPlatform.Windows)
            {
                return new CursorAuthReadResult(CursorAuthReadStatus.EncryptedDesktopUnsupported, null, null);
            }
            var decoded = isEncrypted
                ? DecodeWindowsIdeToken(storedToken, desktopDbPath)
                : new TokenReadResult(TokenReadStatus.Ok, storedToken, null);
            if (decoded.Status == TokenReadStatus.Error && decoded.Message is { } ideError) return CursorAuthReadResult.ErrorResult(ideError);
            if (decoded.Status == TokenReadStatus.Ok
                && LiveOrExpired(decoded.Token, CursorAuthSource.Desktop, desktop.MembershipType, desktop.SubscriptionStatus) is { } desktopSession)
            {
                return CursorAuthReadResult.OkResult(desktopSession);
            }
        }

        if (expired is not null) return CursorAuthReadResult.OkResult(expired);
        return errors.Count > 0 ? CursorAuthReadResult.ErrorResult(errors[0]) : CursorAuthReadResult.MissingResult();
    }

    private async Task<TokenReadResult> ReadMacKeychainAsync(IReadOnlyDictionary<string, string> environment, CancellationToken cancellationToken)
    {
        var result = await _processes.RunAsync("security", ["find-generic-password", "-s", KeychainService, "-a", KeychainAccount, "-w"],
            environment, null, TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
        if (result.Succeeded && result.StandardOutput.Trim() is { Length: > 0 } token) return new TokenReadResult(TokenReadStatus.Ok, token, null);
        if (result.ExitCode == 44
            || result.StandardError.Contains("could not be found", StringComparison.OrdinalIgnoreCase)
            || result.StandardOutput.Contains("could not be found", StringComparison.OrdinalIgnoreCase))
        {
            return new TokenReadResult(TokenReadStatus.Missing, null, null);
        }
        return new TokenReadResult(TokenReadStatus.Error, null, KeychainError);
    }

    private async Task<TokenReadResult> ReadLinuxKeyringAsync(IReadOnlyDictionary<string, string> environment, CancellationToken cancellationToken)
    {
        var result = await _processes.RunAsync("secret-tool", ["search", "service", "cursor-credentials", "account", "cursor-user"],
            environment, null, TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded) return new TokenReadResult(TokenReadStatus.Error, null, KeyringError);
        foreach (var line in result.StandardOutput.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (line.StartsWith("secret = ", StringComparison.Ordinal))
            {
                return TokenFromCredentialsJson(line["secret = ".Length..], out var token)
                    ? new TokenReadResult(TokenReadStatus.Ok, token, null)
                    : new TokenReadResult(TokenReadStatus.Missing, null, null);
            }
        }
        return result.StandardOutput.Contains('[', StringComparison.Ordinal)
            ? new TokenReadResult(TokenReadStatus.Error, null, LockedKeyringError)
            : new TokenReadResult(TokenReadStatus.Missing, null, null);
    }

    private TokenReadResult ReadWindowsDpapiToken(string authPath)
    {
        string blob;
        try
        {
            if (Path.GetDirectoryName(authPath) is not { Length: > 0 } authDir)
            {
                return new TokenReadResult(TokenReadStatus.Missing, null, null);
            }
            var dpapiPath = Path.Combine(authDir, "auth.dpapi");
            if (ReadBoundedFileText(dpapiPath) is not { } dpapiText)
            {
                return new TokenReadResult(TokenReadStatus.Missing, null, null);
            }
            using var document = JsonDocument.Parse(dpapiText);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("version", out var version)
                || version.ValueKind != JsonValueKind.Number
                || version.GetInt32() != 1
                || !document.RootElement.TryGetProperty("dpapi", out var dpapi)
                || dpapi.ValueKind != JsonValueKind.String
                || dpapi.GetString() is not { Length: > 0 } parsedBlob)
            {
                return new TokenReadResult(TokenReadStatus.Missing, null, null);
            }
            blob = parsedBlob;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException)
        {
            return new TokenReadResult(TokenReadStatus.Missing, null, null);
        }
        byte[] protectedBytes;
        try
        {
            protectedBytes = Convert.FromBase64String(blob);
        }
        catch (FormatException)
        {
            return new TokenReadResult(TokenReadStatus.Missing, null, null);
        }
        var plaintext = UnprotectCurrentUser(protectedBytes);
        return plaintext is null
            ? new TokenReadResult(TokenReadStatus.Error, null, DpapiError)
            : TokenFromCredentialsJson(Encoding.UTF8.GetString(plaintext), out var token)
                ? new TokenReadResult(TokenReadStatus.Ok, token, null)
                : new TokenReadResult(TokenReadStatus.Missing, null, null);
    }

    private static TokenReadResult ReadCliFileToken(string authPath)
    {
        try
        {
            if (ReadBoundedFileText(authPath) is not { } text) return new TokenReadResult(TokenReadStatus.Missing, null, null);
            if (TokenFromCredentialsJson(text, out var token)) return new TokenReadResult(TokenReadStatus.Ok, token, null);
            using var document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("storedIn", out var storedIn)
                && storedIn.ValueKind == JsonValueKind.String
                && storedIn.GetString() == "os-secret-store"
                ? new TokenReadResult(TokenReadStatus.InKeyring, null, null)
                : new TokenReadResult(TokenReadStatus.Missing, null, null);
        }
        catch (JsonException)
        {
            return new TokenReadResult(TokenReadStatus.Error, null, CliInvalidError);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new TokenReadResult(TokenReadStatus.Error, null, CliReadError);
        }
    }

    private static bool TokenFromCredentialsJson(string json, out string? token)
    {
        token = null;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("accessToken", out var accessToken)
                && accessToken.ValueKind == JsonValueKind.String
                && accessToken.GetString() is { Length: > 0 } value)
            {
                token = value;
                return true;
            }
        }
        catch (JsonException)
        {
        }
        return false;
    }

    private static async Task<DesktopRows> ReadDesktopRowsAsync(string dbPath, CancellationToken cancellationToken)
    {
        try
        {
            if (!File.Exists(dbPath)) return new DesktopRows(null, null, null);
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = 1,
            }.ToString();
            using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT key, value FROM ItemTable WHERE key IN ('cursorAuth/accessToken', 'cursorAuth/stripeMembershipType', 'cursorAuth/stripeSubscriptionStatus')";
            string? accessToken = null, membershipType = null, subscriptionStatus = null;
            using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var key = reader.GetString(0);
                var value = reader.IsDBNull(1) ? null : reader.GetString(1);
                if (key == "cursorAuth/accessToken") accessToken = value;
                else if (key == "cursorAuth/stripeMembershipType") membershipType = value;
                else if (key == "cursorAuth/stripeSubscriptionStatus") subscriptionStatus = value;
            }
            return new DesktopRows(accessToken, membershipType, subscriptionStatus);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            // A missing, busy or locked IDE database is transient and must not mask other sign-in sources.
            return new DesktopRows(null, null, null);
        }
    }

    private static TokenReadResult DecodeWindowsIdeToken(string stored, string desktopDbPath)
    {
        try
        {
            var encrypted = Convert.FromBase64String(stored[SafeStoragePrefix.Length..]);
            var userDataDir = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(desktopDbPath)));
            if (string.IsNullOrEmpty(userDataDir))
            {
                return new TokenReadResult(TokenReadStatus.Missing, null, null);
            }
            var localState = Path.Combine(userDataDir, "Local State");
            if (ReadBoundedFileText(localState) is not { } localStateText)
            {
                return new TokenReadResult(TokenReadStatus.Missing, null, null);
            }
            using var document = JsonDocument.Parse(localStateText);
            if (!document.RootElement.TryGetProperty("os_crypt", out var osCrypt)
                || !osCrypt.TryGetProperty("encrypted_key", out var encryptedKey)
                || encryptedKey.ValueKind != JsonValueKind.String
                || encryptedKey.GetString() is not { Length: > 0 } encryptedKeyBase64)
            {
                return new TokenReadResult(TokenReadStatus.Missing, null, null);
            }
            var wrapped = Convert.FromBase64String(encryptedKeyBase64);
            if (wrapped.Length < 5 || Encoding.ASCII.GetString(wrapped.AsSpan(0, 5)) != "DPAPI") return new TokenReadResult(TokenReadStatus.Missing, null, null);
            var key = UnprotectCurrentUser(wrapped.AsSpan(5).ToArray());
            if (key is null) return new TokenReadResult(TokenReadStatus.Error, null, IdeKeyError);
            var plaintext = DecryptChromiumV10(encrypted, key);
            return plaintext is null
                ? new TokenReadResult(TokenReadStatus.Missing, null, null)
                : new TokenReadResult(TokenReadStatus.Ok, Encoding.UTF8.GetString(plaintext), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException or CryptographicException)
        {
            return new TokenReadResult(TokenReadStatus.Missing, null, null);
        }
    }

    private static byte[]? DecryptChromiumV10(byte[] encrypted, byte[] key)
    {
        if (encrypted.Length < 3 + 12 + 16 || encrypted[0] != 'v' || encrypted[1] != '1' || encrypted[2] != '0') return null;
        var nonce = encrypted.AsSpan(3, 12);
        var ciphertext = encrypted.AsSpan(15, encrypted.Length - 15 - 16);
        var tag = encrypted.AsSpan(encrypted.Length - 16, 16);
        var plaintext = new byte[ciphertext.Length];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, ciphertext, tag, plaintext);
            return plaintext;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static byte[]? UnprotectCurrentUser(byte[] encrypted)
    {
        if (!OperatingSystem.IsWindows() || encrypted.Length == 0) return null;
        var inputBuffer = Marshal.AllocHGlobal(encrypted.Length);
        var output = new DataBlob();
        try
        {
            Marshal.Copy(encrypted, 0, inputBuffer, encrypted.Length);
            var input = new DataBlob { CbData = encrypted.Length, PbData = inputBuffer };
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptprotectUiForbidden, ref output) || output.PbData == IntPtr.Zero)
            {
                return null;
            }
            var plaintext = new byte[output.CbData];
            Marshal.Copy(output.PbData, plaintext, 0, output.CbData);
            return plaintext;
        }
        finally
        {
            if (output.PbData != IntPtr.Zero) LocalFree(output.PbData);
            Marshal.FreeHGlobal(inputBuffer);
        }
    }

    private static CursorAuthPlatform CurrentPlatform() =>
        OperatingSystem.IsWindows() ? CursorAuthPlatform.Windows : OperatingSystem.IsMacOS() ? CursorAuthPlatform.MacOS : CursorAuthPlatform.Linux;

    private static string DefaultCliAuthPath(CursorAuthPlatform platform, IReadOnlyDictionary<string, string> environment) => platform switch
    {
        CursorAuthPlatform.MacOS => Path.Combine(Home(environment), ".cursor", "auth.json"),
        CursorAuthPlatform.Windows => Path.Combine(Config("APPDATA", environment, Path.Combine(Home(environment), "AppData", "Roaming")), "Cursor", "auth.json"),
        _ => Path.Combine(Config("XDG_CONFIG_HOME", environment, Path.Combine(Home(environment), ".config")), "cursor", "auth.json"),
    };

    private static string DefaultDesktopStateDbPath(CursorAuthPlatform platform, IReadOnlyDictionary<string, string> environment) => platform switch
    {
        CursorAuthPlatform.MacOS => Path.Combine(Home(environment), "Library", "Application Support", "Cursor", "User", "globalStorage", "state.vscdb"),
        CursorAuthPlatform.Windows => Path.Combine(Config("APPDATA", environment, Path.Combine(Home(environment), "AppData", "Roaming")), "Cursor", "User", "globalStorage", "state.vscdb"),
        _ => Path.Combine(Config("XDG_CONFIG_HOME", environment, Path.Combine(Home(environment), ".config")), "Cursor", "User", "globalStorage", "state.vscdb"),
    };

    private static string Home(IReadOnlyDictionary<string, string> environment) =>
        Lookup(environment, "HOME")
        ?? Lookup(environment, "USERPROFILE")
        ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static string Config(string name, IReadOnlyDictionary<string, string> environment, string fallback) =>
        Lookup(environment, name) ?? Environment.GetEnvironmentVariable(name) ?? fallback;

    private static string? ReadBoundedFileText(string path)
    {
        if (!File.Exists(path)) return null;
        var info = new FileInfo(path);
        if (info.Length > ProbeRunner.MaxOutputBytes) return null;
        return File.ReadAllText(path);
    }

    private static string? Lookup(IReadOnlyDictionary<string, string> environment, string name) =>
        environment.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private enum TokenReadStatus { Missing, Error, Ok, InKeyring }
    private sealed record TokenReadResult(TokenReadStatus Status, string? Token, string? Message);
    private sealed record DesktopRows(string? AccessToken, string? MembershipType, string? SubscriptionStatus);

    private const uint CryptprotectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int CbData;
        public IntPtr PbData;
    }

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(ref DataBlob pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, uint dwFlags, ref DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
