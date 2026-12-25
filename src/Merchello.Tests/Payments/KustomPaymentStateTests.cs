using System.Net;
using System.Text;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Kustom;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// Kustom's push only names the order, in the URL, and is repeated until the order is acknowledged. Its portal webhooks
/// only carry IDs. Read 2026-12-24: https://docs.kustom.co/checkout/integrate/confirmation-and-push.md,
/// https://docs.kustom.co/checkout/callbacks.md, https://docs.kustom.co/basics/conventions/webhooks.md and
/// https://docs.kustom.co/basics/order-lifecycle.md
/// </summary>
[Collection("Integration Tests")]
public class KustomPaymentStateTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>, IAsyncLifetime
{
    private const string OrderId = "0a7c1b1e-93d5-5c25-9b1a-6f2f5c0f8b11";
    private const string Acknowledge = $"POST /ordermanagement/v1/orders/{OrderId}/acknowledge";
    private static readonly string Secret = "whsec_" + Convert.ToBase64String("0123456789abcdef0123456789abcdef"u8);

    private readonly GatewayWebhookHarness _harness = new(fixture);
    private Invoice _invoice = null!;
    private int _events;

    public async Task InitializeAsync()
    {
        await _harness.UseAsync(
            new KustomPaymentProvider(NullLogger<KustomPaymentProvider>.Instance, GatewayWebhookHarness.Currency, _harness.Http),
            new Dictionary<string, string> { ["username"] = "user", ["password"] = "pass", ["webhookSecret"] = Secret });
        _invoice = await _harness.CreateInvoiceAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>The documentation does not say what the body of a push is, only that the order is not in it.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("order=1&status=done")]
    public async Task Push_IsWhatTheOrderSays_WhateverTheBody(string body)
    {
        Answer("AUTHORIZED");

        (await PushAsync(body)).ShouldBe(200);

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{OrderId} Authorized 100");
    }

    [Fact]
    public async Task Push_WithoutItsToken_IsRefused()
    {
        Answer("CAPTURED", 100);

        (await _harness.PostAsync("kustom", "", url: PushUrl("wrong"))).ShouldBe(400);
        (await _harness.PostAsync("kustom", "")).ShouldBe(400);

        (await _harness.DescribeAsync(_invoice)).ShouldBeEmpty();
        _harness.Calls.ShouldNotContain(Acknowledge);
    }

    /// <summary>An acknowledged order is never pushed again, so it must be on record by then.</summary>
    [Fact]
    public async Task Order_IsAcknowledged_OnlyAfterItIsRecorded()
    {
        Answer("AUTHORIZED", currency: "SEK"); // Cannot be recorded on this invoice
        (await PushAsync()).ShouldBe(500);
        _harness.Calls.ShouldNotContain(Acknowledge);

        Answer("AUTHORIZED");
        (await PushAsync()).ShouldBe(200);

        _harness.Calls.Count(c => c == Acknowledge).ShouldBe(1);
    }

    /// <summary>Kustom keeps pushing when the acknowledgement got lost, also when the event is known to us.</summary>
    [Fact]
    public async Task RepeatedPush_AcknowledgesAgain()
    {
        Answer("AUTHORIZED");
        await PushAsync();
        _harness.Security
            .Setup(s => s.TryMarkAsProcessingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        _harness.Security
            .Setup(s => s.HasBeenProcessedAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        (await PushAsync()).ShouldBe(200);

        _harness.Calls.Count(c => c == Acknowledge).ShouldBe(2);
        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{OrderId} Authorized 100");
    }

    [Fact]
    public async Task RepeatedPush_WhileTheFirstOneRuns_DoesNotAcknowledge()
    {
        Answer("AUTHORIZED");
        _harness.Security
            .Setup(s => s.TryMarkAsProcessingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        await PushAsync();

        _harness.Calls.ShouldNotContain(Acknowledge);
    }

    /// <summary>Checkouts that were opened before the upgrade have a push URL without the invoice.</summary>
    [Fact]
    public async Task Push_ToAUrlOfAnOlderVersion_IsAccepted()
    {
        Answer("AUTHORIZED");
        var token = GatewayWebhookHarness.HmacHex(Secret, _invoice.Id.ToString("N"));
        var url = $"https://shop.example/umbraco/merchello/webhooks/payments/kustom?kustom_order_id={OrderId}&token=";

        (await _harness.PostAsync("kustom", "", url: url + "0" + token[1..] + "0")).ShouldBe(400);
        (await _harness.PostAsync("kustom", "", url: url + token)).ShouldBe(200);

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{OrderId} Authorized 100");
    }

    [Fact]
    public async Task CapturesInThePortal_AreAddedUp()
    {
        Answer("AUTHORIZED");
        await PushAsync();
        Answer("PART_CAPTURED", 40);
        (await SendPortalEventAsync("capture.created")).ShouldBe(200);
        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{OrderId} Captured 40");

        Answer("CAPTURED", 100);
        await SendPortalEventAsync("capture.created");
        await SendPortalEventAsync("order.created");

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{OrderId} Captured 100");
    }

    /// <summary>"CLOSED: nothing is left to capture or refund."</summary>
    [Theory]
    [InlineData(100, "Captured 100")]
    [InlineData(40, "Captured 40")]
    [InlineData(0, "Voided 100")]
    public async Task ClosedOrder_IsWhatWasCaptured(int captured, string expected)
    {
        Answer("AUTHORIZED");
        await PushAsync();

        Answer("CLOSED", captured);
        (await SendPortalEventAsync("capture.created")).ShouldBe(200);

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{OrderId} {expected}");
    }

    [Theory]
    [InlineData("CANCELLED")]
    [InlineData("EXPIRED")]
    public async Task EndedOrder_IsVoided(string status)
    {
        Answer("AUTHORIZED");
        await PushAsync();

        Answer(status);
        (await PushAsync()).ShouldBe(200);

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{OrderId} Voided 100");
    }

    [Fact]
    public async Task RejectedReview_VoidsTheAuthorization()
    {
        Answer("AUTHORIZED");
        await PushAsync();

        Answer("AUTHORIZED", fraudStatus: "REJECTED");
        await PushAsync();

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{OrderId} Voided 100");
    }

    [Fact]
    public async Task FailedLookup_AsksForTheEventAgain()
    {
        await _harness.RecordAsync(_invoice, "kustom", OrderId);
        _harness.Gateway = _ => GatewayWebhookHarness.Json("{}", HttpStatusCode.ServiceUnavailable);

        (await PushAsync()).ShouldBe(500);
        (await SendPortalEventAsync("capture.created")).ShouldBe(500);
        (await SendPortalEventAsync("refund.created")).ShouldBe(500);

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{OrderId} Captured 100");
    }

    /// <summary>Its payment is not on record yet, and without the order nobody knows whose refund it is.</summary>
    [Fact]
    public async Task RefundBeforeThePayment_WhileTheLookupFails_IsAskedForAgain()
    {
        _harness.Gateway = _ => GatewayWebhookHarness.Json("{}", HttpStatusCode.ServiceUnavailable);

        (await SendPortalEventAsync("refund.created")).ShouldBe(500);
    }

    /// <summary>Kustom retries for up to 3 days, and does not say that a retry is signed again.</summary>
    [Theory]
    [InlineData(0, 200)]
    [InlineData(-72, 200)]
    [InlineData(-120, 400)]
    [InlineData(1, 400)]
    public async Task PortalEvent_IsAcceptedAsLongAsKustomRetries(int hours, int expected)
    {
        Answer("CAPTURED", 100);

        (await SendPortalEventAsync("capture.created", DateTimeOffset.UtcNow.AddHours(hours))).ShouldBe(expected);

        (await _harness.DescribeAsync(_invoice)).ShouldBe(expected == 200 ? $"{OrderId} Captured 100" : "");
    }

    /// <summary>The options "pay now", "pay later" and "slice it" are gone. Orders that were opened with one are not.</summary>
    [Theory]
    [InlineData("pay-now")]
    [InlineData("pay-later")]
    [InlineData("slice-it")]
    public async Task OrderOpenedWithARemovedOption_SettlesAndCanBeRefunded(string methodAlias)
    {
        Answer("CAPTURED", 100);

        var paid = await _harness.Payments.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = _invoice.Id,
            ProviderAlias = "kustom",
            MethodAlias = methodAlias,
            SessionId = OrderId,
            PaymentMethodToken = OrderId,
            Amount = 100m,
            CurrencyCode = "GBP",
            IsConfirmation = true
        });
        (await PushAsync()).ShouldBe(200);

        paid.Success.ShouldBeTrue(paid.Messages.FirstOrDefault()?.Message);
        paid.ResultObject!.PaymentMethod.ShouldBe("Kustom Checkout");
        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{OrderId} Captured 100");

        var refunded = await _harness.Payments.ProcessRefundAsync(new ProcessRefundParameters
        {
            PaymentId = paid.ResultObject.Id,
            Amount = 40m,
            Reason = "Returned"
        });
        refunded.Success.ShouldBeTrue(refunded.Messages.FirstOrDefault()?.Message);
        _harness.Calls.ShouldContain($"POST /ordermanagement/v1/orders/{OrderId}/refunds");
    }

    private void Answer(string status, int captured = 0, string fraudStatus = "ACCEPTED", string currency = "GBP") =>
        _harness.Gateway = request => request.Method == HttpMethod.Post
            ? new HttpResponseMessage(HttpStatusCode.NoContent)
            : GatewayWebhookHarness.Json(new
            {
                order_id = OrderId,
                status,
                fraud_status = fraudStatus,
                order_amount = 10000,
                captured_amount = captured * 100,
                refunded_amount = 0,
                remaining_authorized_amount = 10000 - (captured * 100),
                purchase_currency = currency,
                merchant_reference1 = _invoice.Id.ToString("N")
            });

    private Task<int> PushAsync(string body = "") => _harness.PostAsync("kustom", body, url: PushUrl());

    private string PushUrl(string? token = null)
    {
        var reference = _invoice.Id.ToString("N");
        token ??= GatewayWebhookHarness.HmacHex(Convert.ToBase64String(Encoding.UTF8.GetBytes("user:pass")), reference);
        return $"https://shop.example/umbraco/merchello/webhooks/payments/kustom?invoice={reference}&token={token}&kustom_order_id={OrderId}";
    }

    private Task<int> SendPortalEventAsync(string type, DateTimeOffset? sent = null)
    {
        var id = $"evt_{++_events}";
        var payload = JsonSerializer.Serialize(new
        {
            id,
            merchant_id = "PN12345",
            timestamp = "2026-12-24T10:00:00Z",
            type,
            data = new Dictionary<string, string>
            {
                ["order_id"] = OrderId,
                [type.StartsWith("refund") ? "refund_id" : "capture_id"] = "4ba29b50-be7b-44f5-a492-113e6a865e22",
                ["created_at"] = "2026-12-24T10:00:00Z"
            }
        });
        var timestamp = (sent ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds().ToString();
        KustomPaymentProvider.TryComputeStandardWebhookSignature(id, timestamp, payload, Secret, out var signature).ShouldBeTrue();
        return _harness.PostAsync("kustom", payload, new Dictionary<string, string>
        {
            ["webhook-id"] = id,
            ["webhook-timestamp"] = timestamp,
            ["webhook-signature"] = $"v1,{signature}"
        });
    }
}
