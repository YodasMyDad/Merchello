using System.Net;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Providers.Quickpay;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// A Quickpay callback is the payment as it is after a change, with every operation so far. The last operation can fail
/// while the payment stands. Read 2026-12-24:
/// https://learn.quickpay.net/tech-talk/api/callback/ and https://learn.quickpay.net/tech-talk/appendixes/errors/
/// </summary>
[Collection("Integration Tests")]
public class QuickpayPaymentStateTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>, IAsyncLifetime
{
    private const string Approved = "20000";
    private const string Pending = "";

    private readonly GatewayWebhookHarness _harness = new(fixture);
    private Invoice _invoice = null!;

    public async Task InitializeAsync()
    {
        await _harness.UseAsync(
            new QuickpayPaymentProvider(NullLogger<QuickpayPaymentProvider>.Instance, GatewayWebhookHarness.Currency, _harness.Http),
            new Dictionary<string, string> { ["apiKey"] = "key", ["privateKey"] = "private" });
        _invoice = await _harness.CreateInvoiceAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData("40000")] // Rejected by acquirer
    [InlineData("40003")] // Operation aborted
    [InlineData("50000")] // Gateway error
    [InlineData("50300")] // Communications error
    public async Task FailedSecondCapture_LeavesTheFirstOne(string code)
    {
        await SendAsync(("authorize", 100, Approved), ("capture", 100, Approved));
        await SendAsync(("authorize", 100, Approved), ("capture", 100, Approved), ("capture", 100, code));

        (await _harness.DescribeAsync(_invoice)).ShouldBe("9001 Captured 100");
    }

    [Theory]
    [InlineData("40000")]
    [InlineData("50300")]
    public async Task FailedCapture_LeavesTheAuthorization(string code)
    {
        await SendAsync(("authorize", 100, Approved));
        await SendAsync(("authorize", 100, Approved), ("capture", 100, code));

        (await _harness.DescribeAsync(_invoice)).ShouldBe("9001 Authorized 100");
    }

    [Fact]
    public async Task FailedCapture_StillRecordsWhatWasMissed()
    {
        await SendAsync(("authorize", 100, Approved), ("capture", 40, Approved), ("capture", 60, "40000"));

        (await _harness.DescribeAsync(_invoice)).ShouldBe("9001 Captured 40");
    }

    /// <summary>40002 is "Authorization expired".</summary>
    [Fact]
    public async Task ExpiredAuthorization_IsVoided()
    {
        await SendAsync(("authorize", 100, Approved));
        await SendAsync(("authorize", 100, Approved), ("capture", 100, "40002"));

        (await _harness.DescribeAsync(_invoice)).ShouldBe("9001 Voided 100");
    }

    [Theory]
    [InlineData(new[] { 1, 2 })]
    [InlineData(new[] { 2, 1 })]
    [InlineData(new[] { 1, 1, 2, 2, 1 })]
    public async Task TwoCapturesInTheManager_AreAddedUp(int[] captures)
    {
        await SendAsync(("authorize", 100, Approved));
        foreach (var count in captures)
        {
            await SendAsync([("authorize", 100, Approved), .. new[] { ("capture", 40, Approved), ("capture", 60, Approved) }.Take(count)]);
        }

        (await _harness.DescribeAsync(_invoice)).ShouldBe("9001 Captured 100");
    }

    [Fact]
    public async Task Cancellation_VoidsTheAuthorization_ButNotWhatWasCaptured()
    {
        await SendAsync(("authorize", 100, Approved));
        await SendAsync(("authorize", 100, Approved), ("cancel", 100, Approved));
        (await _harness.DescribeAsync(_invoice)).ShouldBe("9001 Voided 100");

        _invoice = await _harness.CreateInvoiceAsync();
        await SendAsync(9002, ("authorize", 100, Approved));
        await SendAsync(9002, ("authorize", 100, Approved), ("capture", 40, Approved), ("cancel", 60, Approved));
        (await _harness.DescribeAsync(_invoice)).ShouldBe("9002 Captured 40");
    }

    [Fact]
    public async Task RejectedCard_IsNoPayment_AndALaterApprovalIs()
    {
        await SendAsync(("authorize", 100, "40000"));
        (await _harness.DescribeAsync(_invoice)).ShouldBeEmpty();

        await SendAsync(("authorize", 100, "40000"), ("authorize", 100, Approved));
        (await _harness.DescribeAsync(_invoice)).ShouldBe("9001 Authorized 100");
    }

    [Fact]
    public async Task Refund_IsRecordedOnce_AndAFailedOneNever()
    {
        await SendAsync(("authorize", 100, Approved), ("capture", 100, Approved));
        await SendAsync(("authorize", 100, Approved), ("capture", 100, Approved), ("refund", 30, "40000"));
        await SendAsync(("authorize", 100, Approved), ("capture", 100, Approved), ("refund", 30, "40000"), ("refund", 30, Approved));
        await SendAsync(("authorize", 100, Approved), ("capture", 100, Approved), ("refund", 30, "40000"), ("refund", 30, Approved));

        (await _harness.DescribeAsync(_invoice)).ShouldBe("9001 Captured 100, 9001:4 PartialRefund -30");
    }

    /// <summary>
    /// Quickpay accepted the refund as pending, so it is on record. 40000 is a refusal. After 50000 and 50300, an error at the
    /// gateway or on the line to the acquirer, nobody knows whether the money went.
    /// </summary>
    [Theory]
    [InlineData("40000", 100, 0)]
    [InlineData("50000", 70, 1)]
    [InlineData("50300", 70, 1)]
    public async Task PendingRefund_ThatIsNotApproved_IsUndoneOrAskedToStaff(string code, int expected, int questions)
    {
        await SendAsync(("authorize", 100, Approved), ("capture", 100, Approved));
        var payment = (await _harness.LoadAsync(_invoice)).Payments!.Single();
        _harness.Gateway = _ => GatewayWebhookHarness.Json(
            JsonSerializer.Deserialize<object>(CreatePayload(9001, ("authorize", 100, Approved), ("capture", 100, Approved), ("refund", 30, Pending)))!,
            HttpStatusCode.Accepted);
        (await RefundAsync(payment)).Success.ShouldBeTrue();

        await SendAsync(("authorize", 100, Approved), ("capture", 100, Approved), ("refund", 30, code));
        await SendAsync(("authorize", 100, Approved), ("capture", 100, Approved), ("refund", 30, code));

        var after = await _harness.LoadAsync(_invoice);
        after.Payments!.Where(p => p.PaymentSuccess).Sum(p => p.Amount).ShouldBe(expected);
        after.Notes.Count(n => n.Description!.Contains("9001:3")).ShouldBe(1);
        (await GetQuestionsAsync(payment)).ShouldBe(questions);
    }

    /// <summary>Quickpay sends the callback of a refund that it refused at once as well. The next refund is another one.</summary>
    [Fact]
    public async Task CallbackOfARefusedRefund_SaysNothingAboutTheNextOne()
    {
        await SendAsync(("authorize", 100, Approved), ("capture", 100, Approved));
        var payment = (await _harness.LoadAsync(_invoice)).Payments!.Single();
        _harness.Gateway = _ => GatewayWebhookHarness.Json(
            JsonSerializer.Deserialize<object>(CreatePayload(9001, ("authorize", 100, Approved), ("capture", 100, Approved), ("refund", 30, "40000")))!);
        (await RefundAsync(payment)).IsOutcomeUnknown.ShouldBeFalse();
        _harness.Gateway = request => request.Method == HttpMethod.Get
            ? GatewayWebhookHarness.Json(JsonSerializer.Deserialize<object>(CreatePayload(9001, ("authorize", 100, Approved), ("capture", 100, Approved)))!)
            : throw new TaskCanceledException("No answer in time.");
        (await RefundAsync(payment)).IsOutcomeUnknown.ShouldBeTrue();
        var notes = (await _harness.LoadAsync(_invoice)).Notes.Count;

        await SendAsync(("authorize", 100, Approved), ("capture", 100, Approved), ("refund", 30, "40000"));

        (await GetQuestionsAsync(payment)).ShouldBe(1);
        (await _harness.LoadAsync(_invoice)).Notes.Count.ShouldBe(notes);

        await SendAsync(("authorize", 100, Approved), ("capture", 100, Approved), ("refund", 30, "40000"), ("refund", 30, "40000"));

        (await GetQuestionsAsync(payment)).ShouldBe(0);
    }

    /// <summary>The same text as the sample in the documentation, with our IDs.</summary>
    [Fact]
    public async Task DocumentedCallback_IsAnAuthorization()
    {
        var payload = $$"""
            {"id":9001,"order_id":"R1","accepted":true,"type":"Payment","text_on_statement":null,"branding_id":null,
            "variables":{"invoice_id":"{{_invoice.Id}}"},"currency":"GBP","state":"new",
            "metadata":{"type":"card","brand":"quickpay-test-card","last4":"0008"},"link":null,"shipping_address":null,"invoice_address":null,"basket":[],"shipping":null,
            "operations":[{"id":1,"type":"authorize","amount":10000,"pending":false,"qp_status_code":"20000","qp_status_msg":"Approved","aq_status_code":"20000","aq_status_msg":"Approved","data":{},"callback_url":"https://shop.example/hook","callback_success":null,"callback_response_code":null,"callback_duration":null,"acquirer":"clearhaus","callback_at":null,"created_at":"2015-03-05T10:06:18+00:00"}],
            "test_mode":true,"acquirer":"clearhaus","facilitator":null,"created_at":"2015-03-05T10:06:18Z","balance":0,"retented_at":null}
            """;

        (await PostAsync(payload)).ShouldBe(200);

        (await _harness.DescribeAsync(_invoice)).ShouldBe("9001 Authorized 100");
    }

    /// <summary>Quickpay sends a callback up to 24 times, so an old one can arrive after a later attempt was paid.</summary>
    [Theory]
    [InlineData(true, 200)]
    [InlineData(false, 500)]
    public async Task OldDecline_LeavesAPaymentThatWasPaidSince(bool isLookupAnswered, int expected)
    {
        await SendAsync(("authorize", 100, Approved), ("capture", 100, Approved));
        _harness.Gateway = _ => isLookupAnswered
            ? GatewayWebhookHarness.Json(CreatePayload(9001, ("authorize", 100, Approved), ("capture", 100, Approved)))
            : GatewayWebhookHarness.Json("{}", HttpStatusCode.ServiceUnavailable);

        (await PostAsync(CreatePayload(9001, ("authorize", 100, "40000")))).ShouldBe(expected);

        (await _harness.DescribeAsync(_invoice)).ShouldBe("9001 Captured 100");
    }

    private Task SendAsync(params (string Type, int Amount, string Code)[] operations) => SendAsync(9001, operations);

    private async Task SendAsync(long id, params (string Type, int Amount, string Code)[] operations) =>
        (await PostAsync(CreatePayload(id, operations))).ShouldBe(200);

    private async Task<PaymentRefundResult> RefundAsync(Payment payment)
    {
        var result = await _harness.Payments.ProcessRefundAsync(new ProcessRefundParameters { PaymentId = payment.Id, Amount = 30m, Reason = "Damaged" });
        fixture.DbContext.ChangeTracker.Clear();
        return result.ShouldBeAssignableTo<PaymentRefundResult>()!;
    }

    private async Task<int> GetQuestionsAsync(Payment payment) =>
        (await _harness.Payments.PreviewRefundAsync(new PreviewRefundParameters { PaymentId = payment.Id })).ResultObject!.UnconfirmedRefunds.Count;

    private string CreatePayload(long id, params (string Type, int Amount, string Code)[] operations) =>
        JsonSerializer.Serialize(new
        {
            id,
            order_id = "R1",
            accepted = operations.Any(o => o is { Type: "authorize", Code: Approved }),
            type = "Payment",
            variables = new Dictionary<string, string> { ["invoice_id"] = _invoice.Id.ToString() },
            currency = "GBP",
            state = "processed",
            operations = operations.Select((o, index) => new
            {
                id = index + 1,
                type = o.Type,
                amount = o.Amount * 100,
                pending = o.Code == Pending,
                qp_status_code = o.Code,
                qp_status_msg = o.Code == Approved ? "Approved" : "Not approved"
            }),
            test_mode = true
        });

    private Task<int> PostAsync(string payload) => _harness.PostAsync(
        "quickpay",
        payload,
        new Dictionary<string, string> { ["QuickPay-Checksum-Sha256"] = GatewayWebhookHarness.HmacHex("private", payload) });
}
