using System.Globalization;
using System.Net;
using System.Text;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Stripe;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Providers.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Stripe;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

/// <summary>
/// Comprehensive unit tests for <see cref="StripePaymentProvider"/> covering configuration lifecycle,
/// Stripe.net 53.2.1 (Endive) payloads, capture/refund validation, webhooks, express checkout,
/// payment links, subscriptions, error sanitization, and multi-currency math.
/// </summary>
public class StripePaymentProviderTests
{
    private const string TestWebhookSecret = "whsec_test_enterprise_audit_secret";

    private static ICurrencyService CreateCurrencyService()
        => new CurrencyService(Options.Create(new MerchelloSettings
        {
            StoreCurrencyCode = "USD",
            DefaultRounding = MidpointRounding.AwayFromZero
        }));

    private static StripeHarness CreateHarness(
        Func<HttpRequestMessage, string?, CancellationToken, Task<HttpResponseMessage>>? responder = null)
    {
        var handler = new StubHttpMessageHandler(responder);
        var httpClient = new HttpClient(handler);
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient("Stripe")).Returns(httpClient);

        var provider = new StripePaymentProvider(
            CreateCurrencyService(),
            NullLogger<StripePaymentProvider>.Instance,
            factoryMock.Object);

        return new StripeHarness(provider, handler, httpClient, factoryMock);
    }

    private static PaymentProviderConfiguration CreateConfig(
        string secretKey = "sk_test_123456",
        string publishableKey = "pk_test_123456",
        string webhookSecret = TestWebhookSecret,
        string? captureMode = null)
    {
        var values = new Dictionary<string, string>
        {
            ["secretKey"] = secretKey,
            ["publishableKey"] = publishableKey,
            ["webhookSecret"] = webhookSecret
        };

        if (captureMode is not null)
        {
            values["captureMode"] = captureMode;
        }

        return new PaymentProviderConfiguration(values);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json)
        => new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private static Dictionary<string, string> ParseFormBody(string? body)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(body))
        {
            return result;
        }

        foreach (var pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            if (idx < 0)
            {
                result[Uri.UnescapeDataString(pair.Replace('+', ' '))] = string.Empty;
                continue;
            }

            result[Uri.UnescapeDataString(pair[..idx].Replace('+', ' '))] =
                Uri.UnescapeDataString(pair[(idx + 1)..].Replace('+', ' '));
        }

        return result;
    }

    private static Dictionary<string, string> BuildSignedHeaders(string payload, string secret = TestWebhookSecret)
    {
        var signatureHeader = EventUtility.GenerateSignatureHeader(payload, secret);
        return new Dictionary<string, string>
        {
            ["Stripe-Signature"] = signatureHeader
        };
    }

    #region Configuration & Lifecycle Tests

    [Fact]
    public async Task GetConfigurationFieldsAsync_IncludesCaptureModeFieldWithAutomaticAndManualOptions()
    {
        using var harness = CreateHarness();

        var fields = (await harness.Provider.GetConfigurationFieldsAsync()).ToList();

        var captureModeField = fields.Single(f => f.Key == "captureMode");
        captureModeField.FieldType.ShouldBe(ConfigurationFieldType.Select);
        captureModeField.IsRequired.ShouldBeFalse();
        captureModeField.DefaultValue.ShouldBe("automatic");
        captureModeField.Options.ShouldNotBeNull();
        captureModeField.Options!.Select(o => o.Value).ShouldContain("automatic");
        captureModeField.Options!.Select(o => o.Value).ShouldContain("manual");
    }

    [Fact]
    public async Task ConfigureAsync_WhenClearedWithNullOrEmptySecret_ResetsConfigAndBlocksOperations()
    {
        using var harness = CreateHarness();

        await harness.Provider.ConfigureAsync(CreateConfig());
        var configuredExpress = await harness.Provider.GetExpressCheckoutClientConfigAsync("applepay", 25m, "USD");
        configuredExpress.ShouldNotBeNull();

        // Clear with null configuration
        await harness.Provider.ConfigureAsync(null);
        var afterNullExpress = await harness.Provider.GetExpressCheckoutClientConfigAsync("applepay", 25m, "USD");
        afterNullExpress.ShouldBeNull();
        var afterNullSession = await harness.Provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            MethodAlias = "cards-elements",
            Amount = 25m,
            Currency = "USD",
            ReturnUrl = "https://example.com/return",
            CancelUrl = "https://example.com/cancel"
        });
        afterNullSession.Success.ShouldBeFalse();
        (await harness.Provider.ValidateWebhookAsync("{}", new Dictionary<string, string>())).ShouldBeFalse();

        // Re-configure then clear with empty secretKey
        await harness.Provider.ConfigureAsync(CreateConfig());
        await harness.Provider.ConfigureAsync(CreateConfig(secretKey: "   "));
        var afterEmptyKeyExpress = await harness.Provider.GetExpressCheckoutClientConfigAsync("applepay", 25m, "USD");
        afterEmptyKeyExpress.ShouldBeNull();
        var afterEmptyCapture = await harness.Provider.CapturePaymentAsync("pi_123", 10m, "USD");
        afterEmptyCapture.Success.ShouldBeFalse();
    }

    #endregion

    #region Payment Sessions, Endive SDK & Manual Capture

    [Fact]
    public async Task CreatePaymentSessionAsync_RedirectCards_UsesAllowedPaymentMethodTypesManualCaptureAndSavePaymentMethod()
    {
        var customerId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();

        using var harness = CreateHarness((req, _, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/v1/customers/search")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, $$"""
                {
                  "object": "search_result",
                  "has_more": false,
                  "data": [{ "id": "cus_existing", "object": "customer", "metadata": { "merchelloCustomerId": "{{customerId}}" } }]
                }
                """));
            }

            if (path == "/v1/checkout/sessions")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """
                {
                  "id": "cs_test_123",
                  "object": "checkout.session",
                  "url": "https://checkout.stripe.com/c/pay/cs_test_123"
                }
                """));
            }

            throw new InvalidOperationException($"Unexpected request: {req.Method} {req.RequestUri}");
        });

        await harness.Provider.ConfigureAsync(CreateConfig(captureMode: "manual"));

        var result = await harness.Provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = invoiceId,
            MethodAlias = "cards",
            Amount = 49.99m,
            Currency = "USD",
            CustomerId = customerId,
            CustomerEmail = "buyer@example.com",
            SavePaymentMethod = true,
            ReturnUrl = "https://example.com/return",
            CancelUrl = "https://example.com/cancel"
        });

        result.Success.ShouldBeTrue();
        result.SessionId.ShouldBe("cs_test_123");

        var sessionReq = harness.Handler.Requests.Single(r => r.Uri.AbsolutePath == "/v1/checkout/sessions");
        var form = ParseFormBody(sessionReq.Body);
        form["allowed_payment_method_types[0]"].ShouldBe("card");
        form.Keys.Any(k => k.StartsWith("payment_method_types", StringComparison.Ordinal)).ShouldBeFalse();
        form["payment_intent_data[capture_method]"].ShouldBe("manual");
        form["payment_intent_data[setup_future_usage]"].ShouldBe("off_session");
        form["customer"].ShouldBe("cus_existing");
        // Stripe rejects specifying both customer and customer_email
        form.ContainsKey("customer_email").ShouldBeFalse();
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_CardsHosted_SetsAllowRedirectsNeverAndEndiveSdkUrl()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "id": "pi_hosted_1",
              "object": "payment_intent",
              "client_secret": "pi_hosted_1_secret_xyz",
              "amount": 2500,
              "currency": "usd",
              "status": "requires_payment_method"
            }
            """)));

        await harness.Provider.ConfigureAsync(CreateConfig(captureMode: "manual"));

        var result = await harness.Provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            MethodAlias = "cards-hosted",
            Amount = 25m,
            Currency = "USD",
            ReturnUrl = "https://example.com/return",
            CancelUrl = "https://example.com/cancel"
        });

        result.Success.ShouldBeTrue();
        result.JavaScriptSdkUrl.ShouldBe("https://js.stripe.com/endive/stripe.js");

        var form = ParseFormBody(harness.Handler.Requests[0].Body);
        form["automatic_payment_methods[enabled]"].ShouldBe("true");
        form["automatic_payment_methods[allow_redirects]"].ShouldBe("never");
        form["capture_method"].ShouldBe("manual");
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_SanitizesStripeExceptionMessage()
    {
        using var harness = CreateHarness((_, _, _) =>
        {
            var response = JsonResponse(
                HttpStatusCode.BadRequest,
                """
                {
                  "error": {
                    "code": "amount_too_small",
                    "message": "Amount must be at least $0.50 usd",
                    "type": "invalid_request_error"
                  }
                }
                """);
            response.Headers.Add("Request-Id", "req_audit_test_123");
            return Task.FromResult(response);
        });

        await harness.Provider.ConfigureAsync(CreateConfig());

        var result = await harness.Provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            MethodAlias = "cards-elements",
            Amount = 0.10m,
            Currency = "USD",
            ReturnUrl = "https://example.com/return",
            CancelUrl = "https://example.com/cancel"
        });

        result.Success.ShouldBeFalse();
        result.ErrorCode.ShouldBe("amount_too_small");
        result.ErrorMessage.ShouldBe("Amount must be at least $0.50 usd");
        result.ErrorMessage!.ShouldNotContain("Request req_");
    }

    #endregion

    #region Express Checkout & Payment Links

    [Theory]
    [InlineData("applepay", true)]
    [InlineData("googlepay", true)]
    [InlineData("link", true)]
    [InlineData("amazonpay", false)]
    [InlineData("paypal", false)]
    [InlineData("klarna", false)]
    public async Task GetExpressCheckoutClientConfigAsync_AlignsAvailabilityWithInlineSupportedWallets(
        string methodAlias,
        bool expectedAvailable)
    {
        using var harness = CreateHarness();
        await harness.Provider.ConfigureAsync(CreateConfig());

        var config = await harness.Provider.GetExpressCheckoutClientConfigAsync(methodAlias, 50m, "USD");

        config.ShouldNotBeNull();
        config!.IsAvailable.ShouldBe(expectedAvailable);
        config.SdkUrl.ShouldBe("https://js.stripe.com/endive/stripe.js");
    }

    [Fact]
    public async Task ProcessExpressCheckoutAsync_StampsInvoiceIdOntoPaymentIntentMetadataWhenMissing()
    {
        var invoiceId = Guid.NewGuid();
        using var harness = CreateHarness((req, _, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v1/payment_intents/pi_express_1")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """
                {
                  "id": "pi_express_1",
                  "object": "payment_intent",
                  "amount": 4500,
                  "amount_received": 4500,
                  "currency": "usd",
                  "status": "succeeded",
                  "metadata": { "source": "merchello" }
                }
                """));
            }

            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v1/payment_intents/pi_express_1")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, $$"""
                {
                  "id": "pi_express_1",
                  "object": "payment_intent",
                  "amount": 4500,
                  "amount_received": 4500,
                  "currency": "usd",
                  "status": "succeeded",
                  "metadata": { "invoiceId": "{{invoiceId}}" }
                }
                """));
            }

            throw new InvalidOperationException($"Unexpected request: {req.Method} {req.RequestUri}");
        });

        await harness.Provider.ConfigureAsync(CreateConfig());

        var result = await harness.Provider.ProcessExpressCheckoutAsync(new ExpressCheckoutRequest
        {
            BasketId = Guid.NewGuid(),
            MethodAlias = "applepay",
            PaymentToken = "pi_express_1",
            Amount = 45m,
            Currency = "USD",
            CustomerData = new ExpressCheckoutCustomerData { Email = "buyer@example.com" },
            ProviderData = new Dictionary<string, string>
            {
                ["invoiceId"] = invoiceId.ToString()
            }
        });

        result.Success.ShouldBeTrue();
        result.Status.ShouldBe(PaymentResultStatus.Completed);

        var updateReq = harness.Handler.Requests.Single(r =>
            r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/v1/payment_intents/pi_express_1");
        var form = ParseFormBody(updateReq.Body);
        form["metadata[invoiceId]"].ShouldBe(invoiceId.ToString());
    }

    /// <summary>
    /// The shopper's wallet payment was refunded in the meantime. The settlement details are only extra, so when that look-up
    /// fails the refund must still be seen.
    /// </summary>
    [Fact]
    public async Task ProcessExpressCheckoutAsync_RefundedAndSettlementLookupFails_IsNotPaid()
    {
        using var harness = CreateHarness((req, _, _) =>
        {
            if (Uri.UnescapeDataString(req.RequestUri!.Query).Contains("balance_transaction", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.BadRequest, """{ "error": { "type": "invalid_request_error", "message": "No." } }"""));
            }

            var charge = Uri.UnescapeDataString(req.RequestUri.Query).Contains("expand[0]=latest_charge", StringComparison.Ordinal)
                ? """{ "id": "ch_1", "object": "charge", "amount": 4500, "amount_refunded": 4500, "refunded": true }"""
                : "\"ch_1\"";
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, $$"""
            {
              "id": "pi_express_1",
              "object": "payment_intent",
              "amount": 4500,
              "amount_received": 4500,
              "currency": "usd",
              "status": "succeeded",
              "metadata": {},
              "latest_charge": {{charge}}
            }
            """));
        });
        await harness.Provider.ConfigureAsync(CreateConfig());

        var result = await harness.Provider.ProcessExpressCheckoutAsync(new ExpressCheckoutRequest
        {
            BasketId = Guid.NewGuid(),
            MethodAlias = "applepay",
            PaymentToken = "pi_express_1",
            Amount = 45m,
            Currency = "USD",
            CustomerData = new ExpressCheckoutCustomerData { Email = "buyer@example.com" }
        });

        result.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task UpdatePaymentSessionVaultAsync_Save_SetsOffSessionUsageAndCustomerOnTheExistingPaymentIntent()
    {
        var customerId = Guid.NewGuid();
        var invoiceId = Guid.NewGuid();
        using var harness = CreateHarness((req, _, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/v1/customers/search")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, $$"""
                {
                  "object": "search_result",
                  "has_more": false,
                  "data": [{ "id": "cus_existing", "object": "customer", "metadata": { "merchelloCustomerId": "{{customerId}}" } }]
                }
                """));
            }

            if (path == "/v1/payment_intents/pi_vault_1")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, $$"""
                {
                  "id": "pi_vault_1",
                  "object": "payment_intent",
                  "amount": 4500,
                  "currency": "usd",
                  "status": "requires_payment_method",
                  "metadata": { "invoiceId": "{{invoiceId}}" }
                }
                """));
            }

            throw new InvalidOperationException($"Unexpected request: {req.Method} {req.RequestUri}");
        });

        await harness.Provider.ConfigureAsync(CreateConfig());

        var result = await harness.Provider.UpdatePaymentSessionVaultAsync(new PaymentSessionVaultUpdateRequest
        {
            InvoiceId = invoiceId,
            SessionId = "pi_vault_1",
            SavePaymentMethod = true,
            CustomerId = customerId,
            CustomerEmail = "buyer@example.com",
            CustomerName = "Buyer Example"
        });

        result.Success.ShouldBeTrue(result.ErrorMessage);

        var updateReq = harness.Handler.Requests.Single(r =>
            r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/v1/payment_intents/pi_vault_1");
        var form = ParseFormBody(updateReq.Body);
        form["setup_future_usage"].ShouldBe("off_session");
        form["customer"].ShouldBe("cus_existing");
    }

    [Fact]
    public async Task UpdatePaymentSessionVaultAsync_DoNotSave_ClearsSetupFutureUsageWithoutTouchingTheCustomer()
    {
        var invoiceId = Guid.NewGuid();
        using var harness = CreateHarness((req, _, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/v1/payment_intents/pi_vault_2")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, $$"""
                {
                  "id": "pi_vault_2",
                  "object": "payment_intent",
                  "amount": 4500,
                  "currency": "usd",
                  "status": "requires_payment_method",
                  "setup_future_usage": "off_session",
                  "metadata": { "invoiceId": "{{invoiceId}}" }
                }
                """));
            }

            throw new InvalidOperationException($"Unexpected request: {req.Method} {req.RequestUri}");
        });

        await harness.Provider.ConfigureAsync(CreateConfig());

        var result = await harness.Provider.UpdatePaymentSessionVaultAsync(new PaymentSessionVaultUpdateRequest
        {
            InvoiceId = invoiceId,
            SessionId = "pi_vault_2",
            SavePaymentMethod = false,
            CustomerId = Guid.NewGuid(),
            CustomerEmail = "buyer@example.com"
        });

        result.Success.ShouldBeTrue(result.ErrorMessage);

        var updateReq = harness.Handler.Requests.Single(r =>
            r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/v1/payment_intents/pi_vault_2");
        var form = ParseFormBody(updateReq.Body);
        // Stripe clears a value when the key is sent empty; leaving it out would keep the card being saved.
        form.ShouldContainKey("setup_future_usage");
        form["setup_future_usage"].ShouldBeEmpty();
        form.ShouldNotContainKey("customer");
    }

    [Theory]
    [InlineData("cs_test_hosted_session", "requires_payment_method", true)]
    [InlineData("pi_vault_3", "requires_payment_method", false)]
    [InlineData("pi_vault_3", "succeeded", true)]
    [InlineData("pi_vault_3", "processing", true)]
    public async Task UpdatePaymentSessionVaultAsync_NeverChangesAForeignOrFinishedPaymentIntent(
        string sessionId,
        string status,
        bool isSameInvoice)
    {
        var invoiceId = Guid.NewGuid();
        var intentInvoiceId = isSameInvoice ? invoiceId : Guid.NewGuid();
        using var harness = CreateHarness((req, _, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v1/payment_intents/pi_vault_3")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, $$"""
                {
                  "id": "pi_vault_3",
                  "object": "payment_intent",
                  "amount": 4500,
                  "currency": "usd",
                  "status": "{{status}}",
                  "metadata": { "invoiceId": "{{intentInvoiceId}}" }
                }
                """));
            }

            throw new InvalidOperationException($"Unexpected request: {req.Method} {req.RequestUri}");
        });

        await harness.Provider.ConfigureAsync(CreateConfig());

        var result = await harness.Provider.UpdatePaymentSessionVaultAsync(new PaymentSessionVaultUpdateRequest
        {
            InvoiceId = invoiceId,
            SessionId = sessionId,
            SavePaymentMethod = true,
            CustomerId = Guid.NewGuid(),
            CustomerEmail = "buyer@example.com"
        });

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNullOrWhiteSpace();
        harness.Handler.Requests.ShouldNotContain(r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task CreatePaymentLinkAsync_ValidatesPositiveAmountAndSetsSingleUseRestrictionAndPaymentIntentMetadata()
    {
        var invoiceId = Guid.NewGuid();
        using var harness = CreateHarness((req, _, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/v1/prices")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{ "id": "price_123", "object": "price" }"""));
            }

            if (req.RequestUri!.AbsolutePath == "/v1/payment_links")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """
                {
                  "id": "plink_123",
                  "object": "payment_link",
                  "url": "https://buy.stripe.com/test_123"
                }
                """));
            }

            throw new InvalidOperationException($"Unexpected request: {req.Method} {req.RequestUri}");
        });

        await harness.Provider.ConfigureAsync(CreateConfig());

        var zeroResult = await harness.Provider.CreatePaymentLinkAsync(new PaymentLinkRequest
        {
            InvoiceId = invoiceId,
            Amount = 0m,
            Currency = "USD"
        });
        zeroResult.Success.ShouldBeFalse();
        harness.Handler.Requests.ShouldBeEmpty();

        var result = await harness.Provider.CreatePaymentLinkAsync(new PaymentLinkRequest
        {
            InvoiceId = invoiceId,
            Amount = 99.50m,
            Currency = "USD",
            Description = "Order #1001"
        });

        result.Success.ShouldBeTrue();
        result.ProviderLinkId.ShouldBe("plink_123");
        result.PaymentUrl.ShouldBe("https://buy.stripe.com/test_123");

        var linkReq = harness.Handler.Requests.Single(r => r.Uri.AbsolutePath == "/v1/payment_links");
        var form = ParseFormBody(linkReq.Body);
        form["payment_intent_data[metadata][invoiceId]"].ShouldBe(invoiceId.ToString());
        form["payment_intent_data[description]"].ShouldBe("Order #1001");
        form["restrictions[completed_sessions][limit]"].ShouldBe("1");
    }

    #endregion

    #region Capture & Refund Validation

    [Theory]
    [InlineData("", "10.0")]
    [InlineData("   ", "10.0")]
    [InlineData("pi_123", "0.0")]
    [InlineData("pi_123", "-5.0")]
    public async Task CapturePaymentAsync_ValidatesTransactionIdAndAmount(string transactionId, string amountText)
    {
        using var harness = CreateHarness();
        await harness.Provider.ConfigureAsync(CreateConfig());
        var amount = decimal.Parse(amountText, CultureInfo.InvariantCulture);

        var result = await harness.Provider.CapturePaymentAsync(transactionId, amount, "USD");

        result.Success.ShouldBeFalse();
        harness.Handler.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task CapturePaymentAsync_WithCurrencyCode_SkipsGetAndFailsWhenStatusIsNotSucceeded()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "id": "pi_cap_1",
              "object": "payment_intent",
              "amount": 5000,
              "amount_received": 0,
              "currency": "usd",
              "status": "requires_capture"
            }
            """)));

        await harness.Provider.ConfigureAsync(CreateConfig());

        var result = await harness.Provider.CapturePaymentAsync("pi_cap_1", 25m, "USD");

        result.Success.ShouldBeFalse();
        result.ErrorCode.ShouldBe("requires_capture");
        // Must have skipped GET /v1/payment_intents/pi_cap_1 because currencyCode was provided
        harness.Handler.Requests.ShouldHaveSingleItem();
        harness.Handler.Requests[0].Method.ShouldBe(HttpMethod.Post);
        harness.Handler.Requests[0].Uri.AbsolutePath.ShouldBe("/v1/payment_intents/pi_cap_1/capture");
        var form = ParseFormBody(harness.Handler.Requests[0].Body);
        form["amount_to_capture"].ShouldBe("2500");
    }

    [Theory]
    [InlineData("", "10.0")]
    [InlineData("pi_123", "0.0")]
    [InlineData("pi_123", "-1.0")]
    public async Task RefundPaymentAsync_ValidatesTransactionIdAndAmount(string transactionId, string amountText)
    {
        using var harness = CreateHarness();
        await harness.Provider.ConfigureAsync(CreateConfig());
        var amount = decimal.Parse(amountText, CultureInfo.InvariantCulture);

        var result = await harness.Provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = transactionId,
            Amount = amount,
            CurrencyCode = "USD"
        });

        result.Success.ShouldBeFalse();
        harness.Handler.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task RefundPaymentAsync_RoutesChargeIdVsPaymentIntent_UsesProvidedCurrencyAndFailsOnFailedRefundStatus()
    {
        var callCount = 0;
        using var harness = CreateHarness((_, _, _) =>
        {
            callCount++;
            if (callCount == 1)
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """
                {
                  "id": "re_charge_1",
                  "object": "refund",
                  "amount": 1500,
                  "currency": "usd",
                  "status": "succeeded"
                }
                """));
            }

            return Task.FromResult(JsonResponse(HttpStatusCode.OK, """
            {
              "id": "re_failed_2",
              "object": "refund",
              "amount": 2000,
              "currency": "usd",
              "status": "failed",
              "failure_reason": "expired_or_canceled_card"
            }
            """));
        });

        await harness.Provider.ConfigureAsync(CreateConfig());

        var chargeRefund = await harness.Provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "ch_legacy_123",
            Amount = 15m,
            CurrencyCode = "USD"
        });

        chargeRefund.Success.ShouldBeTrue();
        chargeRefund.RefundTransactionId.ShouldBe("re_charge_1");
        chargeRefund.AmountRefunded.ShouldBe(15m);
        var chargeForm = ParseFormBody(harness.Handler.Requests[0].Body);
        chargeForm["charge"].ShouldBe("ch_legacy_123");
        chargeForm.ContainsKey("payment_intent").ShouldBeFalse();
        chargeForm["amount"].ShouldBe("1500");

        var failedRefund = await harness.Provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "pi_modern_456",
            Amount = 20m,
            CurrencyCode = "USD"
        });

        failedRefund.Success.ShouldBeFalse();
        failedRefund.ErrorCode.ShouldBe("expired_or_canceled_card");
        failedRefund.ErrorMessage.ShouldNotBeNull();
        failedRefund.ErrorMessage.ShouldContain("expired_or_canceled_card");
        var piForm = ParseFormBody(harness.Handler.Requests[1].Body);
        piForm["payment_intent"].ShouldBe("pi_modern_456");
        piForm.ContainsKey("charge").ShouldBeFalse();
        // Neither call should have issued an extra GET because CurrencyCode was supplied
        harness.Handler.Requests.Count.ShouldBe(2);
    }

    #endregion

    #region Webhooks

    [Fact]
    public async Task ProcessWebhookAsync_ChargeRefundedWithoutRefundsArray_GeneratesUniquePerEventIdsForPartialRefunds()
    {
        using var harness = CreateHarness();
        await harness.Provider.ConfigureAsync(CreateConfig());

        var invoiceId = Guid.NewGuid();
        var payload1 = $$"""
        {
          "id": "evt_partial_refund_1",
          "object": "event",
          "type": "charge.refunded",
          "data": {
            "object": {
              "id": "ch_shared_1",
              "object": "charge",
              "amount": 10000,
              "amount_refunded": 2000,
              "currency": "usd",
              "payment_intent": "pi_orig_1",
              "metadata": { "invoiceId": "{{invoiceId}}" }
            }
          }
        }
        """;

        var payload2 = $$"""
        {
          "id": "evt_partial_refund_2",
          "object": "event",
          "type": "charge.refunded",
          "data": {
            "object": {
              "id": "ch_shared_1",
              "object": "charge",
              "amount": 10000,
              "amount_refunded": 5000,
              "currency": "usd",
              "payment_intent": "pi_orig_1",
              "metadata": { "invoiceId": "{{invoiceId}}" }
            }
          }
        }
        """;

        var result1 = await harness.Provider.ProcessWebhookAsync(payload1, BuildSignedHeaders(payload1));
        var result2 = await harness.Provider.ProcessWebhookAsync(payload2, BuildSignedHeaders(payload2));

        result1.Success.ShouldBeTrue();
        result1.EventType.ShouldBe(WebhookEventType.RefundCompleted);
        result1.TransactionId.ShouldBe("ch-ref-evt_partial_refund_1");
        result1.Amount.ShouldBe(20m);
        result1.IsCumulativeRefundAmount.ShouldBeTrue();
        result1.OriginalTransactionId.ShouldBe("pi_orig_1");

        result2.Success.ShouldBeTrue();
        result2.EventType.ShouldBe(WebhookEventType.RefundCompleted);
        result2.TransactionId.ShouldBe("ch-ref-evt_partial_refund_2");
        result2.TransactionId.ShouldNotBe(result1.TransactionId);
        result2.Amount.ShouldBe(50m);
        result2.IsCumulativeRefundAmount.ShouldBeTrue();
    }

    [Fact]
    public async Task ProcessWebhookAsync_ChargeRefundedWithoutExpandedRefunds_FetchesCanonicalRefundIdFromApiToPreventDuplicates()
    {
        var invoiceId = Guid.NewGuid();
        using var harness = CreateHarness((req, _, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v1/refunds")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """
                {
                  "object": "list",
                  "data": [
                    {
                      "id": "re_canonical_999",
                      "object": "refund",
                      "amount": 2500,
                      "currency": "usd",
                      "status": "succeeded",
                      "payment_intent": "pi_orig_999"
                    }
                  ]
                }
                """));
            }

            return Task.FromResult(JsonResponse(HttpStatusCode.NotFound, "{}"));
        });
        await harness.Provider.ConfigureAsync(CreateConfig());

        var payload = $$"""
        {
          "id": "evt_charge_ref_fetch",
          "object": "event",
          "type": "charge.refunded",
          "data": {
            "object": {
              "id": "ch_fetch_999",
              "object": "charge",
              "amount": 10000,
              "amount_refunded": 2500,
              "currency": "usd",
              "payment_intent": "pi_orig_999",
              "metadata": { "invoiceId": "{{invoiceId}}" }
            }
          }
        }
        """;

        var result = await harness.Provider.ProcessWebhookAsync(payload, BuildSignedHeaders(payload));

        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(WebhookEventType.RefundCompleted);
        result.TransactionId.ShouldBe("re_canonical_999");
        result.Amount.ShouldBe(25.00m);
        result.IsCumulativeRefundAmount.ShouldBeFalse();
        result.OriginalTransactionId.ShouldBe("pi_orig_999");
        harness.Handler.Requests.ShouldContain(r => r.Method == HttpMethod.Get && r.Uri.AbsolutePath == "/v1/refunds");
    }

    [Theory]
    [InlineData("refund.created", "succeeded", WebhookEventType.RefundCompleted)]
    [InlineData("refund.updated", "succeeded", WebhookEventType.RefundCompleted)]
    [InlineData("refund.created", "pending", WebhookEventType.Unknown)]
    [InlineData("refund.updated", "failed", WebhookEventType.RefundFailed)]
    [InlineData("refund.updated", "canceled", WebhookEventType.RefundFailed)]
    [InlineData("refund.failed", "failed", WebhookEventType.RefundFailed)]
    public async Task ProcessWebhookAsync_RefundCreatedAndUpdated_EmitsRefundCompletedOnlyWhenSucceeded(
        string stripeEventType,
        string refundStatus,
        WebhookEventType expectedEventType)
    {
        using var harness = CreateHarness();
        await harness.Provider.ConfigureAsync(CreateConfig());

        var payload = $$"""
        {
          "id": "evt_ref_1",
          "object": "event",
          "type": "{{stripeEventType}}",
          "data": {
            "object": {
              "id": "re_exact_1",
              "object": "refund",
              "amount": 3500,
              "currency": "gbp",
              "payment_intent": "pi_orig_gbp",
              "charge": "ch_orig_gbp",
              "reason": "requested_by_customer",
              "status": "{{refundStatus}}"
            }
          }
        }
        """;

        var result = await harness.Provider.ProcessWebhookAsync(payload, BuildSignedHeaders(payload));

        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(expectedEventType);
        result.TransactionId.ShouldBe("re_exact_1");
        result.OriginalTransactionId.ShouldBe("pi_orig_gbp");
        if (expectedEventType == WebhookEventType.RefundCompleted)
        {
            result.Amount.ShouldBe(35m);
            result.CurrencyCode.ShouldBe("GBP");
            result.IsCumulativeRefundAmount.ShouldBeFalse();
            result.Reason.ShouldBe("requested_by_customer");
        }
    }

    [Fact]
    public async Task ProcessWebhookAsync_PaymentIntentAmountCapturableUpdated_SetsIsAuthorizedOnly()
    {
        using var harness = CreateHarness();
        await harness.Provider.ConfigureAsync(CreateConfig());

        var invoiceId = Guid.NewGuid();
        var payload = $$"""
        {
          "id": "evt_auth_1",
          "object": "event",
          "type": "payment_intent.amount_capturable_updated",
          "data": {
            "object": {
              "id": "pi_auth_1",
              "object": "payment_intent",
              "amount": 8000,
              "amount_capturable": 8000,
              "currency": "usd",
              "status": "requires_capture",
              "metadata": { "invoiceId": "{{invoiceId}}" }
            }
          }
        }
        """;

        var result = await harness.Provider.ProcessWebhookAsync(payload, BuildSignedHeaders(payload));

        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        result.IsAuthorizedOnly.ShouldBeTrue();
        result.TransactionId.ShouldBe("pi_auth_1");
        result.InvoiceId.ShouldBe(invoiceId);
        result.Amount.ShouldBe(80m);
    }

    [Fact]
    public async Task ProcessWebhookAsync_CheckoutSessionCompletedWithManualCapture_SetsIsAuthorizedOnlyInSingleExpandCall()
    {
        var invoiceId = Guid.NewGuid();
        using var harness = CreateHarness((req, _, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/v1/payment_intents/pi_cs_manual_1")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """
                {
                  "id": "pi_cs_manual_1",
                  "object": "payment_intent",
                  "amount": 5000,
                  "currency": "usd",
                  "status": "requires_capture",
                  "latest_charge": {
                    "id": "ch_1",
                    "object": "charge",
                    "outcome": { "risk_score": 12, "risk_level": "normal" },
                    "balance_transaction": {
                      "id": "txn_1",
                      "object": "balance_transaction",
                      "currency": "usd",
                      "net": 4825,
                      "exchange_rate": 1.0
                    }
                  }
                }
                """));
            }

            throw new InvalidOperationException($"Unexpected request: {req.Method} {req.RequestUri}");
        });

        await harness.Provider.ConfigureAsync(CreateConfig(captureMode: "manual"));

        var payload = $$"""
        {
          "id": "evt_cs_manual_1",
          "object": "event",
          "type": "checkout.session.completed",
          "data": {
            "object": {
              "id": "cs_manual_1",
              "object": "checkout.session",
              "amount_total": 5000,
              "currency": "usd",
              "payment_intent": "pi_cs_manual_1",
              "payment_status": "unpaid",
              "metadata": { "invoiceId": "{{invoiceId}}" }
            }
          }
        }
        """;

        var result = await harness.Provider.ProcessWebhookAsync(payload, BuildSignedHeaders(payload));

        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        result.IsAuthorizedOnly.ShouldBeTrue();
        result.TransactionId.ShouldBe("pi_cs_manual_1");
        result.RiskScore.ShouldBe(12m);
        result.SettlementAmount.ShouldBe(48.25m);

        // Single expanded PaymentIntent GET (collapsed from 2 HTTP calls)
        harness.Handler.Requests.ShouldHaveSingleItem();
        harness.Handler.Requests[0].Uri.Query.ShouldContain("expand");
        harness.Handler.Requests[0].Uri.Query.ShouldContain("latest_charge.balance_transaction");
    }

    [Fact]
    public async Task ProcessWebhookAsync_CheckoutSessionExpired_MapsToPaymentCancelled()
    {
        using var harness = CreateHarness();
        await harness.Provider.ConfigureAsync(CreateConfig());

        var invoiceId = Guid.NewGuid();
        var payload = $$"""
        {
          "id": "evt_cs_exp_1",
          "object": "event",
          "type": "checkout.session.expired",
          "data": {
            "object": {
              "id": "cs_expired_1",
              "object": "checkout.session",
              "amount_total": 4000,
              "currency": "eur",
              "metadata": { "invoiceId": "{{invoiceId}}" }
            }
          }
        }
        """;

        var result = await harness.Provider.ProcessWebhookAsync(payload, BuildSignedHeaders(payload));

        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(WebhookEventType.PaymentCancelled);
        result.TransactionId.ShouldBe("cs_expired_1");
        result.InvoiceId.ShouldBe(invoiceId);
        result.Amount.ShouldBe(40m);
    }

    [Fact]
    public async Task ProcessWebhookAsync_SubscriptionTrialWillEnd_MapsToSubscriptionTrialEnding()
    {
        using var harness = CreateHarness();
        await harness.Provider.ConfigureAsync(CreateConfig());

        var payload = """
        {
          "id": "evt_trial_end_1",
          "object": "event",
          "type": "customer.subscription.trial_will_end",
          "data": {
            "object": {
              "id": "sub_trial_1",
              "object": "subscription",
              "customer": "cus_sub_1",
              "status": "trialing",
              "trial_end": 1800000000
            }
          }
        }
        """;

        var result = await harness.Provider.ProcessWebhookAsync(payload, BuildSignedHeaders(payload));

        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(WebhookEventType.SubscriptionTrialEnding);
        result.SubscriptionData.ShouldNotBeNull();
        result.SubscriptionData!.ProviderSubscriptionId.ShouldBe("sub_trial_1");
        result.SubscriptionData.Status.ShouldBe(SubscriptionStatus.Trialing);
    }

    [Fact]
    public async Task ProcessWebhookAsync_InvoicePaymentFailed_SurfacesLastFinalizationErrorReason()
    {
        using var harness = CreateHarness();
        await harness.Provider.ConfigureAsync(CreateConfig());

        var payload = """
        {
          "id": "evt_inv_fail_1",
          "object": "event",
          "type": "invoice.payment_failed",
          "data": {
            "object": {
              "id": "in_fail_1",
              "object": "invoice",
              "customer": "cus_sub_1",
              "currency": "usd",
              "amount_due": 2900,
              "parent": {
                "type": "subscription_details",
                "subscription_details": {
                  "subscription": "sub_fail_1"
                }
              },
              "last_finalization_error": {
                "message": "Your card has insufficient funds."
              }
            }
          }
        }
        """;

        var result = await harness.Provider.ProcessWebhookAsync(payload, BuildSignedHeaders(payload));

        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(WebhookEventType.SubscriptionPaymentFailed);
        result.Reason.ShouldBe("Your card has insufficient funds.");
    }

    #endregion

    #region Subscriptions

    [Theory]
    [InlineData("trialing", SubscriptionStatus.Trialing)]
    [InlineData("active", SubscriptionStatus.Active)]
    [InlineData("past_due", SubscriptionStatus.PastDue)]
    [InlineData("paused", SubscriptionStatus.Paused)]
    [InlineData("canceled", SubscriptionStatus.Cancelled)]
    [InlineData("incomplete", SubscriptionStatus.Unpaid)]
    [InlineData("incomplete_expired", SubscriptionStatus.Unpaid)]
    [InlineData("unpaid", SubscriptionStatus.Unpaid)]
    [InlineData("some_future_unknown_status", SubscriptionStatus.Unpaid)]
    [InlineData(null, SubscriptionStatus.Unpaid)]
    public void MapStripeSubscriptionStatus_NeverDefaultsIncompleteOrUnknownToActive(
        string? stripeStatus,
        SubscriptionStatus expected)
    {
        StripePaymentProvider.MapStripeSubscriptionStatus(stripeStatus).ShouldBe(expected);
    }

    [Fact]
    public async Task GetProviderSubscriptionAsync_MapsPauseCollectionAndPeriodDetails()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """
            {
              "id": "sub_paused_coll",
              "object": "subscription",
              "customer": "cus_1",
              "status": "active",
              "pause_collection": { "behavior": "void" },
              "cancel_at_period_end": false,
              "items": {
                "object": "list",
                "data": [
                  {
                    "id": "si_1",
                    "object": "subscription_item",
                    "current_period_start": 1750000000,
                    "current_period_end": 1752592000,
                    "price": { "id": "price_monthly_1", "object": "price" }
                  }
                ]
              }
            }
            """)));

        await harness.Provider.ConfigureAsync(CreateConfig());

        var result = await harness.Provider.GetProviderSubscriptionAsync("sub_paused_coll");

        result.Success.ShouldBeTrue();
        result.Status.ShouldBe(SubscriptionStatus.Paused);
        result.ProviderPlanId.ShouldBe("price_monthly_1");
        result.CurrentPeriodStartUtc.ShouldNotBeNull();
        result.CurrentPeriodEndUtc.ShouldNotBeNull();
        result.NextBillingDateUtc.ShouldNotBeNull();
    }

    [Fact]
    public async Task CreateSubscriptionAsync_ReusesDeterministicProductAndMapsDeferredInitialCycleToActive()
    {
        var productId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var expectedProductId = $"merchello_prod_{productId:N}";
        var firstBilling = DateTime.UtcNow.AddDays(30);

        using var harness = CreateHarness((req, _, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == $"/v1/products/{expectedProductId}")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, $$"""
                { "id": "{{expectedProductId}}", "object": "product", "name": "Pro Plan" }
                """));
            }

            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v1/subscriptions")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, $$"""
                {
                  "id": "sub_deferred_1",
                  "object": "subscription",
                  "customer": "cus_123",
                  "status": "trialing",
                  "trial_end": {{new DateTimeOffset(firstBilling).ToUnixTimeSeconds()}},
                  "items": {
                    "object": "list",
                    "data": [{ "id": "si_1", "object": "subscription_item", "price": { "id": "price_1", "object": "price" } }]
                  }
                }
                """));
            }

            throw new InvalidOperationException($"Unexpected request: {req.Method} {req.RequestUri}");
        });

        await harness.Provider.ConfigureAsync(CreateConfig());

        var result = await harness.Provider.CreateSubscriptionAsync(new CreateProviderSubscriptionRequest
        {
            CustomerId = customerId,
            CustomerEmail = "sub@example.com",
            ProviderCustomerId = "cus_123",
            ProductId = productId,
            PlanName = "Pro Plan",
            UnitAmount = 19.99m,
            CurrencyCode = "USD",
            FirstBillingDateUtc = DateTime.SpecifyKind(firstBilling, DateTimeKind.Unspecified)
        });

        result.Success.ShouldBeTrue();
        result.Status.ShouldBe(SubscriptionStatus.Active);
        result.TrialEndsAtUtc.ShouldBeNull();

        var createSubReq = harness.Handler.Requests.Single(r => r.Uri.AbsolutePath == "/v1/subscriptions");
        createSubReq.IdempotencyKey.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task CancelSubscriptionAsync_ImmediateWithReason_PassesCancellationDetails()
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            HttpStatusCode.OK,
            """{ "id": "sub_cancel_1", "object": "subscription", "status": "canceled", "cancel_at_period_end": false }""")));

        await harness.Provider.ConfigureAsync(CreateConfig());

        var result = await harness.Provider.CancelSubscriptionAsync("sub_cancel_1", cancelAtPeriodEnd: false, reason: "Customer requested");

        result.Success.ShouldBeTrue();
        result.Status.ShouldBe(SubscriptionStatus.Cancelled);
        harness.Handler.Requests[0].Method.ShouldBe(HttpMethod.Delete);
        var queryOrBody = harness.Handler.Requests[0].Uri.Query + "&" + harness.Handler.Requests[0].Body;
        Uri.UnescapeDataString(queryOrBody.Replace('+', ' ')).ShouldContain("Customer requested");
    }

    [Fact]
    public async Task ResumeSubscriptionAsync_WhenStatusIsPaused_CallsResumeEndpoint()
    {
        using var harness = CreateHarness((req, _, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v1/subscriptions/sub_p_1")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """
                { "id": "sub_p_1", "object": "subscription", "status": "paused" }
                """));
            }

            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v1/subscriptions/sub_p_1/resume")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """
                { "id": "sub_p_1", "object": "subscription", "status": "active" }
                """));
            }

            throw new InvalidOperationException($"Unexpected request: {req.Method} {req.RequestUri}");
        });

        await harness.Provider.ConfigureAsync(CreateConfig());

        var result = await harness.Provider.ResumeSubscriptionAsync("sub_p_1");

        result.Success.ShouldBeTrue();
        result.Status.ShouldBe(SubscriptionStatus.Active);
        harness.Handler.Requests.Any(r => r.Uri.AbsolutePath == "/v1/subscriptions/sub_p_1/resume").ShouldBeTrue();
    }

    #endregion

    #region Multi-Currency Minor Units

    [Theory]
    [InlineData("USD", "19.99", 1999L, "19.99")]
    [InlineData("JPY", "1500", 1500L, "1500")]
    [InlineData("HUF", "5000", 500000L, "5000")]
    [InlineData("TWD", "1200", 120000L, "1200")]
    [InlineData("ISK", "2500", 250000L, "2500")]
    [InlineData("UGX", "5000", 500000L, "5000")]
    [InlineData("KWD", "12.346", 12350L, "12.350")]
    [InlineData("KWD", "12.344", 12340L, "12.340")]
    public void CurrencyConversion_HandlesZeroTwoThreeDecimalAndSpecialStripeCurrencies(
        string currency,
        string amountText,
        long expectedMinor,
        string expectedRoundTripText)
    {
        using var harness = CreateHarness();
        var amount = decimal.Parse(amountText, CultureInfo.InvariantCulture);
        var expectedRoundTrip = decimal.Parse(expectedRoundTripText, CultureInfo.InvariantCulture);

        var minor = harness.Provider.ConvertToStripeAmount(amount, currency);
        minor.ShouldBe(expectedMinor);

        var roundTrip = harness.Provider.ConvertFromStripeAmount(minor, currency);
        roundTrip.ShouldBe(expectedRoundTrip);
    }

    #endregion

    #region Batch B02 Security & Financial Reconciliation Regression Tests

    [Fact]
    public async Task VerifyExpressIntentOwnershipForCompensationAsync_RequiresMerchelloExpressAndMatchingBasketMetadata()
    {
        var expectedBasketId = Guid.NewGuid();
        var otherBasketId = Guid.NewGuid();
        var expectedStoreId = Guid.NewGuid();

        using var harness = CreateHarness((req, _, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v1/payment_intents/pi_valid_express")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, $$"""
                {
                  "id": "pi_valid_express",
                  "object": "payment_intent",
                  "amount": 4500,
                  "currency": "usd",
                  "status": "succeeded",
                  "metadata": {
                    "source": "merchello",
                    "expressCheckout": "true",
                    "basketId": "{{expectedBasketId}}",
                    "storeId": "{{expectedStoreId}}"
                  }
                }
                """));
            }

            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v1/payment_intents/pi_sub_renewal")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """
                {
                  "id": "pi_sub_renewal",
                  "object": "payment_intent",
                  "amount": 4500,
                  "currency": "usd",
                  "status": "succeeded",
                  "metadata": {}
                }
                """));
            }

            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v1/payment_intents/pi_other_basket")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, $$"""
                {
                  "id": "pi_other_basket",
                  "object": "payment_intent",
                  "amount": 4500,
                  "currency": "usd",
                  "status": "succeeded",
                  "metadata": {
                    "source": "merchello",
                    "expressCheckout": "true",
                    "basketId": "{{otherBasketId}}"
                  }
                }
                """));
            }

            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v1/payment_intents/pi_standard_elements")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, $$"""
                {
                  "id": "pi_standard_elements",
                  "object": "payment_intent",
                  "amount": 4500,
                  "currency": "usd",
                  "status": "succeeded",
                  "metadata": {
                    "source": "merchello",
                    "basketId": "{{expectedBasketId}}"
                  }
                }
                """));
            }

            return Task.FromResult(JsonResponse(HttpStatusCode.NotFound, "{}"));
        });
        await harness.Provider.ConfigureAsync(CreateConfig());

        (await harness.Provider.VerifyExpressIntentOwnershipForCompensationAsync("pi_valid_express", expectedBasketId, expectedStoreId))
            .ShouldBeTrue();
        (await harness.Provider.VerifyExpressIntentOwnershipForCompensationAsync("pi_valid_express", expectedBasketId, Guid.NewGuid()))
            .ShouldBeFalse();
        (await harness.Provider.VerifyExpressIntentOwnershipForCompensationAsync("pi_sub_renewal", expectedBasketId, expectedStoreId))
            .ShouldBeFalse();
        (await harness.Provider.VerifyExpressIntentOwnershipForCompensationAsync("pi_other_basket", expectedBasketId, expectedStoreId))
            .ShouldBeFalse();
        (await harness.Provider.VerifyExpressIntentOwnershipForCompensationAsync("pi_standard_elements", expectedBasketId, expectedStoreId))
            .ShouldBeFalse();
        (await harness.Provider.VerifyExpressIntentOwnershipForCompensationAsync("pi_missing", expectedBasketId, expectedStoreId))
            .ShouldBeFalse();
    }

    [Fact]
    public async Task ProcessWebhookAsync_InvoicePaid_ResolvesPaymentIntentTransactionId_WhilePreservingProviderInvoiceId()
    {
        using var harness = CreateHarness((req, _, _) =>
        {
            if (req.Method == HttpMethod.Get &&
                req.RequestUri!.AbsolutePath == "/v1/invoice_payments" &&
                req.RequestUri.Query.Contains("invoice=in_api_lookup_1", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """
                {
                  "object": "list",
                  "data": [
                    {
                      "id": "inpay_1",
                      "object": "invoice_payment",
                      "invoice": "in_api_lookup_1",
                      "is_default": true,
                      "status": "paid",
                      "payment": {
                        "type": "payment_intent",
                        "payment_intent": "pi_renewal_from_api_1"
                      }
                    }
                  ]
                }
                """));
            }

            return Task.FromResult(JsonResponse(HttpStatusCode.NotFound, "{}"));
        });
        await harness.Provider.ConfigureAsync(CreateConfig());

        // Case 1: Modern Stripe API with expanded payments.data on invoice.paid
        const string expandedPayload = """
        {
          "id": "evt_inv_paid_expanded",
          "object": "event",
          "type": "invoice.paid",
          "data": {
            "object": {
              "id": "in_expanded_1",
              "object": "invoice",
              "billing_reason": "subscription_cycle",
              "currency": "usd",
              "amount_paid": 2999,
              "customer": "cus_sub_1",
              "parent": {
                "type": "subscription_details",
                "subscription_details": { "subscription": "sub_123" }
              },
              "payments": {
                "object": "list",
                "data": [
                  {
                    "id": "inpay_exp_1",
                    "object": "invoice_payment",
                    "is_default": true,
                    "status": "paid",
                    "payment": {
                      "type": "payment_intent",
                      "payment_intent": "pi_renewal_expanded_1"
                    }
                  }
                ]
              }
            }
          }
        }
        """;

        var expandedResult = await harness.Provider.ProcessWebhookAsync(expandedPayload, BuildSignedHeaders(expandedPayload));
        expandedResult.Success.ShouldBeTrue();
        expandedResult.EventType.ShouldBe(WebhookEventType.SubscriptionRenewed);
        expandedResult.TransactionId.ShouldBe("pi_renewal_expanded_1");
        expandedResult.SubscriptionData.ShouldNotBeNull();
        expandedResult.SubscriptionData.ProviderInvoiceId.ShouldBe("in_expanded_1");

        // Case 2: Unexpanded modern Stripe invoice.paid -> falls back to GET /v1/invoice_payments
        const string unexpandedPayload = """
        {
          "id": "evt_inv_paid_api",
          "object": "event",
          "type": "invoice.paid",
          "data": {
            "object": {
              "id": "in_api_lookup_1",
              "object": "invoice",
              "billing_reason": "subscription_cycle",
              "currency": "usd",
              "amount_paid": 2999,
              "customer": "cus_sub_1",
              "parent": {
                "type": "subscription_details",
                "subscription_details": { "subscription": "sub_123" }
              }
            }
          }
        }
        """;

        var apiResult = await harness.Provider.ProcessWebhookAsync(unexpandedPayload, BuildSignedHeaders(unexpandedPayload));
        apiResult.Success.ShouldBeTrue();
        apiResult.EventType.ShouldBe(WebhookEventType.SubscriptionRenewed);
        apiResult.TransactionId.ShouldBe("pi_renewal_from_api_1");
        apiResult.SubscriptionData.ShouldNotBeNull();
        apiResult.SubscriptionData.ProviderInvoiceId.ShouldBe("in_api_lookup_1");
        harness.Handler.Requests.ShouldContain(r => r.Method == HttpMethod.Get && r.Uri.AbsolutePath == "/v1/invoice_payments");
    }

    [Fact]
    public async Task RefundPaymentAsync_LegacyStripeInvoiceId_ResolvesPaymentIntentBeforeRefunding()
    {
        using var harness = CreateHarness((req, _, _) =>
        {
            if (req.Method == HttpMethod.Get &&
                req.RequestUri!.AbsolutePath == "/v1/invoice_payments" &&
                req.RequestUri.Query.Contains("invoice=in_legacy_renewal_1", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """
                {
                  "object": "list",
                  "data": [
                    {
                      "id": "inpay_legacy_1",
                      "object": "invoice_payment",
                      "invoice": "in_legacy_renewal_1",
                      "is_default": true,
                      "status": "paid",
                      "payment": {
                        "type": "payment_intent",
                        "payment_intent": "pi_resolved_from_legacy_in"
                      }
                    }
                  ]
                }
                """));
            }

            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v1/refunds")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """
                {
                  "id": "re_legacy_1",
                  "object": "refund",
                  "amount": 1999,
                  "currency": "usd",
                  "status": "succeeded"
                }
                """));
            }

            return Task.FromResult(JsonResponse(HttpStatusCode.NotFound, "{}"));
        });
        await harness.Provider.ConfigureAsync(CreateConfig());

        var result = await harness.Provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "in_legacy_renewal_1",
            Amount = 19.99m,
            CurrencyCode = "USD",
            Reason = "Requested by customer"
        });

        result.Success.ShouldBeTrue();
        result.RefundTransactionId.ShouldBe("re_legacy_1");

        var postRefund = harness.Handler.Requests.Single(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/v1/refunds");
        var form = ParseFormBody(postRefund.Body);
        form["payment_intent"].ShouldBe("pi_resolved_from_legacy_in");
        form.ContainsKey("charge").ShouldBeFalse();
    }

    [Fact]
    public async Task ProcessWebhookAsync_ChargeRefundedWithMultiplePartialRefunds_ReturnsAllSucceededRefundEntriesOldestFirst()
    {
        var invoiceId = Guid.NewGuid();
        using var harness = CreateHarness((req, _, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v1/refunds")
            {
                // Stripe returns newest first (re_2 then re_1)
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """
                {
                  "object": "list",
                  "has_more": false,
                  "data": [
                    {
                      "id": "re_2",
                      "object": "refund",
                      "amount": 3000,
                      "currency": "usd",
                      "status": "succeeded",
                      "created": 1735000020,
                      "payment_intent": "pi_multi_ref_1"
                    },
                    {
                      "id": "re_1",
                      "object": "refund",
                      "amount": 2000,
                      "currency": "usd",
                      "status": "succeeded",
                      "created": 1735000010,
                      "payment_intent": "pi_multi_ref_1"
                    }
                  ]
                }
                """));
            }

            return Task.FromResult(JsonResponse(HttpStatusCode.NotFound, "{}"));
        });
        await harness.Provider.ConfigureAsync(CreateConfig());

        var payload = $$"""
        {
          "id": "evt_multi_partial_1",
          "object": "event",
          "type": "charge.refunded",
          "data": {
            "object": {
              "id": "ch_multi_ref_1",
              "object": "charge",
              "amount": 10000,
              "amount_refunded": 5000,
              "currency": "usd",
              "payment_intent": "pi_multi_ref_1",
              "metadata": { "invoiceId": "{{invoiceId}}" }
            }
          }
        }
        """;

        var result = await harness.Provider.ProcessWebhookAsync(payload, BuildSignedHeaders(payload));

        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(WebhookEventType.RefundCompleted);
        result.IsCumulativeRefundAmount.ShouldBeFalse();
        result.RefundEntries.ShouldNotBeNull();
        result.RefundEntries.Count.ShouldBe(2);
        result.RefundEntries[0].TransactionId.ShouldBe("re_1");
        result.RefundEntries[0].Amount.ShouldBe(20.00m);
        result.RefundEntries[1].TransactionId.ShouldBe("re_2");
        result.RefundEntries[1].Amount.ShouldBe(30.00m);
    }

    #endregion

    #region Pay by Bank (Open Banking) Tests

    [Fact]
    public void GetAvailablePaymentMethods_IncludesPayByBankRedirectMethod()
    {
        using var harness = CreateHarness();

        var payByBank = harness.Provider.GetAvailablePaymentMethods()
            .Single(m => m.Alias == Core.Constants.PaymentProviders.MethodAliases.PayByBank);

        payByBank.DisplayName.ShouldBe("Pay by Bank");
        payByBank.IntegrationType.ShouldBe(PaymentIntegrationType.Redirect);
        payByBank.ShowInCheckoutByDefault.ShouldBeFalse();
        payByBank.IsExpressCheckout.ShouldBeFalse();
        payByBank.MethodType.ShouldBe(PaymentMethodTypes.BankTransfer);
        payByBank.SupportsSubscriptions.ShouldBeFalse();
        payByBank.IconHtml.ShouldBe(ProviderBrandLogoCatalog.PayByBank);
        payByBank.CheckoutIconHtml.ShouldBe(ProviderBrandLogoCatalog.PayByBank);
        payByBank.SupportedRegions.ShouldNotBeNull();
        payByBank.SupportedRegions.Select(r => r.Code).ShouldContain("GB");
        payByBank.SupportedRegions.Select(r => r.Code).ShouldContain("IE");
        payByBank.SupportedRegions.Select(r => r.Code).ShouldContain("FI");
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_PayByBank_UsesPayByBankTypeAndForcesAutomaticCaptureWithoutVaulting()
    {
        var invoiceId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        using var harness = CreateHarness((req, _, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/v1/checkout/sessions")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, """
                {
                  "id": "cs_test_pbb_123",
                  "object": "checkout.session",
                  "url": "https://checkout.stripe.com/c/pay/cs_test_pbb_123"
                }
                """));
            }

            return Task.FromResult(JsonResponse(HttpStatusCode.NotFound, "{}"));
        });

        // Even when provider has manual capture enabled and SavePaymentMethod is requested,
        // Stripe Pay by Bank must force automatic capture and omit setup_future_usage.
        await harness.Provider.ConfigureAsync(CreateConfig(captureMode: "manual"));

        var result = await harness.Provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = invoiceId,
            MethodAlias = "paybybank",
            Amount = 89.50m,
            Currency = "GBP",
            ReturnUrl = "https://shop.example.co.uk/checkout/return",
            CancelUrl = "https://shop.example.co.uk/checkout/cancel",
            CustomerId = customerId,
            CustomerEmail = "buyer@example.co.uk",
            SavePaymentMethod = true,
            Description = "Order #1042"
        });

        result.Success.ShouldBeTrue();
        result.IntegrationType.ShouldBe(PaymentIntegrationType.Redirect);
        result.SessionId.ShouldBe("cs_test_pbb_123");
        result.RedirectUrl.ShouldBe("https://checkout.stripe.com/c/pay/cs_test_pbb_123");

        var sessionReq = harness.Handler.Requests.Single(r => r.Uri.AbsolutePath == "/v1/checkout/sessions");
        var form = ParseFormBody(sessionReq.Body);
        form["mode"].ShouldBe("payment");
        form.Values.ShouldContain("pay_by_bank");
        form.Keys.ShouldNotContain(k => k.Contains("capture_method", StringComparison.OrdinalIgnoreCase));
        form.Keys.ShouldNotContain(k => k.Contains("setup_future_usage", StringComparison.OrdinalIgnoreCase));
        form["line_items[0][price_data][currency]"].ShouldBe("gbp");
        form["line_items[0][price_data][unit_amount]"].ShouldBe("8950");
        form["metadata[invoiceId]"].ShouldBe(invoiceId.ToString());
        form["payment_intent_data[metadata][paymentMethodType]"].ShouldBe("pay_by_bank");
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_PayByBank_RejectsUnsupportedCurrencyAndZeroAmount()
    {
        using var harness = CreateHarness((_, _, _) => throw new InvalidOperationException("Should not call Stripe API"));
        await harness.Provider.ConfigureAsync(CreateConfig());

        var usdResult = await harness.Provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            MethodAlias = "paybybank",
            Amount = 40m,
            Currency = "USD",
            ReturnUrl = "https://shop.example.com/checkout/return",
            CancelUrl = "https://shop.example.com/checkout/cancel"
        });
        usdResult.Success.ShouldBeFalse();
        usdResult.ErrorCode.ShouldBe("unsupported_currency");

        var zeroResult = await harness.Provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            MethodAlias = "paybybank",
            Amount = 0m,
            Currency = "GBP",
            SavePaymentMethod = true,
            ReturnUrl = "https://shop.example.co.uk/checkout/return",
            CancelUrl = "https://shop.example.co.uk/checkout/cancel"
        });
        zeroResult.Success.ShouldBeFalse();
        zeroResult.ErrorCode.ShouldBe("invalid_amount");
    }

    [Fact]
    public async Task ProcessPaymentAsync_CheckoutSessionReturn_VerifiesUnderlyingPaymentIntentAndSkipsSingleUseVaultAttach()
    {
        var invoiceId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var attachCalled = false;

        using var harness = CreateHarness((req, _, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/v1/checkout/sessions/cs_test_pbb_999")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, $$"""
                {
                  "id": "cs_test_pbb_999",
                  "object": "checkout.session",
                  "mode": "payment",
                  "status": "complete",
                  "payment_status": "paid",
                  "currency": "gbp",
                  "amount_total": 6500,
                  "payment_intent": "pi_pbb_999",
                  "metadata": { "invoiceId": "{{invoiceId}}" }
                }
                """));
            }

            if (path == "/v1/payment_intents/pi_pbb_999")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, $$"""
                {
                  "id": "pi_pbb_999",
                  "object": "payment_intent",
                  "amount": 6500,
                  "amount_received": 6500,
                  "currency": "gbp",
                  "status": "succeeded",
                  "payment_method": {
                    "id": "pm_pbb_999",
                    "object": "payment_method",
                    "type": "pay_by_bank"
                  },
                  "metadata": { "invoiceId": "{{invoiceId}}" }
                }
                """));
            }

            if (path.EndsWith("/attach", StringComparison.Ordinal))
            {
                attachCalled = true;
            }

            return Task.FromResult(JsonResponse(HttpStatusCode.NotFound, "{}"));
        });

        await harness.Provider.ConfigureAsync(CreateConfig());

        var result = await harness.Provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "stripe",
            MethodAlias = "paybybank",
            SessionId = "cs_test_pbb_999",
            Amount = 65.00m,
            CurrencyCode = "GBP",
            CustomerId = customerId,
            CustomerEmail = "buyer@example.co.uk",
            SavePaymentMethod = true
        });

        result.Success.ShouldBeTrue();
        result.Status.ShouldBe(PaymentResultStatus.Completed);
        result.TransactionId.ShouldBe("pi_pbb_999");
        result.Amount.ShouldBe(65.00m);
        result.VaultedMethodDetails.ShouldBeNull();
        attachCalled.ShouldBeFalse();
    }

    [Fact]
    public async Task ProcessPaymentAsync_OpenCheckoutSession_StaysPendingEvenWhenLastAttemptFailed()
    {
        var invoiceId = Guid.NewGuid();
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(HttpStatusCode.OK, $$"""
            {
              "id": "cs_test_open_1",
              "object": "checkout.session",
              "mode": "payment",
              "status": "open",
              "payment_status": "unpaid",
              "currency": "gbp",
              "amount_total": 6500,
              "payment_intent": "pi_open_1",
              "metadata": { "invoiceId": "{{invoiceId}}" }
            }
            """)));
        await harness.Provider.ConfigureAsync(CreateConfig());

        var result = await harness.Provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "stripe",
            SessionId = "cs_test_open_1",
            Amount = 65.00m,
            CurrencyCode = "GBP"
        });

        result.Success.ShouldBeTrue();
        result.Status.ShouldBe(PaymentResultStatus.Pending);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.NotFound, false)]
    public async Task ProcessPaymentAsync_RetrievalErrors_FlagUnknownOutcomesAsTransient(HttpStatusCode statusCode, bool isTransient)
    {
        using var harness = CreateHarness((_, _, _) => Task.FromResult(JsonResponse(
            statusCode,
            """{ "error": { "type": "invalid_request_error", "message": "Nope" } }""")));
        await harness.Provider.ConfigureAsync(CreateConfig());

        var result = await harness.Provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            ProviderAlias = "stripe",
            PaymentMethodToken = "pi_unknown_1",
            Amount = 65.00m,
            CurrencyCode = "GBP"
        });

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBe(isTransient);
    }

    [Fact]
    public async Task WebhookTemplates_IncludeAsyncCheckoutSessionEventsForPayByBank()
    {
        using var harness = CreateHarness();
        await harness.Provider.ConfigureAsync(CreateConfig());

        var templates = await harness.Provider.GetWebhookEventTemplatesAsync();
        templates.Select(t => t.EventType).ShouldContain("checkout.session.async_payment_succeeded");
        templates.Select(t => t.EventType).ShouldContain("checkout.session.async_payment_failed");

        var invoiceId = Guid.NewGuid();
        var (payload, headers) = await harness.Provider.GenerateTestWebhookPayloadAsync(new Core.Payments.Services.Parameters.TestWebhookParameters
        {
            EventType = "checkout.session.async_payment_succeeded",
            InvoiceId = invoiceId,
            TransactionId = "pi_async_pbb_1",
            Amount = 32.00m,
            Currency = "GBP"
        });
        headers["X-Merchello-Skip-Validation"] = "true";

        var processed = await harness.Provider.ProcessWebhookAsync(payload, headers);
        processed.Success.ShouldBeTrue();
        processed.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        processed.InvoiceId.ShouldBe(invoiceId);
        processed.TransactionId.ShouldBe("pi_async_pbb_1");
        processed.Amount.ShouldBe(32.00m);
    }

    #endregion

    private sealed class StripeHarness(
        StripePaymentProvider provider,
        StubHttpMessageHandler handler,
        HttpClient httpClient,
        Mock<IHttpClientFactory> factoryMock) : IDisposable
    {
        public StripePaymentProvider Provider { get; } = provider;
        public StubHttpMessageHandler Handler { get; } = handler;
        public Mock<IHttpClientFactory> FactoryMock { get; } = factoryMock;

        public void Dispose()
        {
            httpClient.Dispose();
            Handler.Dispose();
        }
    }

    private sealed record CapturedRequest(
        HttpMethod Method,
        Uri Uri,
        string? Body,
        string? IdempotencyKey);

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, string?, CancellationToken, Task<HttpResponseMessage>>? responder) : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : null;
            var idempotencyKey = request.Headers.TryGetValues("Idempotency-Key", out var values)
                ? values.FirstOrDefault()
                : null;

            Requests.Add(new CapturedRequest(request.Method, request.RequestUri!, body, idempotencyKey));

            if (responder is not null)
            {
                return await responder(request, body, cancellationToken);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
        }
    }
}
