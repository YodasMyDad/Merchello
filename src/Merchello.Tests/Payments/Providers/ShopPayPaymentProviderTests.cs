using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.ShopPay;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

public class ShopPayPaymentProviderTests
{
    private readonly Mock<ILogger<ShopPayPaymentProvider>> _loggerMock = new();
    private readonly Mock<ICurrencyService> _currencyServiceMock = new();

    public ShopPayPaymentProviderTests()
    {
        _currencyServiceMock
            .Setup(c => c.GetDecimalPlaces(It.IsAny<string>()))
            .Returns((string currency) =>
                string.Equals(currency, "JPY", StringComparison.OrdinalIgnoreCase) ? 0 : 2);

        _currencyServiceMock
            .Setup(c => c.Round(It.IsAny<decimal>(), It.IsAny<string>()))
            .Returns((decimal amount, string currency) =>
            {
                var decimals = string.Equals(currency, "JPY", StringComparison.OrdinalIgnoreCase) ? 0 : 2;
                return Math.Round(amount, decimals, MidpointRounding.AwayFromZero);
            });
    }

    private ShopPayPaymentProvider CreateProvider(StubHttpMessageHandler? handler = null)
    {
        if (handler is null)
        {
            return new ShopPayPaymentProvider(_loggerMock.Object, _currencyServiceMock.Object);
        }

        var httpClient = new HttpClient(handler);
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient("ShopPay")).Returns(httpClient);

        return new ShopPayPaymentProvider(_loggerMock.Object, _currencyServiceMock.Object, factoryMock.Object);
    }

    private static PaymentProviderConfiguration CreateConfig(
        string? shopDomain = "demo-store.myshopify.com",
        string? shopId = "12345678",
        string? clientId = "shoppay-client-id",
        string? storefrontAccessToken = "sf_token_123",
        string? adminAccessToken = "shpat_admin_123",
        string? webhookSecret = "shopify_webhook_secret",
        string? apiVersion = "2026-10",
        bool isTestMode = true)
    {
        var values = new Dictionary<string, string>();
        if (shopDomain is not null) values["shopDomain"] = shopDomain;
        if (shopId is not null) values["shopId"] = shopId;
        if (clientId is not null) values["clientId"] = clientId;
        if (storefrontAccessToken is not null) values["storefrontAccessToken"] = storefrontAccessToken;
        if (adminAccessToken is not null) values["adminAccessToken"] = adminAccessToken;
        if (webhookSecret is not null) values["webhookSecret"] = webhookSecret;
        if (apiVersion is not null) values["apiVersion"] = apiVersion;
        return new PaymentProviderConfiguration(values, isTestMode);
    }

    private static string ComputeShopifyHmac(string secret, string payload)
    {
        var hash = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(secret),
            Encoding.UTF8.GetBytes(payload));
        return Convert.ToBase64String(hash);
    }

    [Fact]
    public void Metadata_HasExpectedValues()
    {
        var provider = CreateProvider();

        provider.Metadata.Alias.ShouldBe("shoppay");
        provider.Metadata.DisplayName.ShouldBe("Shop Pay");
        provider.Metadata.Icon.ShouldBe("icon-credit-card");
        provider.Metadata.IconHtml.ShouldBe(ProviderBrandLogoCatalog.ShopPay);
        provider.Metadata.SupportsRefunds.ShouldBeTrue();
        provider.Metadata.SupportsPartialRefunds.ShouldBeTrue();
        provider.Metadata.SupportsAuthAndCapture.ShouldBeFalse();
        provider.Metadata.RequiresWebhook.ShouldBeTrue();
        provider.Metadata.SupportsPaymentLinks.ShouldBeFalse();
        provider.Metadata.SupportsVaultedPayments.ShouldBeFalse();
        provider.Metadata.WebhookPath.ShouldBe("/umbraco/merchello/webhooks/payments/shoppay");
    }

    [Fact]
    public void GetAvailablePaymentMethods_ReturnsShopPayWidgetMethod()
    {
        var provider = CreateProvider();

        var methods = provider.GetAvailablePaymentMethods();

        methods.Count.ShouldBe(1);
        var method = methods[0];
        method.Alias.ShouldBe("shoppay");
        method.DisplayName.ShouldBe("Shop Pay");
        method.IntegrationType.ShouldBe(PaymentIntegrationType.Widget);
        method.IconHtml.ShouldBe(ProviderBrandLogoCatalog.ShopPay);
        method.CheckoutIconHtml.ShouldBe(ProviderBrandLogoCatalog.ShopPay);
        method.ShowInCheckoutByDefault.ShouldBeTrue();
        method.DefaultSortOrder.ShouldBe(15);
        method.MethodType.ShouldBe("shop-pay");
        method.IsExpressCheckout.ShouldBeFalse();
    }

    [Fact]
    public async Task GetConfigurationFieldsAsync_ReturnsExpectedFieldsWith2026_10Default()
    {
        var provider = CreateProvider();

        var fields = (await provider.GetConfigurationFieldsAsync()).ToList();

        fields.Count.ShouldBe(7);

        var shopDomain = fields.FirstOrDefault(f => f.Key == "shopDomain");
        shopDomain.ShouldNotBeNull();
        shopDomain.FieldType.ShouldBe(ConfigurationFieldType.Text);
        shopDomain.IsRequired.ShouldBeTrue();

        var shopId = fields.FirstOrDefault(f => f.Key == "shopId");
        shopId.ShouldNotBeNull();
        shopId.FieldType.ShouldBe(ConfigurationFieldType.Text);
        shopId.IsRequired.ShouldBeTrue();

        var clientId = fields.FirstOrDefault(f => f.Key == "clientId");
        clientId.ShouldNotBeNull();
        clientId.FieldType.ShouldBe(ConfigurationFieldType.Text);
        clientId.IsRequired.ShouldBeTrue();

        var storefrontToken = fields.FirstOrDefault(f => f.Key == "storefrontAccessToken");
        storefrontToken.ShouldNotBeNull();
        storefrontToken.FieldType.ShouldBe(ConfigurationFieldType.Password);
        storefrontToken.IsSensitive.ShouldBeTrue();
        storefrontToken.IsRequired.ShouldBeTrue();

        var adminToken = fields.FirstOrDefault(f => f.Key == "adminAccessToken");
        adminToken.ShouldNotBeNull();
        adminToken.FieldType.ShouldBe(ConfigurationFieldType.Password);
        adminToken.IsSensitive.ShouldBeTrue();
        adminToken.IsRequired.ShouldBeFalse();

        var webhookSecret = fields.FirstOrDefault(f => f.Key == "webhookSecret");
        webhookSecret.ShouldNotBeNull();
        webhookSecret.FieldType.ShouldBe(ConfigurationFieldType.Password);
        webhookSecret.IsSensitive.ShouldBeTrue();
        webhookSecret.IsRequired.ShouldBeFalse();

        var apiVersion = fields.FirstOrDefault(f => f.Key == "apiVersion");
        apiVersion.ShouldNotBeNull();
        apiVersion.FieldType.ShouldBe(ConfigurationFieldType.Text);
        apiVersion.IsRequired.ShouldBeFalse();
        apiVersion.DefaultValue.ShouldBe("2026-10");
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("2026-02")]
    [InlineData("2026-13")]
    [InlineData("../admin")]
    public async Task ConfigureAsync_InvalidApiVersion_FallsBackToDefault2026_10(string badVersion)
    {
        string? capturedUrl = null;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            capturedUrl = req.RequestUri!.ToString();
            return Task.FromResult(StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                {
                  "data": {
                    "shopPayPaymentRequestSessionCreate": {
                      "shopPayPaymentRequestSession": {
                        "token": "sp_tok_1",
                        "sourceIdentifier": "inv-1",
                        "checkoutUrl": "https://shop.app/checkout/sp_tok_1"
                      },
                      "userErrors": []
                    }
                  }
                }
                """));
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig(apiVersion: badVersion));

        var result = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            Amount = 10m,
            Currency = "USD",
            ReturnUrl = "https://store.example/return",
            CancelUrl = "https://store.example/cancel"
        });

        result.Success.ShouldBeTrue();
        capturedUrl.ShouldBe("https://demo-store.myshopify.com/api/2026-10/graphql.json");
    }

    [Fact]
    public async Task UnconfiguredProvider_FailsClosedOnAllOperations()
    {
        var provider = CreateProvider();
        var invoiceId = Guid.NewGuid();

        var sessionResult = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = invoiceId,
            Amount = 49.99m,
            Currency = "USD",
            ReturnUrl = "https://store.example/return",
            CancelUrl = "https://store.example/cancel"
        });
        sessionResult.Success.ShouldBeFalse();

        var processResult = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "shoppay",
            SessionId = "sp_tok_1"
        });
        processResult.Success.ShouldBeFalse();

        var refundResult = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "sp_tok_1",
            Amount = 10m,
            CurrencyCode = "USD"
        });
        refundResult.Success.ShouldBeFalse();

        var webhookValid = await provider.ValidateWebhookAsync("{}", new Dictionary<string, string>());
        webhookValid.ShouldBeFalse();
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_Uses2026_10SchemaWithoutPaymentRequestArgumentAndIncludesLocale()
    {
        HttpRequestMessage? capturedRequest = null;
        string? capturedBody = null;
        var invoiceId = Guid.NewGuid();

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            capturedRequest = req;
            capturedBody = req.Content is not null ? await req.Content.ReadAsStringAsync() : null;
            var json = $$"""
                {
                  "data": {
                    "shopPayPaymentRequestSessionCreate": {
                      "shopPayPaymentRequestSession": {
                        "token": "sp_sess_tok_999",
                        "sourceIdentifier": "{{invoiceId}}",
                        "checkoutUrl": "https://shop.app/checkout/sp_sess_tok_999"
                      },
                      "userErrors": []
                    }
                  }
                }
                """;
            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, json);
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig(
            shopDomain: "https://demo-store.myshopify.com/",
            shopId: "987654321",
            clientId: "client_abc",
            storefrontAccessToken: "sf_secret_token",
            apiVersion: "2026-10",
            isTestMode: true));

        var result = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = invoiceId,
            MethodAlias = "shoppay",
            Amount = 129.95m,
            Currency = "usd",
            Locale = "en_GB",
            Description = "Order #500",
            ReturnUrl = "https://store.example/return",
            CancelUrl = "https://store.example/cancel"
        });

        result.Success.ShouldBeTrue();
        result.IntegrationType.ShouldBe(PaymentIntegrationType.Widget);
        result.ProviderAlias.ShouldBe("shoppay");
        result.MethodAlias.ShouldBe("shoppay");
        result.AdapterUrl.ShouldBe("/App_Plugins/Merchello/js/checkout/adapters/shoppay-payment-adapter.js");
        result.JavaScriptSdkUrl.ShouldBe("https://cdn.shopify.com/shopifycloud/shop-js/shop-pay-payment-request.js");
        result.ClientToken.ShouldBe("sp_sess_tok_999");
        result.SessionId.ShouldBe("sp_sess_tok_999");

        result.SdkConfiguration.ShouldNotBeNull();
        result.SdkConfiguration["shopId"].ShouldBe(987654321L);
        result.SdkConfiguration["clientId"].ShouldBe("client_abc");
        result.SdkConfiguration["token"].ShouldBe("sp_sess_tok_999");
        result.SdkConfiguration["checkoutUrl"].ShouldBe("https://shop.app/checkout/sp_sess_tok_999");
        result.SdkConfiguration["sourceIdentifier"].ShouldBe(invoiceId.ToString());
        result.SdkConfiguration["orderId"].ShouldBe("sp_sess_tok_999");
        result.SdkConfiguration["amount"].ShouldBe(129.95m);
        result.SdkConfiguration["currency"].ShouldBe("USD");
        result.SdkConfiguration["locale"].ShouldBe("en-GB");
        result.SdkConfiguration["debug"].ShouldBe(true);

        capturedRequest.ShouldNotBeNull();
        capturedRequest.Method.ShouldBe(HttpMethod.Post);
        capturedRequest.RequestUri!.ToString().ShouldBe("https://demo-store.myshopify.com/api/2026-10/graphql.json");
        capturedRequest.Headers.GetValues("X-Shopify-Storefront-Access-Token").Single().ShouldBe("sf_secret_token");

        capturedBody.ShouldNotBeNull();
        using var doc = JsonDocument.Parse(capturedBody);
        var query = doc.RootElement.GetProperty("query").GetString()!;
        query.ShouldContain("shopPayPaymentRequestSessionCreate(sourceIdentifier: $sourceIdentifier)");
        query.ShouldNotContain("$paymentRequest");
        query.ShouldNotContain("paymentRequest:");
        var vars = doc.RootElement.GetProperty("variables");
        vars.GetProperty("sourceIdentifier").GetString().ShouldStartWith($"{invoiceId}-");
        vars.TryGetProperty("paymentRequest", out _).ShouldBeFalse();
    }

    /// <summary>
    /// Shopify: a source identifier "must be unique for each session". A shopper who tries again gets a new session for the
    /// same invoice, and the order of either one must lead back to that invoice.
    /// </summary>
    [Fact]
    public async Task EachSessionOfAnInvoice_HasItsOwnSourceIdentifier_ThatLeadsBackToTheInvoice()
    {
        List<string> sent = [];
        var provider = CreateProvider(new StubHttpMessageHandler(async (request, ct) =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var variables = body.RootElement.GetProperty("variables");
            if (variables.TryGetProperty("id", out _))
            {
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, $$$"""{"data":{"order":{"id":"gid://shopify/Order/1","sourceIdentifier":"{{{sent[^1]}}}"} } }""");
            }

            sent.Add(variables.GetProperty("sourceIdentifier").GetString()!);
            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, $$$"""
                {"data":{"shopPayPaymentRequestSessionCreate":{"shopPayPaymentRequestSession":{"token":"t{{{sent.Count}}}","sourceIdentifier":"{{{sent[^1]}}}","checkoutUrl":"https://shop.app/1"},"userErrors":[]} } }
                """);
        }));
        await provider.ConfigureAsync(CreateConfig(adminAccessToken: "shpat_admin_123"));
        var invoiceId = Guid.NewGuid();

        for (var i = 1; i <= 2; i++)
        {
            var session = await provider.CreatePaymentSessionAsync(new PaymentRequest
            {
                InvoiceId = invoiceId, Amount = 10m, Currency = "USD", Description = "Order", ReturnUrl = "https://store.example/r", CancelUrl = "https://store.example/c"
            });
            session.SdkConfiguration!["sourceIdentifier"].ShouldBe(sent[^1]);
        }

        sent.Distinct().Count().ShouldBe(2);
        // The second one is what an earlier version sent
        foreach (var source in new[] { sent[0], invoiceId.ToString() })
        {
            (await SendAsync("orders/paid", $$"""{"id":1,"source_identifier":"{{source}}","total_price":"10.00","currency":"USD"}""")).InvoiceId.ShouldBe(invoiceId);
        }

        // This refund does not say where the order came from, so the order is looked up
        (await SendAsync("refunds/create", """{"id":2,"order_id":1,"transactions":[{"id":3,"kind":"refund","status":"success","amount":"5.00","currency":"USD"}]}"""))
            .InvoiceId.ShouldBe(invoiceId);
        (await SendAsync("orders/paid", """{"id":1,"source_identifier":"1234-12-1000","total_price":"10.00","currency":"USD"}""")).InvoiceId.ShouldBeNull();

        Task<WebhookProcessingResult> SendAsync(string topic, string payload) =>
            provider.ProcessWebhookAsync(payload, new Dictionary<string, string> { ["X-Shopify-Topic"] = topic, ["X-Shopify-Webhook-Id"] = Guid.NewGuid().ToString() });
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_WhenGraphQlUserErrorsReturned_ReturnsFailedResult()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                {
                  "data": {
                    "shopPayPaymentRequestSessionCreate": {
                      "shopPayPaymentRequestSession": null,
                      "userErrors": [
                        { "field": ["sourceIdentifier"], "message": "Duplicate source identifier", "code": "INVALID" }
                      ]
                    }
                  }
                }
                """)));

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            Amount = 19.99m,
            Currency = "USD",
            ReturnUrl = "https://store.example/return",
            CancelUrl = "https://store.example/cancel"
        });

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldBe("Duplicate source identifier");
        result.ErrorCode.ShouldBe("INVALID");
    }

    [Theory]
    [InlineData("COMPLETED", true, PaymentResultStatus.Completed)]
    [InlineData("ready", true, PaymentResultStatus.Pending)]
    [InlineData("PENDING", true, PaymentResultStatus.Pending)]
    [InlineData("PROCESSING", true, PaymentResultStatus.Pending)]
    [InlineData("FAILED", false, PaymentResultStatus.Failed)]
    [InlineData("action_required", true, PaymentResultStatus.Pending)]
    public async Task ProcessPaymentAsync_SubmitsSessionUsing2026_10ProcessingStatusAndMandatoryLocale(
        string processingState,
        bool expectedSuccess,
        PaymentResultStatus expectedStatus)
    {
        string? capturedBody = null;
        string? capturedIdempotencyHeader = null;

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            var body = req.Content is not null ? await req.Content.ReadAsStringAsync() : null;
            if (body?.Contains("shopPayPaymentRequestReceipt(") == true)
            {
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, "{}"); // The order is looked up after the charge
            }

            capturedBody = body;
            capturedIdempotencyHeader = req.Headers.TryGetValues("Idempotency-Key", out var vals)
                ? vals.SingleOrDefault()
                : null;
            var json = $$"""
                {
                  "data": {
                    "shopPayPaymentRequestSessionSubmit": {
                      "paymentRequestReceipt": {
                        "token": "sp_receipt_abc",
                        "processingStatusType": "{{processingState}}"
                      },
                      "userErrors": []
                    }
                  }
                }
                """;
            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, json);
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            ProviderAlias = "shoppay",
            SessionId = "sp_sess_abc",
            PaymentMethodToken = """{"type":"shop_pay"}""",
            IdempotencyKey = "idem-submit-42",
            Amount = 75.00m,
            CurrencyCode = "USD",
            Metadata = new Dictionary<string, string> { ["locale"] = "en-US" }
        });

        result.Success.ShouldBe(expectedSuccess);
        result.Status.ShouldBe(expectedStatus);

        if (expectedSuccess)
        {
            result.TransactionId.ShouldBe("sp_receipt_abc");
        }

        capturedIdempotencyHeader.ShouldBe("idem-submit-42");
        capturedBody.ShouldNotBeNull();
        using var doc = JsonDocument.Parse(capturedBody);
        var query = doc.RootElement.GetProperty("query").GetString()!;
        query.ShouldContain("$paymentRequest: ShopPayPaymentRequestInput!");
        query.ShouldContain("processingStatusType");
        query.ShouldNotContain("processingStatus {");
        var vars = doc.RootElement.GetProperty("variables");
        vars.GetProperty("token").GetString().ShouldBe("sp_sess_abc");
        vars.GetProperty("idempotencyKey").GetString().ShouldBe("idem-submit-42");
        var pr = vars.GetProperty("paymentRequest");
        pr.GetProperty("locale").GetString().ShouldBe("en-US");
        pr.GetProperty("presentmentCurrency").GetString().ShouldBe("USD");
        pr.GetProperty("total").GetProperty("amount").GetString().ShouldBe("75.00");
        pr.GetProperty("paymentMethod").GetString().ShouldBe("""{"type":"shop_pay"}""");
        vars.TryGetProperty("paymentMethodData", out _).ShouldBeFalse();
    }

    /// <summary>
    /// The answer to a charge and its webhook name the same Shopify order. A lookup that fails leaves the charge as it is.
    /// </summary>
    [Theory]
    [InlineData("""{"data":{"shopPayPaymentRequestReceipt":{"order":{"id":"gid://shopify/Order/9001002003"}}}}""", true)]
    [InlineData("""{"data":{"shopPayPaymentRequestReceipt":{"order":null}}}""", false)]
    [InlineData(null, false)]
    public async Task ACharge_HasTheSameReferenceAsItsWebhook(string? lookup, bool isFound)
    {
        var provider = CreateProvider(new StubHttpMessageHandler(async (request, _) =>
            (await request.Content!.ReadAsStringAsync()).Contains("shopPayPaymentRequestReceipt(")
                ? StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, lookup ?? throw new HttpRequestException("No connection."))
                : StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                    {"data":{"shopPayPaymentRequestSessionSubmit":{"paymentRequestReceipt":{"token":"rcpt_1","processingStatusType":"COMPLETED"},"userErrors":[]}}}
                    """)));
        await provider.ConfigureAsync(CreateConfig());

        var charge = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = Guid.NewGuid(), ProviderAlias = "shoppay", SessionId = "sp_sess_abc", Amount = 75m, CurrencyCode = "USD"
        });
        var webhook = await provider.ProcessWebhookAsync(
            """{"id":9001002003,"checkout_token":"chk_1","currency":"USD","total_price":"75.00"}""",
            new Dictionary<string, string> { ["X-Shopify-Topic"] = "orders/paid" });

        (charge.Status, charge.TransactionId).ShouldBe((PaymentResultStatus.Completed, "rcpt_1"));
        (webhook.TransactionId, webhook.GatewayReference).ShouldBe(("chk_1", "gid://shopify/Order/9001002003"));
        charge.GatewayReference.ShouldBe(isFound ? webhook.GatewayReference : null);
    }

    [Fact]
    public async Task ProcessPaymentAsync_WhenIdempotencyKeyOmitted_UsesDeterministicSha256KeyAndDefaultLocale()
    {
        var invoiceId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        List<string?> capturedKeys = [];
        string? capturedLocale = null;

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            capturedKeys.Add(req.Headers.TryGetValues("Idempotency-Key", out var vals) ? vals.SingleOrDefault() : null);
            var body = await req.Content!.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            capturedLocale = doc.RootElement.GetProperty("variables").GetProperty("paymentRequest").GetProperty("locale").GetString();

            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                {
                  "data": {
                    "shopPayPaymentRequestSessionSubmit": {
                      "paymentRequestReceipt": {
                        "token": "sp_receipt_legacy",
                        "processingStatusType": "PROCESSING"
                      },
                      "userErrors": []
                    }
                  }
                }
                """);
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var req = new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "shoppay",
            SessionId = "sp_tok_deterministic",
            Amount = 42.00m,
            CurrencyCode = "USD"
        };

        var r1 = await provider.ProcessPaymentAsync(req);
        var r2 = await provider.ProcessPaymentAsync(req);

        r1.Success.ShouldBeTrue();
        r1.Status.ShouldBe(PaymentResultStatus.Pending);
        r2.Success.ShouldBeTrue();

        capturedLocale.ShouldBe("en");
        capturedKeys.Count.ShouldBe(2);
        capturedKeys[0].ShouldNotBeNullOrWhiteSpace();
        capturedKeys[0].ShouldBe(capturedKeys[1]);
        capturedKeys[0]!.ShouldStartWith($"sp_{invoiceId:N}_");
        capturedKeys[0].ShouldBe(ShopPayPaymentProvider.BuildDeterministicIdempotencyKey(invoiceId, "sp_tok_deterministic"));
    }

    [Fact]
    public async Task RefundPaymentAsync_WhenAdminAccessTokenMissing_FailsClosedWithoutHttpCalls()
    {
        var httpCalled = false;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            httpCalled = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig(adminAccessToken: null));

        var result = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "sp_receipt_1",
            Amount = 20m,
            CurrencyCode = "USD"
        });

        httpCalled.ShouldBeFalse();
        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNullOrEmpty();
        result.ErrorMessage!.ShouldContain("Admin API");
    }

    [Fact]
    public async Task RefundPaymentAsync_QueriesReceiptAndExecutesRefundCreateMutation()
    {
        List<string> requestUrls = [];
        List<string> requestBodies = [];
        List<string?> idempotencyKeys = [];

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            requestUrls.Add(req.RequestUri!.ToString());
            req.Headers.GetValues("X-Shopify-Access-Token").Single().ShouldBe("shpat_admin_secret");
            idempotencyKeys.Add(req.Headers.TryGetValues("Idempotency-Key", out var k) ? k.SingleOrDefault() : null);

            var body = await req.Content!.ReadAsStringAsync();
            requestBodies.Add(body);

            if (body.Contains("shopPayPaymentRequestReceipt", StringComparison.Ordinal))
            {
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                    {
                      "data": {
                        "shopPayPaymentRequestReceipt": {
                          "token": "sp_receipt_555",
                          "order": {
                            "id": "gid://shopify/Order/555001",
                            "currencyCode": "USD",
                            "transactions": [
                              {
                                "id": "gid://shopify/OrderTransaction/777001",
                                "kind": "CAPTURE",
                                "status": "SUCCESS",
                                "gateway": "shopify_payments",
                                "amountSet": {
                                  "presentmentMoney": { "amount": "99.00", "currencyCode": "USD" }
                                }
                              }
                            ]
                          }
                        }
                      }
                    }
                    """);
            }

            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                {
                  "data": {
                    "refundCreate": {
                      "refund": {
                        "id": "gid://shopify/Refund/888001",
                        "totalRefundedSet": {
                          "presentmentMoney": { "amount": "25.50", "currencyCode": "USD" }
                        }
                      },
                      "userErrors": []
                    }
                  }
                }
                """);
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig(adminAccessToken: "shpat_admin_secret"));

        var result = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "sp_receipt_555",
            Amount = 25.50m,
            CurrencyCode = "USD",
            Reason = "Partial return",
            IdempotencyKey = "idem-sp-ref-1"
        });

        result.Success.ShouldBeTrue();
        result.RefundTransactionId.ShouldBe("gid://shopify/Refund/888001");
        result.AmountRefunded.ShouldBe(25.50m);

        requestUrls.Count.ShouldBe(2);
        requestUrls[0].ShouldBe("https://demo-store.myshopify.com/admin/api/2026-10/graphql.json");
        requestUrls[1].ShouldBe("https://demo-store.myshopify.com/admin/api/2026-10/graphql.json");
        idempotencyKeys[1].ShouldBe("idem-sp-ref-1");

        using var refundDoc = JsonDocument.Parse(requestBodies[1]);
        refundDoc.RootElement.GetProperty("query").GetString()!.ShouldContain("refundCreate(input: $input) @idempotent(key: $idempotencyKey)");
        refundDoc.RootElement.GetProperty("variables").GetProperty("idempotencyKey").GetString().ShouldBe("idem-sp-ref-1");
        var input = refundDoc.RootElement.GetProperty("variables").GetProperty("input");
        input.GetProperty("orderId").GetString().ShouldBe("gid://shopify/Order/555001");
        input.GetProperty("currency").GetString().ShouldBe("USD");
        input.GetProperty("note").GetString().ShouldBe("Partial return");
        var tx = input.GetProperty("transactions")[0];
        tx.GetProperty("parentId").GetString().ShouldBe("gid://shopify/OrderTransaction/777001");
        tx.GetProperty("amount").GetString().ShouldBe("25.50");
        tx.GetProperty("kind").GetString().ShouldBe("REFUND");
    }

    [Fact]
    public async Task RefundPaymentAsync_WhenCurrencyCannotBeResolved_FailsClosedWithoutUsdFallback()
    {
        var callCount = 0;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            callCount++;
            return Task.FromResult(StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                {
                  "data": {
                    "shopPayPaymentRequestReceipt": {
                      "token": "sp_receipt_nocurr",
                      "order": {
                        "id": "gid://shopify/Order/555002",
                        "currencyCode": null,
                        "transactions": [
                          {
                            "id": "gid://shopify/OrderTransaction/777002",
                            "kind": "SALE",
                            "status": "SUCCESS",
                            "gateway": "shopify_payments"
                          }
                        ]
                      }
                    }
                  }
                }
                """));
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig(adminAccessToken: "shpat_admin_secret"));

        var result = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "sp_receipt_nocurr",
            Amount = 10m,
            CurrencyCode = null
        });

        result.Success.ShouldBeFalse();
        result.ErrorMessage!.ShouldContain("Currency");
        callCount.ShouldBe(1); // Must NOT invoke refundCreate
    }

    [Fact]
    public async Task RefundPaymentAsync_WhenNoSuccessfulCaptureOrSaleParentExists_FailsClosedWithoutNodes0Fallback()
    {
        var callCount = 0;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            callCount++;
            return Task.FromResult(StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                {
                  "data": {
                    "shopPayPaymentRequestReceipt": {
                      "token": "sp_receipt_noparent",
                      "order": {
                        "id": "gid://shopify/Order/555003",
                        "currencyCode": "USD",
                        "transactions": [
                          {
                            "id": "gid://shopify/OrderTransaction/777003",
                            "kind": "AUTHORIZATION",
                            "status": "SUCCESS",
                            "gateway": "shopify_payments",
                            "amountSet": {
                              "presentmentMoney": { "amount": "50.00", "currencyCode": "USD" }
                            }
                          },
                          {
                            "id": "gid://shopify/OrderTransaction/777004",
                            "kind": "CAPTURE",
                            "status": "FAILURE",
                            "gateway": "shopify_payments"
                          }
                        ]
                      }
                    }
                  }
                }
                """));
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig(adminAccessToken: "shpat_admin_secret"));

        var result = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "sp_receipt_noparent",
            Amount = 50m,
            CurrencyCode = "USD"
        });

        result.Success.ShouldBeFalse();
        result.ErrorMessage!.ShouldContain("CAPTURE or SALE");
        callCount.ShouldBe(1); // Must NOT invoke refundCreate
    }

    [Fact]
    public async Task ValidateWebhookAsync_VerifiesBase64HmacShopDomainAndTestModeSkipGuard()
    {
        const string secret = "shopify_app_client_secret";
        const string payload = """{"id":12345,"total_price":"49.99","currency":"USD"}""";

        var provider = CreateProvider();
        await provider.ConfigureAsync(CreateConfig(
            shopDomain: "demo-store.myshopify.com",
            webhookSecret: secret,
            isTestMode: false));

        var validHmac = ComputeShopifyHmac(secret, payload);
        (await provider.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["x-shopify-hmac-sha256"] = validHmac,
            ["X-Shopify-Shop-Domain"] = "DEMO-STORE.myshopify.com"
        })).ShouldBeTrue();

        // Cross-store replay with valid HMAC but mismatched shop domain MUST be rejected
        (await provider.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["X-Shopify-Hmac-Sha256"] = validHmac,
            ["X-Shopify-Shop-Domain"] = "other-merchant.myshopify.com"
        })).ShouldBeFalse();

        // Missing X-Shopify-Shop-Domain when ShopDomain is configured MUST fail closed
        (await provider.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["X-Shopify-Hmac-Sha256"] = validHmac
        })).ShouldBeFalse();

        // Tampered payload rejected
        (await provider.ValidateWebhookAsync(payload + "x", new Dictionary<string, string>
        {
            ["X-Shopify-Hmac-Sha256"] = validHmac
        })).ShouldBeFalse();

        // Wrong HMAC rejected
        (await provider.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["X-Shopify-Hmac-Sha256"] = Convert.ToBase64String(new byte[32])
        })).ShouldBeFalse();

        // Missing HMAC header rejected
        (await provider.ValidateWebhookAsync(payload, new Dictionary<string, string>())).ShouldBeFalse();

        // Skip validation rejected in production mode
        (await provider.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["X-Merchello-Skip-Validation"] = "true"
        })).ShouldBeFalse();

        // Skip validation allowed ONLY when IsTestMode == true
        await provider.ConfigureAsync(CreateConfig(webhookSecret: null, isTestMode: true));
        (await provider.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["X-Merchello-Skip-Validation"] = "true"
        })).ShouldBeTrue();
    }

    [Fact]
    public async Task ProcessWebhookAsync_HandlesOrdersPaidCancelledAndRefundsCreateWithGidNormalization()
    {
        var provider = CreateProvider();
        await provider.ConfigureAsync(CreateConfig(adminAccessToken: null));

        // 1. orders/paid with note_attributes invoiceId and total_price_set
        var paidInvoiceId = Guid.NewGuid();
        var paidPayload = $$"""
            {
              "id": 10001,
              "checkout_token": "chk_tok_paid_1",
              "total_price": "149.95",
              "currency": "USD",
              "presentment_currency": "GBP",
              "total_price_set": {
                "shop_money": { "amount": "149.95", "currency_code": "USD" },
                "presentment_money": { "amount": "118.50", "currency_code": "GBP" }
              },
              "note_attributes": [
                { "name": "invoiceId", "value": "{{paidInvoiceId}}" }
              ]
            }
            """;

        var paidResult = await provider.ProcessWebhookAsync(paidPayload, new Dictionary<string, string>
        {
            ["X-Shopify-Topic"] = "orders/paid",
            ["X-Shopify-Webhook-Id"] = "wh_paid_001"
        });

        paidResult.Success.ShouldBeTrue();
        paidResult.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        paidResult.EventId.ShouldBe("wh_paid_001");
        paidResult.TransactionId.ShouldBe("chk_tok_paid_1");
        paidResult.InvoiceId.ShouldBe(paidInvoiceId);
        paidResult.Amount.ShouldBe(118.50m);
        paidResult.CurrencyCode.ShouldBe("GBP");

        // 2. orders/cancelled with source_identifier invoiceId
        var cancelledInvoiceId = Guid.NewGuid();
        var cancelledPayload = $$"""
            {
              "id": 10002,
              "source_identifier": "{{cancelledInvoiceId}}",
              "total_price": "50.00",
              "currency": "EUR"
            }
            """;

        var cancelledResult = await provider.ProcessWebhookAsync(cancelledPayload, new Dictionary<string, string>
        {
            ["X-Shopify-Topic"] = "orders/cancelled",
            ["X-Shopify-Webhook-Id"] = "wh_cancel_002"
        });

        cancelledResult.Success.ShouldBeTrue();
        cancelledResult.EventType.ShouldBe(WebhookEventType.PaymentCancelled);
        cancelledResult.EventId.ShouldBe("wh_cancel_002");
        cancelledResult.InvoiceId.ShouldBe(cancelledInvoiceId);
        cancelledResult.Amount.ShouldBe(50.00m);
        cancelledResult.CurrencyCode.ShouldBe("EUR");

        // 3. refunds/create normalizes numeric refund ID to gid://shopify/Refund/{id}
        var refundInvoiceId = Guid.NewGuid();
        var refundPayload = $$"""
            {
              "id": 20001,
              "order_id": 10001,
              "checkout_token": "{{refundInvoiceId}}",
              "transactions": [
                { "id": 30001, "kind": "refund", "status": "success", "amount": "20.00", "currency": "USD" },
                { "id": 30002, "kind": "refund", "status": "failure", "amount": "5.00", "currency": "USD" }
              ]
            }
            """;

        var refundResult = await provider.ProcessWebhookAsync(refundPayload, new Dictionary<string, string>
        {
            ["X-Shopify-Topic"] = "refunds/create",
            ["X-Shopify-Webhook-Id"] = "wh_refund_003"
        });

        refundResult.Success.ShouldBeTrue();
        refundResult.EventType.ShouldBe(WebhookEventType.RefundCompleted);
        refundResult.EventId.ShouldBe("wh_refund_003");
        refundResult.TransactionId.ShouldBe("gid://shopify/Refund/20001");
        refundResult.InvoiceId.ShouldBe(refundInvoiceId);
        refundResult.Amount.ShouldBe(20.00m);
        refundResult.CurrencyCode.ShouldBe("USD");
    }

    [Fact]
    public async Task ProcessWebhookAsync_RefundsCreate_AcceptsPendingTransactionsAndReconcilesOrderViaAdminGraphQl()
    {
        var resolvedInvoiceId = Guid.NewGuid();
        string? queriedOrderId = null;

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            queriedOrderId = doc.RootElement.GetProperty("variables").GetProperty("id").GetString();

            var json = $$"""
                {
                  "data": {
                    "order": {
                      "id": "gid://shopify/Order/999001",
                      "sourceIdentifier": "{{resolvedInvoiceId}}",
                      "customAttributes": [],
                      "transactions": [
                        {
                          "id": "gid://shopify/OrderTransaction/444001",
                          "kind": "CAPTURE",
                          "status": "SUCCESS",
                          "paymentId": "pay_ref_orig_777"
                        }
                      ]
                    }
                  }
                }
                """;
            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, json);
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig(adminAccessToken: "shpat_admin_123"));

        // External Shopify admin refund payload without note_attributes or checkout_token, with pending refund transaction
        const string refundPayload = """
            {
              "id": 70001,
              "order_id": 999001,
              "transactions": [
                { "id": 80001, "kind": "refund", "status": "pending", "amount": "15.25", "currency": "GBP" }
              ]
            }
            """;

        var result = await provider.ProcessWebhookAsync(refundPayload, new Dictionary<string, string>
        {
            ["X-Shopify-Topic"] = "refunds/create",
            ["X-Shopify-Webhook-Id"] = "wh_ref_ext_1"
        });

        queriedOrderId.ShouldBe("gid://shopify/Order/999001");
        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(WebhookEventType.RefundCompleted);
        result.TransactionId.ShouldBe("gid://shopify/Refund/70001");
        result.InvoiceId.ShouldBe(resolvedInvoiceId);
        result.OriginalTransactionId.ShouldBe("pay_ref_orig_777");
        result.Amount.ShouldBe(15.25m);
        result.CurrencyCode.ShouldBe("GBP");
    }

    [Fact]
    public async Task ProcessWebhookAsync_DisputesCreateAndUpdate_MapsOpenedResolvedAndInProgress()
    {
        var provider = CreateProvider();
        await provider.ConfigureAsync(CreateConfig(adminAccessToken: null));
        var invoiceId = Guid.NewGuid();

        var createPayload = $$"""
            {
              "id": 55001,
              "order_id": 10055,
              "amount": "95.00",
              "currency": "USD",
              "reason": "fraudulent",
              "status": "needs_response",
              "source_identifier": "{{invoiceId}}"
            }
            """;

        var opened = await provider.ProcessWebhookAsync(createPayload, new Dictionary<string, string>
        {
            ["X-Shopify-Topic"] = "disputes/create",
            ["X-Shopify-Webhook-Id"] = "wh_disp_1"
        });

        opened.Success.ShouldBeTrue();
        opened.EventType.ShouldBe(WebhookEventType.DisputeOpened);
        opened.TransactionId.ShouldBe("gid://shopify/ShopifyPaymentsDispute/55001");
        opened.OriginalTransactionId.ShouldBe("gid://shopify/Order/10055");
        opened.InvoiceId.ShouldBe(invoiceId);
        opened.Amount.ShouldBe(95.00m);
        opened.CurrencyCode.ShouldBe("USD");
        opened.Reason.ShouldBe("fraudulent");

        var wonPayload = $$"""
            {
              "id": 55001,
              "order_id": 10055,
              "amount": "95.00",
              "currency": "USD",
              "reason": "fraudulent",
              "status": "won",
              "source_identifier": "{{invoiceId}}"
            }
            """;

        var resolved = await provider.ProcessWebhookAsync(wonPayload, new Dictionary<string, string>
        {
            ["X-Shopify-Topic"] = "disputes/update",
            ["X-Shopify-Webhook-Id"] = "wh_disp_2",
            ["X-Shopify-Triggered-At"] = "2026-04-01T12:00:00+02:00"
        });

        resolved.Success.ShouldBeTrue();
        resolved.EventType.ShouldBe(WebhookEventType.DisputeResolved);
        resolved.DisputeOutcome.ShouldBe("won");
        resolved.OccurredAtUtc.ShouldBe(new DateTime(2026, 4, 1, 10, 0, 0, DateTimeKind.Utc));

        // The merchant accepts the dispute, so the money is gone. An inquiry that ended with a refund is no chargeback.
        foreach (var (status, outcome) in new[] { ("accepted", "lost"), ("lost", "lost"), ("charge_refunded", "charge_refunded") })
        {
            var ended = await provider.ProcessWebhookAsync(wonPayload.Replace("\"won\"", $"\"{status}\""), new Dictionary<string, string>
            {
                ["X-Shopify-Topic"] = "disputes/update",
                ["X-Shopify-Webhook-Id"] = $"wh_{status}"
            });
            (ended.EventType, ended.DisputeOutcome).ShouldBe((WebhookEventType.DisputeResolved, outcome));
        }

        var reviewPayload = $$"""
            {
              "id": 55001,
              "order_id": 10055,
              "amount": "95.00",
              "currency": "USD",
              "status": "under_review"
            }
            """;

        var inReview = await provider.ProcessWebhookAsync(reviewPayload, new Dictionary<string, string>
        {
            ["X-Shopify-Topic"] = "disputes/update",
            ["X-Shopify-Webhook-Id"] = "wh_disp_3"
        });

        inReview.Success.ShouldBeTrue();
        inReview.EventType.ShouldBe(WebhookEventType.Unknown);
    }

    [Fact]
    public async Task WebhookSimulator_TemplatesAndRoundTrip_ValidateAndProcessCorrectly()
    {
        var provider = CreateProvider();
        await provider.ConfigureAsync(CreateConfig(webhookSecret: "sim_secret_key", isTestMode: true));

        var templates = await provider.GetWebhookEventTemplatesAsync();
        templates.Count.ShouldBe(5);
        templates.ShouldContain(t => t.EventType == "orders/paid" && t.MerchelloEventType == WebhookEventType.PaymentCompleted);
        templates.ShouldContain(t => t.EventType == "orders/cancelled" && t.MerchelloEventType == WebhookEventType.PaymentCancelled);
        templates.ShouldContain(t => t.EventType == "refunds/create" && t.MerchelloEventType == WebhookEventType.RefundCompleted);
        templates.ShouldContain(t => t.EventType == "disputes/create" && t.MerchelloEventType == WebhookEventType.DisputeOpened);
        templates.ShouldContain(t => t.EventType == "disputes/update" && t.MerchelloEventType == WebhookEventType.DisputeResolved);

        var invoiceId = Guid.NewGuid();
        var (payload, headers) = await provider.GenerateTestWebhookPayloadAsync(new TestWebhookParameters
        {
            EventType = "orders/paid",
            TransactionId = "sp_sim_tok_77",
            InvoiceId = invoiceId,
            Amount = 88.40m,
            Currency = "USD"
        });

        headers.ShouldContainKey("X-Shopify-Hmac-Sha256");
        headers.ShouldContainKey("X-Shopify-Topic");
        headers.ShouldContainKey("X-Shopify-Webhook-Id");
        headers.ShouldContainKey("X-Shopify-Shop-Domain");

        (await provider.ValidateWebhookAsync(payload, headers)).ShouldBeTrue();

        var processed = await provider.ProcessWebhookAsync(payload, headers);
        processed.Success.ShouldBeTrue();
        processed.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        processed.TransactionId.ShouldBe("sp_sim_tok_77");
        processed.InvoiceId.ShouldBe(invoiceId);
        processed.Amount.ShouldBe(88.40m);
        processed.CurrencyCode.ShouldBe("USD");
        processed.EventId.ShouldBe(headers["X-Shopify-Webhook-Id"]);
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("sub.localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("10.0.0.1")]
    [InlineData("::1")]
    [InlineData("[::1]")]
    [InlineData("foo.local")]
    [InlineData("foo.internal")]
    [InlineData("metadata.google.internal")]
    [InlineData("intranet")]
    [InlineData("https://169.254.169.254/")]
    [InlineData("demo-store.myshopify.com:8080")]
    [InlineData("user@demo-store.myshopify.com")]
    [InlineData("demo-store.myshopify.com/evil")]
    [InlineData("foo.local.")]
    [InlineData("-bad.myshopify.com")]
    [InlineData("bad\r\n.myshopify.com")]
    [InlineData("shop.example.com")]
    [InlineData("myshopify.com")]
    public async Task NormalizeShopDomain_RejectsLocalIpAndMalformedHostsAndFailsClosed(string invalidDomain)
    {
        ShopPayPaymentProvider.NormalizeShopDomain(invalidDomain).ShouldBeNull();

        var httpCalled = false;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            httpCalled = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig(shopDomain: invalidDomain));

        var result = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            Amount = 25m,
            Currency = "USD",
            ReturnUrl = "https://store.example/return",
            CancelUrl = "https://store.example/cancel"
        });

        result.Success.ShouldBeFalse();
        httpCalled.ShouldBeFalse();
    }

    [Theory]
    [InlineData("my-store.myshopify.com", "my-store.myshopify.com")]
    [InlineData("https://My-Store.MyShopify.com/", "my-store.myshopify.com")]
    public void NormalizeShopDomain_AcceptsValidPublicDomains(string rawDomain, string expectedNormalized)
    {
        ShopPayPaymentProvider.NormalizeShopDomain(rawDomain).ShouldBe(expectedNormalized);
    }

    [Fact]
    public async Task ProcessWebhookAsync_OrderPaid_MultiCurrencyMoneySetAndStrictLegacyCurrencyPairing()
    {
        var provider = CreateProvider();
        await provider.ConfigureAsync(CreateConfig());

        // 1. Prefers total_price_set.presentment_money (amount + currency_code paired together)
        var presentmentInvoiceId = Guid.NewGuid();
        var presentmentPayload = $$"""
            {
              "id": 40001,
              "checkout_token": "chk_mc_1",
              "total_price": "200.00",
              "currency": "USD",
              "presentment_currency": "EUR",
              "total_price_set": {
                "shop_money": { "amount": "200.00", "currency_code": "USD" },
                "presentment_money": { "amount": "184.25", "currency_code": "EUR" }
              },
              "source_identifier": "{{presentmentInvoiceId}}"
            }
            """;

        var presentmentResult = await provider.ProcessWebhookAsync(presentmentPayload, new Dictionary<string, string>
        {
            ["X-Shopify-Topic"] = "orders/paid",
            ["X-Shopify-Webhook-Id"] = "wh_mc_1"
        });

        presentmentResult.Success.ShouldBeTrue();
        presentmentResult.Amount.ShouldBe(184.25m);
        presentmentResult.CurrencyCode.ShouldBe("EUR");

        // 2. Falls back to total_price_set.shop_money when presentment_money is absent
        var shopMoneyInvoiceId = Guid.NewGuid();
        var shopMoneyPayload = $$"""
            {
              "id": 40002,
              "checkout_token": "chk_mc_2",
              "total_price": "200.00",
              "currency": "USD",
              "presentment_currency": "EUR",
              "total_price_set": {
                "shop_money": { "amount": "200.00", "currency_code": "USD" }
              },
              "source_identifier": "{{shopMoneyInvoiceId}}"
            }
            """;

        var shopMoneyResult = await provider.ProcessWebhookAsync(shopMoneyPayload, new Dictionary<string, string>
        {
            ["X-Shopify-Topic"] = "orders/paid",
            ["X-Shopify-Webhook-Id"] = "wh_mc_2"
        });

        shopMoneyResult.Success.ShouldBeTrue();
        shopMoneyResult.Amount.ShouldBe(200.00m);
        shopMoneyResult.CurrencyCode.ShouldBe("USD");

        // 3. When total_price_set is absent, pairs total_price strictly with order.Currency (never presentment_currency)
        var legacyInvoiceId = Guid.NewGuid();
        var legacyPayload = $$"""
            {
              "id": 40003,
              "checkout_token": "chk_mc_3",
              "total_price": "149.95",
              "currency": "USD",
              "presentment_currency": "GBP",
              "source_identifier": "{{legacyInvoiceId}}"
            }
            """;

        var legacyResult = await provider.ProcessWebhookAsync(legacyPayload, new Dictionary<string, string>
        {
            ["X-Shopify-Topic"] = "orders/paid",
            ["X-Shopify-Webhook-Id"] = "wh_mc_3"
        });

        legacyResult.Success.ShouldBeTrue();
        legacyResult.Amount.ShouldBe(149.95m);
        legacyResult.CurrencyCode.ShouldBe("USD");
    }

    [Fact]
    public async Task ProcessWebhookAsync_RefundsCreateWithEmptyOrFailedTransactions_ReturnsUnknownInsteadOfRefundCompleted()
    {
        var provider = CreateProvider();
        await provider.ConfigureAsync(CreateConfig(adminAccessToken: null));

        var emptyTxPayload = """
            {
              "id": 20099,
              "order_id": 10099,
              "transactions": []
            }
            """;

        var emptyResult = await provider.ProcessWebhookAsync(emptyTxPayload, new Dictionary<string, string>
        {
            ["X-Shopify-Topic"] = "refunds/create",
            ["X-Shopify-Webhook-Id"] = "wh_ref_empty"
        });

        emptyResult.Success.ShouldBeTrue();
        emptyResult.EventType.ShouldBe(WebhookEventType.Unknown);

        var failedTxPayload = """
            {
              "id": 20100,
              "order_id": 10099,
              "transactions": [
                {
                  "id": 9001,
                  "kind": "refund",
                  "status": "failure",
                  "amount": "25.00",
                  "currency": "USD"
                }
              ]
            }
            """;

        var failedResult = await provider.ProcessWebhookAsync(failedTxPayload, new Dictionary<string, string>
        {
            ["X-Shopify-Topic"] = "refunds/create",
            ["X-Shopify-Webhook-Id"] = "wh_ref_failed"
        });

        failedResult.Success.ShouldBeTrue();
        failedResult.EventType.ShouldBe(WebhookEventType.Unknown);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadGateway, "{}", true)]
    [InlineData(HttpStatusCode.RequestTimeout, "{}", true)]
    [InlineData(HttpStatusCode.Unauthorized, "{}", false)]
    [InlineData(HttpStatusCode.OK, "<html>proxy</html>", true)]
    [InlineData(HttpStatusCode.OK, """{"errors":[{"message":"Internal error","extensions":{"code":"INTERNAL_SERVER_ERROR"}}]}""", true)]
    [InlineData(HttpStatusCode.OK, """{"errors":[{"message":"Throttled","extensions":{"code":"THROTTLED"}}]}""", false)]
    [InlineData(HttpStatusCode.OK, """{"data":{"shopPayPaymentRequestSessionSubmit":{"paymentRequestReceipt":null,"userErrors":[{"message":"Used","code":"IDEMPOTENCY_KEY_ALREADY_USED"}]}}}""", true)]
    [InlineData(HttpStatusCode.OK, """{"data":{"shopPayPaymentRequestSessionSubmit":{"paymentRequestReceipt":null,"userErrors":[{"message":"Invalid","code":"PAYMENT_REQUEST_INVALID_INPUT"}]}}}""", false)]
    [InlineData(HttpStatusCode.OK, """{"data":{"shopPayPaymentRequestSessionSubmit":{"paymentRequestReceipt":{"token":"r","processingStatusType":"something_new"},"userErrors":[]}}}""", true)]
    [InlineData(HttpStatusCode.OK, """{"data":{"shopPayPaymentRequestSessionSubmit":{"paymentRequestReceipt":{"token":"r","processingStatusType":"failed"},"userErrors":[]}}}""", false)]
    public async Task ProcessPaymentAsync_WhenNotPaid_SeparatesUnknownOutcomesFromRefusals(
        HttpStatusCode statusCode,
        string body,
        bool expectedTransient)
    {
        var result = await SubmitSessionAsync(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(StubHttpMessageHandler.JsonResponse(statusCode, body))));

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBe(expectedTransient);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessPaymentAsync_WhenSubmissionDoesNotComplete_ReportsUnknownOutcome(bool timedOut)
    {
        var result = await SubmitSessionAsync(new StubHttpMessageHandler((_, _) => throw (timedOut
            ? (Exception)new TaskCanceledException("The request timed out.")
            : new HttpRequestException("Connection reset."))));

        result.IsTransientFailure.ShouldBeTrue();
    }

    [Theory]
    [InlineData("PENDING", true)]
    [InlineData("FAILURE", false)]
    public async Task RefundPaymentAsync_UsesRefundTransactionStatusAndNeverRecordsZero(string transactionStatus, bool expectedSuccess)
    {
        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            var body = await req.Content!.ReadAsStringAsync();
            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, body.Contains("refundCreate", StringComparison.Ordinal)
                ? $$"""
                    {
                      "data": {
                        "refundCreate": {
                          "refund": {
                            "id": "gid://shopify/Refund/888002",
                            "transactions": { "nodes": [ { "status": "{{transactionStatus}}" } ] },
                            "totalRefundedSet": { "presentmentMoney": { "amount": "0.00", "currencyCode": "USD" } }
                          },
                          "userErrors": []
                        }
                      }
                    }
                    """
                : """
                    {
                      "data": {
                        "order": {
                          "id": "gid://shopify/Order/555009",
                          "currencyCode": "USD",
                          "transactions": [ { "id": "gid://shopify/OrderTransaction/777009", "kind": "SALE", "status": "SUCCESS", "gateway": "shopify_payments" } ]
                        }
                      }
                    }
                    """);
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "gid://shopify/Order/555009",
            Amount = 12.50m,
            CurrencyCode = "USD"
        });

        result.Success.ShouldBe(expectedSuccess);
        if (expectedSuccess)
        {
            result.AmountRefunded.ShouldBe(12.50m);
        }
    }

    private async Task<PaymentResult> SubmitSessionAsync(StubHttpMessageHandler handler)
    {
        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        return await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            ProviderAlias = "shoppay",
            SessionId = "sp_sess_abc",
            Amount = 75m,
            CurrencyCode = "USD"
        });
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            handler(request, cancellationToken);

        public static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json) =>
            new(statusCode)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
    }
}
