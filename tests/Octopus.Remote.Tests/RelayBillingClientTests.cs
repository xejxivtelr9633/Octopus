using System.Net;
using System.Text;
using Octopus.Remote.Relay;
using Xunit;

namespace Octopus.Remote.Tests;

public sealed class RelayBillingClientTests
{
    [Fact]
    public async Task BillingClient_ParsesSummarySettingsBatchesTransactionsRedeemUsageAndAiModels()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = new StubHandler(req =>
        {
            Assert.Equal("Bearer", req.Headers.Authorization?.Scheme);
            Assert.Equal("oa1.billing-token", req.Headers.Authorization?.Parameter);

            return (req.Method.Method, req.RequestUri!.AbsolutePath) switch
            {
                ("GET", "/v1/billing/summary") => Json(HttpStatusCode.OK, """
                    {
                      "ownerType": "account",
                      "ownerId": "acc_1",
                      "effectivePlanId": "pro",
                      "effectivePlanName": "Pro",
                      "isPaidPlan": true,
                      "creditsPerUsd": 1000,
                      "remainingCredits": 19850.5,
                      "totalCredits": 20000,
                      "reservedCredits": 10,
                      "periodStart": "2026-12-01T00:00:00Z",
                      "periodEnd": "2027-01-01T00:00:00Z",
                      "periodPlanUsageCredits": 149.5,
                      "periodOverageUsageCredits": 0,
                      "effectiveAllowOverage": false,
                      "allowOverageOverride": null,
                      "effectiveDiscountRate": 0.9,
                      "wallet": {
                        "currency": "USD",
                        "availableBalance": 25.5,
                        "cashBalance": 25.5,
                        "giftBalance": 0,
                        "frozenAmount": 0,
                        "totalConsumed": 4.2,
                        "bound": true
                      }
                    }
                    """),
                ("PATCH", "/v1/billing/settings") => Json(HttpStatusCode.OK, """
                    {
                      "effectiveAllowOverage": true,
                      "allowOverageOverride": true
                    }
                    """),
                ("GET", "/v1/billing/batches") => Json(HttpStatusCode.OK, """
                    {
                      "creditsPerUsd": 1000,
                      "batches": [
                        {
                          "id": "bat_1",
                          "sourceType": "subscription_cycle",
                          "sourceRef": "stripe_cycle:sub_1:1700000000",
                          "label": "Pro Monthly Credits",
                          "totalCredits": 20000,
                          "remainingCredits": 19850.5,
                          "reservedCredits": 0,
                          "availableCredits": 19850.5,
                          "effectiveAt": "2026-12-01T00:00:00Z",
                          "expiresAt": "2027-01-01T00:00:00Z",
                          "status": "active",
                          "createdAt": "2026-12-01T00:00:00Z"
                        }
                      ]
                    }
                    """),
                ("GET", "/v1/billing/transactions") => Json(HttpStatusCode.OK, """
                    {
                      "total": 1,
                      "items": [
                        {
                          "id": "tx_1",
                          "occurredAt": "2026-12-10T10:00:00Z",
                          "type": "credit_grant",
                          "description": "Pro Monthly Credits",
                          "amount": 20000,
                          "unit": "Credits",
                          "source": "subscription_cycle"
                        }
                      ]
                    }
                    """),
                ("POST", "/v1/billing/redeem") => req.Content!.ReadAsStringAsync(ct).GetAwaiter().GetResult().Contains("GOODCODE", StringComparison.Ordinal)
                    ? Json(HttpStatusCode.OK, """
                        {
                          "id": "bat_redeem",
                          "sourceType": "redeem_code",
                          "sourceRef": "GOODCODE",
                          "label": "Promo",
                          "totalCredits": 1000,
                          "remainingCredits": 1000,
                          "reservedCredits": 0,
                          "availableCredits": 1000,
                          "effectiveAt": "2026-12-10T00:00:00Z",
                          "expiresAt": "2027-01-10T00:00:00Z",
                          "status": "active",
                          "createdAt": "2026-12-10T00:00:00Z"
                        }
                        """)
                    : Json(HttpStatusCode.NotFound, """{"error":"code_not_found"}"""),
                ("GET", "/v1/usage/summary") => Json(HttpStatusCode.OK, """
                    {
                      "periodStart": "2026-12-01T00:00:00Z",
                      "periodEnd": "2027-01-01T00:00:00Z",
                      "creditsPerUsd": 1000,
                      "sandboxQuota": {
                        "cpuUsedCores": 2,
                        "cpuTotalCores": 8,
                        "diskUsedGiB": 12.5,
                        "diskTotalGiB": 150,
                        "memoryUsedGiB": 4,
                        "memoryTotalGiB": 16
                      },
                      "models": [
                        {
                          "modelId": "claude-haiku-4-5",
                          "modalityKind": "chat",
                          "inputTokens": 1200,
                          "outputTokens": 600,
                          "cacheReadTokens": 400,
                          "cacheWriteTokens": 0,
                          "reasoningTokens": 0,
                          "audioSeconds": 0,
                          "videoSeconds": 0,
                          "imageCount": 0,
                          "planCredits": 3.2,
                          "overageCredits": 0,
                          "requestCount": 2
                        }
                      ],
                      "overview": {
                        "totalInputTokens": 1200,
                        "totalOutputTokens": 600,
                        "totalCacheReadTokens": 400,
                        "totalReasoningTokens": 0,
                        "averageCacheHitRate": 0.25,
                        "totalPlanCredits": 3.2,
                        "totalOverageCredits": 0,
                        "totalRequests": 2
                      }
                    }
                    """),
                ("GET", "/v1/ai/v1/models") => Json(HttpStatusCode.OK, """
                    {
                      "creditsPerUsd": 1000,
                      "effectivePlanId": "pro",
                      "ownerDiscount": 0.9,
                      "effectiveAllowOverage": false,
                      "data": [
                        {
                          "id": "claude-sonnet-4-6",
                          "displayName": "Claude Sonnet 4.6",
                          "providerGroup": "anthropic",
                          "modalityKind": "chat",
                          "modelTier": "flagship",
                          "requiredMinPlan": "pro",
                          "creditsEnabled": true,
                          "accessibleWithPlanCredits": true,
                          "accessibleWithOverage": false,
                          "modelDiscount": 1.0,
                          "ownerDiscount": 0.9,
                          "effectiveDiscount": 0.9,
                          "aliases": ["claude-sonnet-4.6"],
                          "rates": [
                            {
                              "meter": "input_tokens",
                              "unit": "per_1m",
                              "officialUsd": 3.0,
                              "baseCredits": 3000,
                              "effectiveCredits": 2700
                            }
                          ]
                        }
                      ]
                    }
                    """),
                _ => Json(HttpStatusCode.NotFound, """{"error":"not_found"}"""),
            };
        });

        using var http = new HttpClient(handler);
        var relay = new Uri("https://octoterm.si/");

        var summary = await RelayBillingClient.GetSummaryAsync(relay, "oa1.billing-token", ct, http);
        Assert.NotNull(summary);
        Assert.Equal("pro", summary!.EffectivePlanId);
        Assert.Equal(1000, summary.CreditsPerUsd);
        Assert.Equal(19850.5m, summary.RemainingCredits);
        Assert.Equal(20000m, summary.TotalCredits);
        Assert.False(summary.EffectiveAllowOverage);
        Assert.Equal(0.9m, summary.EffectiveDiscountRate);
        Assert.NotNull(summary.Wallet);
        Assert.Equal(25.5m, summary.Wallet!.AvailableBalance);

        var settings = await RelayBillingClient.UpdateSettingsAsync(relay, "oa1.billing-token", true, ct, http);
        Assert.NotNull(settings);
        Assert.True(settings!.EffectiveAllowOverage);
        Assert.Equal(true, settings.AllowOverageOverride);

        var batches = await RelayBillingClient.ListBatchesAsync(relay, "oa1.billing-token", activeOnly: false, ct, http);
        var batch = Assert.Single(batches);
        Assert.Equal("bat_1", batch.Id);
        Assert.Equal(20000m, batch.TotalCredits);

        var transactions = await RelayBillingClient.ListTransactionsAsync(relay, "oa1.billing-token", "all", ct, http);
        var tx = Assert.Single(transactions);
        Assert.Equal("tx_1", tx.Id);
        Assert.Equal(20000m, tx.Amount);

        var redeemOk = await RelayBillingClient.RedeemCodeAsync(relay, "oa1.billing-token", "GOODCODE", ct, http);
        Assert.True(redeemOk.Succeeded);
        Assert.Equal(1000m, redeemOk.Batch!.TotalCredits);

        var redeemBad = await RelayBillingClient.RedeemCodeAsync(relay, "oa1.billing-token", "BADCODE", ct, http);
        Assert.False(redeemBad.Succeeded);
        Assert.Equal("code_not_found", redeemBad.Error);

        var usage = await RelayBillingClient.GetUsageSummaryAsync(relay, "oa1.billing-token", ct, http);
        Assert.NotNull(usage);
        Assert.Equal(8, usage!.SandboxQuota.CpuTotalCores);
        Assert.Equal(150, usage.SandboxQuota.DiskTotalGiB);
        var modelRow = Assert.Single(usage.Models);
        Assert.Equal("claude-haiku-4-5", modelRow.ModelId);
        Assert.Equal(3.2m, modelRow.PlanCredits);

        var aiModels = await RelayBillingClient.GetAiModelsAsync(relay, "oa1.billing-token", ct, http);
        Assert.NotNull(aiModels);
        Assert.Equal(1000, aiModels!.CreditsPerUsd);
        var model = Assert.Single(aiModels.Models);
        Assert.Equal("claude-sonnet-4-6", model.Id);
        Assert.True(model.AccessibleWithPlanCredits);
        var rate = Assert.Single(model.Rates);
        Assert.Equal(2700m, rate.EffectiveCredits);
    }

    [Fact]
    public async Task ProbeAiModels_Distinguishes404FromTransientErrors()
    {
        var ct = TestContext.Current.CancellationToken;
        var relay = new Uri("https://octoterm.si/");

        using (var http404 = new HttpClient(new StubHandler(_ => Json(HttpStatusCode.NotFound, """{"error":"not_found"}"""))))
        {
            var probe = await RelayBillingClient.ProbeAiModelsAsync(relay, "oa1.t", ct, http404);
            Assert.False(probe.Supported);
            Assert.True(probe.NotFound);
            Assert.Null(probe.Models);
        }

        using (var http503 = new HttpClient(new StubHandler(_ => Json(HttpStatusCode.ServiceUnavailable, """{"error":"busy"}"""))))
        {
            var probe = await RelayBillingClient.ProbeAiModelsAsync(relay, "oa1.t", ct, http503);
            Assert.False(probe.Supported);
            Assert.False(probe.NotFound);
            Assert.Null(probe.Models);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
