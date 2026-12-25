using System.Net;
using System.Text;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.PayPal;
using Merchello.Core.Subscriptions.Providers.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

/// <summary>
/// What PayPal is asked to bill for each renewal. The buyer approves every new amount there.
/// </summary>
public class PayPalSubscriptionTests
{
    private readonly List<(string Path, JsonElement Body)> _requests = [];

    [Fact]
    public async Task Create_WithDelivery_BillsOneAmount()
    {
        var provider = await CreateProviderAsync();

        var result = await provider.CreateSubscriptionAsync(Request(shipping: 4m));

        result.Success.ShouldBeTrue(result.ErrorMessage);
        PlanPrice().ShouldBe("24.00");
        Sent("/v1/billing/subscriptions").GetProperty("quantity").GetString().ShouldBe("1");
    }

    [Fact]
    public async Task Create_WithoutDelivery_StillBillsByQuantity()
    {
        var provider = await CreateProviderAsync();

        await provider.CreateSubscriptionAsync(Request(shipping: null));

        PlanPrice().ShouldBe("10.00");
        Sent("/v1/billing/subscriptions").GetProperty("quantity").GetString().ShouldBe("2");
    }

    [Fact]
    public async Task Create_WithAPlanOfTheMerchant_AddsNothingToItsPrice()
    {
        var provider = await CreateProviderAsync();

        await provider.CreateSubscriptionAsync(Request(shipping: 4m, planId: "P-OWN"));

        _requests.ShouldNotContain(r => r.Path == "/v1/billing/plans");
        Sent("/v1/billing/subscriptions").GetProperty("plan_id").GetString().ShouldBe("P-OWN");
        Sent("/v1/billing/subscriptions").GetProperty("quantity").GetString().ShouldBe("2");
    }

    [Fact]
    public async Task UpdateAmount_WaitsForTheBuyer()
    {
        var provider = await CreateProviderAsync();

        var result = await provider.UpdateSubscriptionRenewalAmountAsync(new UpdateProviderSubscriptionAmountRequest
        {
            ProviderSubscriptionId = "I-1",
            ProductId = Guid.NewGuid(),
            PlanName = "Coffee",
            UnitAmount = 10m,
            Quantity = 3,
            ShippingAmount = 4m,
            CurrencyCode = "GBP"
        });

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.ProviderPlanId.ShouldBe("P-NEW");
        result.ApprovalRedirectUrl.ShouldBe("https://www.paypal.com/approve");
        PlanPrice().ShouldBe("34.00");
        var revision = Sent("/v1/billing/subscriptions/I-1/revise");
        revision.GetProperty("plan_id").GetString().ShouldBe("P-NEW");
        revision.GetProperty("quantity").GetString().ShouldBe("1");
    }

    [Fact]
    public async Task UpdatedWebhook_ReportsThePlan_AndSaysNothingAboutTheStatus()
    {
        var provider = await CreateProviderAsync();

        var result = await provider.ProcessWebhookAsync(
            """
            {
                "id": "WH-1",
                "event_type": "BILLING.SUBSCRIPTION.UPDATED",
                "resource": { "id": "I-1", "status": "ACTIVE", "plan_id": "P-NEW", "quantity": "1" }
            }
            """,
            new Dictionary<string, string>());

        result.SubscriptionData.ShouldNotBeNull();
        result.SubscriptionData!.ProviderPlanId.ShouldBe("P-NEW");
        result.SubscriptionData.KeepsStatus.ShouldBeTrue();
        result.SubscriptionData.Status.ShouldBeNull();
    }

    private string? PlanPrice() => Sent("/v1/billing/plans")
        .GetProperty("billing_cycles")[0]
        .GetProperty("pricing_scheme")
        .GetProperty("fixed_price")
        .GetProperty("value")
        .GetString();

    private JsonElement Sent(string path) => _requests.Single(r => r.Path == path).Body;

    private static CreateProviderSubscriptionRequest Request(decimal? shipping, string? planId = null) => new()
    {
        CustomerId = Guid.NewGuid(),
        CustomerEmail = "shopper@example.com",
        ProductId = Guid.NewGuid(),
        PlanName = "Coffee",
        ProviderPlanId = planId,
        UnitAmount = 10m,
        Quantity = 2,
        ShippingAmount = shipping,
        CurrencyCode = "GBP"
    };

    private async Task<PayPalPaymentProvider> CreateProviderAsync()
    {
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(new Api(Answer)));
        var provider = new PayPalPaymentProvider(clients.Object, currencyService: null, NullLogger<PayPalPaymentProvider>.Instance);
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["clientId"] = "id",
            ["clientSecret"] = "secret",
            ["webhookId"] = "WH"
        }, isTestMode: true));
        return provider;
    }

    private string Answer(string path, string body)
    {
        if (path == "/v1/oauth2/token")
        {
            return """{"access_token":"token","expires_in":3600}""";
        }

        _requests.Add((path, JsonDocument.Parse(body).RootElement));
        return path switch
        {
            "/v1/billing/plans" => """{"id":"P-NEW","status":"ACTIVE"}""",
            "/v1/catalogs/products" => """{"id":"PROD"}""",
            _ => """{"id":"I-1","status":"APPROVAL_PENDING","links":[{"rel":"approve","href":"https://www.paypal.com/approve"}]}"""
        };
    }

    private sealed class Api(Func<string, string, string> answer) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                answer(request.RequestUri!.AbsolutePath, request.Content == null ? "{}" : await request.Content.ReadAsStringAsync(cancellationToken)),
                Encoding.UTF8,
                "application/json")
        };
    }
}
