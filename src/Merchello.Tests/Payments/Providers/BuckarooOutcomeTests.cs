using System.Net;
using System.Text;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Buckaroo;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

public class BuckarooOutcomeTests
{
    private static readonly Guid InvoiceId = Guid.Parse("7d5a9c1e-0b42-4f6e-9a83-5c1f2e3d4b6a");
    private static readonly Dictionary<string, string> NoHeaders = [];

    // =====================================================
    // Unconfirmed lookups
    // =====================================================

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.Forbidden, true)]
    [InlineData(HttpStatusCode.RequestTimeout, true)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.BadRequest, false)]
    [InlineData(HttpStatusCode.NotFound, false)]
    public async Task ProcessPaymentAsync_StatusLookupHttpError_OnlyReportsDeclineWhenGatewayAnswered(
        HttpStatusCode statusCode,
        bool expectedTransient)
    {
        var provider = await CreateProviderAsync(new StubHandler((_, _) => Json("{}", statusCode)));

        var result = await provider.ProcessPaymentAsync(LookupRequest());

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBe(expectedTransient);
    }

    [Fact]
    public async Task ProcessPaymentAsync_NetworkErrorTimeoutOrUnreadableBody_IsTransient()
    {
        Func<HttpResponseMessage>[] responders =
        [
            () => throw new HttpRequestException("connection reset"),
            () => throw new TaskCanceledException("timed out"),
            () => Json("<html>gateway</html>")
        ];

        foreach (var responder in responders)
        {
            var provider = await CreateProviderAsync(new StubHandler((_, _) => responder()));

            var result = await provider.ProcessPaymentAsync(LookupRequest());

            result.Success.ShouldBeFalse();
            result.IsTransientFailure.ShouldBeTrue();
        }
    }

    [Fact]
    public async Task ProcessPaymentAsync_WhenCallerCancels_Throws()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var provider = await CreateProviderAsync(new StubHandler((_, _) => throw new TaskCanceledException()));

        await Should.ThrowAsync<OperationCanceledException>(() => provider.ProcessPaymentAsync(LookupRequest(), cts.Token));
    }

    [Theory]
    [InlineData(190, PaymentResultStatus.Completed, false)]
    [InlineData(490, PaymentResultStatus.Failed, false)]
    [InlineData(690, PaymentResultStatus.Failed, false)]
    [InlineData(791, PaymentResultStatus.Pending, false)]
    [InlineData(794, PaymentResultStatus.Pending, false)]
    [InlineData(890, PaymentResultStatus.Cancelled, false)]
    [InlineData(999, PaymentResultStatus.Failed, true)]
    public async Task ProcessPaymentAsync_MapsBuckarooStatusCodes(
        int statusCode,
        PaymentResultStatus expectedStatus,
        bool expectedTransient)
    {
        var provider = await CreateProviderAsync(new StubHandler((_, _) => Json(StatusBody(statusCode, mutationType: 1))));

        var result = await provider.ProcessPaymentAsync(LookupRequest());

        result.Status.ShouldBe(expectedStatus);
        result.IsTransientFailure.ShouldBe(expectedTransient);
    }

    // =====================================================
    // Authorize / CancelAuthorize as Buckaroo really reports them (Action is null)
    // =====================================================

    [Theory]
    [InlineData(3, PaymentResultStatus.Authorized)]
    [InlineData(2, PaymentResultStatus.Completed)]
    [InlineData(1, PaymentResultStatus.Completed)]
    public async Task ProcessPaymentAsync_InformationalTransaction_IsAuthorizedNotPaid(
        int mutationType,
        PaymentResultStatus expectedStatus)
    {
        var provider = await CreateProviderAsync(new StubHandler((_, _) => Json(StatusBody(190, mutationType))));

        var result = await provider.ProcessPaymentAsync(LookupRequest());

        result.Success.ShouldBeTrue();
        result.Status.ShouldBe(expectedStatus);
        result.Amount.ShouldBe(49.50m);
    }

    [Theory]
    [InlineData("visa", "I088", 3, true)]
    [InlineData("afterpay", "I038", 3, true)]
    [InlineData("visa", "C800", 1, false)]
    [InlineData("afterpay", "C039", 1, false)]
    public async Task ProcessWebhookAsync_DebitPush_OnlyInformationalIsAuthorizedOnly(
        string service,
        string transactionType,
        int mutationType,
        bool expectedAuthorizedOnly)
    {
        var provider = await CreateProviderAsync();
        var payload = $$"""
            {
              "Transaction": {
                "Key": "TX_DEBIT_1",
                "Invoice": "{{InvoiceId:N}}",
                "Currency": "EUR",
                "AmountDebit": 49.50,
                "TransactionType": "{{transactionType}}",
                "MutationType": {{mutationType}},
                "IsTest": true,
                "RelatedTransactions": null,
                "AdditionalParameters": null,
                "Status": { "Code": { "Code": 190 } },
                "Services": [ { "Name": "{{service}}", "Action": null } ]
              }
            }
            """;

        var result = await provider.ProcessWebhookAsync(payload, NoHeaders);

        result.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        result.IsAuthorizedOnly.ShouldBe(expectedAuthorizedOnly);
        result.InvoiceId.ShouldBe(InvoiceId);
    }

    [Theory]
    [InlineData("I801", 3, "cancel_authorize", WebhookEventType.PaymentCancelled)]
    [InlineData("C041", 1, "refund", WebhookEventType.RefundCompleted)]
    public async Task ProcessWebhookAsync_CreditPush_ReleasedAuthorizationIsNotARefund(
        string transactionType,
        int mutationType,
        string relationType,
        WebhookEventType expectedEventType)
    {
        var provider = await CreateProviderAsync();
        var payload = $$"""
            {
              "Transaction": {
                "Key": "TX_CREDIT_1",
                "Invoice": "{{InvoiceId:N}}",
                "Currency": "EUR",
                "AmountCredit": 49.50,
                "TransactionType": "{{transactionType}}",
                "MutationType": {{mutationType}},
                "IsTest": true,
                "RelatedTransactions": [ { "RelationType": "{{relationType}}", "RelatedTransactionKey": "TX_ORIGINAL_1" } ],
                "Status": { "Code": { "Code": 190 } },
                "Services": [ { "Name": "visa", "Action": null } ]
              }
            }
            """;

        var result = await provider.ProcessWebhookAsync(payload, NoHeaders);

        result.EventType.ShouldBe(expectedEventType);
        result.OriginalTransactionId.ShouldBe("TX_ORIGINAL_1");
    }

    // =====================================================
    // SEPA Direct Debit refunds
    // =====================================================

    [Theory]
    [InlineData("SepaDirectDebit", "Backoffice")]
    [InlineData("ideal", null)]
    public async Task RefundPaymentAsync_SendsBackofficeChannelOnlyForSepaDirectDebit(string serviceCode, string? expectedChannel)
    {
        string? channel = null;
        var provider = await CreateProviderAsync(new StubHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                return Json(StatusBody(190, mutationType: 1, serviceCode));
            }

            channel = request.Headers.TryGetValues("Channel", out var values) ? values.Single() : null;
            return Json("""{ "Key": "TX_REFUND_1", "Status": { "Code": { "Code": 190 } } }""");
        }));

        var result = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "TX_1",
            Amount = 10m,
            CurrencyCode = "EUR"
        });

        result.Success.ShouldBeTrue();
        channel.ShouldBe(expectedChannel);
    }

    // =====================================================
    // Riverty / AfterPay
    // =====================================================

    [Fact]
    public async Task CreatePaymentSessionAsync_Riverty_SendsArticlesCustomerAndShortInvoiceNumber()
    {
        string? body = null;
        var provider = await CreateProviderAsync(new StubHandler((_, requestBody) =>
        {
            body = requestBody;
            return Json(RedirectBody);
        }));

        var result = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = InvoiceId,
            MethodAlias = "afterpay",
            Amount = 121m,
            TaxAmount = 21m,
            Currency = "EUR",
            ReturnUrl = "https://store.example/return",
            CancelUrl = "https://store.example/cancel",
            CustomerName = "Test van Acceptatie",
            CustomerEmail = "buyer@example.com",
            BillingAddressOne = "Hoofdstraat 90a",
            BillingTownCity = "Heerenveen",
            BillingPostalCode = "8441EE",
            BillingCountryCode = "NL",
            BillingPhone = "0698765433",
            OrderLines =
            [
                new PaymentRequestLineItem { Name = "Toy car", Sku = "CAR", Quantity = 2, UnitPrice = 60.50m, TotalAmount = 121m, TaxAmount = 21m, TaxRate = 21m },
                new PaymentRequestLineItem { Name = "Delivery", UnitPrice = 12.10m, TotalAmount = 12.10m, TaxAmount = 2.10m, TaxRate = 21m, Type = "shipping_fee" },
                new PaymentRequestLineItem { Name = "Voucher", UnitPrice = -12.10m, TotalAmount = -12.10m, TaxAmount = -2.10m, TaxRate = 21m, Type = "discount" }
            ]
        });

        result.Success.ShouldBeTrue();
        using var doc = JsonDocument.Parse(body!);
        doc.RootElement.GetProperty("Invoice").GetString().ShouldBe(InvoiceId.ToString("N")[..19]);
        GetAdditional(doc.RootElement, "merchello_invoice_id").ShouldBe(InvoiceId.ToString("N"));

        var parameters = GetServiceParameters(doc.RootElement);
        parameters["Article/1/Description"].ShouldBe("Toy car");
        parameters["Article/1/GrossUnitPrice"].ShouldBe("60.50");
        parameters["Article/1/Quantity"].ShouldBe("2");
        parameters["Article/1/VatPercentage"].ShouldBe("21.00");
        parameters["Article/1/Identifier"].ShouldBe("CAR");
        parameters["Article/2/Type"].ShouldBe("ShippingFee");
        parameters["Article/2/Identifier"].ShouldBe("2");
        parameters["Article/3/Type"].ShouldBe("Discount");
        parameters["Article/3/GrossUnitPrice"].ShouldBe("-12.10");
        parameters["BillingCustomer//Category"].ShouldBe("Person");
        parameters["BillingCustomer//FirstName"].ShouldBe("Test");
        parameters["BillingCustomer//LastName"].ShouldBe("van Acceptatie");
        parameters["BillingCustomer//Street"].ShouldBe("Hoofdstraat");
        parameters["BillingCustomer//StreetNumber"].ShouldBe("90");
        parameters["BillingCustomer//StreetNumberAdditional"].ShouldBe("a");
        parameters["BillingCustomer//Country"].ShouldBe("NL");
        parameters["BillingCustomer//MobilePhone"].ShouldBe("0698765433");
    }

    [Theory]
    [InlineData("Kerkstraat 12", null, "Kerkstraat", "12", null)]
    [InlineData("Plein 1944 5", null, "Plein 1944", "5", null)]
    [InlineData("Kerkstraat 12 bus 3", null, "Kerkstraat", "12", "bus 3")]
    [InlineData("Kerkstraat 12-3", null, "Kerkstraat", "12", "3")]
    [InlineData("Kerkstraat", "12 B", "Kerkstraat", "12", "B")]
    [InlineData("Kerkstraat", "Unit B", "Kerkstraat", null, null)]
    public async Task CreatePaymentSessionAsync_Riverty_SplitsStreetAndHouseNumber(
        string addressOne,
        string? addressTwo,
        string street,
        string? number,
        string? additional)
    {
        string? body = null;
        var provider = await CreateProviderAsync(new StubHandler((_, requestBody) =>
        {
            body = requestBody;
            return Json(RedirectBody);
        }));

        await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = InvoiceId,
            MethodAlias = "afterpay",
            Amount = 50m,
            Currency = "EUR",
            ReturnUrl = "https://store.example/return",
            CancelUrl = "https://store.example/cancel",
            BillingAddressOne = addressOne,
            BillingAddressTwo = addressTwo
        });

        using var doc = JsonDocument.Parse(body!);
        var parameters = GetServiceParameters(doc.RootElement);
        parameters["BillingCustomer//Street"].ShouldBe(street);
        parameters.GetValueOrDefault("BillingCustomer//StreetNumber").ShouldBe(number);
        parameters.GetValueOrDefault("BillingCustomer//StreetNumberAdditional").ShouldBe(additional);

        // Part payments carry no order lines, so one article covers the whole amount.
        parameters["Article/1/GrossUnitPrice"].ShouldBe("50.00");
        parameters.Keys.ShouldNotContain(k => k.StartsWith("Article/2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Riverty_ShortInvoiceNumber_StillResolvesToTheMerchelloInvoice()
    {
        var shortInvoice = InvoiceId.ToString("N")[..19];
        var transaction = $$"""
            {
              "Key": "TX_RIVERTY_1",
              "Invoice": "{{shortInvoice}}",
              "ServiceCode": "afterpay",
              "Currency": "EUR",
              "AmountDebit": 49.50,
              "MutationType": 1,
              "AdditionalParameters": { "List": [ { "Name": "merchello_invoice_id", "Value": "{{InvoiceId:N}}" } ] },
              "Status": { "Code": { "Code": 190 } }
            }
            """;
        var provider = await CreateProviderAsync(new StubHandler((_, _) => Json(transaction)));

        var webhook = await provider.ProcessWebhookAsync($$"""{ "Transaction": {{transaction}} }""", NoHeaders);
        var matching = await provider.ProcessPaymentAsync(LookupRequest());
        var other = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            ProviderAlias = "buckaroo",
            SessionId = "TX_RIVERTY_1",
            CurrencyCode = "EUR"
        });

        webhook.InvoiceId.ShouldBe(InvoiceId);
        matching.Status.ShouldBe(PaymentResultStatus.Completed);
        other.Success.ShouldBeFalse();
        other.IsTransientFailure.ShouldBeFalse();
    }

    [Theory]
    [InlineData(10.00, true)]
    [InlineData(49.50, false)]
    public async Task RefundPaymentAsync_Riverty_UsesUniqueInvoiceNumberAndArticleOnlyForPartialRefund(
        double amount,
        bool expectArticle)
    {
        var shortInvoice = InvoiceId.ToString("N")[..19];
        string? body = null;
        var provider = await CreateProviderAsync(new StubHandler((request, requestBody) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                return Json($$"""
                    {
                      "Key": "TX_1",
                      "Invoice": "{{shortInvoice}}",
                      "ServiceCode": "afterpay",
                      "Currency": "EUR",
                      "AmountDebit": 49.50,
                      "AdditionalParameters": { "List": [
                        { "Name": "merchello_invoice_id", "Value": "{{InvoiceId:N}}" },
                        { "Name": "merchello_vat_percentage", "Value": "21.00" } ] },
                      "Status": { "Code": { "Code": 190 } }
                    }
                    """);
            }

            body = requestBody;
            return Json("""{ "Key": "TX_REFUND_1", "Status": { "Code": { "Code": 190 } } }""");
        }));

        var result = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "TX_1",
            Amount = (decimal)amount,
            CurrencyCode = "EUR"
        });

        result.Success.ShouldBeTrue();
        using var doc = JsonDocument.Parse(body!);
        var refundInvoice = doc.RootElement.GetProperty("Invoice").GetString()!;
        refundInvoice.ShouldNotBe(shortInvoice);
        refundInvoice.Length.ShouldBeLessThanOrEqualTo(19);
        GetAdditional(doc.RootElement, "merchello_invoice_id").ShouldBe(InvoiceId.ToString("N"));

        var parameters = GetServiceParameters(doc.RootElement);
        if (expectArticle)
        {
            parameters["Article/1/RefundType"].ShouldBe("Refund");
            parameters["Article/1/GrossUnitPrice"].ShouldBe("10.00");
            parameters["Article/1/VatPercentage"].ShouldBe("21.00");
        }
        else
        {
            parameters.ShouldBeEmpty();
        }
    }

    // =====================================================
    // Helpers
    // =====================================================

    private const string RedirectBody =
        """{ "Key": "TX_1", "Status": { "Code": { "Code": 790 } }, "RequiredAction": { "RedirectURL": "https://testcheckout.buckaroo.nl/redirect/1" } }""";

    private static ProcessPaymentRequest LookupRequest() => new()
    {
        InvoiceId = InvoiceId,
        ProviderAlias = "buckaroo",
        SessionId = "TX_1",
        CurrencyCode = "EUR",
        Amount = 49.50m
    };

    private static string StatusBody(int statusCode, int mutationType, string serviceCode = "visa") => $$"""
        {
          "Key": "TX_1",
          "Invoice": "{{InvoiceId:N}}",
          "ServiceCode": "{{serviceCode}}",
          "Currency": "EUR",
          "AmountDebit": 49.50,
          "TransactionType": "V088",
          "MutationType": {{mutationType}},
          "AdditionalParameters": null,
          "Services": [ { "Name": "{{serviceCode}}", "Action": null } ],
          "Status": { "Code": { "Code": {{statusCode}} } }
        }
        """;

    private static Dictionary<string, string> GetServiceParameters(JsonElement root)
    {
        var service = root.GetProperty("Services").GetProperty("ServiceList")[0];
        return service.TryGetProperty("Parameters", out var parameters)
            ? parameters.EnumerateArray().ToDictionary(
                p => $"{p.GetProperty("GroupType").GetString()}/{p.GetProperty("GroupID").GetString()}/{p.GetProperty("Name").GetString()}",
                p => p.GetProperty("Value").GetString()!)
            : [];
    }

    private static string? GetAdditional(JsonElement root, string name) =>
        root.GetProperty("AdditionalParameters").GetProperty("AdditionalParameter").EnumerateArray()
            .Single(p => p.GetProperty("Name").GetString() == name)
            .GetProperty("Value").GetString();

    private static async Task<BuckarooPaymentProvider> CreateProviderAsync(StubHandler? handler = null)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(handler ?? new StubHandler((_, _) => Json("{}")), disposeHandler: false));

        var provider = new BuckarooPaymentProvider(
            NullLogger<BuckarooPaymentProvider>.Instance,
            new CurrencyService(Options.Create(new MerchelloSettings())),
            factory.Object);
        await provider.ConfigureAsync(new PaymentProviderConfiguration(
            new Dictionary<string, string> { ["websiteKey"] = "WEBKEY", ["secretKey"] = "SECRET" },
            isTestMode: true));
        return provider;
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode statusCode = HttpStatusCode.OK) =>
        new(statusCode) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return responder(request, body);
        }
    }
}
