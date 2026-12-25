using System.Net;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Mollie;
using Merchello.Core.Payments.Providers.WorldPay;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// A chargeback that a gateway reports takes the money from the invoice, and a reversed one gives it back. Mollie can tell
/// about one chargeback with two kinds of webhook, and any of them can come twice or late.
/// </summary>
[Collection("Integration Tests")]
public class GatewayChargebackTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    private const string Secret = "signing_secret";

    private readonly GatewayWebhookHarness _harness = new(fixture);
    private readonly List<Chargeback> _chargebacks = [];
    private bool _isChargebackListDown;
    private bool _doesTotalKeepReversed;
    private decimal _refunded;
    private string? _failedRefundId;

    [Theory]
    [InlineData("classic")]
    [InlineData("received")]
    [InlineData("classic received classic received")]
    [InlineData("received classic received")]
    public async Task Mollie_Chargeback_TakesTheMoneyOnce(string arrival)
    {
        var invoice = await CreateMolliePaymentAsync();
        var chargeback = Add("chb_1", 40m);

        foreach (var webhook in arrival.Split(' '))
        {
            (await SendAsync(webhook, chargeback)).ShouldBe(200);
        }

        (await _harness.DescribeAsync(invoice)).ShouldBe("CHB-chb_1 Chargeback -40, tr_1 Captured 100");
        (await GetStatusAsync(invoice)).ShouldBe((InvoicePaymentStatus.ChargedBack, 60m));
        _harness.Published.Published.OfType<PaymentDisputeOpenedNotification>().Count().ShouldBe(1);
        _harness.Published.Published.OfType<PaymentDisputeResolvedNotification>().Count().ShouldBe(1);
    }

    [Theory]
    [InlineData("classic")]
    [InlineData("reversed")]
    [InlineData("reversed received")] // the received event is late
    [InlineData("classic received reversed classic")]
    public async Task Mollie_ReversedChargeback_GivesTheMoneyBack(string arrival)
    {
        foreach (var wasReceivedBefore in new[] { true, false })
        {
            fixture.ResetDatabase();
            _chargebacks.Clear();
            var invoice = await CreateMolliePaymentAsync();
            var chargeback = Add("chb_1", 40m);
            var receivedEvent = CreateEvent("received", chargeback);
            if (wasReceivedBefore)
            {
                (await SendAsync("received", chargeback)).ShouldBe(200);
                (await GetStatusAsync(invoice)).ShouldBe((InvoicePaymentStatus.ChargedBack, 60m));
            }

            chargeback.ReversedAt = chargeback.CreatedAt.AddHours(1);
            foreach (var webhook in arrival.Split(' '))
            {
                (await (webhook == "received" ? PostEventAsync(receivedEvent) : SendAsync(webhook, chargeback))).ShouldBe(200);
            }

            (await GetStatusAsync(invoice)).ShouldBe((InvoicePaymentStatus.Paid, 100m));
        }
    }

    [Fact]
    public async Task Mollie_TwoPartialChargebacks_AreEachTakenOnce()
    {
        var invoice = await CreateMolliePaymentAsync();
        var first = Add("chb_1", 40m);
        await SendAsync("received", first);
        var second = Add("chb_2", 25m);
        await SendAsync("classic", second);
        await SendAsync("received", second);
        await SendAsync("classic", second);
        (await GetStatusAsync(invoice)).ShouldBe((InvoicePaymentStatus.ChargedBack, 35m));

        first.ReversedAt = first.CreatedAt.AddHours(1);
        await SendAsync("classic", first);

        (await GetStatusAsync(invoice)).ShouldBe((InvoicePaymentStatus.ChargedBack, 75m));
    }

    /// <summary>Mollie sends one and the same webhook for the refunds and the chargebacks of a payment.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Mollie_PartlyRefundedPayment_IsChargedBackAndReversed(bool isRefundOnRecord, bool doesTotalKeepReversed)
    {
        _doesTotalKeepReversed = doesTotalKeepReversed;
        var invoice = await CreateMolliePaymentAsync();
        if (isRefundOnRecord)
        {
            var payment = (await _harness.LoadAsync(invoice)).Payments!.Single();
            (await _harness.Payments.RecordManualRefundAsync(new RecordManualRefundParameters { PaymentId = payment.Id, Amount = 30m, Reason = "Refund" }))
                .Success.ShouldBeTrue();
            fixture.DbContext.ChangeTracker.Clear();
        }

        _refunded = 30m;
        var chargeback = Add("chb_1", 40m);
        (await SendAsync("classic", chargeback)).ShouldBe(200);
        (await GetStatusAsync(invoice)).ShouldBe((InvoicePaymentStatus.ChargedBack, 30m));

        chargeback.ReversedAt = chargeback.CreatedAt.AddHours(1);
        (await SendAsync("classic", chargeback)).ShouldBe(200);
        (await SendAsync("classic", chargeback)).ShouldBe(200);
        (await GetStatusAsync(invoice)).ShouldBe((InvoicePaymentStatus.PartiallyRefunded, 70m));
    }

    [Fact]
    public async Task Mollie_RefundThatOnlyFitsAfterTheReversal_IsRecordedInFull()
    {
        var invoice = await CreateMolliePaymentAsync();
        var chargeback = Add("chb_1", 40m);
        await SendAsync("classic", chargeback);

        chargeback.ReversedAt = chargeback.CreatedAt.AddHours(1);
        _refunded = 80m;
        (await SendAsync("classic", chargeback)).ShouldBe(200);

        (await GetStatusAsync(invoice)).ShouldBe((InvoicePaymentStatus.PartiallyRefunded, 20m));
    }

    [Fact]
    public async Task Mollie_FailedRefund_DoesNotHideTheReversedChargeback()
    {
        var invoice = await CreateMolliePaymentAsync();
        var chargeback = Add("chb_1", 40m);
        await SendAsync("classic", chargeback);

        _failedRefundId = "re_1";
        chargeback.ReversedAt = chargeback.CreatedAt.AddHours(1);
        (await SendAsync("classic", chargeback)).ShouldBe(200);

        (await GetStatusAsync(invoice)).ShouldBe((InvoicePaymentStatus.Paid, 100m));
    }

    [Fact]
    public async Task Mollie_ChargebacksCannotBeRead_IsAskedAgain()
    {
        var invoice = await CreateMolliePaymentAsync();
        var chargeback = Add("chb_1", 40m);
        _isChargebackListDown = true;
        (await SendAsync("classic", chargeback)).ShouldNotBe(200);
        (await _harness.DescribeAsync(invoice)).ShouldBe("tr_1 Captured 100");

        _isChargebackListDown = false;
        (await SendAsync("classic", chargeback)).ShouldBe(200);
        (await GetStatusAsync(invoice)).ShouldBe((InvoicePaymentStatus.ChargedBack, 60m));
    }

    [Theory]
    [InlineData("chargedBack chargedBack", InvoicePaymentStatus.ChargedBack, 0)]
    [InlineData("chargebackOpened chargedBack", InvoicePaymentStatus.ChargedBack, 0)]
    [InlineData("chargedBack chargebackOpened", InvoicePaymentStatus.ChargedBack, 0)]
    [InlineData("chargebackOpened chargebackOpened", InvoicePaymentStatus.Paid, 100)]
    public async Task WorldPay_OnlyAChargedBackPaymentLosesTheMoney_Once(string arrival, InvoicePaymentStatus expected, int kept)
    {
        await _harness.UseAsync(
            new WorldPayPaymentProvider(NullLogger<WorldPayPaymentProvider>.Instance, GatewayWebhookHarness.Currency, _harness.Http),
            new() { ["serviceKey"] = "svc", ["clientKey"] = "cli", ["merchantEntity"] = "default", ["merchantId"] = "id", ["webhookSecret"] = Secret });
        var invoice = await _harness.CreateInvoiceAsync();
        await _harness.RecordAsync(invoice, "worldpay", "pay_1");

        var number = 0;
        foreach (var type in arrival.Split(' '))
        {
            var payload = JsonSerializer.Serialize(new
            {
                eventId = $"evt-{++number}",
                eventTimestamp = DateTime.UtcNow,
                eventDetails = new
                {
                    classification = "chargeback",
                    type,
                    transactionReference = invoice.Id,
                    paymentId = "pay_1",
                    amount = new { value = 10000, currencyCode = "GBP", exponent = 2 }
                }
            });
            (await _harness.PostAsync("worldpay", payload, new() { ["Event-Signature"] = $"1/SHA256/{GatewayWebhookHarness.HmacHex(Secret, payload)}" })).ShouldBe(200);
        }

        (await GetStatusAsync(invoice)).ShouldBe((expected, kept));
    }

    private async Task<Invoice> CreateMolliePaymentAsync()
    {
        _harness.Gateway = Answer;
        await _harness.UseAsync(
            new MolliePaymentProvider(NullLogger<MolliePaymentProvider>.Instance, GatewayWebhookHarness.Currency, _harness.Http),
            new() { ["apiKey"] = "test_dHar4XY7LxsDOtmnkVtjNVWXLSlXsM", ["webhookSigningSecret"] = Secret });
        var invoice = await _harness.CreateInvoiceAsync();
        await _harness.RecordAsync(invoice, "mollie", "tr_1");
        return invoice;
    }

    private HttpResponseMessage Answer(HttpRequestMessage request)
    {
        switch (request.RequestUri!.AbsolutePath)
        {
            case "/v2/payments/tr_1":
                object[] refunds = _failedRefundId == null
                    ? []
                    : [new { resource = "refund", id = _failedRefundId, status = "failed", amount = Money(10m), createdAt = DateTimeOffset.UtcNow }];
                return GatewayWebhookHarness.Json(new
                {
                    resource = "payment",
                    id = "tr_1",
                    status = "paid",
                    amount = Money(100m),
                    amountRefunded = _refunded > 0m ? Money(_refunded) : null,
                    amountChargedBack = Money(_chargebacks.Where(c => c.ReversedAt == null || _doesTotalKeepReversed).Sum(c => c.Amount)),
                    _links = new { chargebacks = new { href = "https://api.mollie.com/v2/payments/tr_1/chargebacks" } },
                    _embedded = new { refunds }
                });
            case "/v2/payments/tr_1/chargebacks" when !_isChargebackListDown:
                return GatewayWebhookHarness.Json(new { count = _chargebacks.Count, _embedded = new { chargebacks = _chargebacks.Select(ToJson) } });
            default:
                return GatewayWebhookHarness.Json("{}", HttpStatusCode.ServiceUnavailable);
        }
    }

    private Chargeback Add(string id, decimal amount)
    {
        var chargeback = new Chargeback(id, amount, DateTimeOffset.UtcNow.AddHours(-3));
        _chargebacks.Add(chargeback);
        return chargeback;
    }

    private Task<int> SendAsync(string webhook, Chargeback chargeback) =>
        webhook == "classic" ? _harness.PostAsync("mollie", "id=tr_1") : PostEventAsync(CreateEvent(webhook, chargeback));

    private Task<int> PostEventAsync(string payload) =>
        _harness.PostAsync("mollie", payload, new() { ["X-Mollie-Signature"] = $"sha256={GatewayWebhookHarness.HmacHex(Secret, payload)}" });

    private static string CreateEvent(string name, Chargeback chargeback) => JsonSerializer.Serialize(new
    {
        resource = "event",
        id = $"event_{chargeback.Id}_{name}",
        type = $"chargeback.{name}",
        entityId = chargeback.Id,
        createdAt = DateTimeOffset.UtcNow,
        _embedded = new { entity = ToJson(chargeback) }
    });

    private static object ToJson(Chargeback chargeback) => new
    {
        resource = "chargeback",
        id = chargeback.Id,
        paymentId = "tr_1",
        amount = Money(chargeback.Amount),
        createdAt = chargeback.CreatedAt,
        reversedAt = chargeback.ReversedAt
    };

    private static object Money(decimal amount) => new { currency = "GBP", value = FormattableString.Invariant($"{amount:0.00}") };

    private async Task<(InvoicePaymentStatus Status, decimal Kept)> GetStatusAsync(Invoice invoice)
    {
        var details = (await _harness.Payments.GetInvoicePaymentStatusDetailsAsync(invoice.Id)).ShouldNotBeNull();
        return (details.Status, details.NetPayment);
    }

    private sealed record Chargeback(string Id, decimal Amount, DateTimeOffset CreatedAt)
    {
        public DateTimeOffset? ReversedAt { get; set; }
    }
}
