using System.Net;
using System.Text;
using Octopus.Remote.Relay;
using Xunit;

namespace Octopus.Remote.Tests;

public sealed class RelayCoWorkClientTests
{
    [Fact]
    public async Task RechargeClient_ParsesOptionsCheckoutOrderAndErrorDetails()
    {
        var handler = new StubHandler(req =>
        {
            Assert.Equal("Bearer", req.Headers.Authorization?.Scheme);
            Assert.Equal("oa1.test-token", req.Headers.Authorization?.Parameter);

            return (req.Method.Method, req.RequestUri!.AbsolutePath) switch
            {
                ("GET", "/v1/integrations/cowork/recharge/options") => Json(HttpStatusCode.OK, """
                    {
                      "currency": "USD",
                      "amounts": [5, 10, 20, 50],
                      "rechargeEnabled": true,
                      "canRecharge": true,
                      "blockedReason": null,
                      "payCurrencies": [{ "currency": "HKD", "rate": 7.8 }]
                    }
                    """),
                ("POST", "/v1/integrations/cowork/recharge/checkout") => Json(HttpStatusCode.OK, """
                    {
                      "orderNo": "RC-2026-0001",
                      "checkoutUrl": "https://checkout.stripe.com/c/pay/RC-2026-0001",
                      "amount": 20,
                      "currency": "USD",
                      "payCurrency": "HKD",
                      "payAmount": 156,
                      "expiresAt": "2026-12-03T12:30:00Z"
                    }
                    """),
                ("GET", "/v1/integrations/cowork/recharge/orders/RC-2026-0001") => Json(HttpStatusCode.OK, """
                    {
                      "orderNo": "RC-2026-0001",
                      "status": "Completed",
                      "amount": 20,
                      "actualAmount": 20,
                      "giftAmount": 2,
                      "currency": "USD",
                      "payCurrency": "HKD",
                      "payAmount": 156
                    }
                    """),
                ("GET", "/v1/integrations/cowork/recharge/orders/FORBIDDEN") => Json(HttpStatusCode.Forbidden, """
                    {
                      "error": "recharge_forbidden",
                      "detail": "只有 Team Owner 或 Admin 可以充值"
                    }
                    """),
                _ => Json(HttpStatusCode.NotFound, "{\"error\":\"not_found\"}"),
            };
        });

        using var http = new HttpClient(handler);
        var relay = new Uri("https://octoterm.si/");

        var options = await RelayCoWorkClient.GetRechargeOptionsAsync(relay, "oa1.test-token", httpClient: http);
        Assert.True(options.Succeeded);
        Assert.NotNull(options.Options);
        Assert.Equal("USD", options.Options!.Currency);
        Assert.Equal([5m, 10m, 20m, 50m], options.Options.Amounts);
        Assert.True(options.Options.CanRecharge);
        var hkd = Assert.Single(options.Options.PayCurrencies);
        Assert.Equal("HKD", hkd.Currency);
        Assert.Equal(7.8m, hkd.Rate);

        var checkout = await RelayCoWorkClient.CreateRechargeCheckoutAsync(relay, "oa1.test-token", 20m, "hkd", httpClient: http);
        Assert.True(checkout.Succeeded);
        Assert.Equal("RC-2026-0001", checkout.Checkout!.OrderNo);
        Assert.Equal("https://checkout.stripe.com/c/pay/RC-2026-0001", checkout.Checkout.CheckoutUrl);
        Assert.Equal("HKD", checkout.Checkout.PayCurrency);
        Assert.Equal(156m, checkout.Checkout.PayAmount);

        var order = await RelayCoWorkClient.GetRechargeOrderAsync(relay, "oa1.test-token", "RC-2026-0001", httpClient: http);
        Assert.True(order.Succeeded);
        Assert.True(order.Order!.IsSettled);
        Assert.True(order.Order.IsTerminal);
        Assert.Equal(20m, order.Order.ActualAmount);
        Assert.Equal(2m, order.Order.GiftAmount);

        var forbidden = await RelayCoWorkClient.GetRechargeOrderAsync(relay, "oa1.test-token", "FORBIDDEN", httpClient: http);
        Assert.False(forbidden.Succeeded);
        Assert.Equal("recharge_forbidden", forbidden.Error);
        Assert.Equal("只有 Team Owner 或 Admin 可以充值", forbidden.Detail);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
