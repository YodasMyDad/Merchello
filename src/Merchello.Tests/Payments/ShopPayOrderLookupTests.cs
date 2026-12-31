using System.Net;
using System.Security.Cryptography;
using System.Text;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.ShopPay;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// A refund or dispute made in Shopify only names the Shopify order. Merchello knows that order from the payment's own
/// webhook, or asks Shopify. When neither says which payment it is, Shopify must send the event again.
/// </summary>
[Collection("Integration Tests")]
public class ShopPayOrderLookupTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>, IAsyncLifetime
{
    private const string Refund = """{"id":70001,"order_id":999001,"transactions":[{"id":1,"kind":"refund","status":"success","amount":"40.00","currency":"GBP"}]}""";
    private const string Dispute = """{"id":55001,"order_id":999001,"amount":"100.00","currency":"GBP","reason":"fraudulent","status":"needs_response"}""";

    private readonly GatewayWebhookHarness _harness = new(fixture);

    public Task InitializeAsync() => _harness.UseAsync(
        new ShopPayPaymentProvider(NullLogger<ShopPayPaymentProvider>.Instance, GatewayWebhookHarness.Currency, _harness.Http),
        new Dictionary<string, string>
        {
            ["shopDomain"] = "demo.myshopify.com",
            ["shopId"] = "1",
            ["clientId"] = "client",
            ["storefrontAccessToken"] = "storefront",
            ["adminAccessToken"] = "shpat_1",
            ["webhookSecret"] = "secret"
        });

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData("503")]
    [InlineData("throttled")]
    [InlineData("connection-lost")]
    [InlineData("timeout")]
    [InlineData("not-json")]
    [InlineData("no-data")]
    public async Task ShopifyDoesNotAnswer_TheRefundIsNotLost(string answer)
    {
        var invoice = await CreatePaidInvoiceAsync(order: null);
        _harness.Gateway = _ => Fail(answer);

        (await SendAsync("refunds/create", Refund)).ShouldBe(500);
        (await _harness.DescribeAsync(invoice)).ShouldBe("rcpt_1 Captured 100");

        _harness.Gateway = _ => Order(invoice);
        (await SendAsync("refunds/create", Refund)).ShouldBe(200);
        (await _harness.DescribeAsync(invoice)).ShouldBe("gid://shopify/Refund/70001 PartialRefund -40, rcpt_1 Captured 100");
    }

    [Fact]
    public async Task ShopifyDoesNotAnswer_TheDisputeIsNotLost()
    {
        var invoice = await CreatePaidInvoiceAsync(order: null);
        _harness.Gateway = _ => Fail("503");

        (await SendAsync("disputes/create", Dispute)).ShouldBe(500);
        (await PaymentAsync(invoice, "rcpt_1")).DisputeStatus.ShouldBeNull();

        _harness.Gateway = _ => Order(invoice);
        (await SendAsync("disputes/create", Dispute)).ShouldBe(200);
        (await PaymentAsync(invoice, "rcpt_1")).DisputeStatus.ShouldNotBeNull();
    }

    /// <summary>
    /// The shop can also sell in Shopify itself. A refund there would be refused for as long as the token is wrong, and Shopify
    /// removes a webhook after eight failures, so later refunds of this shop would not arrive either.
    /// </summary>
    [Theory]
    [InlineData("401")]
    [InlineData("403")]
    [InlineData("access-denied")]
    public async Task ShopifyRefusesTheToken_AnUnknownOrderIsAcknowledged(string answer)
    {
        var invoice = await CreatePaidInvoiceAsync(order: "gid://shopify/Order/5");
        _harness.Gateway = _ => Fail(answer);

        (await SendAsync("refunds/create", Refund)).ShouldBe(200);
        (await SendAsync("disputes/create", Dispute)).ShouldBe(200);

        (await _harness.DescribeAsync(invoice)).ShouldBe("rcpt_1 Captured 100");
    }

    [Fact]
    public async Task AnOrderThatMerchelloKnows_NeedsNoAnswerFromShopify()
    {
        var invoice = await CreatePaidInvoiceAsync(order: "gid://shopify/Order/999001");
        await CreatePaidInvoiceAsync(order: "gid://shopify/Order/9990011", transactionId: "rcpt_other");
        _harness.Gateway = _ => Fail("503");

        (await SendAsync("refunds/create", Refund)).ShouldBe(200);
        (await SendAsync("disputes/create", Dispute)).ShouldBe(200);

        (await _harness.DescribeAsync(invoice)).ShouldBe("gid://shopify/Refund/70001 PartialRefund -40, rcpt_1 Captured 100");
        (await PaymentAsync(invoice, "rcpt_1")).DisputeStatus.ShouldNotBeNull();
    }

    /// <summary>Shopify's own ID of a payment is not the one that Merchello stored, so the latest payment was taken.</summary>
    [Fact]
    public async Task TheSecondOfTwoPayments_IsTheOneThatIsRefunded()
    {
        var invoice = await _harness.CreateInvoiceAsync();
        var first = await RecordAsync(invoice, "rcpt_1", "gid://shopify/Order/999001", 50m);
        await RecordAsync(invoice, "rcpt_2", "gid://shopify/Order/999002", 50m);
        _harness.Gateway = _ => Order(invoice);

        (await SendAsync("refunds/create", Refund)).ShouldBe(200);

        (await PaymentAsync(invoice, "gid://shopify/Refund/70001")).ParentPaymentId.ShouldBe(first.Id);
    }

    [Fact]
    public async Task AnOrderThatIsNotFromMerchello_IsAcknowledged()
    {
        var invoice = await CreatePaidInvoiceAsync(order: null);
        foreach (var answer in new[]
                 {
                     """{"data":{"order":null}}""",
                     """{"data":{"order":{"id":"gid://shopify/Order/999001","sourceIdentifier":"pos-17"} } }"""
                 })
        {
            _harness.Gateway = _ => GatewayWebhookHarness.Json(answer);
            (await SendAsync("refunds/create", Refund)).ShouldBe(200);
            (await SendAsync("disputes/create", Dispute)).ShouldBe(200);
        }

        (await _harness.DescribeAsync(invoice)).ShouldBe("rcpt_1 Captured 100");
    }

    private static HttpResponseMessage Fail(string answer) => answer switch
    {
        "throttled" => GatewayWebhookHarness.Json("""{"errors":[{"message":"Throttled","extensions":{"code":"THROTTLED"}}]}"""),
        "access-denied" => GatewayWebhookHarness.Json("{\"errors\":[{\"message\":\"Access denied\",\"extensions\":{\"code\":\"ACCESS_DENIED\"}}]}"),
        "connection-lost" => throw new HttpRequestException("connection lost"),
        "timeout" => throw new TaskCanceledException("timeout"),
        "not-json" => GatewayWebhookHarness.Json("<html>"),
        "no-data" => GatewayWebhookHarness.Json("{}"),
        _ => GatewayWebhookHarness.Json("{}", (HttpStatusCode)int.Parse(answer))
    };

    private static HttpResponseMessage Order(Invoice invoice) => GatewayWebhookHarness.Json(
        $$$"""
        {"data":{"order":{"id":"gid://shopify/Order/999001","sourceIdentifier":"{{{invoice.Id}}}",
          "transactions":[{"id":"gid://shopify/OrderTransaction/1","kind":"SALE","status":"SUCCESS","paymentId":"shopify_payment_1"}]} } }
        """);

    private Task<int> SendAsync(string topic, string payload) => _harness.PostAsync("shoppay", payload, new Dictionary<string, string>
    {
        ["X-Shopify-Topic"] = topic,
        ["X-Shopify-Webhook-Id"] = $"wh-{topic}",
        ["X-Shopify-Shop-Domain"] = "demo.myshopify.com",
        ["X-Shopify-Hmac-Sha256"] = Convert.ToBase64String(HMACSHA256.HashData("secret"u8.ToArray(), Encoding.UTF8.GetBytes(payload)))
    });

    private async Task<Invoice> CreatePaidInvoiceAsync(string? order, string transactionId = "rcpt_1")
    {
        var invoice = await _harness.CreateInvoiceAsync();
        await RecordAsync(invoice, transactionId, order, 100m);
        return invoice;
    }

    private async Task<Payment> RecordAsync(Invoice invoice, string transactionId, string? order, decimal amount)
    {
        var result = await _harness.Payments.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "shoppay",
            TransactionId = transactionId,
            GatewayReference = order,
            Amount = amount,
            CurrencyCode = invoice.CurrencyCode
        });
        result.Success.ShouldBeTrue(result.Messages.FirstOrDefault()?.Message);
        fixture.DbContext.ChangeTracker.Clear();
        return result.ResultObject!;
    }

    private async Task<Payment> PaymentAsync(Invoice invoice, string transactionId) =>
        (await _harness.LoadAsync(invoice)).Payments!.Single(p => p.TransactionId == transactionId);
}
