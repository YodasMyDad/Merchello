using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Mollie;
using Merchello.Core.Payments.Providers.TrueLayer;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// Money that a gateway sends back, or tries to, after the payment was settled.
/// </summary>
[Collection("Integration Tests")]
public class GatewayRefundEventTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    private readonly GatewayWebhookHarness _harness = new(fixture);

    /// <summary>Mollie only says that something changed. Two refunds can have failed since the last time.</summary>
    [Fact]
    public async Task Mollie_EveryFailedRefund_IsCorrected()
    {
        await _harness.UseAsync(
            new MolliePaymentProvider(NullLogger<MolliePaymentProvider>.Instance, GatewayWebhookHarness.Currency, _harness.Http),
            new Dictionary<string, string> { ["apiKey"] = "test_dHar4XY7LxsDOtmnkVtjNVWXLSlXsM" });
        var invoice = await _harness.CreateInvoiceAsync();
        await _harness.RecordAsync(invoice, "mollie", "tr_1");
        await ReportRefundAsync("mollie", "tr_1", "re_1", 30m);
        await ReportRefundAsync("mollie", "tr_1", "re_2", 20m);
        await ReportRefundAsync("mollie", "tr_1", "re_3", 10m);
        _harness.Gateway = _ => GatewayWebhookHarness.Json(new
        {
            resource = "payment",
            id = "tr_1",
            status = "paid",
            amount = Money("100.00"),
            amountRefunded = Money("10.00"),
            metadata = new { invoiceId = invoice.Id },
            _embedded = new
            {
                refunds = new[] { Refund("re_1", "failed", "30.00", 1), Refund("re_2", "canceled", "20.00", 2), Refund("re_3", "refunded", "10.00", 3) }
            }
        });

        (await _harness.PostAsync("mollie", "id=tr_1")).ShouldBe(200);
        (await _harness.PostAsync("mollie", "id=tr_1")).ShouldBe(200);

        (await _harness.LoadAsync(invoice)).Payments!
            .Where(p => p.PaymentSuccess)
            .Select(p => p.TransactionId)
            .ShouldBe(["tr_1", "re_3"], ignoreOrder: true);

        static object Money(string value) => new { currency = "GBP", value };
        static object Refund(string id, string status, string value, int day) => new
        {
            id, status, amount = Money(value), createdAt = $"2026-01-0{day}T10:00:00+00:00", metadata = new { source = "merchello" }
        };
    }

    /// <summary>
    /// "payment_reversed": the money was sent back to the customer after it had arrived. The event has no amount.
    /// https://docs.truelayer.com/docs/payment-webhooks
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    public async Task TrueLayer_ReversedPayment_IsRefundedInFull(int refundedBefore)
    {
        await _harness.UseAsync(new TrueLayerWithoutSignatures(_harness.Http), []);
        var invoice = await _harness.CreateInvoiceAsync();
        await _harness.RecordAsync(invoice, "truelayer", "pay-1");
        if (refundedBefore > 0)
        {
            await ReportRefundAsync("truelayer", "pay-1", "re-1", refundedBefore);
        }

        var payload = JsonSerializer.Serialize(new
        {
            type = "payment_reversed",
            event_version = 1,
            event_id = "evt-1",
            payment_id = "pay-1",
            reversed_at = "2026-12-24T10:00:00Z",
            metadata = new { invoiceId = invoice.Id }
        });
        (await _harness.PostAsync("truelayer", payload)).ShouldBe(200);
        (await _harness.PostAsync("truelayer", payload)).ShouldBe(200);

        var payments = (await _harness.LoadAsync(invoice)).Payments!;
        payments.Where(p => p.PaymentSuccess).Sum(p => p.Amount).ShouldBe(0m);
        payments.Single(p => p.TransactionId == "pay-1:reversed").Amount.ShouldBe(refundedBefore - 100m);
        (await _harness.Payments.GetInvoicePaymentStatusAsync(invoice.Id)).ShouldBe(InvoicePaymentStatus.Refunded);
    }

    private async Task ReportRefundAsync(string alias, string transactionId, string refundTransactionId, decimal amount)
    {
        (await _harness.Payments.RecordWebhookRefundAsync(new RecordWebhookRefundParameters
        {
            ProviderAlias = alias,
            OriginalTransactionId = transactionId,
            RefundTransactionId = refundTransactionId,
            Amount = amount,
            CurrencyCode = "GBP",
            WebhookEventId = $"evt_{refundTransactionId}"
        })).Success.ShouldBeTrue();
        fixture.DbContext.ChangeTracker.Clear();
    }

    private sealed class TrueLayerWithoutSignatures(IHttpClientFactory http)
        : TrueLayerPaymentProvider(NullLogger<TrueLayerPaymentProvider>.Instance, GatewayWebhookHarness.Currency, http)
    {
        public override Task<bool> ValidateWebhookAsync(
            string payload, IDictionary<string, string> headers, CancellationToken cancellationToken = default) => Task.FromResult(true);
    }
}
