using System.Net;
using System.Text;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Kustom;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

public class KustomOutcomeTests
{
    private static readonly Guid InvoiceId = Guid.Parse("5b1f3c0e-6a1d-4a53-9d0b-0f6f0c7f2a11");

    private static async Task<KustomPaymentProvider> CreateProviderAsync(
        Func<HttpRequestMessage, HttpResponseMessage> responder,
        List<string>? bodies = null)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(new StubHandler(responder, bodies ?? [])));
        var provider = new KustomPaymentProvider(
            NullLogger<KustomPaymentProvider>.Instance,
            new CurrencyService(Options.Create(new MerchelloSettings { StoreCurrencyCode = "EUR" })),
            factory.Object);
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["username"] = "kustom-user",
            ["password"] = "kustom-pass"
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
        ProviderAlias = "kustom",
        SessionId = "ord-1",
        CurrencyCode = "EUR"
    };

    private static HttpResponseMessage SessionResponder(HttpRequestMessage request) =>
        request.RequestUri!.AbsolutePath.StartsWith("/hpp/", StringComparison.Ordinal)
            ? Json(new { session_id = "hpp-1", redirect_url = "https://pay.playground.kustom.co/hpp-1" })
            : Json(new { order_id = "ord-1" });

    private static async Task<string> GetMerchantUrlAsync(int requestIndex, string name)
    {
        List<string> bodies = [];
        using var provider = await CreateProviderAsync(SessionResponder, bodies);
        await provider.CreatePaymentSessionAsync(SessionRequest("kustom-checkout"));
        using var doc = JsonDocument.Parse(bodies[requestIndex]);
        return doc.RootElement.GetProperty("merchant_urls").GetProperty(name).GetString()!;
    }

    private static Task<string> GetStatusUpdateUrlAsync() => GetMerchantUrlAsync(1, "status_update");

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

        (await provider.CreatePaymentSessionAsync(SessionRequest("kustom-checkout", (decimal)amount, (decimal)tax))).Success.ShouldBeTrue();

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
    [InlineData("checkout_complete", PaymentResultStatus.Authorized)]
    [InlineData("checkout_incomplete", PaymentResultStatus.Failed)]
    public async Task ProcessPayment_OrderNotYetInOrderManagement_UsesTheCheckoutOrder(string checkoutStatus, PaymentResultStatus expected)
    {
        using var provider = await CreateProviderAsync(r => r.RequestUri!.AbsolutePath.StartsWith("/checkout/", StringComparison.Ordinal)
            ? Order(checkoutStatus, fraudStatus: null)
            : new HttpResponseMessage(HttpStatusCode.NotFound));

        var result = await provider.ProcessPaymentAsync(ReturnRequest());

        result.Status.ShouldBe(expected);
        result.IsTransientFailure.ShouldBeFalse();
    }

    [Theory]
    [InlineData("push", "ACCEPTED", WebhookEventType.PaymentCompleted)]
    [InlineData("notification", "ACCEPTED", WebhookEventType.PaymentCompleted)]
    [InlineData("notification", "REJECTED", WebhookEventType.PaymentFailed)]
    [InlineData("push", "PENDING", WebhookEventType.Unknown)]
    public async Task BodylessOrderCallback_ReportsTheOrdersCurrentState(string callback, string fraudStatus, WebhookEventType expected)
    {
        var url = (await GetMerchantUrlAsync(0, callback)).Replace("{checkout.order.id}", "ord-1", StringComparison.Ordinal);
        var headers = CallbackHeaders(url);
        using var provider = await CreateProviderAsync(_ => Order(fraudStatus: fraudStatus));

        (await provider.ValidateWebhookAsync(string.Empty, headers)).ShouldBeTrue();
        var result = await provider.ProcessWebhookAsync(string.Empty, headers);

        result.EventType.ShouldBe(expected);
        result.TransactionId.ShouldBe("ord-1");
        result.InvoiceId.ShouldBe(InvoiceId);
        result.EventId!.ShouldEndWith($":AUTHORIZED:{fraudStatus}");
    }

    [Theory]
    [InlineData("order.created")]
    [InlineData("capture.created")]
    public async Task PortalWebhook_OrderEvents_RecordPayment(string type)
    {
        using var provider = await CreateProviderAsync(_ => Order());

        var result = await provider.ProcessWebhookAsync(
            JsonSerializer.Serialize(new { id = "kevt_1", type, data = new { order_id = "ord-1" } }),
            new Dictionary<string, string> { ["webhook-id"] = "kevt_1" });

        result.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        result.EventId.ShouldBe("kevt_1");
        result.InvoiceId.ShouldBe(InvoiceId);
        result.Amount.ShouldBe(100m);
    }

    [Fact]
    public async Task PortalWebhook_RefundCreated_FetchesTheRefundedAmount()
    {
        var payload = JsonSerializer.Serialize(new { id = "kevt_2", type = "refund.created", data = new { order_id = "ord-1", refund_id = "ref-1" } });
        using var provider = await CreateProviderAsync(r => r.RequestUri!.AbsolutePath.EndsWith("/refunds/ref-1", StringComparison.Ordinal)
            ? Json(new { refund_id = "ref-1", refunded_amount = 2500 })
            : Order("CAPTURED"));
        using var unavailable = await CreateProviderAsync(r => r.RequestUri!.AbsolutePath.EndsWith("/refunds/ref-1", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : Order("CAPTURED"));

        var result = await provider.ProcessWebhookAsync(payload, new Dictionary<string, string>());

        result.EventType.ShouldBe(WebhookEventType.RefundCompleted);
        result.TransactionId.ShouldBe("ref-1");
        result.OriginalTransactionId.ShouldBe("ord-1");
        result.Amount.ShouldBe(25m);
        (await unavailable.ProcessWebhookAsync(payload, new Dictionary<string, string>())).Success.ShouldBeFalse();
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
