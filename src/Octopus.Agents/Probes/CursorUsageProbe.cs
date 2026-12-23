using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Octopus.Core.Agents;

namespace Octopus.Agents.Probes;

internal sealed record CursorUsageWindow(string Id, string Name, double UsedPercent, int WindowMinutes, long? ResetsAt);
internal sealed record CursorUsageMapped(string? PlanType, bool IsUnlimited, List<CursorUsageWindow> Buckets, CursorUsageWindow? Monthly, int WindowMinutes);

internal static class CursorUsageMapper
{
    public const int DefaultWindowMinutes = 43200;

    public static CursorUsageMapped MapSummary(JsonElement root)
    {
        var (windowMinutes, resetsAt) = BillingWindow(root);
        var individual = ObjectProperty(root, "individualUsage");
        var primary = individual is { } usage ? ObjectProperty(usage, "plan") : null;
        var fallback = individual is { } usage2 ? ObjectProperty(usage2, "overall") : null;
        var plan = PreferEnabledPool(primary, fallback);
        var planEnabled = plan is null || !plan.Value.TryGetProperty("enabled", out var enabled) || enabled.ValueKind != JsonValueKind.False;
        var buckets = new List<CursorUsageWindow>();
        if (planEnabled && plan is { } pool)
        {
            if (Number(pool, "autoPercentUsed") is { } auto) buckets.Add(Window("cursor_models", "Cursor Models", auto, windowMinutes, resetsAt));
            if (Number(pool, "apiPercentUsed") is { } api) buckets.Add(Window("other_models", "Other Models", api, windowMinutes, resetsAt));
        }
        if (individual is { } usageElement && ObjectProperty(usageElement, "onDemand") is { } onDemand
            && onDemand.TryGetProperty("enabled", out var onDemandEnabled)
            && onDemandEnabled.ValueKind == JsonValueKind.True
            && PoolPercent(onDemand) is { } onDemandPercent)
        {
            buckets.Add(Window("on_demand", "On-demand", onDemandPercent, windowMinutes, resetsAt));
        }
        CursorUsageWindow? monthly = null;
        if (planEnabled && plan is { } monthlyPool && (Number(monthlyPool, "totalPercentUsed") ?? PoolPercent(monthlyPool)) is { } monthlyPercent)
        {
            monthly = Window("plan", "Plan", monthlyPercent, windowMinutes, resetsAt);
        }
        return new CursorUsageMapped(
            TrimmedString(root, "membershipType"),
            root.TryGetProperty("isUnlimited", out var unlimited) && unlimited.ValueKind == JsonValueKind.True,
            buckets,
            monthly,
            windowMinutes);
    }

    public static CursorUsageMapped MapPeriod(JsonElement root)
    {
        var (windowMinutes, resetsAt) = BillingWindow(root);
        var buckets = new List<CursorUsageWindow>();
        CursorUsageWindow? monthly = null;
        if (ObjectProperty(root, "planUsage") is { } pool)
        {
            var enabled = !pool.TryGetProperty("enabled", out var enabledElement) || enabledElement.ValueKind != JsonValueKind.False;
            if (enabled)
            {
                if (Number(pool, "autoPercentUsed") is { } auto) buckets.Add(Window("cursor_models", "Cursor Models", auto, windowMinutes, resetsAt));
                if (Number(pool, "apiPercentUsed") is { } api) buckets.Add(Window("other_models", "Other Models", api, windowMinutes, resetsAt));
                if ((Number(pool, "totalPercentUsed") ?? PoolPercent(pool)) is { } total) monthly = Window("plan", "Plan", total, windowMinutes, resetsAt);
            }
        }
        return new CursorUsageMapped(null, false, buckets, monthly, windowMinutes);
    }

    public static (int WindowMinutes, long? ResetsAt) BillingWindow(JsonElement root)
    {
        var start = TimestampMs(root, "billingCycleStart");
        var end = TimestampMs(root, "billingCycleEnd");
        var minutes = start is { } startMs && end is { } endMs && endMs > startMs
            ? Math.Max(1, (int)Math.Round((endMs - startMs) / 60000.0))
            : DefaultWindowMinutes;
        return (minutes, end);
    }

    private static CursorUsageWindow Window(string id, string name, double percent, int minutes, long? resetsAt) =>
        new(id, name, Math.Clamp(percent, 0, 100), minutes, resetsAt);

    private static JsonElement? PreferEnabledPool(JsonElement? primary, JsonElement? fallback)
    {
        if (primary is { } primaryElement
            && primaryElement.TryGetProperty("enabled", out var enabled)
            && enabled.ValueKind == JsonValueKind.False
            && fallback is { } fallbackElement
            && fallbackElement.TryGetProperty("enabled", out var fallbackEnabled)
            && fallbackEnabled.ValueKind == JsonValueKind.True)
        {
            return fallback;
        }
        return primary ?? fallback;
    }

    private static double? PoolPercent(JsonElement pool)
    {
        var limit = Number(pool, "limit");
        var used = Number(pool, "used");
        if (limit is > 0 && used is { } value) return value / limit.Value * 100;
        return Number(pool, "totalPercentUsed");
    }

    private static JsonElement? ObjectProperty(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : null;

    private static string? TrimmedString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
        && value.GetString() is { } text
        && !string.IsNullOrWhiteSpace(text)
            ? text.Trim()
            : null;

    internal static double? Number(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number)) return number;
        if (value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed)) return parsed;
        return null;
    }

    internal static long? TimestampMs(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number)) return EpochMs(number);
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } text) return null;
        if (double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var numeric) && double.IsFinite(numeric)) return EpochMs(numeric);
        return DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var date) ? date.ToUnixTimeMilliseconds() : null;
    }

    private static long EpochMs(double value) => checked((long)(value > 1_000_000_000_000 ? value : value * 1000));
}

internal class CursorUsageProbe
{
    private static readonly Uri SummaryUri = new("https://cursor.com/api/usage-summary");
    private static readonly Uri PeriodUri = new("https://cursor.com/api/dashboard/get-current-period-usage");
    private static readonly Uri LegacyUri = new("https://cursor.com/api/usage");
    // The UI can compare accounts during a run without storing a cross-install account identifier.
    private static readonly byte[] SubjectHashKey = RandomNumberGenerator.GetBytes(32);

    private readonly ICursorAuthReader _auth;
    private readonly Func<IReadOnlyDictionary<string, string>, HttpMessageHandler>? _handlerFactory;
    private readonly TimeProvider _time;

    public CursorUsageProbe() : this(new CursorAuthReader(), null, null)
    {
    }

    internal CursorUsageProbe(ICursorAuthReader auth, Func<IReadOnlyDictionary<string, string>, HttpMessageHandler>? handlerFactory, TimeProvider? time = null)
    {
        _auth = auth;
        _handlerFactory = handlerFactory;
        _time = time ?? TimeProvider.System;
    }

    internal virtual async Task<ProbeOutcome> RunAsync(AgentProbe probe, IReadOnlyDictionary<string, string> environment, CancellationToken cancellationToken)
    {
        CursorAuthSession? session = null;
        ProbeOutcome outcome;
        try
        {
            var auth = await _auth.ReadAsync(environment, cancellationToken).ConfigureAwait(false);
            if (auth.Status == CursorAuthReadStatus.EncryptedDesktopUnsupported)
                return Structured("unavailable", "encryptedDesktopUnsupported");
            if (auth.Status == CursorAuthReadStatus.Error)
                return Structured("error", "missingCredentials", message: auth.Message);
            if (auth.Session is not { } selected)
                return Structured("unavailable", "missingCredentials");

            session = selected;
            outcome = session.Token.IsExpired(_time.GetUtcNow())
                ? Structured("unavailable", "staleToken")
                : await ReadUsageAsync(session, environment, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            outcome = ProbeOutcome.Fail(ProbeErrorKind.Timeout, "Cursor usage did not answer in time");
        }
        catch (HttpRequestException)
        {
            outcome = ProbeOutcome.Fail(ProbeErrorKind.InvalidOutput, "Cursor usage could not be reached");
        }
        catch (Exception)
        {
            // Details can name a user's file or proxy; the failure state is enough for the plugin to offer retry.
            outcome = ProbeOutcome.Fail(ProbeErrorKind.InvalidOutput, "Cursor usage could not be read");
        }

        return session is null ? outcome : WithCredentialProvenance(outcome, session);
    }

    private async Task<ProbeOutcome> ReadUsageAsync(CursorAuthSession session, IReadOnlyDictionary<string, string> environment, CancellationToken cancellationToken)
    {
        using var client = CreateClient(environment);
        using var summaryResponse = await SendAsync(client, HttpMethod.Get, SummaryUri, session.Token, null, cancellationToken).ConfigureAwait(false);
        if (summaryResponse.StatusCode == HttpStatusCode.Unauthorized) return Structured("unavailable", "staleToken");
        if (summaryResponse.StatusCode == HttpStatusCode.TooManyRequests) return RateLimited(summaryResponse);
        if (!summaryResponse.IsSuccessStatusCode) return ProbeOutcome.Fail(ProbeErrorKind.InvalidOutput, $"Cursor usage returned HTTP {(int)summaryResponse.StatusCode}");
        var summaryBody = await ReadBoundedStringAsync(summaryResponse.Content, cancellationToken).ConfigureAwait(false);
        if (summaryBody is null) return ProbeOutcome.Fail(ProbeErrorKind.OutputTooLarge, $"Cursor usage response passed {ProbeRunner.MaxOutputBytes} bytes");
        CursorUsageMapped mapped;
        try
        {
            using var document = JsonDocument.Parse(summaryBody);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return ProbeOutcome.Fail(ProbeErrorKind.InvalidOutput, "Cursor usage returned an invalid summary");
            mapped = CursorUsageMapper.MapSummary(document.RootElement);
        }
        catch (JsonException)
        {
            return ProbeOutcome.Fail(ProbeErrorKind.InvalidOutput, "Cursor usage returned invalid JSON");
        }
        return await FinishAsync(client, session.Token, mapped, session.MembershipType, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ProbeOutcome> FinishAsync(HttpClient client, CursorSessionToken token, CursorUsageMapped summary, string? membershipType, CancellationToken cancellationToken)
    {
        var planType = summary.PlanType ?? (string.IsNullOrWhiteSpace(membershipType) ? null : membershipType.Trim());
        var unified = planType?.StartsWith("unified_", StringComparison.Ordinal) == true;
        var planPools = summary.Buckets.Where(b => b.Id != "on_demand").ToList();
        var summaryPoolsIdle = !summary.IsUnlimited && planPools.Count > 0 && planPools.All(b => b.UsedPercent == 0);
        if (unified || summaryPoolsIdle)
        {
            try
            {
                using var response = await SendAsync(client, HttpMethod.Post, PeriodUri, token, "{}", cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    var periodBody = await ReadBoundedStringAsync(response.Content, cancellationToken).ConfigureAwait(false);
                    if (periodBody is null)
                    {
                        if (unified) return ProbeOutcome.Fail(ProbeErrorKind.OutputTooLarge, $"Cursor period usage response passed {ProbeRunner.MaxOutputBytes} bytes");
                    }
                    else
                    {
                        using var document = JsonDocument.Parse(periodBody);
                        var startMs = CursorUsageMapper.TimestampMs(document.RootElement, "billingCycleStart");
                        var endMs = CursorUsageMapper.TimestampMs(document.RootElement, "billingCycleEnd");
                        var period = CursorUsageMapper.MapPeriod(document.RootElement);
                        if (startMs is not null && endMs is not null && endMs > startMs
                            && (period.Monthly is not null || period.Buckets.Count > 0) && (unified || period.WindowMinutes < 27 * 24 * 60))
                        {
                            var windows = period.Buckets.ToList();
                            if (summary.Buckets.FirstOrDefault(b => b.Id == "on_demand") is { } onDemand) windows.Add(onDemand);
                            if (period.Monthly is not null) windows.Add(period.Monthly);
                            return Structured("ok", null, plan: planType, windows: windows);
                        }
                    }
                }
                else if (unified && response.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented))
                {
                    if (response.StatusCode == HttpStatusCode.Unauthorized) return Structured("unavailable", "staleToken");
                    if (response.StatusCode == HttpStatusCode.TooManyRequests) return RateLimited(response);
                    return ProbeOutcome.Fail(ProbeErrorKind.InvalidOutput, $"Cursor period usage returned HTTP {(int)response.StatusCode}");
                }
            }
            catch (JsonException)
            {
                // A retired or changed period endpoint leaves the monthly summary usable.
            }
            catch (HttpRequestException)
            {
                if (unified) return ProbeOutcome.Fail(ProbeErrorKind.InvalidOutput, "Cursor period usage could not be reached");
            }
        }

        if (summary.IsUnlimited) return Structured("ok", null, plan: planType, isUnlimited: true);
        if (summary.Monthly is not null || summary.Buckets.Count > 0)
        {
            var windows = summary.Buckets.ToList();
            if (summary.Monthly is not null) windows.Add(summary.Monthly);
            return Structured("ok", null, plan: planType, windows: windows);
        }

        var legacyOutcome = await LegacyAsync(client, token, planType, cancellationToken).ConfigureAwait(false);
        return legacyOutcome ?? Structured("unavailable", "noAllowance", plan: planType);
    }

    private async Task<ProbeOutcome?> LegacyAsync(HttpClient client, CursorSessionToken token, string? planType, CancellationToken cancellationToken)
    {
        var uri = new Uri(LegacyUri, "?user=" + Uri.EscapeDataString(token.Subject));
        using var response = await SendAsync(client, HttpMethod.Get, uri, token, null, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized) return Structured("unavailable", "staleToken");
        if (response.StatusCode == HttpStatusCode.TooManyRequests) return RateLimited(response);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
            return null;
        if (!response.IsSuccessStatusCode)
            return ProbeOutcome.Fail(ProbeErrorKind.InvalidOutput, $"Cursor legacy usage returned HTTP {(int)response.StatusCode}");
        var body = await ReadBoundedStringAsync(response.Content, cancellationToken).ConfigureAwait(false);
        if (body is null) return ProbeOutcome.Fail(ProbeErrorKind.OutputTooLarge, $"Cursor legacy usage response passed {ProbeRunner.MaxOutputBytes} bytes");
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return ProbeOutcome.Fail(ProbeErrorKind.InvalidOutput, "Cursor legacy usage returned invalid JSON");
        JsonElement? chosen = null;
        var largest = double.NegativeInfinity;
        foreach (var property in root.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Object
                || CursorUsageMapper.Number(property.Value, "maxRequestUsage") is not { } maximum
                || maximum <= 0
                || CursorUsageMapper.Number(property.Value, "numRequests") is null)
            {
                continue;
            }
            if (property.Name == "gpt-4")
            {
                chosen = property.Value;
                break;
            }
            if (maximum > largest)
            {
                largest = maximum;
                chosen = property.Value;
            }
        }
        if (chosen is not { } quota) return null;
        var used = CursorUsageMapper.Number(quota, "numRequests") ?? 0;
        var maximumRequests = CursorUsageMapper.Number(quota, "maxRequestUsage") ?? 0;
        if (maximumRequests <= 0) return null;
        long? resetsAt = CursorUsageMapper.TimestampMs(root, "startOfMonth") is { } startMs ? AddOneMonthUtc(startMs) : null;
        var window = new CursorUsageWindow("plan", "Plan", Math.Clamp(used / maximumRequests * 100, 0, 100), CursorUsageMapper.DefaultWindowMinutes, resetsAt);
        return Structured("ok", null, plan: planType, windows: [window]);
    }

    private static long AddOneMonthUtc(long epochMs)
    {
        var start = DateTimeOffset.FromUnixTimeMilliseconds(epochMs);
        var year = start.Month == 12 ? start.Year + 1 : start.Year;
        var month = start.Month == 12 ? 1 : start.Month + 1;
        var day = Math.Min(start.Day, DateTime.DaysInMonth(year, month));
        return new DateTimeOffset(year, month, day, start.Hour, start.Minute, start.Second, start.Millisecond, TimeSpan.Zero).ToUnixTimeMilliseconds();
    }

    private HttpClient CreateClient(IReadOnlyDictionary<string, string> environment)
    {
        var handler = _handlerFactory?.Invoke(environment) ?? CreateDefaultHandler(environment);
        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(10),
            MaxResponseContentBufferSize = ProbeRunner.MaxOutputBytes,
        };
    }

    internal static HttpMessageHandler CreateDefaultHandler(IReadOnlyDictionary<string, string> environment)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false };
        var proxyText = Lookup(environment, "HTTPS_PROXY") ?? Lookup(environment, "https_proxy")
            ?? Lookup(environment, "ALL_PROXY") ?? Lookup(environment, "all_proxy")
            ?? Lookup(environment, "HTTP_PROXY") ?? Lookup(environment, "http_proxy");
        if (!Uri.TryCreate(proxyText, UriKind.Absolute, out var proxy) || string.IsNullOrEmpty(proxy.Host)
            || proxy.Scheme is not ("http" or "https" or "socks4" or "socks4a" or "socks5"))
        {
            return handler;
        }
        var noProxyEntries = (Lookup(environment, "NO_PROXY") ?? Lookup(environment, "no_proxy"))
            ?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
        if (noProxyEntries.Contains("*")) return handler;

        handler.Proxy = new WebProxy(proxy)
        {
            BypassList = noProxyEntries.Select(entry => Regex.Escape(entry).Replace("\\*", ".*", StringComparison.Ordinal)).ToArray(),
        };
        handler.UseProxy = true;
        return handler;
    }

    private static string? Lookup(IReadOnlyDictionary<string, string> environment, string name) =>
        environment.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, Uri uri, CursorSessionToken token, string? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, uri);
        request.Headers.TryAddWithoutValidation("Cookie", token.BuildSessionCookie());
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("Origin", "https://cursor.com");
        request.Headers.TryAddWithoutValidation("Referer", "https://cursor.com/dashboard");
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string?> ReadBoundedStringAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is > ProbeRunner.MaxOutputBytes) return null;
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > ProbeRunner.MaxOutputBytes) return null;
            buffer.Write(chunk, 0, read);
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private ProbeOutcome RateLimited(HttpResponseMessage response)
    {
        var retryAfter = RetryAfterDelay(response);
        return ProbeOutcome.Fail(ProbeErrorKind.ExitCode, "Cursor usage is rate limited right now", retryAfter);
    }

    private TimeSpan? RetryAfterDelay(HttpResponseMessage response)
    {
        TimeSpan? raw = null;
        if (response.Headers.RetryAfter?.Delta is { } delta) raw = delta;
        else if (response.Headers.RetryAfter?.Date is { } date) raw = date - _time.GetUtcNow();
        if (raw is not { } delay || delay <= TimeSpan.Zero) return null;
        var cap = TimeSpan.FromHours(1);
        return delay > cap ? cap : delay;
    }

    private static ProbeOutcome WithCredentialProvenance(ProbeOutcome outcome, CursorAuthSession session)
    {
        var root = outcome.Json is { } json ? JsonNode.Parse(json)!.AsObject() : new JsonObject();
        root["credentialSource"] = session.Source switch
        {
            CursorAuthSource.Keychain => "cliKeyring",
            CursorAuthSource.Cli => "cli",
            CursorAuthSource.Desktop => "desktop",
            _ => throw new ArgumentOutOfRangeException(nameof(session)),
        };
        var hash = HMACSHA256.HashData(SubjectHashKey, Encoding.UTF8.GetBytes(session.Token.Subject));
        root["credentialSubjectHash"] = Convert.ToHexStringLower(hash.AsSpan(0, 8));
        return outcome with { Json = root.ToJsonString() };
    }

    private static ProbeOutcome Structured(
        string status,
        string? failureKind,
        string? message = null,
        string? plan = null,
        bool isUnlimited = false,
        IReadOnlyList<CursorUsageWindow>? windows = null)
    {
        var root = new JsonObject { ["status"] = status };
        if (failureKind is not null) root["failureKind"] = failureKind;
        if (!string.IsNullOrWhiteSpace(message)) root["message"] = message;
        if (!string.IsNullOrWhiteSpace(plan)) root["plan"] = plan;
        root["isUnlimited"] = isUnlimited;
        var array = new JsonArray();
        foreach (var window in windows ?? [])
        {
            var entry = new JsonObject
            {
                ["id"] = window.Id,
                ["name"] = window.Name,
                ["usedPercent"] = window.UsedPercent,
                ["windowMinutes"] = window.WindowMinutes,
            };
            if (window.ResetsAt is { } resetsAt) entry["resetsAt"] = resetsAt;
            array.Add((JsonNode)entry);
        }
        root["windows"] = array;
        return new ProbeOutcome(ProbeErrorKind.None, null, root.ToJsonString());
    }
}
