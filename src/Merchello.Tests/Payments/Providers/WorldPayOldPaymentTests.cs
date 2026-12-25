using System.Net;
using System.Text;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.WorldPay;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.Payments.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

/// <summary>
/// Merchello 2.14.2 took payments with WorldPay's Card Payments API, later versions use its Payments API. A payment is
/// captured, released and refunded where it was made.
/// See https://docs.worldpay.com/access/products/card-payments/openapi/manage-payments
/// and https://docs.worldpay.com/access/products/payments/openapi/manage-payments
/// </summary>
[Collection("Integration Tests")]
public class WorldPayOldPaymentTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    private const string OldMediaType = "application/vnd.worldpay.payments-v7+json";
    private const string OldLink = "eyJrIjoiazNhYjYzMiJ9";

    private readonly List<(string Path, HttpRequestMessage Request, string? Body)> _sent = [];

    [Theory]
    [InlineData("capture", "/payments/settlements/full/")]
    [InlineData("partial capture", "/payments/settlements/partials/")]
    [InlineData("void", "/payments/authorizations/cancellations/")]
    [InlineData("refund", "/payments/settlements/refunds/full/")]
    [InlineData("partial refund", "/payments/settlements/refunds/partials/")]
    public async Task APaymentOfAnOldVersion_IsChangedAtTheAddressThatVersionUsed(string action, string path)
    {
        var provider = await CreateAsync();

        (await RunAsync(provider, action, OldLink)).Success.ShouldBeTrue();

        var (sentPath, request, body) = _sent.ShouldHaveSingleItem();
        sentPath.ShouldBe(path + OldLink);
        request.Method.ShouldBe(HttpMethod.Post);
        request.Headers.Accept.ToString().ShouldBe(OldMediaType);
        request.Headers.GetValues("WP-Api-Version").ShouldBe(["2024-06-01"]);
        request.Headers.Contains("WP-CorrelationId").ShouldBeTrue();
        request.Headers.TryGetValues("Idempotency-Key", out var keys).ShouldBe(action.Contains("refund"));
        (keys ?? ["key-1"]).ShouldBe(["key-1"]);
        if (!action.Contains("partial"))
        {
            body.ShouldBeNull();
            return;
        }

        request.Content!.Headers.ContentType!.MediaType.ShouldBe(OldMediaType);
        using var json = JsonDocument.Parse(body!);
        json.RootElement.GetProperty("value").GetProperty("currency").GetString().ShouldBe("GBP");
        json.RootElement.GetProperty("value").GetProperty("amount").GetInt64().ShouldBe(500);
        json.RootElement.GetProperty("reference").GetString().ShouldNotBeNullOrWhiteSpace();
        json.RootElement.TryGetProperty("sequence", out _).ShouldBe(action == "partial capture");
    }

    [Theory]
    [InlineData("capture", "/settlements")]
    [InlineData("partial capture", "/partialSettlements")]
    [InlineData("void", "/cancellations")]
    [InlineData("refund", "/refunds")]
    [InlineData("partial refund", "/partialRefunds")]
    public async Task APaymentOfThisVersion_IsChangedAtThePaymentsApi(string action, string path)
    {
        var provider = await CreateAsync(_ => Json("""
            { "outcome": "authorized", "paymentId": "payN-1", "_links": { "self": { "href": "https://try.access.worldpay.com/api/payments/newLink" } } }
            """, 201));
        var paid = await PayAsync(provider);
        paid.Success.ShouldBeTrue(paid.ErrorMessage);
        _sent.Clear();

        (await RunAsync(provider, action, paid.TransactionId!)).Success.ShouldBeTrue();

        var (sentPath, request, _) = _sent.ShouldHaveSingleItem();
        sentPath.ShouldBe("/api/payments/newLink" + path);
        request.Headers.Accept.ToString().ShouldBe("application/json");
    }

    /// <summary>
    /// WorldPay: "POST to the cardPayments:refund action link received in your full settlement". It is another link than the
    /// one of the authorization.
    /// </summary>
    [Theory]
    [InlineData("cardPayments")]
    [InlineData("payments")]
    public async Task AnOldAuthorizationThatIsCaptured_IsRefundedWithTheLinkOfItsSettlement(string relation)
    {
        fixture.ResetDatabase();
        CaptureTestDriver.Use(fixture, await CreateAsync(_ => Json($$"""
            {
              "_links": {
                "{{relation}}:reverse": { "href": "https://try.access.worldpay.com/payments/sales/reversals/reverseLink" },
                "{{relation}}:refund": { "href": "https://try.access.worldpay.com/payments/settlements/refunds/full/settled%3DLink" },
                "{{relation}}:events": { "href": "https://try.access.worldpay.com/payments/events/eventsLink" },
                "curies": [ { "name": "{{relation}}", "href": "https://try.access.worldpay.com/rels/payments/{rel}", "templated": true } ]
              }
            }
            """, 202)));
        var payments = fixture.GetService<IPaymentService>();
        var (_, payment) = await CaptureTestDriver.AuthorizeAsync(fixture, 100m);

        var capture = await payments.CapturePaymentAsync(new CapturePaymentParameters { PaymentId = payment.Id });
        capture.Success.ShouldBeTrue(CaptureTestDriver.Text(capture));
        fixture.DbContext.ChangeTracker.Clear();
        var refund = await payments.ProcessRefundAsync(new ProcessRefundParameters { PaymentId = payment.Id, Amount = 30m, Reason = "Returned" });

        refund.Success.ShouldBeTrue(CaptureTestDriver.Text(refund));
        _sent.Select(s => s.Path).ShouldBe(["/payments/settlements/full/auth_1", "/payments/settlements/refunds/partials/settled%3DLink"]);
    }

    [Theory]
    [InlineData("""{ "outcome": "sentForSettlement" }""")]
    [InlineData("")]
    public async Task ASettlementWithoutARefundLink_KeepsTheLinkOfTheAuthorization(string answer)
    {
        var provider = await CreateAsync(_ => Json(answer, 202));

        var capture = await provider.CapturePaymentAsync(OldLink);

        capture.Success.ShouldBeTrue();
        capture.TransactionId.ShouldBe(OldLink);
        capture.ReplacePaymentTransactionId.ShouldBeFalse();
    }

    /// <summary>
    /// The address of the other API is no second try: nobody knows what it makes of this link.
    /// </summary>
    [Theory]
    [InlineData("capture", 404, "")]
    [InlineData("void", 404, """{ "errorName": "resourceNotFound", "message": "Not found" }""")]
    [InlineData("refund", 404, """{ "errorName": "resourceNotFound", "message": "Not found" }""")]
    [InlineData("partial refund", 400, """{ "errorName": "urlContainsInvalidValue", "message": "The URL contains a value or values that are invalid." }""")]
    public async Task WhenWorldPayDoesNotKnowTheOldPayment_StaffHearWhatToDo(string action, int statusCode, string answer)
    {
        var provider = await CreateAsync(_ => Json(answer, statusCode));

        var result = await RunAsync(provider, action, OldLink);

        result.Success.ShouldBeFalse();
        result.Message.ShouldNotBeNull().ShouldContain("earlier version of Merchello");
        result.Message.ShouldContain("WorldPay dashboard");
        result.IsKnownToBeRefused.ShouldBeTrue();
        _sent.ShouldAllBe(s => s.Path.StartsWith("/payments/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("capture")]
    [InlineData("refund")]
    [InlineData("partial refund")]
    public async Task WithoutAClearAnswer_TheOutcomeStaysUnknown(string action)
    {
        var provider = await CreateAsync(_ => Json("""{ "errorName": "internalErrorOccurred", "message": "Error" }""", 500));

        var result = await RunAsync(provider, action, OldLink);

        result.Success.ShouldBeFalse();
        result.IsKnownToBeRefused.ShouldBeFalse();
        _sent.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task APartialRefundThatIsSentAgain_HasTheSameReference()
    {
        var provider = await CreateAsync();

        await RunAsync(provider, "partial refund", OldLink);
        await RunAsync(provider, "partial refund", OldLink);

        _sent.Select(s => s.Body).Distinct().ShouldHaveSingleItem();
    }

    /// <summary>
    /// A payment that is not settled yet cannot be refunded, only cancelled.
    /// </summary>
    [Fact]
    public async Task ARefundOfAnOldPaymentThatIsNotSettled_CancelsItAtTheSameApi()
    {
        var provider = await CreateAsync(request => request.RequestUri!.AbsolutePath.Contains("/refunds/")
            ? Json("""{ "errorName": "actionNotAvailable", "message": "Payment not yet settled" }""", 409)
            : Json("""{ "commandId": "cmd-1" }""", 202));

        (await RunAsync(provider, "refund", OldLink)).Success.ShouldBeTrue();

        _sent.Select(s => s.Path).ShouldBe(["/payments/settlements/refunds/full/" + OldLink, "/payments/authorizations/cancellations/" + OldLink]);
    }

    /// <summary>
    /// 2.14.2 saved the last part of WorldPay's address, or without one its own ID. It goes back as WorldPay wrote it.
    /// </summary>
    [Theory]
    [InlineData("bGluaw%3D%3D", "/payments/authorizations/cancellations/bGluaw%3D%3D")]
    [InlineData("wp_6f9619ff8b86d011b42d00c04fc964ff_20260901120000", "/payments/authorizations/cancellations/wp_6f9619ff8b86d011b42d00c04fc964ff_20260901120000")]
    public async Task WhateverAnOldVersionSaved_GoesToTheOldAddressAsItIs(string transactionId, string path)
    {
        var provider = await CreateAsync();

        (await RunAsync(provider, "void", transactionId)).Success.ShouldBeTrue();

        _sent.ShouldHaveSingleItem().Path.ShouldBe(path);
    }

    private static async Task<(bool Success, string? Message, bool IsKnownToBeRefused)> RunAsync(WorldPayPaymentProvider provider, string action, string transactionId)
    {
        switch (action)
        {
            case "capture" or "partial capture":
                var capture = await provider.CapturePaymentAsync(transactionId, action == "capture" ? null : 5m, "GBP");
                return (capture.Success, capture.ErrorMessage, !capture.Success && capture.ErrorCode != PaymentCaptureErrorCodes.OutcomeUnknown);
            case "void":
                var release = await provider.VoidPaymentAsync(transactionId);
                return (release.Success, release.ErrorMessage, !release.Success);
            default:
                var refund = await provider.RefundPaymentAsync(new RefundRequest
                {
                    PaymentId = Guid.NewGuid(),
                    TransactionId = transactionId,
                    Amount = action == "refund" ? 20m : 5m,
                    OriginalAmount = 20m,
                    CurrencyCode = "GBP",
                    IdempotencyKey = "key-1"
                });
                return (refund.Success, refund.ErrorMessage, refund.IsRefused);
        }
    }

    private static Task<PaymentResult> PayAsync(WorldPayPaymentProvider provider) => provider.ProcessPaymentAsync(new ProcessPaymentRequest
    {
        InvoiceId = Guid.NewGuid(),
        ProviderAlias = "worldpay",
        PaymentMethodToken = "https://try.access.worldpay.com/sessions/1",
        Amount = 20m,
        CurrencyCode = "GBP",
        CustomerEmail = "shopper@example.com",
        CustomerName = "Test Shopper",
        IdempotencyKey = "attempt",
        Metadata = new Dictionary<string, string> { ["returnUrl"] = "https://shop.example.com/3ds-return" }
    });

    private async Task<WorldPayPaymentProvider> CreateAsync(Func<HttpRequestMessage, HttpResponseMessage>? answer = null)
    {
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(f => f.CreateClient("WorldPay")).Returns(() => new HttpClient(new RecordingHandler(this, answer ?? (_ => Json("{}", 202)))));
        var provider = new WorldPayPaymentProvider(NullLogger<WorldPayPaymentProvider>.Instance, fixture.GetService<ICurrencyService>(), clients.Object);
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["serviceKey"] = "service", ["clientKey"] = "client", ["merchantEntity"] = "default", ["merchantId"] = "checkout-id", ["captureMode"] = "manual"
        }, isTestMode: true));
        return provider;
    }

    private static HttpResponseMessage Json(string body, int statusCode) => new((HttpStatusCode)statusCode)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private sealed class RecordingHandler(WorldPayOldPaymentTests test, Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            test._sent.Add((request.RequestUri!.AbsolutePath, request, request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));
            return answer(request);
        }
    }
}
