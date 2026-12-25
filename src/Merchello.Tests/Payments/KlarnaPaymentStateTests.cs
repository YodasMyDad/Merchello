using System.Net;
using System.Text;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Providers.Klarna;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// Klarna's hosted page calls a URL of ours without a signature, with its fields under "session". Read 2026-12-24:
/// https://docs.klarna.com/acquirer/klarna/web-payments/integrate-with-klarna-payments/integrate-via-hpp/api-documentation/status-callbacks/
/// The calls about Klarna's fraud review could not be found in the current documentation, so the order itself decides.
/// </summary>
[Collection("Integration Tests")]
public class KlarnaPaymentStateTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>, IAsyncLifetime
{
    private const string OrderId = "f3392f8b-6116-4073-ab96-e330819e2c07";

    private readonly GatewayWebhookHarness _harness = new(fixture);
    private Invoice _invoice = null!;
    private int _events;

    public async Task InitializeAsync()
    {
        await _harness.UseAsync(
            new KlarnaPaymentProvider(NullLogger<KlarnaPaymentProvider>.Instance, GatewayWebhookHarness.Currency, _harness.Http),
            new Dictionary<string, string> { ["username"] = "user", ["password"] = "pass", ["webhookSecret"] = "secret" });
        _invoice = await _harness.CreateInvoiceAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData("AUTHORIZED", 0, "Authorized 100")]
    [InlineData("PART_CAPTURED", 40, "Captured 40")]
    [InlineData("CAPTURED", 100, "Captured 100")]
    public async Task CompletedHostedPage_IsWhatTheOrderSays(string status, int captured, string expected)
    {
        Answer(status, captured);

        (await SendPageStatusAsync("COMPLETED")).ShouldBe(200);
        (await SendPageStatusAsync("COMPLETED")).ShouldBe(200);

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{OrderId} {expected}");
    }

    /// <summary>The shopper can try again after FAILED, and none of the others says anything about money.</summary>
    [Theory]
    [InlineData("WAITING")]
    [InlineData("IN_PROGRESS")]
    [InlineData("BACK")]
    [InlineData("FAILED")]
    [InlineData("CANCELLED")]
    [InlineData("ERROR")]
    [InlineData("DISABLED")]
    public async Task OtherHostedPageStatus_LeavesThePayment(string status)
    {
        Answer("AUTHORIZED");
        await SendPageStatusAsync("COMPLETED");

        (await SendPageStatusAsync(status)).ShouldBe(200);

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{OrderId} Authorized 100");
    }

    [Fact]
    public async Task CallbackWithoutItsToken_IsRefused()
    {
        Answer("CAPTURED", 100);

        (await _harness.PostAsync("klarna", PageStatus("COMPLETED"), url: CallbackUrl("wrong"))).ShouldBe(400);

        (await _harness.DescribeAsync(_invoice)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("FRAUD_RISK_REJECTED", "CAPTURED", 100)]
    [InlineData("FRAUD_RISK_STOPPED", "CAPTURED", 100)]
    [InlineData("FRAUD_RISK_STOPPED", "PART_CAPTURED", 40)]
    public async Task ReviewThatEndsAfterTheCapture_LeavesThePayment(string eventName, string status, int captured)
    {
        Answer(status, captured);
        await SendPageStatusAsync("COMPLETED");

        (await SendReviewAsync(eventName)).ShouldBe(200);

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{OrderId} Captured {captured}");
    }

    /// <summary>Klarna will not pay for this order, so staff must not ship it.</summary>
    [Theory]
    [InlineData("FRAUD_RISK_REJECTED", "AUTHORIZED")]
    [InlineData("FRAUD_RISK_STOPPED", "AUTHORIZED")]
    [InlineData("FRAUD_RISK_STOPPED", "CANCELLED")]
    public async Task OrderThatKlarnaStops_IsVoided(string eventName, string status)
    {
        Answer("AUTHORIZED");
        await SendPageStatusAsync("COMPLETED");

        Answer(status, fraudStatus: "REJECTED");
        (await SendReviewAsync(eventName)).ShouldBe(200);

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{OrderId} Voided 100");
    }

    [Theory]
    [InlineData("FRAUD_RISK_REJECTED", true)]
    [InlineData("FRAUD_RISK_REJECTED", false)]
    [InlineData("FRAUD_RISK_STOPPED", false)]
    [InlineData("ORDER_CANCELLED", false)]
    public async Task FailedLookup_AsksForTheEventAgain(string eventName, bool hasToken)
    {
        await _harness.RecordAsync(_invoice, "klarna", OrderId);
        _harness.Gateway = _ => GatewayWebhookHarness.Json("{}", HttpStatusCode.ServiceUnavailable);

        (await SendReviewAsync(eventName, hasToken)).ShouldBe(500);

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{OrderId} Captured 100");
    }

    [Fact]
    public async Task PendingReview_IsRecordedOnceItIsAccepted()
    {
        Answer("AUTHORIZED", fraudStatus: "PENDING");
        await SendPageStatusAsync("COMPLETED");
        (await _harness.DescribeAsync(_invoice)).ShouldBeEmpty();

        Answer("AUTHORIZED");
        await SendReviewAsync("FRAUD_RISK_ACCEPTED");

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{OrderId} Authorized 100");
    }

    [Fact]
    public async Task CapturesInKlarnasPortal_AreAddedUp()
    {
        Answer("PART_CAPTURED", 40);
        await SendReviewAsync("ORDER_CAPTURED", hasToken: false);
        Answer("CAPTURED", 100);
        await SendReviewAsync("ORDER_CAPTURED", hasToken: false);

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{OrderId} Captured 100");
    }

    /// <summary>Its payment is not on record yet, and without the order nobody knows whose refund it is.</summary>
    [Fact]
    public async Task RefundBeforeThePayment_WhileTheLookupFails_IsAskedForAgain()
    {
        _harness.Gateway = _ => GatewayWebhookHarness.Json("{}", HttpStatusCode.ServiceUnavailable);

        (await SendReviewAsync("ORDER_REFUNDED", hasToken: false)).ShouldBe(500);
    }

    private void Answer(string status, int captured = 0, string fraudStatus = "ACCEPTED") => _harness.Gateway = _ => GatewayWebhookHarness.Json(new
    {
        order_id = OrderId,
        status,
        fraud_status = fraudStatus,
        order_amount = 10000,
        captured_amount = captured * 100,
        refunded_amount = 0,
        remaining_authorized_amount = 10000 - (captured * 100),
        purchase_currency = "GBP",
        merchant_reference1 = _invoice.Id.ToString("N")
    });

    private string PageStatus(string status) => JsonSerializer.Serialize(new
    {
        event_id = $"d9f3b1c2-{++_events}",
        session = new
        {
            session_id = "9cbc9884-1fdb-45a8-9694-9340340d0436",
            status,
            order_id = status == "COMPLETED" ? OrderId : null,
            klarna_reference = status == "COMPLETED" ? "KREF1" : null,
            updated_at = "2026-12-24T10:00:00.000Z",
            expires_at = "2026-12-26T10:00:00.000Z"
        }
    });

    private Task<int> SendPageStatusAsync(string status) => _harness.PostAsync("klarna", PageStatus(status), url: CallbackUrl());

    private Task<int> SendReviewAsync(string eventName, bool hasToken = true)
    {
        var payload = JsonSerializer.Serialize(new { order_id = OrderId, event_type = eventName });
        return _harness.PostAsync(
            "klarna",
            payload,
            hasToken ? null : new Dictionary<string, string> { ["Klarna-Signature"] = GatewayWebhookHarness.HmacHex("secret", payload) },
            hasToken ? CallbackUrl() : null);
    }

    private string CallbackUrl(string? token = null)
    {
        var reference = _invoice.Id.ToString("N");
        token ??= GatewayWebhookHarness.HmacHex(Convert.ToBase64String(Encoding.UTF8.GetBytes("user:pass")), reference);
        return $"https://shop.example/umbraco/merchello/webhooks/payments/klarna?invoice={reference}&token={token}";
    }
}
