using System.Net;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Revolut;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// One Revolut order can have several payment attempts, events are not sent in order, and refunds and chargebacks are
/// orders too. The state of the order decides. Read 2026-12-24, version 2024-09-01 of
/// https://github.com/revolut-engineering/revolut-openapi (states of an order, order types, webhook events).
/// </summary>
[Collection("Integration Tests")]
public class RevolutPaymentStateTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>, IAsyncLifetime
{
    private const string OrderId = "6516e61c-d279-a454-a837-bc52ce55ed49";

    private readonly GatewayWebhookHarness _harness = new(fixture);
    private Invoice _invoice = null!;

    public async Task InitializeAsync()
    {
        await _harness.UseAsync(
            new RevolutPaymentProvider(NullLogger<RevolutPaymentProvider>.Instance, GatewayWebhookHarness.Currency, _harness.Http),
            new Dictionary<string, string> { ["secretKey"] = "sk", ["webhookSigningSecret"] = "wsk" });
        _invoice = await _harness.CreateInvoiceAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData("completed", "ORDER_PAYMENT_DECLINED")]
    [InlineData("completed", "ORDER_PAYMENT_FAILED")]
    [InlineData("completed", "ORDER_FAILED")]
    [InlineData("completed", "ORDER_CANCELLED")]
    public async Task LateDeclineOfAnEarlierAttempt_LeavesThePaidOrder(string state, string eventName)
    {
        Answer(state);
        await SendAsync("ORDER_COMPLETED");
        (await SendAsync(eventName)).ShouldBe(200);

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{OrderId} Captured 100");
    }

    [Theory]
    [InlineData("ORDER_PAYMENT_DECLINED")]
    [InlineData("ORDER_PAYMENT_FAILED")]
    public async Task LateDeclineOfAnEarlierAttempt_LeavesTheAuthorizedOrder(string eventName)
    {
        Answer("authorised");
        await SendAsync("ORDER_AUTHORISED");
        (await SendAsync(eventName)).ShouldBe(200);

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{OrderId} Authorized 100");
        (await _harness.LoadAsync(_invoice)).ExtendedData.Keys.ShouldNotContain("LastPaymentFailure");
    }

    /// <summary>"An uncaptured order is voided": it becomes cancelled when staff do it, and failed when its time is over.</summary>
    [Theory]
    [InlineData("cancelled", "ORDER_CANCELLED")]
    [InlineData("failed", "ORDER_FAILED")]
    public async Task EndOfAnAuthorizedOrder_VoidsIt(string state, string eventName)
    {
        Answer("authorised");
        await SendAsync("ORDER_AUTHORISED");

        Answer(state);
        (await SendAsync(eventName)).ShouldBe(200);

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{OrderId} Voided 100");
    }

    /// <summary>The settled amount is after Revolut's fee, so it is not what the shopper paid.</summary>
    [Fact]
    public async Task CapturedOrder_IsTheAmountOfTheOrder_InAnyOrder()
    {
        Answer("authorised");
        await SendAsync("ORDER_AUTHORISED");

        Answer("completed");
        await SendAsync("ORDER_COMPLETED");
        await SendAsync("ORDER_AUTHORISED");
        await SendAsync("ORDER_COMPLETED");

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{OrderId} Captured 100");
    }

    /// <summary>
    /// "On Web UI, only capturing full amount is possible", so a smaller capture is ours. The order does not say how much it was.
    /// </summary>
    [Fact]
    public async Task PartialCaptureByStaff_IsNotRaisedByItsEvent()
    {
        await _harness.RecordAsync(_invoice, "revolut", OrderId, amount: 40m);
        Answer("completed");

        (await SendAsync("ORDER_COMPLETED")).ShouldBe(200);

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{OrderId} Captured 40");
    }

    /// <summary>
    /// The order does not say how much was captured, and its amount is that of the whole order. An order can be captured
    /// once, so it was the amount that staff asked for.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PartialCaptureWithALostAnswer_IsTheAmountThatWasAskedFor(bool isEventFirst)
    {
        var isCaptured = false;
        var isLookUpDown = isEventFirst;
        _harness.Gateway = request =>
        {
            isCaptured |= request.Method != HttpMethod.Get;
            return request.Method == HttpMethod.Get && !(isLookUpDown && isCaptured)
                ? Order(isCaptured ? "completed" : "authorised", "payment")
                : GatewayWebhookHarness.Json("{}", HttpStatusCode.GatewayTimeout);
        };
        var payment = await _harness.RecordAsync(_invoice, "revolut", OrderId, PaymentCaptureStatus.Authorized);
        await _harness.Payments.CapturePaymentAsync(new CapturePaymentParameters { PaymentId = payment.Id, Amount = 40m });
        isLookUpDown = false;
        if (!isEventFirst)
        {
            (await _harness.DescribeAsync(_invoice)).ShouldBe($"{OrderId} Captured 40", "the order says that it was captured");
        }

        (await SendAsync("ORDER_COMPLETED")).ShouldBe(200);

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{OrderId} Captured 40");
        _harness.Calls.Count(c => c.StartsWith("POST")).ShouldBe(1);
    }

    /// <summary>Events can arrive in the wrong order. Revolut repeats one that gets an error, but the order stays cancelled.</summary>
    [Theory]
    [InlineData("cancelled", "ORDER_CANCELLED")]
    [InlineData("failed", "ORDER_FAILED")]
    public async Task AuthorizationThatArrivesAfterItsEnd_IsNotOpen(string state, string eventName)
    {
        Answer(state);
        await SendAsync(eventName);

        (await SendAsync("ORDER_AUTHORISED")).ShouldBe(200);
        (await SendAsync("ORDER_AUTHORISED")).ShouldBe(200);

        (await _harness.DescribeAsync(_invoice)).ShouldNotContain("Authorized");
    }

    /// <summary>Order types besides "payment": payment_request, refund, chargeback, chargeback_reversal, credit_reimbursement.</summary>
    [Theory]
    [InlineData("chargeback")]
    [InlineData("chargeback_reversal")]
    [InlineData("credit_reimbursement")]
    public async Task OrderThatIsNoPayment_IsNotRecordedAsOne(string type)
    {
        Answer("completed", type: type);

        (await SendAsync("ORDER_COMPLETED")).ShouldBe(200);

        (await _harness.DescribeAsync(_invoice)).ShouldBeEmpty();
    }

    [Fact]
    public async Task PaymentRequest_IsAPayment()
    {
        Answer("completed", type: "payment_request");

        await SendAsync("ORDER_COMPLETED");

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{OrderId} Captured 100");
    }

    [Fact]
    public async Task RefundBeforeThePayment_IsSentAgain()
    {
        _harness.Gateway = request => request.RequestUri!.AbsolutePath.EndsWith("refund-1")
            ? GatewayWebhookHarness.Json(new { id = "refund-1", type = "refund", state = "completed", amount = 3000, currency = "GBP", related_order_id = OrderId })
            : Order("completed", "payment");

        (await SendAsync("ORDER_COMPLETED", "refund-1")).ShouldBe(500);
        await SendAsync("ORDER_COMPLETED");
        (await SendAsync("ORDER_COMPLETED", "refund-1")).ShouldBe(200);
        (await SendAsync("ORDER_COMPLETED", "refund-1")).ShouldBe(200);

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{OrderId} Captured 100, refund-1 PartialRefund -30");
    }

    [Theory]
    [InlineData("ORDER_COMPLETED")]
    [InlineData("ORDER_PAYMENT_DECLINED")]
    public async Task FailedLookup_AsksForTheEventAgain(string eventName)
    {
        await _harness.RecordAsync(_invoice, "revolut", OrderId);
        _harness.Gateway = _ => GatewayWebhookHarness.Json("{}", HttpStatusCode.BadGateway);

        (await SendAsync(eventName)).ShouldBe(500);

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{OrderId} Captured 100");
    }

    private void Answer(string state, string type = "payment") => _harness.Gateway = _ => Order(state, type);

    private HttpResponseMessage Order(string state, string type) => GatewayWebhookHarness.Json(new
    {
        id = OrderId,
        token = "b47a0cf4-7a83-4bb4-b2a1-0a7e8d4c8a5e",
        type,
        state,
        created_at = "2023-09-29T14:58:36.079398Z",
        updated_at = "2023-09-29T15:07:09.119146Z",
        amount = 10000,
        currency = "GBP",
        outstanding_amount = 0,
        capture_mode = "manual",
        merchant_order_data = new { reference = _invoice.Id.ToString() },
        payments = new[]
        {
            new
            {
                id = "65b7a1f6-0b5c-a5b2-9a0c-4f1a4f6a7d11",
                state = state == "completed" ? "captured" : state == "authorised" ? "authorised" : "failed",
                amount = 10000,
                currency = "GBP",
                settled_amount = 9850,
                settled_currency = "GBP",
                fees = new[] { new { type = "acquiring", amount = 150, currency = "GBP" } }
            }
        }
    });

    private Task<int> SendAsync(string eventName, string orderId = OrderId)
    {
        var payload = JsonSerializer.Serialize(new { @event = eventName, order_id = orderId, merchant_order_ext_ref = orderId == OrderId ? _invoice.Id.ToString() : null });
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        return _harness.PostAsync("revolut", payload, new Dictionary<string, string>
        {
            ["Revolut-Request-Timestamp"] = timestamp,
            ["Revolut-Signature"] = "v1=" + GatewayWebhookHarness.HmacHex("wsk", $"v1.{timestamp}.{payload}")
        });
    }
}
