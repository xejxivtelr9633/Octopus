using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Octopus.Remote.Relay;

/// <summary>Live Octopus Credits + CoWork overage billing summary (<c>/v1/billing/summary</c>).</summary>
public sealed record BillingWalletSummaryInfo(
    string Currency,
    decimal AvailableBalance,
    decimal CashBalance,
    decimal GiftBalance,
    decimal FrozenAmount,
    decimal TotalConsumed,
    bool Bound);

public sealed record BillingSummaryInfo(
    string OwnerType,
    string OwnerId,
    string EffectivePlanId,
    string EffectivePlanName,
    bool IsPaidPlan,
    int CreditsPerUsd,
    decimal RemainingCredits,
    decimal TotalCredits,
    decimal ReservedCredits,
    DateTimeOffset? PeriodStart,
    DateTimeOffset? PeriodEnd,
    decimal PeriodPlanUsageCredits,
    decimal PeriodOverageUsageCredits,
    bool EffectiveAllowOverage,
    bool? AllowOverageOverride,
    decimal EffectiveDiscountRate,
    DateTimeOffset? DiscountExpiresAt,
    BillingWalletSummaryInfo? Wallet);

public sealed record BillingSettingsInfo(bool EffectiveAllowOverage, bool? AllowOverageOverride);

public sealed record CreditBatchInfo(
    string Id,
    string SourceType,
    string SourceRef,
    string Label,
    decimal TotalCredits,
    decimal RemainingCredits,
    decimal ReservedCredits,
    decimal AvailableCredits,
    DateTimeOffset EffectiveAt,
    DateTimeOffset ExpiresAt,
    string Status,
    DateTimeOffset CreatedAt);

public sealed record BillingTransactionInfo(
    string Id,
    DateTimeOffset OccurredAt,
    string Type,
    string Description,
    decimal Amount,
    string Unit,
    string Source);

public sealed record SandboxResourceQuotaInfo(
    double CpuUsedCores,
    double CpuTotalCores,
    double DiskUsedGiB,
    double DiskTotalGiB,
    double MemoryUsedGiB,
    double MemoryTotalGiB);

public sealed record UsageModelRowInfo(
    string ModelId,
    string ModalityKind,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheWriteTokens,
    long ReasoningTokens,
    decimal AudioSeconds,
    decimal VideoSeconds,
    long ImageCount,
    decimal PlanCredits,
    decimal OverageCredits,
    long RequestCount);

public sealed record UsageOverviewInfo(
    long TotalInputTokens,
    long TotalOutputTokens,
    long TotalCacheReadTokens,
    long TotalReasoningTokens,
    double AverageCacheHitRate,
    decimal TotalPlanCredits,
    decimal TotalOverageCredits,
    long TotalRequests);

public sealed record UsageSummaryInfo(
    DateTimeOffset PeriodStart,
    DateTimeOffset PeriodEnd,
    int CreditsPerUsd,
    SandboxResourceQuotaInfo SandboxQuota,
    IReadOnlyList<UsageModelRowInfo> Models,
    UsageOverviewInfo Overview);

public sealed record AiModelRateInfo(
    string Meter,
    string Unit,
    decimal OfficialUsd,
    decimal BaseCredits,
    decimal EffectiveCredits,
    IReadOnlyDictionary<string, string>? Variant);

public sealed record AiGatewayModelInfo(
    string Id,
    string DisplayName,
    string ProviderGroup,
    string ModalityKind,
    string ModelTier,
    string RequiredMinPlan,
    bool CreditsEnabled,
    bool AccessibleWithPlanCredits,
    bool AccessibleWithOverage,
    decimal ModelDiscount,
    decimal OwnerDiscount,
    decimal EffectiveDiscount,
    IReadOnlyList<string> Aliases,
    IReadOnlyList<AiModelRateInfo> Rates);

public sealed record AiGatewayModelsInfo(
    int CreditsPerUsd,
    string EffectivePlanId,
    decimal OwnerDiscount,
    bool EffectiveAllowOverage,
    IReadOnlyList<AiGatewayModelInfo> Models);

public sealed record AiGatewayModelsProbeResult(bool Supported, bool NotFound, AiGatewayModelsInfo? Models);

public sealed record CreditRedeemResult(bool Succeeded, CreditBatchInfo? Batch, string? Error);

/// <summary>Client for Octopus Credits, unified billing, usage telemetry, and AI gateway model catalog (<c>/v1/billing/*</c>, <c>/v1/usage/*</c>, <c>/v1/ai/v1/models</c>).</summary>
public static class RelayBillingClient
{
    private static readonly Lazy<HttpClient> HttpLazy = new(static () => new HttpClient(RelayHttp.SharedRelayHandler, disposeHandler: false)
    {
        Timeout = TimeSpan.FromSeconds(15),
    });

    private static HttpClient Http => HttpLazy.Value;

    public static async Task<BillingSummaryInfo?> GetSummaryAsync(
        Uri baseUrl,
        string accessToken,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        using var req = CreateRequest(HttpMethod.Get, baseUrl, "/v1/billing/summary", accessToken);
        using var resp = await (httpClient ?? Http).SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return null;
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var dto = await JsonSerializer.DeserializeAsync(stream, BillingClientJsonContext.Default.BillingSummaryDto, cancellationToken).ConfigureAwait(false);
        if (dto is null)
        {
            return null;
        }

        var wallet = dto.Wallet is { } w
            ? new BillingWalletSummaryInfo(w.Currency ?? "USD", w.AvailableBalance, w.CashBalance, w.GiftBalance, w.FrozenAmount, w.TotalConsumed, w.Bound)
            : null;
        return new BillingSummaryInfo(
            dto.OwnerType ?? "account",
            dto.OwnerId ?? "",
            dto.EffectivePlanId ?? "free",
            dto.EffectivePlanName ?? "Free",
            dto.IsPaidPlan,
            dto.CreditsPerUsd > 0 ? dto.CreditsPerUsd : 1000,
            dto.RemainingCredits,
            dto.TotalCredits,
            dto.ReservedCredits,
            dto.PeriodStart,
            dto.PeriodEnd,
            dto.PeriodPlanUsageCredits,
            dto.PeriodOverageUsageCredits,
            dto.EffectiveAllowOverage,
            dto.AllowOverageOverride,
            dto.EffectiveDiscountRate > 0m ? dto.EffectiveDiscountRate : 1.0000m,
            dto.DiscountExpiresAt,
            wallet);
    }

    public static async Task<BillingSettingsInfo?> UpdateSettingsAsync(
        Uri baseUrl,
        string accessToken,
        bool? allowOverage,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var payload = JsonSerializer.Serialize(new UpdateBillingSettingsDto { AllowOverage = allowOverage }, BillingClientJsonContext.Default.UpdateBillingSettingsDto);
        using var req = CreateRequest(HttpMethod.Patch, baseUrl, "/v1/billing/settings", accessToken, payload);
        using var resp = await (httpClient ?? Http).SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return null;
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var dto = await JsonSerializer.DeserializeAsync(stream, BillingClientJsonContext.Default.BillingSettingsDto, cancellationToken).ConfigureAwait(false);
        return dto is null ? null : new BillingSettingsInfo(dto.EffectiveAllowOverage, dto.AllowOverageOverride);
    }

    public static async Task<IReadOnlyList<CreditBatchInfo>> ListBatchesAsync(
        Uri baseUrl,
        string accessToken,
        bool activeOnly = false,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var path = activeOnly ? "/v1/billing/batches?active=1" : "/v1/billing/batches";
        using var req = CreateRequest(HttpMethod.Get, baseUrl, path, accessToken);
        using var resp = await (httpClient ?? Http).SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return [];
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var dto = await JsonSerializer.DeserializeAsync(stream, BillingClientJsonContext.Default.CreditBatchesDto, cancellationToken).ConfigureAwait(false);
        return dto?.Batches is null ? [] : [.. dto.Batches.Select(ToBatch)];
    }

    public static async Task<IReadOnlyList<BillingTransactionInfo>> ListTransactionsAsync(
        Uri baseUrl,
        string accessToken,
        string type = "all",
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var path = $"/v1/billing/transactions?type={Uri.EscapeDataString(string.IsNullOrWhiteSpace(type) ? "all" : type)}";
        using var req = CreateRequest(HttpMethod.Get, baseUrl, path, accessToken);
        using var resp = await (httpClient ?? Http).SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return [];
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var dto = await JsonSerializer.DeserializeAsync(stream, BillingClientJsonContext.Default.BillingTransactionsDto, cancellationToken).ConfigureAwait(false);
        if (dto?.Items is null)
        {
            return [];
        }

        return [.. dto.Items.Select(i => new BillingTransactionInfo(
            i.Id ?? "",
            i.OccurredAt,
            i.Type ?? "",
            i.Description ?? "",
            i.Amount,
            i.Unit ?? "Credits",
            i.Source ?? ""))];
    }

    public static async Task<CreditRedeemResult> RedeemCodeAsync(
        Uri baseUrl,
        string accessToken,
        string code,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var payload = JsonSerializer.Serialize(new RedeemCodeRequestDto { Code = code }, BillingClientJsonContext.Default.RedeemCodeRequestDto);
        using var req = CreateRequest(HttpMethod.Post, baseUrl, "/v1/billing/redeem", accessToken, payload);
        using var resp = await (httpClient ?? Http).SendAsync(req, cancellationToken).ConfigureAwait(false);
        await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            var err = await TryReadErrorAsync(stream, cancellationToken).ConfigureAwait(false);
            return new CreditRedeemResult(false, null, err ?? $"http_{(int)resp.StatusCode}");
        }

        var dto = await JsonSerializer.DeserializeAsync(stream, BillingClientJsonContext.Default.CreditBatchDto, cancellationToken).ConfigureAwait(false);
        return dto is null
            ? new CreditRedeemResult(false, null, "invalid_response")
            : new CreditRedeemResult(true, ToBatch(dto), null);
    }

    public static async Task<UsageSummaryInfo?> GetUsageSummaryAsync(
        Uri baseUrl,
        string accessToken,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        using var req = CreateRequest(HttpMethod.Get, baseUrl, "/v1/usage/summary", accessToken);
        using var resp = await (httpClient ?? Http).SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return null;
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var dto = await JsonSerializer.DeserializeAsync(stream, BillingClientJsonContext.Default.UsageSummaryDto, cancellationToken).ConfigureAwait(false);
        if (dto is null)
        {
            return null;
        }

        var quota = dto.SandboxQuota is { } q
            ? new SandboxResourceQuotaInfo(q.CpuUsedCores, q.CpuTotalCores, q.DiskUsedGiB, q.DiskTotalGiB, q.MemoryUsedGiB, q.MemoryTotalGiB)
            : new SandboxResourceQuotaInfo(0, 0, 0, 0, 0, 0);
        var models = dto.Models is null
            ? Array.Empty<UsageModelRowInfo>()
            : dto.Models.Select(m => new UsageModelRowInfo(
                m.ModelId ?? "",
                m.ModalityKind ?? "chat",
                m.InputTokens,
                m.OutputTokens,
                m.CacheReadTokens,
                m.CacheWriteTokens,
                m.ReasoningTokens,
                m.AudioSeconds,
                m.VideoSeconds,
                m.ImageCount,
                m.PlanCredits,
                m.OverageCredits,
                m.RequestCount)).ToArray();
        var ov = dto.Overview is { } o
            ? new UsageOverviewInfo(
                o.TotalInputTokens,
                o.TotalOutputTokens,
                o.TotalCacheReadTokens,
                o.TotalReasoningTokens,
                o.AverageCacheHitRate,
                o.TotalPlanCredits,
                o.TotalOverageCredits,
                o.TotalRequests)
            : new UsageOverviewInfo(0, 0, 0, 0, 0, 0, 0, 0);

        return new UsageSummaryInfo(
            dto.PeriodStart,
            dto.PeriodEnd,
            dto.CreditsPerUsd > 0 ? dto.CreditsPerUsd : 1000,
            quota,
            models,
            ov);
    }

    public static async Task<AiGatewayModelsInfo?> GetAiModelsAsync(
        Uri baseUrl,
        string accessToken,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var probe = await ProbeAiModelsAsync(baseUrl, accessToken, cancellationToken, httpClient).ConfigureAwait(false);
        return probe.Models;
    }

    /// <summary>
    /// Probes <c>/v1/ai/v1/models</c> while distinguishing a definitive <c>404 Not Found</c> (older server without
    /// unified AI gateway) from transient 5xx/network failures so callers never permanently poison capability caches.
    /// </summary>
    public static async Task<AiGatewayModelsProbeResult> ProbeAiModelsAsync(
        Uri baseUrl,
        string accessToken,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        using var req = CreateRequest(HttpMethod.Get, baseUrl, "/v1/ai/v1/models", accessToken);
        using var resp = await (httpClient ?? Http).SendAsync(req, cancellationToken).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound)
        {
            return new AiGatewayModelsProbeResult(false, true, null);
        }

        if (!resp.IsSuccessStatusCode)
        {
            return new AiGatewayModelsProbeResult(false, false, null);
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var dto = await JsonSerializer.DeserializeAsync(stream, BillingClientJsonContext.Default.AiGatewayModelsDto, cancellationToken).ConfigureAwait(false);
        if (dto?.Data is null)
        {
            return new AiGatewayModelsProbeResult(false, false, null);
        }

        var models = dto.Data
            .Where(m => !string.IsNullOrWhiteSpace(m.Id))
            .Select(m => new AiGatewayModelInfo(
                m.Id!,
                m.DisplayName ?? m.Id!,
                m.ProviderGroup ?? "",
                m.ModalityKind ?? "chat",
                m.ModelTier ?? "standard",
                m.RequiredMinPlan ?? "free",
                m.CreditsEnabled,
                m.AccessibleWithPlanCredits,
                m.AccessibleWithOverage,
                m.ModelDiscount,
                m.OwnerDiscount,
                m.EffectiveDiscount,
                m.Aliases ?? [],
                m.Rates is null
                    ? []
                    : [.. m.Rates.Select(r => new AiModelRateInfo(
                        r.Meter ?? "",
                        r.Unit ?? "per_1m",
                        r.OfficialUsd,
                        r.BaseCredits,
                        r.EffectiveCredits,
                        r.Variant))]))
            .ToArray();

        var parsed = new AiGatewayModelsInfo(
            dto.CreditsPerUsd > 0 ? dto.CreditsPerUsd : 1000,
            dto.EffectivePlanId ?? "free",
            dto.OwnerDiscount > 0m ? dto.OwnerDiscount : 1.0000m,
            dto.EffectiveAllowOverage,
            models);
        return new AiGatewayModelsProbeResult(true, false, parsed);
    }

    private static CreditBatchInfo ToBatch(CreditBatchDto b) => new(
        b.Id ?? "",
        b.SourceType ?? "",
        b.SourceRef ?? "",
        b.Label ?? "",
        b.TotalCredits,
        b.RemainingCredits,
        b.ReservedCredits,
        b.AvailableCredits,
        b.EffectiveAt,
        b.ExpiresAt,
        b.Status ?? "",
        b.CreatedAt);

    private static HttpRequestMessage CreateRequest(HttpMethod method, Uri baseUrl, string path, string accessToken, string? jsonBody = null)
    {
        var req = new HttpRequestMessage(method, new Uri(baseUrl, path));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (jsonBody is not null)
        {
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        return req;
    }

    private static async Task<string?> TryReadErrorAsync(Stream stream, CancellationToken cancellationToken)
    {
        try
        {
            var err = await JsonSerializer.DeserializeAsync(stream, BillingClientJsonContext.Default.BillingErrorDto, cancellationToken).ConfigureAwait(false);
            return err?.Error;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

internal sealed class BillingWalletDto
{
    public string? Currency { get; set; }
    public decimal AvailableBalance { get; set; }
    public decimal CashBalance { get; set; }
    public decimal GiftBalance { get; set; }
    public decimal FrozenAmount { get; set; }
    public decimal TotalConsumed { get; set; }
    public bool Bound { get; set; }
}

internal sealed class BillingSummaryDto
{
    public string? OwnerType { get; set; }
    public string? OwnerId { get; set; }
    public string? EffectivePlanId { get; set; }
    public string? EffectivePlanName { get; set; }
    public bool IsPaidPlan { get; set; }
    public int CreditsPerUsd { get; set; }
    public decimal RemainingCredits { get; set; }
    public decimal TotalCredits { get; set; }
    public decimal ReservedCredits { get; set; }
    public DateTimeOffset? PeriodStart { get; set; }
    public DateTimeOffset? PeriodEnd { get; set; }
    public decimal PeriodPlanUsageCredits { get; set; }
    public decimal PeriodOverageUsageCredits { get; set; }
    public bool EffectiveAllowOverage { get; set; }
    public bool? AllowOverageOverride { get; set; }
    public decimal EffectiveDiscountRate { get; set; }
    public DateTimeOffset? DiscountExpiresAt { get; set; }
    public BillingWalletDto? Wallet { get; set; }
}

internal sealed class UpdateBillingSettingsDto
{
    public bool? AllowOverage { get; set; }
}

internal sealed class BillingSettingsDto
{
    public bool EffectiveAllowOverage { get; set; }
    public bool? AllowOverageOverride { get; set; }
}

internal sealed class CreditBatchDto
{
    public string? Id { get; set; }
    public string? SourceType { get; set; }
    public string? SourceRef { get; set; }
    public string? Label { get; set; }
    public decimal TotalCredits { get; set; }
    public decimal RemainingCredits { get; set; }
    public decimal ReservedCredits { get; set; }
    public decimal AvailableCredits { get; set; }
    public DateTimeOffset EffectiveAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public string? Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

internal sealed class CreditBatchesDto
{
    public int CreditsPerUsd { get; set; }
    public List<CreditBatchDto>? Batches { get; set; }
}

internal sealed class BillingTransactionDto
{
    public string? Id { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    public string? Type { get; set; }
    public string? Description { get; set; }
    public decimal Amount { get; set; }
    public string? Unit { get; set; }
    public string? Source { get; set; }
}

internal sealed class BillingTransactionsDto
{
    public int Total { get; set; }
    public List<BillingTransactionDto>? Items { get; set; }
}

internal sealed class RedeemCodeRequestDto
{
    public string? Code { get; set; }
}

internal sealed class BillingErrorDto
{
    public string? Error { get; set; }
    public string? Detail { get; set; }
}

internal sealed class SandboxResourceQuotaDto
{
    public double CpuUsedCores { get; set; }
    public double CpuTotalCores { get; set; }
    public double DiskUsedGiB { get; set; }
    public double DiskTotalGiB { get; set; }
    public double MemoryUsedGiB { get; set; }
    public double MemoryTotalGiB { get; set; }
}

internal sealed class UsageModelRowDto
{
    public string? ModelId { get; set; }
    public string? ModalityKind { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CacheReadTokens { get; set; }
    public long CacheWriteTokens { get; set; }
    public long ReasoningTokens { get; set; }
    public decimal AudioSeconds { get; set; }
    public decimal VideoSeconds { get; set; }
    public long ImageCount { get; set; }
    public decimal PlanCredits { get; set; }
    public decimal OverageCredits { get; set; }
    public long RequestCount { get; set; }
}

internal sealed class UsageOverviewDto
{
    public long TotalInputTokens { get; set; }
    public long TotalOutputTokens { get; set; }
    public long TotalCacheReadTokens { get; set; }
    public long TotalReasoningTokens { get; set; }
    public double AverageCacheHitRate { get; set; }
    public decimal TotalPlanCredits { get; set; }
    public decimal TotalOverageCredits { get; set; }
    public long TotalRequests { get; set; }
}

internal sealed class UsageSummaryDto
{
    public DateTimeOffset PeriodStart { get; set; }
    public DateTimeOffset PeriodEnd { get; set; }
    public int CreditsPerUsd { get; set; }
    public SandboxResourceQuotaDto? SandboxQuota { get; set; }
    public List<UsageModelRowDto>? Models { get; set; }
    public UsageOverviewDto? Overview { get; set; }
}

internal sealed class AiModelRateDto
{
    public string? Meter { get; set; }
    public string? Unit { get; set; }
    public decimal OfficialUsd { get; set; }
    public decimal BaseCredits { get; set; }
    public decimal EffectiveCredits { get; set; }
    public Dictionary<string, string>? Variant { get; set; }
}

internal sealed class AiGatewayModelDto
{
    public string? Id { get; set; }
    public string? DisplayName { get; set; }
    public string? ProviderGroup { get; set; }
    public string? ModalityKind { get; set; }
    public string? ModelTier { get; set; }
    public string? RequiredMinPlan { get; set; }
    public bool CreditsEnabled { get; set; }
    public bool AccessibleWithPlanCredits { get; set; }
    public bool AccessibleWithOverage { get; set; }
    public decimal ModelDiscount { get; set; }
    public decimal OwnerDiscount { get; set; }
    public decimal EffectiveDiscount { get; set; }
    public List<string>? Aliases { get; set; }
    public List<AiModelRateDto>? Rates { get; set; }
}

internal sealed class AiGatewayModelsDto
{
    public int CreditsPerUsd { get; set; }
    public string? EffectivePlanId { get; set; }
    public decimal OwnerDiscount { get; set; }
    public bool EffectiveAllowOverage { get; set; }
    public List<AiGatewayModelDto>? Data { get; set; }
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(BillingSummaryDto))]
[JsonSerializable(typeof(UpdateBillingSettingsDto))]
[JsonSerializable(typeof(BillingSettingsDto))]
[JsonSerializable(typeof(CreditBatchDto))]
[JsonSerializable(typeof(CreditBatchesDto))]
[JsonSerializable(typeof(BillingTransactionsDto))]
[JsonSerializable(typeof(RedeemCodeRequestDto))]
[JsonSerializable(typeof(BillingErrorDto))]
[JsonSerializable(typeof(UsageSummaryDto))]
[JsonSerializable(typeof(AiGatewayModelsDto))]
internal sealed partial class BillingClientJsonContext : JsonSerializerContext;
