using System.Net;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Providers.NetsEasy;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// Nexi delivers events more than once and in any order, and an event has the amount of one charge. The summary of the
/// payment says what is reserved, charged and cancelled. Read 2026-12-24:
/// https://developer.nexigroup.com/nexi-checkout/en-EU/api/webhooks/ and
/// https://developer.nexigroup.com/nexi-checkout/en-EU/docs/track-events-using-webhooks/
/// </summary>
[Collection("Integration Tests")]
public class NetsEasyPaymentStateTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>, IAsyncLifetime
{
    private const string PaymentId = "025400006091b1ef6937598058c4e487";
    private const string Reservation = "payment.reservation.created.v2";
    private const string Charge = "payment.charge.created.v2";

    private readonly GatewayWebhookHarness _harness = new(fixture);
    private Invoice _invoice = null!;
    private int _events;

    public async Task InitializeAsync()
    {
        await _harness.UseAsync(
            new NetsEasyPaymentProvider(NullLogger<NetsEasyPaymentProvider>.Instance, GatewayWebhookHarness.Currency, _harness.Http),
            new Dictionary<string, string> { ["secretKey"] = "secret", ["webhookSecret"] = "Webhook12345", ["autoCharge"] = "false" });
        _invoice = await _harness.CreateInvoiceAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>Only an answer of 200 stops Nexi from sending the event again.</summary>
    [Theory]
    [InlineData(Reservation, "Authorized")]
    [InlineData(Charge, "Captured")]
    public async Task FailedLookup_AsksForTheEventAgain(string eventName, string expected)
    {
        _harness.Gateway = _ => GatewayWebhookHarness.Json("{}", HttpStatusCode.ServiceUnavailable);
        (await SendAsync(eventName, 100)).ShouldBe(500);
        (await _harness.DescribeAsync(_invoice)).ShouldBeEmpty();

        Answer(reserved: 100, charged: eventName == Charge ? 100 : 0);
        (await SendAsync(eventName, 100)).ShouldBe(200);
        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{PaymentId} {expected} 100");
    }

    [Theory]
    [InlineData("payment.charge.failed")]
    [InlineData("payment.cancel.created")]
    [InlineData("payment.refund.completed")]
    public async Task FailedLookup_NeverEndsAPayment(string eventName)
    {
        await _harness.RecordAsync(_invoice, "nets-easy", PaymentId);
        _harness.Gateway = _ => GatewayWebhookHarness.Json("{}", HttpStatusCode.InternalServerError);

        (await SendAsync(eventName, 100)).ShouldBe(500);

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{PaymentId} Captured 100");
    }

    [Fact]
    public async Task TwoChargesInThePortal_AreAddedUp()
    {
        Answer(reserved: 100);
        await SendAsync(Reservation, 100);
        Answer(reserved: 100, charged: 40);
        await SendAsync(Charge, 40);
        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{PaymentId} Captured 40");

        Answer(reserved: 100, charged: 100);
        await SendAsync(Charge, 60);
        await SendAsync(Charge, 40);
        await SendAsync(Reservation, 100);

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{PaymentId} Captured 100");
    }

    [Fact]
    public async Task FailedCharge_AfterAnother_LeavesThePayment()
    {
        Answer(reserved: 100, charged: 100);
        await SendAsync(Charge, 100);
        await SendAsync("payment.charge.failed", 100);

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{PaymentId} Captured 100");
    }

    [Fact]
    public async Task FailedCharge_LeavesTheReservation()
    {
        Answer(reserved: 100);
        await SendAsync("payment.charge.failed", 100);
        await SendAsync(Reservation, 100);

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{PaymentId} Authorized 100");
    }

    [Theory]
    [InlineData(0, "Voided 100")]
    [InlineData(40, "Captured 40")]
    public async Task Cancellation_EndsOnlyWhatWasNotCharged(int charged, string expected)
    {
        Answer(reserved: 100);
        await SendAsync(Reservation, 100);

        Answer(reserved: 100, charged: charged, cancelled: 100 - charged);
        await SendAsync("payment.cancel.created", 100 - charged);
        await SendAsync(Reservation, 100);

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{PaymentId} {expected}");
    }

    /// <summary>"The customer has completed the checkout" says nothing about money.</summary>
    [Theory]
    [InlineData(0, 0, "")]
    [InlineData(100, 0, PaymentId + " Authorized 100")]
    [InlineData(100, 100, PaymentId + " Captured 100")]
    public async Task CompletedCheckout_IsWhatTheSummarySays(int reserved, int charged, string expected)
    {
        Answer(reserved, charged);
        (await SendAsync("payment.checkout.completed", 100)).ShouldBe(200);

        (await _harness.DescribeAsync(_invoice)).ShouldBe(expected);
    }

    [Fact]
    public async Task Refund_IsRecordedOnce()
    {
        Answer(reserved: 100, charged: 100);
        await SendAsync(Charge, 100);
        await SendAsync("payment.refund.completed", 30);
        await SendAsync("payment.refund.completed", 30);

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{PaymentId} Captured 100, refund-1 PartialRefund -30");
    }

    private void Answer(int reserved = 0, int charged = 0, int cancelled = 0) => _harness.Gateway = _ => GatewayWebhookHarness.Json(new
    {
        payment = new
        {
            paymentId = PaymentId,
            summary = new { reservedAmount = reserved * 100, chargedAmount = charged * 100, refundedAmount = 0, cancelledAmount = cancelled * 100 },
            orderDetails = new { amount = 10000, currency = "GBP", reference = _invoice.Id.ToString("N") },
            created = "2021-05-04T22:09:47.4951+02:00",
            myReference = _invoice.Id.ToString("N")
        }
    });

    private Task<int> SendAsync(string eventName, int amount)
    {
        var isRefund = eventName.Contains(".refund.");
        var payload = JsonSerializer.Serialize(new
        {
            id = $"df7f9346097842bdb90c869b5c9ccfa{++_events}",
            merchantId = 100017120,
            timestamp = "2021-05-04T22:33:33.5969+02:00",
            @event = eventName,
            data = new Dictionary<string, object?>
            {
                ["paymentMethod"] = "Visa",
                ["paymentType"] = "CARD",
                [isRefund ? "refundId" : "chargeId"] = isRefund ? "refund-1" : null,
                ["amount"] = new { amount = amount * 100, currency = "GBP" },
                ["paymentId"] = PaymentId
            }
        });
        return _harness.PostAsync("nets-easy", payload, new Dictionary<string, string> { ["Authorization"] = "Webhook12345" });
    }
}
