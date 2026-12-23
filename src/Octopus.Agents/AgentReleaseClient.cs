using System.Net.Http.Headers;
using System.Text.Json;
using Octopus.Core.Agents;

namespace Octopus.Agents;

/// <summary>One published version of an agent, newest first in lists. The date is unknown for some sources.</summary>
public sealed record AgentRelease(string Version, DateTimeOffset? PublishedAt);

/// <summary>
/// Reads the public version lists of npm, PyPI, crates.io and GitHub. Used for agents whose package manager cannot say
/// which version is the newest (uv, pipx, cargo) and for scripts. Requests carry no information about the user.
/// </summary>
public sealed class AgentReleaseClient : IDisposable
{
    internal const int MaxReleases = 30;
    private const string DefaultNpmRegistry = "https://registry.npmjs.org/";
    private static readonly TimeSpan CacheTime = TimeSpan.FromMinutes(10);

    private readonly HttpClient _http;
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    /// <summary>GitHub allows 60 anonymous requests an hour; the hourly check and an open page must share them.</summary>
    private readonly Dictionary<string, (DateTimeOffset At, IReadOnlyList<AgentRelease> Releases)> _cache = new(StringComparer.Ordinal);

    public AgentReleaseClient(HttpMessageHandler? handler = null, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromSeconds(12);
        _http.MaxResponseContentBufferSize = 24 * 1024 * 1024;
        // GitHub and crates.io refuse requests without a product name.
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Octopus", null));
    }

    /// <summary>Stable releases, newest first; null when the list could not be read (offline, unknown package).</summary>
    public async Task<IReadOnlyList<AgentRelease>?> ListAsync(
        AgentReleaseFeed feed, string? npmRegistry = null, CancellationToken cancellationToken = default)
    {
        var address = AddressOf(feed, npmRegistry);
        if (address is null) return null;
        lock (_gate)
        {
            if (_cache.TryGetValue(address, out var cached) && _clock.GetUtcNow() - cached.At < CacheTime) return cached.Releases;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            // The short form of an npm document: versions without readmes and history.
            if (feed.Kind == "npm") request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.npm.install-v1+json"));
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(text);
            var releases = Newest(feed.Kind switch
            {
                "github" => ReadGitHub(document.RootElement),
                "npm" => ReadNpm(document.RootElement),
                "pypi" => ReadPyPi(document.RootElement),
                _ => ReadCrates(document.RootElement),
            });
            lock (_gate) _cache[address] = (_clock.GetUtcNow(), releases);
            return releases;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or InvalidOperationException
            || (e is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return null;
        }
    }

    /// <summary>Stable versions only, newest first, at most <see cref="MaxReleases"/>.</summary>
    internal static IReadOnlyList<AgentRelease> Newest(IEnumerable<AgentRelease> releases) =>
    [
        .. releases
            .Where(r => AgentUpgradePlanner.IsStableRelease(r.Version))
            .Select(r => (Release: r, Version: AgentUpgradePlanner.TryParseSemver(r.Version, out var v) ? v : new Version(0, 0, 0)))
            .DistinctBy(r => r.Version)
            .OrderByDescending(r => r.Version)
            .Take(MaxReleases)
            .Select(r => r.Release),
    ];

    /// <summary>The output of <c>npm view &lt;package&gt; versions time dist-tags --json</c>, or a registry document.</summary>
    internal static IEnumerable<AgentRelease> ReadNpm(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) yield break;
        var hasTimes = root.TryGetProperty("time", out var times) && times.ValueKind == JsonValueKind.Object;
        if (!root.TryGetProperty("versions", out var versions)) yield break;
        // A release line can move on under another tag while old numbers stay the highest: never offer more than "latest".
        var limit = root.TryGetProperty("dist-tags", out var tags) && tags.ValueKind == JsonValueKind.Object
            && AgentUpgradePlanner.TryParseSemver(ReadString(tags, "latest"), out var latest) ? latest : null;
        var names = versions.ValueKind switch
        {
            JsonValueKind.Object => versions.EnumerateObject().Select(p => p.Name),
            JsonValueKind.Array => versions.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString() ?? ""),
            JsonValueKind.String => [versions.GetString() ?? ""],
            _ => [],
        };
        foreach (var name in names)
        {
            if (limit is not null && AgentUpgradePlanner.TryParseSemver(name, out var version) && version > limit) continue;
            yield return new AgentRelease(name, hasTimes ? ReadDate(times, name) : null);
        }
    }

    private static IEnumerable<AgentRelease> ReadGitHub(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Array) yield break;
        foreach (var item in root.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || IsTrue(item, "prerelease") || IsTrue(item, "draft")) continue;
            if (ReadString(item, "tag_name") is { } tag) yield return new AgentRelease(tag.TrimStart('v'), ReadDate(item, "published_at"));
        }
    }

    private static IEnumerable<AgentRelease> ReadPyPi(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("releases", out var releases)
            || releases.ValueKind != JsonValueKind.Object)
        {
            yield break;
        }
        foreach (var release in releases.EnumerateObject())
        {
            if (release.Value.ValueKind != JsonValueKind.Array) continue;
            var files = release.Value.EnumerateArray().Where(f => f.ValueKind == JsonValueKind.Object && !IsTrue(f, "yanked")).ToArray();
            if (files.Length > 0) yield return new AgentRelease(release.Name, ReadDate(files[0], "upload_time_iso_8601"));
        }
    }

    private static IEnumerable<AgentRelease> ReadCrates(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("versions", out var versions)
            || versions.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }
        foreach (var item in versions.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object && !IsTrue(item, "yanked") && ReadString(item, "num") is { } number)
            {
                yield return new AgentRelease(number, ReadDate(item, "created_at"));
            }
        }
    }

    internal static string? AddressOf(AgentReleaseFeed feed, string? npmRegistry)
    {
        var package = feed.Package;
        if (package.Length == 0 || package.Contains("..", StringComparison.Ordinal)
            || !package.All(c => char.IsAsciiLetterOrDigit(c) || "@/._-".Contains(c, StringComparison.Ordinal)))
        {
            return null;
        }
        return feed.Kind switch
        {
            "github" when package.Count(c => c == '/') == 1 => $"https://api.github.com/repos/{package}/releases?per_page={MaxReleases}",
            "npm" => (npmRegistry ?? DefaultNpmRegistry).TrimEnd('/') + "/" + package.Replace("/", "%2f", StringComparison.Ordinal),
            "pypi" when !package.Contains('/') => $"https://pypi.org/pypi/{package}/json",
            "crates" when !package.Contains('/') => $"https://crates.io/api/v1/crates/{package}",
            _ => null,
        };
    }

    private static bool IsTrue(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static DateTimeOffset? ReadDate(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var date) ? date : null;

    public void Dispose() => _http.Dispose();
}
