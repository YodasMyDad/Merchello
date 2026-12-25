using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Providers.Quickpay;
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

    private Task SendAsync(params (string Type, int Amount, string Code)[] operations) => SendAsync(9001, operations);

    private async Task SendAsync(long id, params (string Type, int Amount, string Code)[] operations)
    {
        var payload = JsonSerializer.Serialize(new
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
                pending = false,
                qp_status_code = o.Code,
                qp_status_msg = o.Code == Approved ? "Approved" : "Not approved"
            }),
            test_mode = true
        });
        (await PostAsync(payload)).ShouldBe(200);
    }

    private Task<int> PostAsync(string payload) => _harness.PostAsync(
        "quickpay",
        payload,
        new Dictionary<string, string> { ["QuickPay-Checksum-Sha256"] = GatewayWebhookHarness.HmacHex("private", payload) });
}
