using System.Collections.Concurrent;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Octopus.Core.Plugins;
using Octopus.Plugins.Manifests;

namespace Octopus.Plugins.Runtime.Modules;

/// <summary>
/// Downloads, verifies (mandatory SHA-256), safely unpacks, and manages host-owned external binaries declared in
/// <c>contributes.binaries</c>. Binaries live under <see cref="PluginHost.BinariesDirectory"/> (outside the plugin's
/// writable <c>files</c> directory) and are always referenced by logical id rather than raw filesystem path.
/// </summary>
public sealed partial class ManagedBinaryManager : IDisposable
{
    public const int MaxChecksumFileBytes = 1024 * 1024;
    public const int MaxVersionManifestBytes = 256 * 1024;
    public const int MaxArchiveEntries = 5000;

    private static readonly HttpRequestOptionsKey<IReadOnlyList<string>> HostsOptionKey = new("octopus.binary.hosts");

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolveHost;
    private readonly Func<string?> _platformResolver;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _installLocks = new(StringComparer.Ordinal);

    [GeneratedRegex(@"^[0-9A-Za-z][0-9A-Za-z._+-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeVersionPattern();

    [GeneratedRegex(@"^(?<hash>[0-9a-fA-F]{64})\s+\*?(?<name>.+?)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex ChecksumLinePattern();

    public ManagedBinaryManager(
        HttpClient? httpClient = null,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolveHost = null,
        Func<string?>? platformResolver = null)
    {
        _resolveHost = resolveHost ?? Dns.GetHostAddressesAsync;
        _platformResolver = platformResolver ?? CurrentPlatformKey;
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                Credentials = null,
                ConnectTimeout = TimeSpan.FromSeconds(15),
                ConnectCallback = ConnectAsync,
            };
            _http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) };
            _ownsHttp = true;
        }
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
        foreach (var (_, gate) in _installLocks) gate.Dispose();
        _installLocks.Clear();
    }

    public static string? CurrentPlatformKey()
    {
        var arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X64 => "x64",
            _ => null,
        };
        if (arch is null) return null;

        if (OperatingSystem.IsMacOS()) return $"darwin-{arch}";
        if (OperatingSystem.IsLinux()) return $"linux-{arch}";
        if (OperatingSystem.IsWindows()) return $"win32-{arch}";
        return null;
    }

    public BinaryContribution RequireDeclaredBinary(PluginHost plugin, string binaryId)
    {
        plugin.Grants.Require("process.binaries");
        if (binaryId.IndexOfAny(['/', '\\']) >= 0
            || !plugin.Grants.Details("process.binaries").Contains(binaryId, StringComparer.Ordinal))
        {
            throw PluginApiException.Denied($"process.binaries:{binaryId}", canRequest: false);
        }

        return plugin.Manifest.Contributes.Binaries.FirstOrDefault(b => string.Equals(b.Id, binaryId, StringComparison.Ordinal))
            ?? throw new PluginApiException("NotFound", $"Binary \"{binaryId}\" is not declared in contributes.binaries.");
    }

    public JsonObject GetStatusJson(PluginHost plugin, string binaryId)
    {
        var binary = RequireDeclaredBinary(plugin, binaryId);
        var platform = _platformResolver();
        var supported = platform is not null && binary.Source.Targets.ContainsKey(platform);
        var meta = ReadInstalledMeta(plugin, binaryId);
        var executable = meta is not null ? TryResolveExecutablePath(plugin, binary, meta) : null;
        var installed = executable is not null && File.Exists(executable);

        return new JsonObject
        {
            ["id"] = binary.Id,
            ["title"] = binary.Title,
            ["platform"] = platform ?? "unsupported",
            ["supported"] = supported,
            ["installed"] = installed,
            ["version"] = installed ? meta?.Version : null,
            ["sha256"] = installed ? meta?.Sha256 : null,
            ["installedAt"] = installed ? meta?.InstalledAt : null,
        };
    }

    public string ResolveInstalledExecutable(PluginHost plugin, string binaryId)
    {
        var binary = RequireDeclaredBinary(plugin, binaryId);
        var meta = ReadInstalledMeta(plugin, binaryId);
        var executable = meta is not null ? TryResolveExecutablePath(plugin, binary, meta) : null;
        if (executable is null || !File.Exists(executable))
        {
            throw new PluginApiException("NotFound", $"Managed binary \"{binaryId}\" is not installed. Call octopus.process.ensureBinary('{binaryId}') first.");
        }
        return executable;
    }

    public bool Remove(PluginHost plugin, string binaryId)
    {
        _ = RequireDeclaredBinary(plugin, binaryId);
        var dir = BinaryInstallDir(plugin, binaryId);
        if (!Directory.Exists(dir)) return false;
        TryDeleteDirectory(dir);
        plugin.Write(PluginLogLevel.Info, $"process.removeBinary: removed {binaryId}");
        return true;
    }

    public async Task<JsonObject> EnsureInstalledAsync(PluginHost plugin, string binaryId, bool update, CancellationToken ct)
    {
        var binary = RequireDeclaredBinary(plugin, binaryId);
        var platform = _platformResolver();
        if (platform is null || !binary.Source.Targets.TryGetValue(platform, out var target))
        {
            throw PluginApiException.Unsupported($"Managed binary \"{binaryId}\" does not provide a build for platform \"{platform ?? "unknown"}\"");
        }

        var lockKey = $"{plugin.Id}:{binaryId}";
        var gate = _installLocks.GetOrAdd(lockKey, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var existingMeta = ReadInstalledMeta(plugin, binaryId);
            var existingExe = existingMeta is not null ? TryResolveExecutablePath(plugin, binary, existingMeta) : null;
            var isInstalled = existingExe is not null && File.Exists(existingExe);

            if (isInstalled && !update)
            {
                if (binary.Source.Type == "version-manifest"
                    || string.Equals(existingMeta!.Version, binary.Source.Version, StringComparison.Ordinal))
                {
                    return new JsonObject
                    {
                        ["id"] = binary.Id,
                        ["platform"] = platform,
                        ["supported"] = true,
                        ["installed"] = true,
                        ["updated"] = false,
                        ["version"] = existingMeta!.Version,
                        ["sha256"] = existingMeta.Sha256,
                        ["installedAt"] = existingMeta.InstalledAt,
                    };
                }
            }

            plugin.Grants.Require("net");
            var allowedHosts = plugin.Grants.Details("net");

            var version = await ResolveVersionAsync(binary.Source, allowedHosts, ct).ConfigureAwait(false);
            if (isInstalled && string.Equals(existingMeta!.Version, version, StringComparison.Ordinal))
            {
                return new JsonObject
                {
                    ["id"] = binary.Id,
                    ["platform"] = platform,
                    ["supported"] = true,
                    ["installed"] = true,
                    ["updated"] = false,
                    ["version"] = existingMeta.Version,
                    ["sha256"] = existingMeta.Sha256,
                    ["installedAt"] = existingMeta.InstalledAt,
                };
            }

            var archiveName = ExpandVersion(target.Archive, version);
            var downloadUrl = !string.IsNullOrWhiteSpace(target.Url)
                ? ExpandVersion(target.Url!, version)
                : CombineUrl(binary.Source.BaseUrl, archiveName);

            var expectedSha256 = await ResolveExpectedSha256Async(binary.Source, target, version, archiveName, allowedHosts, ct).ConfigureAwait(false);

            Directory.CreateDirectory(plugin.BinariesDirectory);
            var stagingRoot = Path.Combine(plugin.BinariesDirectory, $".staging-{binaryId}-{Guid.NewGuid():N}");
            var archivePath = Path.Combine(stagingRoot, "download.pkg");
            var unpackDir = Path.Combine(stagingRoot, "unpacked");
            Directory.CreateDirectory(unpackDir);

            try
            {
                var actualSha256 = await DownloadAndHashAsync(downloadUrl, archivePath, binary.Source.MaxArchiveBytes, allowedHosts, ct).ConfigureAwait(false);
                if (!CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(actualSha256),
                    Encoding.ASCII.GetBytes(expectedSha256)))
                {
                    throw new PluginApiException("Integrity", $"SHA-256 mismatch for \"{binaryId}\" v{version}: expected {expectedSha256}, got {actualSha256}.");
                }

                await ExtractAsync(archivePath, unpackDir, target, binary.Source.MaxUnpackedBytes, ct).ConfigureAwait(false);

                var entryFull = SafeChildPath(unpackDir, target.Entry);
                if (!File.Exists(entryFull))
                {
                    throw new PluginApiException("NotFound", $"Declared executable entry \"{target.Entry}\" was not found inside the downloaded archive.");
                }

                EnsureExecutablePermission(entryFull);

                var installedAt = DateTimeOffset.UtcNow.ToString("O");
                var meta = new JsonObject
                {
                    ["id"] = binary.Id,
                    ["version"] = version,
                    ["platform"] = platform,
                    ["entry"] = target.Entry,
                    ["sha256"] = actualSha256,
                    ["installedAt"] = installedAt,
                };
                await File.WriteAllTextAsync(Path.Combine(unpackDir, ".binary-meta.json"), meta.ToJsonString(), Encoding.UTF8, ct).ConfigureAwait(false);

                SwapInstalledDirectory(unpackDir, BinaryInstallDir(plugin, binaryId));
                plugin.Write(PluginLogLevel.Info, $"process.ensureBinary: installed {binaryId} v{version} ({platform}, sha256={actualSha256[..12]}...)");

                return new JsonObject
                {
                    ["id"] = binary.Id,
                    ["platform"] = platform,
                    ["supported"] = true,
                    ["installed"] = true,
                    ["updated"] = true,
                    ["version"] = version,
                    ["sha256"] = actualSha256,
                    ["installedAt"] = installedAt,
                };
            }
            finally
            {
                TryDeleteDirectory(stagingRoot);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<string> ResolveVersionAsync(BinarySourceSpec source, IReadOnlyList<string> allowedHosts, CancellationToken ct)
    {
        string raw;
        if (source.Type == "version-manifest")
        {
            var body = await DownloadTextAsync(source.VersionUrl!, MaxVersionManifestBytes, allowedHosts, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            raw = ReadJsonPathString(doc.RootElement, source.VersionField!)
                ?? throw new PluginApiException("Io", $"Version field \"{source.VersionField}\" was not found in version manifest.");
        }
        else
        {
            raw = source.Version ?? "";
        }

        var trimmed = raw.Trim();
        if (!SafeVersionPattern().IsMatch(trimmed) || trimmed.Contains("..", StringComparison.Ordinal))
        {
            throw new PluginApiException("Invalid", $"Resolved binary version \"{trimmed}\" is invalid.");
        }
        return trimmed;
    }

    private async Task<string> ResolveExpectedSha256Async(
        BinarySourceSpec source,
        BinaryTargetSpec target,
        string version,
        string archiveName,
        IReadOnlyList<string> allowedHosts,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(target.Sha256))
        {
            return target.Sha256.Trim().ToLowerInvariant();
        }
        if (string.IsNullOrWhiteSpace(source.ChecksumFile))
        {
            throw new PluginApiException("Integrity", "No SHA-256 checksum or checksumFile is configured for this binary.");
        }

        var checksumFile = ExpandVersion(source.ChecksumFile, version);
        var checksumUrl = CombineUrl(source.BaseUrl, checksumFile);
        var manifest = await DownloadTextAsync(checksumUrl, MaxChecksumFileBytes, allowedHosts, ct).ConfigureAwait(false);
        var targetFileName = Path.GetFileName(archiveName);

        var matches = new List<string>();
        foreach (var rawLine in manifest.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var m = ChecksumLinePattern().Match(line);
            if (!m.Success) continue;
            var listedName = m.Groups["name"].Value.Trim();
            if (listedName.StartsWith("./", StringComparison.Ordinal)) listedName = listedName[2..];
            if (string.Equals(listedName, archiveName, StringComparison.Ordinal)
                || string.Equals(listedName, targetFileName, StringComparison.Ordinal))
            {
                matches.Add(m.Groups["hash"].Value.ToLowerInvariant());
            }
        }

        if (matches.Count != 1)
        {
            throw new PluginApiException("Integrity", $"Checksum manifest did not contain a unique SHA-256 entry for \"{archiveName}\" (found {matches.Count}).");
        }
        return matches[0];
    }

    private async Task<string> DownloadTextAsync(string rawUrl, int maxBytes, IReadOnlyList<string> allowedHosts, CancellationToken ct)
    {
        using var response = await SendCheckedAsync(rawUrl, allowedHosts, ct).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength > maxBytes)
        {
            throw new PluginApiException("TooLarge", $"Response from {rawUrl} exceeds {maxBytes} bytes.");
        }
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + read > maxBytes)
            {
                throw new PluginApiException("TooLarge", $"Response from {rawUrl} exceeds {maxBytes} bytes.");
            }
            ms.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private async Task<string> DownloadAndHashAsync(string rawUrl, string destinationFile, long maxBytes, IReadOnlyList<string> allowedHosts, CancellationToken ct)
    {
        using var response = await SendCheckedAsync(rawUrl, allowedHosts, ct).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength > maxBytes)
        {
            throw new PluginApiException("TooLarge", $"Binary archive exceeds {maxBytes / (1024 * 1024)} MiB limit.");
        }

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var netStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var fileStream = new FileStream(destinationFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await netStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > maxBytes)
            {
                throw new PluginApiException("TooLarge", $"Binary archive exceeds {maxBytes / (1024 * 1024)} MiB limit.");
            }
            hasher.AppendData(buffer, 0, read);
            await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
        }
        return Convert.ToHexStringLower(hasher.GetHashAndReset());
    }

    private async Task<HttpResponseMessage> SendCheckedAsync(string rawUrl, IReadOnlyList<string> allowedHosts, CancellationToken ct)
    {
        var current = NetModule.ParseUrl(rawUrl, allowedHosts);
        for (var hop = 0; hop <= NetModule.MaxRedirects; hop++)
        {
            if (NetModule.IsInternalHost(current) && !NetModule.AllowsLoopbackForHost(current.Host, allowedHosts))
            {
                throw new PluginApiException("Io", $"{current.Host} resolves only to internal addresses.");
            }
            using var req = new HttpRequestMessage(HttpMethod.Get, current);
            req.Options.Set(HostsOptionKey, allowedHosts);
            HttpResponseMessage resp;
            try
            {
                resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException e)
            {
                throw new PluginApiException("Io", e.Message);
            }

            if ((int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location is { } location)
            {
                var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                resp.Dispose();
                if (hop == NetModule.MaxRedirects)
                {
                    throw new PluginApiException("Io", "Too many redirects while downloading managed binary.");
                }
                current = NetModule.ParseUrl(next.AbsoluteUri, allowedHosts);
                continue;
            }

            if (!resp.IsSuccessStatusCode)
            {
                var code = (int)resp.StatusCode;
                resp.Dispose();
                throw new PluginApiException("Io", $"Download from {current.Host} failed with HTTP {code}.");
            }
            return resp;
        }
        throw new PluginApiException("Io", "Too many redirects while downloading managed binary.");
    }

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var hosts = context.InitialRequestMessage.Options.TryGetValue(HostsOptionKey, out var h) ? h : [];
        var allowLoopback = NetModule.AllowsLoopbackForHost(context.DnsEndPoint.Host, hosts);
        var addresses = await _resolveHost(context.DnsEndPoint.Host, ct).ConfigureAwait(false);
        var usable = addresses.Where(a => !NetModule.IsInternal(a) || (allowLoopback && NetModule.IsLoopbackAddress(a))).ToArray();
        if (usable.Length == 0)
        {
            throw new HttpRequestException($"{context.DnsEndPoint.Host} resolves only to internal addresses.");
        }
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(usable, context.DnsEndPoint.Port, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task ExtractAsync(string archivePath, string destDir, BinaryTargetSpec target, long maxUnpackedBytes, CancellationToken ct)
    {
        switch (target.Format)
        {
            case "raw":
            {
                var outPath = SafeChildPath(destDir, target.Entry);
                Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
                File.Copy(archivePath, outPath, overwrite: true);
                break;
            }
            case "zip":
            {
                using var zip = ZipFile.OpenRead(archivePath);
                if (zip.Entries.Count > MaxArchiveEntries)
                {
                    throw new PluginApiException("TooLarge", $"Archive contains more than {MaxArchiveEntries} entries.");
                }
                long total = 0;
                var buffer = new byte[81920];
                foreach (var entry in zip.Entries)
                {
                    var name = entry.FullName.Replace('\\', '/');
                    if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                    {
                        throw new PluginApiException("Integrity", $"Archive contains forbidden symbolic link: {name}");
                    }
                    if (name.EndsWith('/')) continue;
                    var outPath = SafeChildPath(destDir, name);
                    Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
                    await using var input = entry.Open();
                    await using var output = new FileStream(outPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                    int read;
                    while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                    {
                        total += read;
                        if (total > maxUnpackedBytes)
                        {
                            throw new PluginApiException("TooLarge", $"Unpacked binary archive exceeds {maxUnpackedBytes / (1024 * 1024)} MiB.");
                        }
                        await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    }
                }
                break;
            }
            case "tar.gz":
            {
                await using var file = File.OpenRead(archivePath);
                await using var gzip = new GZipStream(file, CompressionMode.Decompress);
                await using var tar = new TarReader(gzip);
                long total = 0;
                var entries = 0;
                var buffer = new byte[81920];
                while (await tar.GetNextEntryAsync(copyData: false, ct).ConfigureAwait(false) is { } entry)
                {
                    if (++entries > MaxArchiveEntries)
                    {
                        throw new PluginApiException("TooLarge", $"Archive contains more than {MaxArchiveEntries} entries.");
                    }
                    if (entry.EntryType is TarEntryType.SymbolicLink or TarEntryType.HardLink)
                    {
                        throw new PluginApiException("Integrity", $"Archive contains forbidden link entry: {entry.Name}");
                    }
                    if (entry.EntryType == TarEntryType.Directory) continue;
                    if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)) continue;

                    var name = entry.Name.Replace('\\', '/');
                    if (name.StartsWith("./", StringComparison.Ordinal)) name = name[2..];
                    var outPath = SafeChildPath(destDir, name);
                    Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
                    if (entry.DataStream is null) continue;
                    await using var output = new FileStream(outPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                    int read;
                    while ((read = await entry.DataStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                    {
                        total += read;
                        if (total > maxUnpackedBytes)
                        {
                            throw new PluginApiException("TooLarge", $"Unpacked binary archive exceeds {maxUnpackedBytes / (1024 * 1024)} MiB.");
                        }
                        await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    }
                }
                break;
            }
            default:
                throw new PluginApiException("Invalid", $"Unsupported archive format \"{target.Format}\".");
        }
    }

    private static string SafeChildPath(string rootDir, string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal)) normalized = normalized[2..];
        if (normalized.Length == 0 || normalized.StartsWith('/') || normalized.Contains(':') || normalized.Contains('\0')
            || normalized.Split('/').Any(seg => seg is "" or "." or ".."))
        {
            throw new PluginApiException("Integrity", $"Unsafe archive path \"{relativePath}\".");
        }
        var root = Path.GetFullPath(rootDir);
        var full = Path.GetFullPath(Path.Combine(root, normalized));
        if (!PackagePath.IsInside(root, full))
        {
            throw new PluginApiException("Integrity", $"Archive entry \"{relativePath}\" escapes destination directory.");
        }
        return full;
    }

    private static void EnsureExecutablePermission(string filePath)
    {
        if (OperatingSystem.IsWindows()) return;
        File.SetUnixFileMode(
            filePath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }

    private static void SwapInstalledDirectory(string unpackedDir, string targetDir)
    {
        string? backup = null;
        if (Directory.Exists(targetDir))
        {
            backup = targetDir + $".bak-{Guid.NewGuid():N}";
            Directory.Move(targetDir, backup);
        }
        try
        {
            Directory.Move(unpackedDir, targetDir);
        }
        catch
        {
            if (backup is not null && !Directory.Exists(targetDir))
            {
                try { Directory.Move(backup, targetDir); } catch { }
            }
            throw;
        }
        if (backup is not null) TryDeleteDirectory(backup);
    }

    private static string BinaryInstallDir(PluginHost plugin, string binaryId) =>
        Path.Combine(plugin.BinariesDirectory, binaryId);

    private sealed record InstalledMeta(string Version, string Entry, string? Sha256, string? InstalledAt);

    private static InstalledMeta? ReadInstalledMeta(PluginHost plugin, string binaryId)
    {
        var metaPath = Path.Combine(BinaryInstallDir(plugin, binaryId), ".binary-meta.json");
        if (!File.Exists(metaPath)) return null;
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(metaPath, Encoding.UTF8)) as JsonObject;
            var version = node?["version"]?.GetValue<string>();
            var entry = node?["entry"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(entry)) return null;
            return new InstalledMeta(
                version,
                entry,
                node?["sha256"]?.GetValue<string>(),
                node?["installedAt"]?.GetValue<string>());
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? TryResolveExecutablePath(PluginHost plugin, BinaryContribution binary, InstalledMeta meta)
    {
        try
        {
            var dir = BinaryInstallDir(plugin, binary.Id);
            return SafeChildPath(dir, meta.Entry);
        }
        catch (PluginApiException)
        {
            return null;
        }
    }

    private static string ExpandVersion(string template, string version) =>
        template.Replace("{version}", version, StringComparison.Ordinal);

    private static string CombineUrl(string baseUrl, string relative)
    {
        var prefix = baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/";
        return prefix + relative.TrimStart('/');
    }

    private static string? ReadJsonPathString(JsonElement root, string dotPath)
    {
        var current = root;
        foreach (var part in dotPath.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(part, out current))
            {
                return null;
            }
        }
        return current.ValueKind == JsonValueKind.String ? current.GetString() : null;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
