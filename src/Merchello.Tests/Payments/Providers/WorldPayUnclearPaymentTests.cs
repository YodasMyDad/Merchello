using System.Net;
using System.Text;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.WorldPay;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

/// <summary>
/// WorldPay may have taken a payment although its answer never came. The payment is then looked up by our reference, and
/// stays unconfirmed when WorldPay does not know it yet. Payloads follow the Payments, Payment Queries and Events docs.
/// </summary>
public class WorldPayUnclearPaymentTests
{
    private const string Challenged = """
        {
          "outcome": "3dsChallenged",
          "challenge": { "reference": "challenge-ref", "url": "https://challenge.test/step-up", "jwt": "jwt" },
          "_actions": {
            "complete3dsChallenge": { "href": "https://try.access.worldpay.com/api/payments/challengeLink/3dsChallenges", "method": "POST" }
          }
        }
        """;

    private readonly Guid _invoiceId = Guid.NewGuid();
    private readonly List<HttpRequestMessage> _queries = [];
    private string? _sentReference;

    [Theory]
    [InlineData("saleSucceeded", "accept", PaymentResultStatus.Completed)]
    [InlineData("settlementRequested", "accept", PaymentResultStatus.Completed)]
    [InlineData("settlementRequestSubmitted", "cancelAny", PaymentResultStatus.Completed)]
    [InlineData("authorizationSucceeded", "accept", PaymentResultStatus.Authorized)]
    public async Task Payment_WithoutAnAnswer_ThatWorldPayTook_IsReportedAsPaid(string lastEvent, string mismatchAction, PaymentResultStatus expected)
    {
        var provider = await CreateProviderAsync(NoAnswer, _ => Found(lastEvent), mismatchAction);

        var result = await PayAsync(provider);

        result.Success.ShouldBeTrue();
        result.Status.ShouldBe(expected);
        result.TransactionId.ShouldBe("payL-1");
        result.Amount.ShouldBe(20m);
        result.GatewayReference.ShouldBe(_sentReference);
        var query = _queries.ShouldHaveSingleItem();
        query.RequestUri!.PathAndQuery.ShouldBe($"/paymentQueries/payments?transactionReference={_sentReference}");
        query.Headers.Accept.ToString().ShouldBe("application/vnd.worldpay.payment-queries-v1.hal+json");
    }

    [Theory]
    [InlineData("authorizationRefused", "accept")]
    [InlineData("authorizationFailed", "accept")]
    [InlineData("saleRefused", "accept")]
    [InlineData("cancellationRequested", "cancelSecurityCode")]
    [InlineData("cancellationRequestSubmitted", "cancelAny")]
    public async Task Payment_WithoutAnAnswer_ThatWorldPayRefusedOrCancelled_IsADecline(string lastEvent, string mismatchAction)
    {
        var provider = await CreateProviderAsync(NoAnswer, _ => Found(lastEvent), mismatchAction);

        var result = await PayAsync(provider);

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBeFalse();
    }

    [Theory]
    [InlineData("unknown yet")]
    [InlineData("query fails")]
    [InlineData("query times out")]
    [InlineData("still running")]
    [InlineData("may still be cancelled")]
    [InlineData("another amount")]
    [InlineData("another reference")]
    [InlineData("two payments")]
    public async Task Payment_WithoutAnAnswer_StaysUnconfirmed_WhenTheLookupIsNoProof(string reason)
    {
        var provider = await CreateProviderAsync(NoAnswer, _ => reason switch
        {
            "unknown yet" => Json("""{"_links":{"self":{"href":"https://try.access.worldpay.com/paymentQueries/payments"}},"_embedded":{"payments":[]}}"""),
            "query fails" => Json("{}", 503),
            "query times out" => throw new TaskCanceledException("Timed out"),
            "still running" => Found("authorizationRequested"),
            "may still be cancelled" => Found("authorizationSucceeded"),
            "another amount" => Found("saleSucceeded", amount: 1),
            "another reference" => Found("saleSucceeded", reference: "other"),
            _ => Found("saleSucceeded", count: 2)
        }, "cancelSecurityCode");

        var result = await PayAsync(provider);

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBeTrue();
        result.GatewayReference.ShouldBe(_sentReference);
    }

    /// <summary>
    /// WorldPay refuses a repeated reference, so a retry of a payment that went through must find that payment.
    /// </summary>
    [Fact]
    public async Task Retry_OfAPaymentThatWentThrough_FindsItAndDoesNotChargeAgain()
    {
        var provider = await CreateProviderAsync(
            _ => Json("""{"errorName":"transactionReferenceIsADuplicate","message":"The transaction reference is a duplicate"}""", 400),
            _ => Found("saleSucceeded"));

        (await PayAsync(provider)).Status.ShouldBe(PaymentResultStatus.Completed);
    }

    [Fact]
    public async Task CardCheck_WithoutAnAnswer_LooksUpTheReferenceOfTheFirstRequest()
    {
        var provider = await CreateProviderAsync(
            request => request.RequestUri!.AbsolutePath == "/api/payments" ? Json(Challenged, 201) : NoAnswer(request),
            _ => Found("saleSucceeded"));

        var check = await PayAsync(provider, idempotencyKey: "attempt");
        var result = await PayAsync(
            provider,
            new Dictionary<string, string> { ["threeDSContinuation"] = check.ActionRequired!.ChallengeData!["continuation"]! },
            idempotencyKey: "attempt-3ds");

        result.Status.ShouldBe(PaymentResultStatus.Completed);
        result.GatewayReference.ShouldBe(_sentReference);
    }

    [Fact]
    public async Task Payment_WithAnAnswer_IsNotLookedUp()
    {
        var provider = await CreateProviderAsync(_ => Json("""{"outcome":"refused"}""", 201), _ => Found("saleSucceeded"));

        (await PayAsync(provider)).IsTransientFailure.ShouldBeFalse();

        _queries.ShouldBeEmpty();
    }

    /// <summary>
    /// A mismatch the merchant wants cancelled is a clear decline, and the events around it say the same.
    /// </summary>
    [Theory]
    [InlineData("cancelSecurityCode")]
    [InlineData("cancelAny")]
    public async Task MismatchCancelledByWorldPay_IsADecline_AndTheAuthorizedEventDoesNotMarkItPaid(string mismatchAction)
    {
        var provider = await CreateProviderAsync(
            _ => Json("""{"outcome":"sentForCancellation","paymentId":"payL-1"}""", 202),
            _ => Json("{}", 404),
            mismatchAction);

        var result = await PayAsync(provider);

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBeFalse();
        result.ErrorMessage!.ShouldContain("did not match");
        (await ReadEventAsync(provider, "authorized")).EventType.ShouldBe(WebhookEventType.Unknown);
        (await ReadEventAsync(provider, "sentForCancellation")).EventType.ShouldBe(WebhookEventType.PaymentCancelled);
        (await ReadEventAsync(provider, "cancelled")).EventType.ShouldBe(WebhookEventType.PaymentCancelled);
        (await ReadEventAsync(provider, "sentForSettlement")).EventType.ShouldBe(WebhookEventType.PaymentCompleted);
    }

    [Theory]
    [InlineData("accept", "automatic")]
    [InlineData("cancelAny", "manual")]
    public async Task AuthorizedEvent_MarksThePaymentPaid_WhenWorldPayCannotCancelIt(string mismatchAction, string captureMode)
    {
        var provider = await CreateProviderAsync(NoAnswer, NoAnswer, mismatchAction, captureMode);

        var authorized = await ReadEventAsync(provider, "authorized");

        authorized.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        authorized.IsAuthorizedOnly.ShouldBeTrue();
    }

    /// <summary>
    /// These events have no payment ID, only the reference we sent.
    /// </summary>
    [Theory]
    [InlineData("error", "payment", WebhookEventType.PaymentFailed)]
    [InlineData("error", "payout", WebhookEventType.Unknown)]
    [InlineData("expired", "payment", WebhookEventType.PaymentCancelled)]
    [InlineData("refused", "payment", WebhookEventType.PaymentFailed)]
    [InlineData("cancelled", "payment", WebhookEventType.PaymentCancelled)]
    public async Task EventWithoutAPaymentId_IsUnderstoodByItsReference(string type, string classification, WebhookEventType expected)
    {
        var provider = await CreateProviderAsync(NoAnswer, NoAnswer);

        var result = await ReadEventAsync(provider, type, classification);

        result.EventType.ShouldBe(expected);
        result.InvoiceId.ShouldBe(_invoiceId);
        result.GatewayReference.ShouldBe($"{_invoiceId}-0123456789abcdef");
    }

    /// <summary>
    /// A payment recorded from an event or a lookup only has the payment ID, and WorldPay needs its link data for a refund.
    /// </summary>
    [Theory]
    [InlineData("payments/settlements/refunds/full/linkData123", "/payments/settlements/refunds/full/linkData123")]
    [InlineData("api/payments/linkData123/refunds", "/api/payments/linkData123/refunds")]
    public async Task Refund_OfAPaymentKnownByItsPaymentId_FollowsTheLinkFromTheLookup(string link, string path)
    {
        List<string> calls = [];
        var provider = await CreateProviderAsync(
            request =>
            {
                calls.Add(request.RequestUri!.AbsolutePath);
                return Json("{}", 202);
            },
            _ => Json($$"""
                {
                  "paymentId": "payL-1",
                  "lastEvent": "saleSucceeded",
                  "_actions": { "refundPayment": { "href": "https://try.access.worldpay.com/{{link}}", "method": "POST" } }
                }
                """));

        var result = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "payL-1",
            Amount = 20m,
            OriginalAmount = 20m,
            CurrencyCode = "GBP"
        });

        result.Success.ShouldBeTrue();
        calls.ShouldBe([path]);
        _queries.ShouldHaveSingleItem().RequestUri!.AbsolutePath.ShouldBe("/paymentQueries/payments/payL-1");
    }

    /// <summary>
    /// The documented answer has no "_actions". Its links carry the link data.
    /// See https://docs.worldpay.com/access/products/payment-queries/retrieve-by-payment-id
    /// </summary>
    [Fact]
    public async Task ActionsOnAPaymentKnownByItsPaymentId_UseTheLinksOfTheDocumentedLookup()
    {
        List<string> calls = [];
        var provider = await CreateProviderAsync(
            request =>
            {
                calls.Add(request.RequestUri!.AbsolutePath);
                return Json("{}", 202);
            },
            _ => Json("""
                {
                  "paymentId": "payL-1",
                  "lastEvent": "saleSucceeded",
                  "_links": {
                    "self": { "href": "https://try.access.worldpay.com/paymentQueries/payments/payL-1" },
                    "cardPayments:events": { "href": "https://try.access.worldpay.com/payments/events/linkEvents" },
                    "cardPayments:partialRefund": { "href": "https://try.access.worldpay.com/payments/settlements/refunds/partials/linkRefund" },
                    "curies": [ { "name": "cardPayments", "href": "https://try.access.worldpay.com/rels/payments/{rel}", "templated": true } ]
                  }
                }
                """));

        (await RefundAsync(provider)).Success.ShouldBeTrue();
        (await provider.VoidPaymentAsync("payL-1")).Success.ShouldBeTrue();
        (await provider.CapturePaymentAsync("payL-1", 20m, "GBP")).Success.ShouldBeTrue();

        calls.ShouldBe([
            "/payments/settlements/refunds/full/linkRefund",
            "/payments/authorizations/cancellations/linkEvents",
            "/payments/settlements/partials/linkEvents"
        ]);
    }

    /// <summary>
    /// The payment ID is no link data, so WorldPay would refuse it or, worse, take it for something else.
    /// </summary>
    [Theory]
    [InlineData("""{ "paymentId": "payL-1", "_links": { "self": { "href": "https://try.access.worldpay.com/paymentQueries/payments/payL-1" } } }""")]
    [InlineData("""{ "paymentId": "payL-1" }""")]
    [InlineData("not json")]
    public async Task ActionsOnAPaymentWithoutLinks_AreNotSent_AndTellStaffWhatToDo(string answer)
    {
        List<string> calls = [];
        var provider = await CreateProviderAsync(
            request =>
            {
                calls.Add(request.RequestUri!.AbsolutePath);
                return Json("{}", 202);
            },
            _ => Json(answer));

        var refund = await RefundAsync(provider);
        var release = await provider.VoidPaymentAsync("payL-1");
        var capture = await provider.CapturePaymentAsync("payL-1", 20m, "GBP");

        refund.Success.ShouldBeFalse();
        refund.ErrorMessage.ShouldNotBeNull().ShouldContain("WorldPay dashboard");
        release.Success.ShouldBeFalse();
        capture.Success.ShouldBeFalse();
        calls.ShouldBeEmpty();
    }

    private static Task<RefundResult> RefundAsync(WorldPayPaymentProvider provider) =>
        provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "payL-1",
            Amount = 20m,
            OriginalAmount = 20m,
            CurrencyCode = "GBP"
        });

    [Theory]
    [InlineData(500, true)]
    [InlineData(400, false)]
    public async Task Refund_WithoutAClearAnswer_TellsStaffToCheckWorldPayFirst(int statusCode, bool isUnknown)
    {
        var provider = await CreateProviderAsync(_ => Json("""{"errorName":"x","message":"No"}""", statusCode), NoAnswer);

        var result = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "api:linkData123",
            Amount = 5m,
            OriginalAmount = 20m,
            CurrencyCode = "GBP"
        });

        result.Success.ShouldBeFalse();
        result.ErrorMessage!.Contains("may have made it").ShouldBe(isUnknown);
    }

    private static HttpResponseMessage NoAnswer(HttpRequestMessage request) => throw new TaskCanceledException("Timed out");

    private HttpResponseMessage Found(string lastEvent, long amount = 2000, string? reference = null, int count = 1)
    {
        var payment = JsonSerializer.Serialize(new
        {
            timestamp = "2026-01-01T10:00:00.000Z",
            paymentId = "payL-1",
            transactionReference = reference ?? _sentReference,
            lastEvent,
            value = new { currency = "GBP", amount }
        });
        return Json($$$"""{"_embedded":{"payments":[{{{string.Join(',', Enumerable.Repeat(payment, count))}}}]}}""");
    }

    private static HttpResponseMessage Json(string body, int statusCode = 200) => new((HttpStatusCode)statusCode)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private Task<PaymentResult> PayAsync(
        WorldPayPaymentProvider provider,
        Dictionary<string, string>? metadata = null,
        string idempotencyKey = "attempt") => provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = _invoiceId,
            ProviderAlias = "worldpay",
            PaymentMethodToken = "https://try.access.worldpay.com/sessions/1",
            Amount = 20m,
            CurrencyCode = "GBP",
            CustomerEmail = "shopper@example.com",
            CustomerName = "Test Shopper",
            IdempotencyKey = idempotencyKey,
            Metadata = new Dictionary<string, string>(metadata ?? []) { ["returnUrl"] = "https://shop.example.com/3ds-return" }
        });

    private Task<WebhookProcessingResult> ReadEventAsync(WorldPayPaymentProvider provider, string type, string classification = "payment") =>
        provider.ProcessWebhookAsync(
            $$"""
            {
              "eventId": "evt-{{type}}",
              "eventTimestamp": "2026-01-01T10:00:00.000Z",
              "eventDetails": {
                "classification": "{{classification}}",
                "transactionReference": "{{_invoiceId}}-0123456789abcdef",
                "type": "{{type}}",
                "amount": { "value": 2000, "currency": "GBP" }
              }
            }
            """,
            new Dictionary<string, string>());

    private async Task<WorldPayPaymentProvider> CreateProviderAsync(
        Func<HttpRequestMessage, HttpResponseMessage> answerCharge,
        Func<HttpRequestMessage, HttpResponseMessage> answerQuery,
        string mismatchAction = "accept",
        string captureMode = "automatic")
    {
        var currency = new Mock<ICurrencyService>();
        currency.Setup(c => c.GetDecimalPlaces(It.IsAny<string>())).Returns(2);
        currency.Setup(c => c.ToMinorUnits(It.IsAny<decimal>(), It.IsAny<string>())).Returns((decimal amount, string _) => (long)(amount * 100m));
        currency.Setup(c => c.FromMinorUnits(It.IsAny<long>(), It.IsAny<string>())).Returns((long minor, string _) => minor / 100m);
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(f => f.CreateClient("WorldPay")).Returns(new HttpClient(new StubHandler(async request =>
        {
            if (request.RequestUri!.AbsolutePath.StartsWith("/paymentQueries/", StringComparison.Ordinal))
            {
                _queries.Add(request);
                return answerQuery(request);
            }

            if (request.RequestUri.AbsolutePath == "/api/payments")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                _sentReference = body.RootElement.GetProperty("transactionReference").GetString();
            }

            return answerCharge(request);
        })));

        var provider = new WorldPayPaymentProvider(NullLogger<WorldPayPaymentProvider>.Instance, currency.Object, clients.Object);
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["serviceKey"] = "service",
            ["clientKey"] = "client",
            ["merchantEntity"] = "default",
            ["merchantId"] = "checkout-id",
            ["narrativeLine1"] = "Shop",
            ["captureMode"] = captureMode,
            ["mismatchAction"] = mismatchAction
        }, isTestMode: true));
        return provider;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }
}
