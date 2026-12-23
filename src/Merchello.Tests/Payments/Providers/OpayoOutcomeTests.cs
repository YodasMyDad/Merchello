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

    private ProcessPaymentRequest CardRequest(params (string Key, string Value)[] formData) => new()
    {
        InvoiceId = _invoiceId,
        ProviderAlias = "opayo",
        SessionId = "msk-1",
        PaymentMethodToken = "card-1",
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

        var provider = new OpayoPaymentProvider(NullLogger<OpayoPaymentProvider>.Instance, currencyService.Object, factory.Object);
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
