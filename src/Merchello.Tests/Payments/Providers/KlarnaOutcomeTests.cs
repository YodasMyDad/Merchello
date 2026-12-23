using System.Net;
using System.Text;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Klarna;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

public class KlarnaOutcomeTests
{
    private static readonly Guid InvoiceId = Guid.Parse("5b1f3c0e-6a1d-4a53-9d0b-0f6f0c7f2a11");

    private static async Task<KlarnaPaymentProvider> CreateProviderAsync(
        Func<HttpRequestMessage, HttpResponseMessage> responder,
        List<string>? bodies = null)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(new StubHandler(responder, bodies ?? [])));
        var provider = new KlarnaPaymentProvider(
            NullLogger<KlarnaPaymentProvider>.Instance,
            new CurrencyService(Options.Create(new MerchelloSettings { StoreCurrencyCode = "EUR" })),
            factory.Object);
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["username"] = "klarna-user",
            ["password"] = "klarna-pass",
            ["region"] = "EU",
            ["webhookSecret"] = "klarna-secret"
        }));
        return provider;
    }

    private static Dictionary<string, string> CallbackHeaders(string callbackUrl) => new()
    {
        ["X-Merchello-Internal-Request-Uri"] = callbackUrl["https://".Length..]
    };

    private static HttpResponseMessage Order(string status = "AUTHORIZED", string? fraudStatus = "ACCEPTED", Guid? invoiceId = null) => Json(new
    {
        order_id = "ord-1",
        status,
        fraud_status = fraudStatus,
        merchant_reference1 = (invoiceId ?? InvoiceId).ToString("N"),
        purchase_currency = "EUR",
        order_amount = 10000,
        captured_amount = 0
    });

    private static PaymentRequest SessionRequest(string methodAlias, decimal amount = 100m, decimal? tax = null) => new()
    {
        InvoiceId = InvoiceId,
        MethodAlias = methodAlias,
        Amount = amount,
        TaxAmount = tax,
        Currency = "EUR",
        BillingCountryCode = "DE",
        Description = new string('d', 400),
        ReturnUrl = "https://shop.example/return",
        CancelUrl = "https://shop.example/cancel",
        WebhookUrl = "https://shop.example/hook"
    };

    private static string HostedPageCallback(string status, string? orderId = "ord-1") => JsonSerializer.Serialize(new
    {
        event_id = "hpp-event-1",
        session = new { session_id = "hpp-1", status, order_id = orderId }
    });

    private static ProcessPaymentRequest ReturnRequest() => new()
    {
        InvoiceId = InvoiceId,
        ProviderAlias = "klarna",
        SessionId = "ord-1",
        CurrencyCode = "EUR"
    };

    private static ProcessPaymentRequest AuthorizationRequest() => new()
    {
        InvoiceId = InvoiceId,
        ProviderAlias = "klarna",
        AuthorizationToken = "auth-1",
        Amount = 100m,
        CurrencyCode = "EUR"
    };

    private static HttpResponseMessage SessionResponder(HttpRequestMessage request) => SessionWithCategories(request, "klarna");

    private static HttpResponseMessage SessionWithCategories(HttpRequestMessage request, params string[] categories) =>
        request.RequestUri!.AbsolutePath.StartsWith("/hpp/", StringComparison.Ordinal)
            ? Json(new { session_id = "hpp-1", redirect_url = "https://pay.playground.klarna.com/hpp-1" })
            : Json(new
            {
                session_id = "kp-1",
                client_token = "token",
                payment_method_categories = categories.Select(c => new { identifier = c }).ToArray()
            });

    private static async Task<string> GetStatusUpdateUrlAsync()
    {
        List<string> bodies = [];
        using var provider = await CreateProviderAsync(SessionResponder, bodies);
        await provider.CreatePaymentSessionAsync(SessionRequest("klarna-pay-later"));
        using var doc = JsonDocument.Parse(bodies[1]);
        return doc.RootElement.GetProperty("merchant_urls").GetProperty("status_update").GetString()!;
    }

    [Fact]
    public async Task ProcessPayment_CallerCancellation_StillThrows()
    {
        using var provider = await CreateProviderAsync(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(() => provider.ProcessPaymentAsync(ReturnRequest(), cts.Token));
    }

    [Fact]
    public async Task ProcessPayment_LookupTimeout_IsUnconfirmed()
    {
        using var provider = await CreateProviderAsync(_ => throw new TaskCanceledException("timeout"));

        (await provider.ProcessPaymentAsync(ReturnRequest())).IsTransientFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task ProcessPayment_UnparseableLookup_IsUnconfirmed()
    {
        using var provider = await CreateProviderAsync(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html>gateway</html>")
        });

        (await provider.ProcessPaymentAsync(ReturnRequest())).IsTransientFailure.ShouldBeTrue();
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.NotFound, false)]
    public async Task ProcessPayment_LookupError_IsOnlyAFailureWhenTheGatewayDoesNotKnowThePayment(HttpStatusCode status, bool isUnconfirmed)
    {
        using var provider = await CreateProviderAsync(_ => new HttpResponseMessage(status));

        var result = await provider.ProcessPaymentAsync(ReturnRequest());

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBe(isUnconfirmed);
    }

    [Theory]
    [InlineData("PENDING", PaymentResultStatus.Pending, true)]
    [InlineData("REJECTED", PaymentResultStatus.Failed, false)]
    [InlineData("ACCEPTED", PaymentResultStatus.Authorized, true)]
    public async Task ProcessPayment_AuthorizedOrder_FollowsFraudStatus(string fraudStatus, PaymentResultStatus expected, bool success)
    {
        using var provider = await CreateProviderAsync(_ => Order(fraudStatus: fraudStatus));

        var result = await provider.ProcessPaymentAsync(ReturnRequest());

        result.Status.ShouldBe(expected);
        result.Success.ShouldBe(success);
        result.IsTransientFailure.ShouldBeFalse();
    }

    [Fact]
    public async Task ProcessPayment_UnrecognisedOrderStatus_IsUnconfirmed()
    {
        using var provider = await CreateProviderAsync(_ => Order(status: "SOMETHING_NEW"));

        (await provider.ProcessPaymentAsync(ReturnRequest())).IsTransientFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task HostedPageCallback_CompletedSession_RecordsPayment()
    {
        var headers = CallbackHeaders(await GetStatusUpdateUrlAsync());
        using var provider = await CreateProviderAsync(_ => Order());
        var payload = HostedPageCallback("COMPLETED");

        (await provider.ValidateWebhookAsync(payload, headers)).ShouldBeTrue();
        var result = await provider.ProcessWebhookAsync(payload, headers);

        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        result.EventId.ShouldBe("hpp-event-1");
        result.TransactionId.ShouldBe("ord-1");
        result.InvoiceId.ShouldBe(InvoiceId);
        result.Amount.ShouldBe(100m);
        result.IsAuthorizedOnly.ShouldBeTrue();
    }

    [Theory]
    [InlineData("IN_PROGRESS")]
    [InlineData("BACK")]
    [InlineData("ERROR")]
    [InlineData("FAILED")]
    [InlineData("CANCELLED")]
    public async Task HostedPageCallback_OtherSessionStatuses_DoNotTouchThePayment(string status)
    {
        var headers = CallbackHeaders(await GetStatusUpdateUrlAsync());
        using var provider = await CreateProviderAsync(_ => throw new InvalidOperationException("No lookup expected."));

        var result = await provider.ProcessWebhookAsync(HostedPageCallback(status, orderId: null), headers);

        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(WebhookEventType.Unknown);
    }

    [Fact]
    public async Task HostedPageCallback_PendingReview_IsNotRecordedAsPaid()
    {
        var headers = CallbackHeaders(await GetStatusUpdateUrlAsync());
        using var provider = await CreateProviderAsync(_ => Order(fraudStatus: "PENDING"));

        (await provider.ProcessWebhookAsync(HostedPageCallback("COMPLETED"), headers)).EventType.ShouldBe(WebhookEventType.Unknown);
    }

    [Fact]
    public async Task Callback_WithForgedTokenOrAnotherInvoicesOrder_IsRejected()
    {
        var url = await GetStatusUpdateUrlAsync();
        var payload = HostedPageCallback("COMPLETED");
        using var provider = await CreateProviderAsync(_ => Order(invoiceId: Guid.NewGuid()));

        var forged = CallbackHeaders(url.Replace(InvoiceId.ToString("N"), Guid.NewGuid().ToString("N"), StringComparison.Ordinal));
        (await provider.ValidateWebhookAsync(payload, forged)).ShouldBeFalse();
        (await provider.ValidateWebhookAsync(payload, CallbackHeaders("https://shop.example/hook"))).ShouldBeFalse();
        (await provider.ProcessWebhookAsync(payload, CallbackHeaders(url))).Success.ShouldBeFalse();
    }

    [Theory]
    [InlineData(100, 19)]
    [InlineData(987654.32, 123456.78)]
    [InlineData(100, 100)]
    public async Task CreateSession_SingleLineFallback_StaysWithinGatewayLimits(double amount, double tax)
    {
        List<string> bodies = [];
        using var provider = await CreateProviderAsync(SessionResponder, bodies);

        (await provider.CreatePaymentSessionAsync(SessionRequest("klarna-pay-later", (decimal)amount, (decimal)tax))).Success.ShouldBeTrue();

        using var doc = JsonDocument.Parse(bodies[0]);
        var line = doc.RootElement.GetProperty("order_lines").EnumerateArray().Single();
        var total = line.GetProperty("total_amount").GetInt64();
        var rate = line.GetProperty("tax_rate").GetInt32();
        var lineTax = line.GetProperty("total_tax_amount").GetInt64();
        rate.ShouldBeInRange(0, 10000);
        Math.Abs(lineTax - (total - (total * 10000m / (10000m + rate)))).ShouldBeLessThanOrEqualTo(1m);
        doc.RootElement.GetProperty("order_tax_amount").GetInt64().ShouldBe(lineTax);
        line.GetProperty("name").GetString()!.Length.ShouldBe(255);
    }

    [Theory]
    [InlineData("klarna-pay-later", "pay_later", "PAY_LATER")]
    [InlineData("klarna-pay-now", "pay_now", "PAY_NOW")]
    [InlineData("klarna-pay-in-3", "pay_over_time", "PAY_OVER_TIME")]
    [InlineData("klarna-financing", "pay_over_time", "PAY_OVER_TIME")]
    [InlineData("klarna-pay-now", "klarna", null)]
    [InlineData("klarna-pay-in-3", "pay_later", null)]
    public async Task CreateSession_OnlyPreselectsACategoryKlarnaOffers(string alias, string offered, string? expected)
    {
        List<string> bodies = [];
        using var provider = await CreateProviderAsync(r => SessionWithCategories(r, offered), bodies);

        (await provider.CreatePaymentSessionAsync(SessionRequest(alias))).Success.ShouldBeTrue();

        using var doc = JsonDocument.Parse(bodies[1]);
        var options = doc.RootElement.GetProperty("options");
        var category = options.TryGetProperty("payment_method_category", out var value) ? value.GetString() : null;
        category.ShouldBe(expected);
    }

    [Theory]
    [InlineData("CZK", "CZ", "cs-CZ")]
    [InlineData("HUF", "HU", "hu-HU")]
    [InlineData("RON", "RO", "ro-RO")]
    [InlineData("MXN", "MX", "es-MX")]
    public async Task CreateSession_UsesTheCountryKlarnaRequiresForTheCurrency(string currency, string country, string locale)
    {
        List<string> bodies = [];
        using var provider = await CreateProviderAsync(SessionResponder, bodies);

        await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = InvoiceId,
            Amount = 100m,
            Currency = currency,
            ReturnUrl = "https://shop.example/return",
            CancelUrl = "https://shop.example/cancel"
        });

        using var doc = JsonDocument.Parse(bodies[0]);
        doc.RootElement.GetProperty("purchase_country").GetString().ShouldBe(country);
        doc.RootElement.GetProperty("locale").GetString().ShouldBe(locale);
    }

    [Theory]
    [InlineData("FRAUD_RISK_ACCEPTED", "ACCEPTED", WebhookEventType.PaymentCompleted)]
    [InlineData("FRAUD_RISK_REJECTED", "REJECTED", WebhookEventType.PaymentFailed)]
    [InlineData("ORDER_REFUNDED", "ACCEPTED", WebhookEventType.Unknown)]
    public async Task PendingOrderNotification_ReportsTheReviewOutcome(string eventType, string fraudStatus, WebhookEventType expected)
    {
        List<string> bodies = [];
        using (var session = await CreateProviderAsync(SessionResponder, bodies))
        {
            await session.CreatePaymentSessionAsync(SessionRequest("klarna-pay-later"));
        }

        using var doc = JsonDocument.Parse(bodies[0]);
        var headers = CallbackHeaders(doc.RootElement.GetProperty("merchant_urls").GetProperty("notification").GetString()!);
        var payload = JsonSerializer.Serialize(new { order_id = "ord-1", event_type = eventType });
        using var provider = await CreateProviderAsync(_ => Order(fraudStatus: fraudStatus));

        (await provider.ValidateWebhookAsync(payload, headers)).ShouldBeTrue();
        var result = await provider.ProcessWebhookAsync(payload, headers);

        result.EventType.ShouldBe(expected);
        result.InvoiceId.ShouldBe(InvoiceId);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, false)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.TooManyRequests, false)]
    [InlineData(HttpStatusCode.RequestTimeout, true)]
    [InlineData(HttpStatusCode.BadGateway, true)]
    public async Task PlaceOrder_HttpError_IsOnlyUnconfirmedWhenAmbiguous(HttpStatusCode status, bool isUnconfirmed)
    {
        using var provider = await CreateProviderAsync(_ => new HttpResponseMessage(status));

        var result = await provider.ProcessPaymentAsync(AuthorizationRequest());

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBe(isUnconfirmed);
    }

    [Fact]
    public async Task PlaceOrder_ConnectionLostOrNoOrderId_IsUnconfirmed()
    {
        using var disconnected = await CreateProviderAsync(_ => throw new HttpRequestException("reset"));
        using var incomplete = await CreateProviderAsync(_ => Json(new { fraud_status = "ACCEPTED" }));

        (await disconnected.ProcessPaymentAsync(AuthorizationRequest())).IsTransientFailure.ShouldBeTrue();
        (await incomplete.ProcessPaymentAsync(AuthorizationRequest())).IsTransientFailure.ShouldBeTrue();
    }

    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
    };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder, List<string> bodies) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content != null)
            {
                bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            }

            cancellationToken.ThrowIfCancellationRequested();
            return responder(request);
        }
    }
}
