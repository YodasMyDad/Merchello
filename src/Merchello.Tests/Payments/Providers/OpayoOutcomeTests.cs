using System.Net;
using System.Text;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Opayo;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

public class OpayoOutcomeTests
{
    private const string ApprovedTransaction =
        """{"transactionId":"tx-1","transactionType":"Payment","status":"Ok","statusCode":"0000","amount":{"totalAmount":2500},"currency":"GBP"}""";

    private readonly Guid _invoiceId = Guid.NewGuid();

    [Theory]
    [InlineData(408, "{}", true)]
    [InlineData(500, "{}", true)]
    [InlineData(201, "<html>proxy</html>", true)]
    [InlineData(201, """{"transactionId":"tx-1","status":"SomethingNew"}""", true)]
    [InlineData(201, """{"transactionId":"tx-1","status":"Error","statusCode":"2015"}""", true)]
    [InlineData(201, """{"transactionId":"tx-1","status":"Error","statusCode":"2003"}""", false)]
    [InlineData(201, """{"transactionId":"tx-1","status":"NotAuthed","statusCode":"2000"}""", false)]
    [InlineData(401, "{}", false)]
    [InlineData(422, "{}", false)]
    public async Task CardPayment_WhenNotApproved_SeparatesUnknownOutcomesFromRefusals(int statusCode, string body, bool expectedTransient)
    {
        using var provider = await CreateProviderAsync((_, _) => Response(statusCode, body));

        var result = await provider.ProcessPaymentAsync(CardRequest());

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBe(expectedTransient);
    }

    [Fact]
    public async Task CardPayment_WhenRequestTimesOut_ReportsUnknownOutcome()
    {
        using var provider = await CreateProviderAsync((_, _) => throw new TaskCanceledException("The request timed out."));

        (await provider.ProcessPaymentAsync(CardRequest())).IsTransientFailure.ShouldBeTrue();
    }

    /// <summary>
    /// Opayo refuses a second transaction with the same vendorTxCode, so only that stops a retry from charging twice.
    /// </summary>
    [Theory]
    [InlineData("attempt-1", "card-2", true)] // A retry sends the same key with a newly entered card
    [InlineData("attempt-2", "card-1", false)]
    [InlineData(null, "card-1", false)]
    public async Task CardPayment_VendorTxCode_IsTheSameForEveryRetryOfOneAttempt(string? secondKey, string secondCard, bool isSame)
    {
        List<string> codes = [];
        using var provider = await CreateProviderAsync((_, body) =>
        {
            using var doc = JsonDocument.Parse(body!);
            codes.Add(doc.RootElement.GetProperty("vendorTxCode").GetString()!);
            throw new TaskCanceledException("The request timed out.");
        });

        var first = await provider.ProcessPaymentAsync(CardRequest("attempt-1", "card-1"));
        await provider.ProcessPaymentAsync(CardRequest(secondKey, secondCard));

        first.GatewayReference.ShouldBe(codes[0], "staff look the payment up in MyOpayo with it");
        codes.ShouldAllBe(code => code.Length <= 40 && code.StartsWith(_invoiceId.ToString("N"), StringComparison.Ordinal));
        (codes[0] == codes[1]).ShouldBe(isSame);
    }

    /// <summary>
    /// The transaction Opayo already has under this code may have been paid.
    /// </summary>
    [Theory]
    [InlineData(422, """{"errors":[{"description":"The VendorTxCode has been used before","property":"vendorTxCode","code":4001}]}""")]
    [InlineData(422, """{"description":"The VendorTxCode has been used before for another transaction","code":"4042"}""")]
    [InlineData(403, """{"statusCode":"4002","statusDetail":"The VendorTxCode is in use by an active transaction"}""")]
    [InlineData(201, """{"transactionId":"tx-2","status":"Invalid","statusCode":"4001"}""")]
    public async Task CardPayment_WhenTheVendorTxCodeWasUsedBefore_IsUnknownAndNotDeclined(int statusCode, string body)
    {
        using var provider = await CreateProviderAsync((_, _) => Response(statusCode, body));

        var result = await provider.ProcessPaymentAsync(CardRequest());

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBeTrue();
        result.GatewayReference.ShouldNotBeNullOrEmpty();
    }

    /// <summary>
    /// Only the lookup returns the amount and currency, so a completed check without them is still our payment.
    /// </summary>
    [Fact]
    public async Task ThreeDsChallenge_WhenOpayoReturnsNoAmountOrCurrency_CompletesWithTheAmountWeAskedFor()
    {
        using var provider = await CreateProviderAsync((req, _) => IsChallengeCompletion(req)
            ? Response(201, """{"transactionId":"tx-1","transactionType":"Payment","status":"Ok","statusCode":"0000"}""")
            : ChallengeRequired());

        var reference = await StartChallengeAsync(provider);
        var result = await provider.ProcessPaymentAsync(ChallengeRequest(_invoiceId, reference));

        result.Status.ShouldBe(PaymentResultStatus.Completed);
        result.Amount.ShouldBe(25m);
    }

    /// <summary>
    /// Checkout copies these into a dictionary that ignores case, so "creq" and "cReq" together would end in an error.
    /// </summary>
    [Fact]
    public async Task ThreeDsChallenge_HasNoTwoFieldsThatDifferOnlyInCase()
    {
        using var provider = await CreateProviderAsync((_, _) => ChallengeRequired());

        var challenge = (await provider.ProcessPaymentAsync(CardRequest())).ActionRequired!.ChallengeData!;

        challenge.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count().ShouldBe(challenge.Count);
        challenge["creq"].ShouldBe("creq");
    }

    [Theory]
    [InlineData("NotAuthed", "Your card was declined.")]
    [InlineData("Rejected", "Your card was declined.")]
    [InlineData("Invalid", "Opayo transaction status: Invalid")]
    public async Task Decline_TellsTheShopperSoInPlainWords(string status, string message)
    {
        using var provider = await CreateProviderAsync((_, _) =>
            Response(201, $$"""{"transactionId":"tx-1","status":"{{status}}","statusCode":"2000"}"""));

        var result = await provider.ProcessPaymentAsync(CardRequest());

        result.IsTransientFailure.ShouldBeFalse();
        (result.ErrorMessage, result.ErrorCode).ShouldBe((message, status));
    }

    [Fact]
    public async Task ThreeDsChallenge_WithAChangedAmount_IsRefusedWithoutCallingOpayo()
    {
        var completions = 0;
        using var provider = await CreateProviderAsync((req, _) =>
        {
            completions += IsChallengeCompletion(req) ? 1 : 0;
            return IsChallengeCompletion(req) ? Response(201, ApprovedTransaction) : ChallengeRequired();
        });
        var reference = await StartChallengeAsync(provider);

        var result = await provider.ProcessPaymentAsync(ChallengeRequest(_invoiceId, reference.Replace("|25", "|1", StringComparison.Ordinal)));

        reference.ShouldContain("|25");
        result.Success.ShouldBeFalse();
        completions.ShouldBe(0);
    }

    [Fact]
    public async Task ThreeDsChallenge_WhenTheFirstLookupFails_AsksOnceMore()
    {
        var lookups = 0;
        using var provider = await CreateProviderAsync((req, _) => IsChallengeCompletion(req)
            ? Response(500, "{}")
            : req.Method != HttpMethod.Get ? ChallengeRequired()
            : ++lookups == 1 ? Response(404, "{}") : Response(200, ApprovedTransaction));

        var reference = await StartChallengeAsync(provider);
        var result = await provider.ProcessPaymentAsync(ChallengeRequest(_invoiceId, reference));

        result.Success.ShouldBeTrue();
        lookups.ShouldBe(2);
    }

    [Theory]
    [InlineData(500, true)]
    [InlineData(422, false)]
    public async Task Refund_WithoutAClearAnswer_TellsStaffToCheckOpayoFirst(int statusCode, bool isUnknown)
    {
        using var provider = await CreateProviderAsync((req, _) =>
            req.Method == HttpMethod.Get ? Response(200, ApprovedTransaction) : Response(statusCode, "{}"));

        var result = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "tx-1",
            Amount = 10m,
            OriginalAmount = 25m,
            CurrencyCode = "GBP",
            IdempotencyKey = "refund-1"
        });

        result.Success.ShouldBeFalse();
        result.ErrorMessage!.Contains("may have made it").ShouldBe(isUnknown);
    }

    [Fact]
    public async Task CardPayment_SendsMandatoryEmailAndInternationalPhone()
    {
        string? sentBody = null;
        using var provider = await CreateProviderAsync((_, body) =>
        {
            sentBody = body;
            return Response(201, ApprovedTransaction);
        });

        (await provider.ProcessPaymentAsync(CardRequest(("customerPhone", "07234 567891")))).Success.ShouldBeTrue();

        using var doc = JsonDocument.Parse(sentBody!);
        doc.RootElement.GetProperty("customerEmail").GetString().ShouldBe("sam@example.com");
        doc.RootElement.GetProperty("customerPhone").GetString().ShouldBe("+447234567891");
    }

    [Fact]
    public async Task ThreeDsChallenge_WhenOpayoOmitsVendorTxCode_CompletesPayment()
    {
        using var provider = await CreateProviderAsync((req, _) => IsChallengeCompletion(req)
            ? Response(201, ApprovedTransaction)
            : ChallengeRequired());

        var reference = await StartChallengeAsync(provider);
        var result = await provider.ProcessPaymentAsync(ChallengeRequest(_invoiceId, reference));

        result.Success.ShouldBeTrue();
        result.Status.ShouldBe(PaymentResultStatus.Completed);
        result.TransactionId.ShouldBe("tx-1");
        result.Amount.ShouldBe(25m);
    }

    [Fact]
    public async Task ThreeDsChallenge_ForAnotherInvoice_IsRefusedWithoutCallingOpayo()
    {
        var completions = 0;
        using var provider = await CreateProviderAsync((req, _) =>
        {
            if (!IsChallengeCompletion(req))
            {
                return ChallengeRequired();
            }

            completions++;
            return Response(201, ApprovedTransaction);
        });

        var reference = await StartChallengeAsync(provider);
        var result = await provider.ProcessPaymentAsync(ChallengeRequest(Guid.NewGuid(), reference));

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBeFalse();
        completions.ShouldBe(0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(403)]
    [InlineData(500)]
    public async Task ThreeDsChallenge_WhenCompletionOutcomeIsUnknown_UsesTransactionLookup(int completionStatus)
    {
        using var provider = await CreateProviderAsync((req, _) => IsChallengeCompletion(req)
            ? completionStatus == 0 ? throw new TaskCanceledException("The request timed out.") : Response(completionStatus, "{}")
            : req.Method == HttpMethod.Get ? Response(200, ApprovedTransaction) : ChallengeRequired());

        var reference = await StartChallengeAsync(provider);
        var result = await provider.ProcessPaymentAsync(ChallengeRequest(_invoiceId, reference));

        result.Success.ShouldBeTrue();
        result.Amount.ShouldBe(25m);
    }

    [Theory]
    [InlineData(404, "{}", true)]
    [InlineData(503, "{}", true)]
    [InlineData(200, """{"transactionId":"tx-1","status":"3DAuth","currency":"GBP"}""", true)]
    [InlineData(200, """{"transactionId":"tx-1","status":"Rejected"}""", false)]
    public async Task ThreeDsChallenge_WhenLookupIsInconclusive_ReportsUnknownOutcome(int lookupStatus, string lookupBody, bool expectedTransient)
    {
        using var provider = await CreateProviderAsync((req, _) => IsChallengeCompletion(req)
            ? Response(500, "{}")
            : req.Method == HttpMethod.Get ? Response(lookupStatus, lookupBody) : ChallengeRequired());

        var reference = await StartChallengeAsync(provider);
        var result = await provider.ProcessPaymentAsync(ChallengeRequest(_invoiceId, reference));

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBe(expectedTransient);
    }

    [Fact]
    public async Task ThreeDsChallenge_WhenOpayoRejectsTheResult_FailsWithoutLookup()
    {
        var lookups = 0;
        using var provider = await CreateProviderAsync((req, _) =>
        {
            if (req.Method == HttpMethod.Get)
            {
                lookups++;
            }

            return IsChallengeCompletion(req) ? Response(422, "{}") : ChallengeRequired();
        });

        var reference = await StartChallengeAsync(provider);
        var result = await provider.ProcessPaymentAsync(ChallengeRequest(_invoiceId, reference));

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBeFalse();
        lookups.ShouldBe(0);
    }

    [Theory]
    [InlineData(503, "{}", true)]
    [InlineData(404, "{}", false)]
    [InlineData(200, ApprovedTransaction, true)]
    public async Task TransactionLookup_WhenPaymentCannotBeConfirmed_OnlyMissingTransactionIsFailed(int statusCode, string body, bool expectedTransient)
    {
        using var provider = await CreateProviderAsync((_, _) => Response(statusCode, body));

        var result = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = _invoiceId,
            ProviderAlias = "opayo",
            SessionId = "tx-1",
            Amount = 25m,
            CurrencyCode = "GBP"
        });

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBe(expectedTransient);
    }

    private async Task<string> StartChallengeAsync(OpayoPaymentProvider provider)
    {
        var result = await provider.ProcessPaymentAsync(CardRequest());
        result.Status.ShouldBe(PaymentResultStatus.RequiresAction);
        return result.ActionRequired!.ChallengeData!["threeDsTransactionId"]!;
    }

    private ProcessPaymentRequest CardRequest(params (string Key, string Value)[] formData) => CardRequest(null, "card-1", formData);

    private ProcessPaymentRequest CardRequest(string? idempotencyKey, string card, params (string Key, string Value)[] formData) => new()
    {
        InvoiceId = _invoiceId,
        ProviderAlias = "opayo",
        SessionId = "msk-1",
        PaymentMethodToken = card,
        IdempotencyKey = idempotencyKey,
        Amount = 25m,
        CurrencyCode = "GBP",
        CustomerEmail = "sam@example.com",
        FormData = formData.ToDictionary(f => f.Key, f => f.Value)
    };

    private static ProcessPaymentRequest ChallengeRequest(Guid invoiceId, string reference) => new()
    {
        InvoiceId = invoiceId,
        ProviderAlias = "opayo",
        SessionId = "msk-1",
        PaymentMethodToken = "card-1",
        Amount = 25m,
        CurrencyCode = "GBP",
        FormData = new Dictionary<string, string>
        {
            ["cRes"] = "cres",
            ["transactionId"] = reference,
            ["threeDsTransactionId"] = reference
        }
    };

    private static bool IsChallengeCompletion(HttpRequestMessage request) =>
        request.RequestUri!.AbsolutePath.EndsWith("/transactions/tx-1/3d-secure-challenge", StringComparison.Ordinal);

    private static HttpResponseMessage ChallengeRequired() =>
        Response(202, """{"transactionId":"tx-1","status":"3DAuth","statusCode":"2021","acsUrl":"https://acs.bank.test/challenge","cReq":"creq"}""");

    private static HttpResponseMessage Response(int statusCode, string body) => new((HttpStatusCode)statusCode)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private static async Task<OpayoPaymentProvider> CreateProviderAsync(Func<HttpRequestMessage, string?, HttpResponseMessage> respond)
    {
        var currencyService = new Mock<ICurrencyService>();
        currencyService.Setup(c => c.ToMinorUnits(It.IsAny<decimal>(), It.IsAny<string>())).Returns((decimal amount, string _) => (long)(amount * 100m));
        currencyService.Setup(c => c.FromMinorUnits(It.IsAny<long>(), It.IsAny<string>())).Returns((long minor, string _) => minor / 100m);
        currencyService.Setup(c => c.Round(It.IsAny<decimal>(), It.IsAny<string>())).Returns((decimal amount, string _) => amount);

        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(new HttpClient(new RespondingHandler(respond)));

        var provider = new OpayoPaymentProvider(NullLogger<OpayoPaymentProvider>.Instance, currencyService.Object, factory.Object)
        {
            LookupRetryDelay = TimeSpan.Zero
        };
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["vendorName"] = "testvendor",
            ["integrationKey"] = "key1",
            ["integrationPassword"] = "pass1"
        }));
        return provider;
    }

    private sealed class RespondingHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return respond(request, body);
        }
    }
}
