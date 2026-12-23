using System.Collections.Concurrent;
using System.Text;
using Octopus.Platform;

namespace Octopus.Ssh;

/// <summary>Detects OpenSSH password / keyboard-interactive authentication failures from stderr output (#437).</summary>
public static class SshAuthErrorDetector
{
    public static bool IsAuthenticationFailure(string? stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr))
        {
            return false;
        }

        return stderr.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("Authentication failed", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("Too many authentication failures", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("keyboard-interactive", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("password authentication", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Details presented to the user when an SSH server requires password or keyboard-interactive authentication (#437).</summary>
public sealed record SshPasswordPromptRequest(
    string HostAlias,
    string HostName,
    string User,
    int Port,
    bool IsRetry = false,
    bool HasSavedPassword = false,
    string? ErrorMessage = null);

/// <summary>Result submitted by the user from the secure SSH password dialog (#437).</summary>
public sealed record SshPasswordPromptResult(
    string Password,
    bool SaveInKeychain = false);

/// <summary>UI-agnostic callback invoked when OpenSSH requires password authentication for a host (#437).</summary>
public interface ISshPasswordPrompter
{
    Task<SshPasswordPromptResult?> PromptAsync(SshPasswordPromptRequest request, CancellationToken cancellationToken = default);
}

/// <summary>
/// Manages per-session in-memory SSH passwords and optional OS keychain persistence through <see cref="ISecretStore"/> (#437).
/// Plaintext passwords are never written to JSON settings, project files, CLI arguments, or logs.
/// </summary>
public sealed class SshCredentialStore(ISecretStore? secretStore = null)
{
    public const string SecretService = "Octopus/ssh";

    private readonly ConcurrentDictionary<string, string> _sessionPasswords = new(StringComparer.OrdinalIgnoreCase);

    public static string NormalizeHostKey(string hostAlias) =>
        string.IsNullOrWhiteSpace(hostAlias) ? string.Empty : hostAlias.Trim().ToLowerInvariant();

    public bool IsKeychainAvailable => secretStore is { IsAvailable: true };

    public void SetSessionPassword(string hostAlias, string password)
    {
        var key = NormalizeHostKey(hostAlias);
        if (key.Length == 0 || string.IsNullOrEmpty(password))
        {
            return;
        }

        _sessionPasswords[key] = password;
    }

    public void InvalidateSessionPassword(string hostAlias)
    {
        var key = NormalizeHostKey(hostAlias);
        if (key.Length > 0)
        {
            _sessionPasswords.TryRemove(key, out _);
        }
    }

    public async Task<bool> HasSavedPasswordAsync(string hostAlias, CancellationToken cancellationToken = default)
    {
        var key = NormalizeHostKey(hostAlias);
        if (key.Length == 0 || secretStore is not { IsAvailable: true })
        {
            return false;
        }

        try
        {
            var saved = await secretStore.GetAsync(SecretService, key, cancellationToken).ConfigureAwait(false);
            return !string.IsNullOrEmpty(saved);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            return false;
        }
    }

    public async Task<string?> TryGetPasswordAsync(string hostAlias, CancellationToken cancellationToken = default)
    {
        var key = NormalizeHostKey(hostAlias);
        if (key.Length == 0)
        {
            return null;
        }

        if (_sessionPasswords.TryGetValue(key, out var cached) && !string.IsNullOrEmpty(cached))
        {
            return cached;
        }

        if (secretStore is not { IsAvailable: true })
        {
            return null;
        }

        try
        {
            var saved = await secretStore.GetAsync(SecretService, key, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(saved))
            {
                _sessionPasswords[key] = saved;
                return saved;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
        }

        return null;
    }

    public async Task SavePasswordAsync(string hostAlias, string password, CancellationToken cancellationToken = default)
    {
        var key = NormalizeHostKey(hostAlias);
        if (key.Length == 0 || string.IsNullOrEmpty(password))
        {
            return;
        }

        _sessionPasswords[key] = password;
        if (secretStore is { IsAvailable: true })
        {
            await secretStore.SetAsync(SecretService, key, password, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task ClearSavedPasswordAsync(string hostAlias, CancellationToken cancellationToken = default)
    {
        var key = NormalizeHostKey(hostAlias);
        if (key.Length == 0)
        {
            return;
        }

        _sessionPasswords.TryRemove(key, out _);
        if (secretStore is { IsAvailable: true })
        {
            try
            {
                await secretStore.DeleteAsync(SecretService, key, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
            }
        }
    }
}

/// <summary>
/// Ephemeral cross-platform <c>SSH_ASKPASS</c> bridge that supplies a password to OpenSSH via child-process environment
/// variables without ever passing the password on the command line or writing it to disk (#437).
/// Supports Windows OpenSSH, macOS OpenSSH, and Linux OpenSSH via <c>SSH_ASKPASS_REQUIRE=force</c>.
/// </summary>
public sealed class SshAskPassSession : IDisposable
{
    public const string SecretEnvVar = "OCTOPUS_SSH_ASKPASS_SECRET";

    private readonly string _tempDir;
    private readonly string _scriptPath;
    private readonly string _password;
    private bool _disposed;

    public SshAskPassSession(string password)
    {
        if (string.IsNullOrEmpty(password))
        {
            throw new ArgumentException("Password must not be empty.", nameof(password));
        }

        _password = password;
        _tempDir = Path.Combine(Path.GetTempPath(), "octopus-askpass-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(_tempDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        if (OperatingSystem.IsWindows())
        {
            _scriptPath = Path.Combine(_tempDir, "askpass.cmd");
            File.WriteAllText(
                _scriptPath,
                "@echo off\r\npowershell.exe -NoProfile -NonInteractive -Command \"[Console]::Out.WriteLine($env:OCTOPUS_SSH_ASKPASS_SECRET)\"\r\n",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        else
        {
            _scriptPath = Path.Combine(_tempDir, "askpass.sh");
            File.WriteAllText(
                _scriptPath,
                "#!/bin/sh\nprintf '%s\\n' \"$OCTOPUS_SSH_ASKPASS_SECRET\"\n",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.SetUnixFileMode(
                _scriptPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    public string ScriptPath => _scriptPath;

    /// <summary>Builds the child-process environment overlay for OpenSSH <c>SSH_ASKPASS</c> without leaking secrets to CLI args.</summary>
    public IReadOnlyDictionary<string, string> BuildEnvironment()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SSH_ASKPASS"] = _scriptPath,
            ["SSH_ASKPASS_REQUIRE"] = "force",
            ["DISPLAY"] = "octopus:0",
            [SecretEnvVar] = _password,
        };
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
