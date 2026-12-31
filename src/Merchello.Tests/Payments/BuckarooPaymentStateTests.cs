using System.Net;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Buckaroo;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// Buckaroo's pushes have a coded type (V088), no action, and often no related transactions. The mutation type tells an
/// authorization (3, "informational") from money that moved. Read 2026-12-24:
/// https://docs.buckaroo.io/docs/creditcards-requests.md, https://docs.buckaroo.io/docs/integration-status.md and
/// https://docs.buckaroo.io/docs/integration-push-messages.md
/// </summary>
[Collection("Integration Tests")]
public class BuckarooPaymentStateTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>, IAsyncLifetime
{
    private const string Authorization = "4E8BD922192746C3918BF4077CXXXXXX";

    private readonly GatewayWebhookHarness _harness = new(fixture);
    private readonly Dictionary<string, object> _transactions = [];
    private Invoice _invoice = null!;

    public async Task InitializeAsync()
    {
        await _harness.UseAsync(
            new BuckarooPaymentProvider(NullLogger<BuckarooPaymentProvider>.Instance, GatewayWebhookHarness.Currency, _harness.Http),
            new Dictionary<string, string> { ["websiteKey"] = "site", ["secretKey"] = "secret", ["captureMode"] = "manual" });
        _invoice = await _harness.CreateInvoiceAsync();
        _harness.Gateway = request => _transactions.TryGetValue(request.RequestUri!.Segments[^1], out var transaction)
            ? GatewayWebhookHarness.Json(transaction)
            : GatewayWebhookHarness.Json("{}", HttpStatusCode.ServiceUnavailable);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task AuthorizePush_IsNoCapturedPayment()
    {
        (await AuthorizeAsync()).ShouldBe(200);
        (await AuthorizeAsync()).ShouldBe(200);

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{Authorization} Authorized 100");
    }

    [Fact]
    public async Task PayPush_IsAPayment()
    {
        (await PushAsync("PAY1", "V089", 2, debit: 100)).ShouldBe(200);

        (await _harness.DescribeAsync(_invoice)).ShouldBe("PAY1 Captured 100");
    }

    [Theory]
    [InlineData("I801", true)]
    [InlineData("I806", true)]
    [InlineData("I801", false)]
    public async Task CancelAuthorizePush_VoidsTheAuthorization(string type, bool hasRelation)
    {
        await AuthorizeAsync();
        _transactions[Authorization] = Transaction(Authorization, "V088", 3, 190, 100, null, [("cancel_authorize", "CANCEL1")]);
        _transactions["CANCEL1"] = Transaction("CANCEL1", type, 3, 190, null, 100, []);

        (await PushAsync("CANCEL1", type, 3, credit: 100, relation: hasRelation ? "cancel_authorize" : null)).ShouldBe(200);

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{Authorization} Voided 100");
    }

    [Fact]
    public async Task CancelAuthorizePush_BeforeTheAuthorization_LeavesNothingOpen()
    {
        (await PushAsync("CANCEL1", "I801", 3, credit: 100, relation: "cancel_authorize")).ShouldBe(200);

        (await AuthorizeAsync()).ShouldBe(200);

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{Authorization} Voided 100");
    }

    [Theory]
    [InlineData("C805", 1, "capture")]
    [InlineData("V201", 2, null)]
    public async Task CapturePush_CapturesTheAuthorization(string type, int mutation, string? relation)
    {
        await AuthorizeAsync();
        Answer(("CAP1", 100, 190));

        (await PushAsync("CAP1", type, mutation, debit: 100, relation: relation)).ShouldBe(200);
        (await PushAsync("CAP1", type, mutation, debit: 100, relation: relation)).ShouldBe(200);
        (await AuthorizeAsync()).ShouldBe(200);

        (await _harness.DescribeAsync(_invoice)).ShouldBe("CAP1 Captured 100");
    }

    /// <summary>
    /// The pushes of the authorization and its capture came in at the same moment. Neither found the other one on record, so
    /// both were recorded. This is what each of them does after that.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AuthorizationAndCaptureAtTheSameMoment_LeaveNothingOpen(bool isAuthorizationLast)
    {
        await _harness.RecordAsync(_invoice, "buckaroo", "CAP1");
        await _harness.RecordAsync(_invoice, "buckaroo", Authorization, PaymentCaptureStatus.Authorized);
        Answer(("CAP1", 100, 190));

        (await (isAuthorizationLast ? AuthorizeAsync() : PushAsync("CAP1", "V201", 2, debit: 100))).ShouldBe(200);

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{Authorization} Voided 100, CAP1 Captured 100");
    }

    [Theory]
    [InlineData("CAP1", "CAP2")]
    [InlineData("CAP2", "CAP1")]
    public async Task TwoCapturesInThePlaza_AreTwoPayments(string first, string second)
    {
        await AuthorizeAsync();
        Answer(("CAP1", 40, 190), ("CAP2", 60, 190));

        await PushAsync(first, "V201", 2, debit: first == "CAP1" ? 40 : 60);
        await PushAsync(second, "V201", 2, debit: second == "CAP1" ? 40 : 60);
        await PushAsync(first, "V201", 2, debit: first == "CAP1" ? 40 : 60);

        (await _harness.DescribeAsync(_invoice)).ShouldBe("CAP1 Captured 40, CAP2 Captured 60");
    }

    [Fact]
    public async Task CapturePush_ThatCannotBeMatchedNow_IsSentAgain()
    {
        await AuthorizeAsync();

        (await PushAsync("CAP1", "V201", 2, debit: 100)).ShouldBe(500);

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{Authorization} Authorized 100");
    }

    [Theory]
    [InlineData(490, null)]
    [InlineData(690, "capture")]
    [InlineData(890, "capture")]
    [InlineData(891, null)]
    public async Task RefusedCapture_LeavesTheAuthorization(int status, string? relation)
    {
        await AuthorizeAsync();
        Answer(("CAP1", 100, status));

        (await PushAsync("CAP1", "V201", 2, debit: 100, status: status, relation: relation)).ShouldBe(200);

        (await _harness.DescribeAsync(_invoice)).ShouldBe($"{Authorization} Authorized 100");
    }

    /// <summary>190 is final, the refusals are so "in most cases". A push can also be repeated hours later.</summary>
    [Theory]
    [InlineData(490)]
    [InlineData(492)]
    [InlineData(690)]
    [InlineData(890)]
    [InlineData(891)]
    public async Task LateRefusal_LeavesThePaidTransaction(int status)
    {
        await PushAsync("PAY1", "V089", 2, debit: 100);
        (await PushAsync("PAY1", "V089", 2, debit: 100, status: status)).ShouldBe(500);
        _transactions["PAY1"] = Transaction("PAY1", "V089", 2, 190, 100, null, []);

        (await PushAsync("PAY1", "V089", 2, debit: 100, status: status)).ShouldBe(200);

        (await _harness.DescribeAsync(_invoice)).ShouldBe("PAY1 Captured 100");
    }

    /// <summary>A direct debit can still be refused after it was accepted.</summary>
    [Fact]
    public async Task Refusal_ThatBuckarooConfirms_EndsThePayment()
    {
        await PushAsync("PAY1", "C008", 1, debit: 100);
        _transactions["PAY1"] = Transaction("PAY1", "C008", 1, 690, 100, null, []);

        (await PushAsync("PAY1", "C008", 1, debit: 100, status: 690)).ShouldBe(200);

        (await _harness.DescribeAsync(_invoice)).ShouldBe("PAY1 Voided 100");
    }

    [Fact]
    public async Task PaymentThatSucceedsAfterItFailed_IsRecorded()
    {
        (await PushAsync("PAY1", "V089", 2, debit: 100, status: 490)).ShouldBe(200);
        (await _harness.DescribeAsync(_invoice)).ShouldBeEmpty();

        await PushAsync("PAY1", "V089", 2, debit: 100);

        (await _harness.DescribeAsync(_invoice)).ShouldBe("PAY1 Captured 100");
    }

    [Theory]
    [InlineData(790)]
    [InlineData(791)]
    [InlineData(792)]
    [InlineData(793)]
    [InlineData(794)]
    public async Task PendingPush_IsNoPayment(int status)
    {
        (await PushAsync("PAY1", "V089", 2, debit: 100, status: status)).ShouldBe(200);

        (await _harness.DescribeAsync(_invoice)).ShouldBeEmpty();
    }

    [Fact]
    public async Task RefundInThePlaza_IsRecordedOnce()
    {
        await PushAsync("PAY1", "V089", 2, debit: 100);

        await PushAsync("REF1", "V197", 2, credit: 30, relation: "refund", relatedKey: "PAY1");
        await PushAsync("REF1", "V197", 2, credit: 30, relation: "refund", relatedKey: "PAY1");

        (await _harness.DescribeAsync(_invoice)).ShouldBe("PAY1 Captured 100, REF1 PartialRefund -30");
    }

    [Theory]
    [InlineData(0, 200)]
    [InlineData(-18 * 60, 200)] // The last of the 11 attempts
    [InlineData(-30 * 60, 400)]
    [InlineData(10, 400)]
    public async Task PushThatIsSentAgainHoursLater_IsStillAccepted(int minutes, int expected)
    {
        (await PushAsync("PAY1", "V089", 2, debit: 100, signedAt: DateTimeOffset.UtcNow.AddMinutes(minutes))).ShouldBe(expected);

        (await _harness.DescribeAsync(_invoice)).ShouldBe(expected == 200 ? "PAY1 Captured 100" : "");
    }

    /// <summary>The status of the authorization, with its captures as related transactions.</summary>
    private void Answer(params (string Key, int Amount, int Status)[] captures)
    {
        _transactions[Authorization] = Transaction(Authorization, "V088", 3, 190, 100, null, [.. captures.Select(c => ("capture", c.Key))]);
        foreach (var (key, amount, status) in captures)
        {
            _transactions[key] = Transaction(key, "V201", 2, status, amount, null, []);
        }
    }

    private Task<int> AuthorizeAsync() => PushAsync(Authorization, "V088", 3, debit: 100);

    private Task<int> PushAsync(
        string key,
        string type,
        int mutation,
        int? debit = null,
        int? credit = null,
        int status = 190,
        string? relation = null,
        string relatedKey = Authorization,
        DateTimeOffset? signedAt = null)
    {
        const string url = "shop.example/umbraco/merchello/webhooks/payments/buckaroo";
        var payload = JsonSerializer.Serialize(new
        {
            Transaction = Transaction(key, type, mutation, status, debit, credit, relation is null ? [] : [(relation, relatedKey)])
        });
        var timestamp = (signedAt ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds().ToString();
        var signature = BuckarooPaymentProvider.ComputePushHmacSignature("site", "secret", "POST", url, timestamp, "nonce", payload);
        return _harness.PostAsync(
            "buckaroo",
            payload,
            new Dictionary<string, string> { ["Authorization"] = $"hmac site:{signature}:nonce:{timestamp}" },
            $"https://{url}");
    }

    private Dictionary<string, object?> Transaction(
        string key,
        string type,
        int mutation,
        int status,
        int? debit,
        int? credit,
        (string Type, string Key)[] related)
    {
        var transaction = new Dictionary<string, object?>
        {
            ["Key"] = key,
            ["Invoice"] = _invoice.Id.ToString("N"),
            ["ServiceCode"] = "mastercard",
            ["Status"] = new
            {
                Code = new { Code = status, Description = status == 190 ? "Success" : "Not successful" },
                SubCode = new { Code = "S001", Description = "Transaction successfully processed" },
                DateTime = "2026-12-24T10:00:00"
            },
            ["IsTest"] = true,
            ["Order"] = null,
            ["Currency"] = "GBP",
            ["TransactionType"] = type,
            ["Services"] = new[] { new { Name = "mastercard", Action = (string?)null, Parameters = Array.Empty<object>() } },
            ["CustomParameters"] = null,
            ["AdditionalParameters"] = null,
            ["MutationType"] = mutation,
            ["RelatedTransactions"] = related.Length == 0 ? null : related.Select(r => new { RelationType = r.Type, RelatedTransactionKey = r.Key }),
            ["IsCancelable"] = false,
            ["PaymentKey"] = "E9A0F6E1A5"
        };
        transaction[credit is null ? "AmountDebit" : "AmountCredit"] = (decimal)(credit ?? debit ?? 0);
        return transaction;
    }
}
