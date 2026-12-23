using System.Net;
using System.Text;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.NetsEasy;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

public class NetsEasyOutcomeTests
{
    private static readonly Guid InvoiceId = Guid.Parse("5b1f3c0e-6a1d-4a53-9d0b-0f6f0c7f2a11");

    private static async Task<NetsEasyPaymentProvider> CreateProviderAsync(
        Func<HttpRequestMessage, HttpResponseMessage> responder,
        List<string>? bodies = null)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(new StubHandler(responder, bodies ?? [])));
        var provider = new NetsEasyPaymentProvider(
            NullLogger<NetsEasyPaymentProvider>.Instance,
            new CurrencyService(Options.Create(new MerchelloSettings { StoreCurrencyCode = "EUR" })),
            factory.Object);
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["secretKey"] = "nets-secret",
            ["webhookSecret"] = "NetsWebhookSecret1234"
        }));
        return provider;
    }

    private static ProcessPaymentRequest ReturnRequest() => new()
    {
        InvoiceId = InvoiceId,
        ProviderAlias = "nets-easy",
        SessionId = "nets-pay-1",
        CurrencyCode = "DKK"
    };

    private static PaymentRequest SessionRequest(string methodAlias, string currency) => new()
    {
        InvoiceId = InvoiceId,
        MethodAlias = methodAlias,
        Amount = 100m,
        Currency = currency,
        ReturnUrl = "https://shop.example/return",
        CancelUrl = "https://shop.example/cancel",
        WebhookUrl = "https://shop.example/hook"
    };

    private static HttpResponseMessage SessionCreated(HttpRequestMessage _) =>
        Json(new { paymentId = "nets-pay-1", hostedPaymentPageUrl = "https://test.checkout.dibspayment.eu/pay" });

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
    [InlineData("dankort", "DKK", "Dankort")]
    [InlineData("vipps", "NOK", "Vipps")]
    [InlineData("mobilepay", "DKK", "MobilePay")]
    [InlineData("mobilepay", "EUR", "MobilePay")]
    [InlineData("swish", "SEK", "Swish")]
    [InlineData("dankort", "EUR", null)]
    [InlineData("vipps", "DKK", null)]
    [InlineData("mobilepay", "SEK", null)]
    [InlineData("swish", "EUR", null)]
    public async Task CreateSession_OnlyRestrictsToAMethodThatCanTakeTheCurrency(string alias, string currency, string? expectedName)
    {
        List<string> bodies = [];
        using var provider = await CreateProviderAsync(SessionCreated, bodies);

        (await provider.CreatePaymentSessionAsync(SessionRequest(alias, currency))).Success.ShouldBeTrue();

        using var doc = JsonDocument.Parse(bodies.Single());
        if (expectedName == null)
        {
            doc.RootElement.TryGetProperty("paymentMethodsConfiguration", out _).ShouldBeFalse();
            return;
        }

        var method = doc.RootElement.GetProperty("paymentMethodsConfiguration").EnumerateArray().Single();
        method.GetProperty("name").GetString().ShouldBe(expectedName);
        method.GetProperty("enabled").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task CreateSession_StripsCharactersNetsRejectsFromItems()
    {
        List<string> bodies = [];
        using var provider = await CreateProviderAsync(SessionCreated, bodies);
        var request = new PaymentRequest
        {
            InvoiceId = InvoiceId,
            Amount = 100m,
            Currency = "DKK",
            ReturnUrl = "https://shop.example/return",
            CancelUrl = "https://shop.example/cancel",
            OrderLines =
            [
                new PaymentRequestLineItem
                {
                    Name = "Cable <2m> A\\B",
                    Sku = "<>",
                    Quantity = 1,
                    UnitPrice = 100m,
                    TotalAmount = 100m,
                    TaxAmount = 20m,
                    TaxRate = 25m
                }
            ]
        };

        (await provider.CreatePaymentSessionAsync(request)).Success.ShouldBeTrue();

        using var doc = JsonDocument.Parse(bodies.Single());
        var item = doc.RootElement.GetProperty("order").GetProperty("items").EnumerateArray().Single();
        item.GetProperty("name").GetString().ShouldBe("Cable 2m AB");
        item.GetProperty("reference").GetString().ShouldBe(InvoiceId.ToString("N"));
    }

    [Fact]
    public async Task RefundFailedWebhook_IsSubscribedAndMapsToRefundFailed()
    {
        List<string> bodies = [];
        using var provider = await CreateProviderAsync(SessionCreated, bodies);
        await provider.CreatePaymentSessionAsync(SessionRequest("netseasy", "DKK"));
        bodies.Single().ShouldContain("\"payment.refund.failed\"");

        var result = await provider.ProcessWebhookAsync(
            JsonSerializer.Serialize(new
            {
                id = "evt-1",
                @event = "payment.refund.failed",
                data = new
                {
                    paymentId = "nets-pay-1",
                    refundId = "nets-refund-1",
                    myReference = InvoiceId.ToString("N"),
                    amount = new { amount = 2500, currency = "DKK" },
                    error = new { code = "25", message = "Refund rejected by acquirer" }
                }
            }),
            new Dictionary<string, string>());

        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(WebhookEventType.RefundFailed);
        result.TransactionId.ShouldBe("nets-refund-1");
        result.OriginalTransactionId.ShouldBe("nets-pay-1");
        result.Amount.ShouldBe(25m);
        result.Reason.ShouldBe("Refund rejected by acquirer");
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
