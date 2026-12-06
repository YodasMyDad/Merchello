using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Mollie;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

public class MolliePaymentProviderTests : IDisposable
{
    private const string TestApiKey = "test_dHar4XY7LxsDOtmnkVtjNVWXLSlXsM";
    private const string TestWebhookSecret = "whsec_mollie_test_secret_12345";

    private readonly Mock<ILogger<MolliePaymentProvider>> _loggerMock = new();
    private readonly ICurrencyService _currencyService = new CurrencyService(Options.Create(new MerchelloSettings()));
    private readonly List<IDisposable> _disposables = [];

    public void Dispose()
    {
        foreach (var disposable in _disposables)
        {
            disposable.Dispose();
        }
    }

    // =====================================================
    // 1. Metadata
    // =====================================================

    [Fact]
    public void Metadata_HasExpectedValues()
    {
        var provider = CreateProvider();

        provider.Metadata.Alias.ShouldBe("mollie");
        provider.Metadata.DisplayName.ShouldBe("Mollie");
        provider.Metadata.Icon.ShouldBe("icon-credit-card");
        provider.Metadata.IconHtml.ShouldBe(ProviderBrandLogoCatalog.Mollie);
        provider.Metadata.SupportsRefunds.ShouldBeTrue();
        provider.Metadata.SupportsPartialRefunds.ShouldBeTrue();
        provider.Metadata.SupportsAuthAndCapture.ShouldBeTrue();
        provider.Metadata.RequiresWebhook.ShouldBeTrue();
        provider.Metadata.SupportsPaymentLinks.ShouldBeTrue();
        provider.Metadata.SupportsVaultedPayments.ShouldBeFalse();
        provider.Metadata.WebhookPath.ShouldBe("/umbraco/merchello/webhooks/payments/mollie");
    }

    // =====================================================
    // 2. Available Payment Methods
    // =====================================================

    [Fact]
    public void GetAvailablePaymentMethods_ReturnsExpectedRedirectMethods()
    {
        var provider = CreateProvider();

        var methods = provider.GetAvailablePaymentMethods().ToList();

        methods.Count.ShouldBe(8);
        methods.ShouldAllBe(m => m.IntegrationType == PaymentIntegrationType.Redirect);
        methods.ShouldAllBe(m => !m.IsExpressCheckout);

        var mollie = methods.FirstOrDefault(m => m.Alias == "mollie");
        mollie.ShouldNotBeNull();
        mollie!.DisplayName.ShouldBe("Mollie Checkout");
        mollie.ShowInCheckoutByDefault.ShouldBeTrue();
        mollie.DefaultSortOrder.ShouldBe(10);
        mollie.MethodType.ShouldBeNull();
        mollie.IconHtml.ShouldBe(ProviderBrandLogoCatalog.Mollie);

        var shortcuts = methods.Where(m => m.Alias != "mollie").ToList();
        shortcuts.ShouldAllBe(m => !m.ShowInCheckoutByDefault);

        methods.First(m => m.Alias == "creditcard").MethodType.ShouldBe(PaymentMethodTypes.Cards);
        methods.First(m => m.Alias == "ideal").IconHtml.ShouldBe(ProviderBrandLogoCatalog.Ideal);
        methods.First(m => m.Alias == "bancontact").IconHtml.ShouldBe(ProviderBrandLogoCatalog.Bancontact);

        var klarna = methods.First(m => m.Alias == "klarna");
        klarna.MethodType.ShouldBe(PaymentMethodTypes.BuyNowPayLater);
        klarna.IconHtml.ShouldBe(ProviderBrandLogoCatalog.Klarna);

        methods.First(m => m.Alias == "banktransfer").MethodType.ShouldBe(PaymentMethodTypes.BankTransfer);
        methods.First(m => m.Alias == "eps").IconHtml.ShouldBe(ProviderBrandLogoCatalog.Eps);
        methods.First(m => m.Alias == "przelewy24").IconHtml.ShouldBe(ProviderBrandLogoCatalog.P24);
    }

    // =====================================================
    // 3. Configuration Fields
    // =====================================================

    [Fact]
    public async Task GetConfigurationFieldsAsync_ReturnsSupportedFieldTypesAndMetadata()
    {
        var provider = CreateProvider();
        var allowedFieldTypes = new HashSet<ConfigurationFieldType>
        {
            ConfigurationFieldType.Text,
            ConfigurationFieldType.Password,
            ConfigurationFieldType.Url,
            ConfigurationFieldType.Textarea,
            ConfigurationFieldType.Checkbox,
            ConfigurationFieldType.Select
        };

        var fields = (await provider.GetConfigurationFieldsAsync()).ToList();

        fields.Count.ShouldBe(4);
        fields.ShouldAllBe(f => allowedFieldTypes.Contains(f.FieldType));

        var apiKey = fields.First(f => f.Key == "apiKey");
        apiKey.FieldType.ShouldBe(ConfigurationFieldType.Password);
        apiKey.IsSensitive.ShouldBeTrue();
        apiKey.IsRequired.ShouldBeTrue();

        var profileId = fields.First(f => f.Key == "profileId");
        profileId.FieldType.ShouldBe(ConfigurationFieldType.Text);
        profileId.IsRequired.ShouldBeFalse();

        var webhookSecret = fields.First(f => f.Key == "webhookSigningSecret");
        webhookSecret.FieldType.ShouldBe(ConfigurationFieldType.Password);
        webhookSecret.IsSensitive.ShouldBeTrue();
        webhookSecret.IsRequired.ShouldBeFalse();

        var captureMode = fields.First(f => f.Key == "captureMode");
        captureMode.FieldType.ShouldBe(ConfigurationFieldType.Select);
        captureMode.IsRequired.ShouldBeFalse();
        captureMode.DefaultValue.ShouldBe("automatic");
        captureMode.Options.ShouldNotBeNull();
        captureMode.Options!.Select(o => o.Value).ShouldBe(new[] { "automatic", "manual" });
    }

    // =====================================================
    // 4. Unconfigured Fail-Closed
    // =====================================================

    [Fact]
    public async Task AllOperations_WhenUnconfigured_FailClosed()
    {
        var provider = CreateProvider();
        var invoiceId = Guid.NewGuid();

        var sessionResult = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = invoiceId,
            Amount = 25m,
            Currency = "EUR",
            ReturnUrl = "https://shop.example.com/checkout/return",
            CancelUrl = "https://shop.example.com/checkout/cancel"
        });
        sessionResult.Success.ShouldBeFalse();
        sessionResult.ErrorMessage.ShouldNotBeNullOrEmpty();

        var processResult = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "mollie",
            SessionId = "tr_WDqYK6vllg"
        });
        processResult.Success.ShouldBeFalse();

        var captureResult = await provider.CapturePaymentAsync("tr_WDqYK6vllg", 10m, "EUR");
        captureResult.Success.ShouldBeFalse();

        var refundResult = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "tr_WDqYK6vllg",
            Amount = 10m,
            CurrencyCode = "EUR"
        });
        refundResult.Success.ShouldBeFalse();

        var validateResult = await provider.ValidateWebhookAsync("id=tr_WDqYK6vllg", new Dictionary<string, string>());
        validateResult.ShouldBeFalse();

        var skipBypassWhenUnconfigured = await provider.ValidateWebhookAsync(
            "{}",
            new Dictionary<string, string> { ["X-Merchello-Skip-Validation"] = "true" });
        skipBypassWhenUnconfigured.ShouldBeFalse();

        var webhookResult = await provider.ProcessWebhookAsync("id=tr_WDqYK6vllg", new Dictionary<string, string>());
        webhookResult.Success.ShouldBeFalse();

        var linkResult = await provider.CreatePaymentLinkAsync(new PaymentLinkRequest
        {
            InvoiceId = invoiceId,
            Amount = 25m,
            Currency = "EUR"
        });
        linkResult.Success.ShouldBeFalse();

        var deactivateResult = await provider.DeactivatePaymentLinkAsync("pl_abc123");
        deactivateResult.ShouldBeFalse();
    }

    // =====================================================
    // 5. CreatePaymentSessionAsync (URLs, Currency, Options)
    // =====================================================

    [Fact]
    public async Task CreatePaymentSessionAsync_DefaultMollieMethod_SendsExpectedRequestAndPreservesQueryParams()
    {
        var invoiceId = Guid.NewGuid();
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.Created, """
            {
                "resource": "payment",
                "id": "tr_WDqYK6vllg",
                "status": "open",
                "amount": { "currency": "EUR", "value": "49.50" },
                "_links": {
                    "checkout": { "href": "https://www.mollie.com/checkout/select-method/WDqYK6vllg", "type": "text/html" }
                }
            }
            """));

        var provider = await CreateConfiguredProviderAsync(handler, extraConfig: new Dictionary<string, string>
        {
            ["profileId"] = "pfl_QkEhN94Ba"
        });

        var result = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = invoiceId,
            MethodAlias = "mollie",
            Amount = 49.5m,
            Currency = "eur",
            ReturnUrl = "https://shop.example.com/checkout/return?lang=nl",
            CancelUrl = "https://shop.example.com/checkout/cancel?step=payment",
            WebhookUrl = "https://shop.example.com/umbraco/merchello/webhooks/payments/mollie",
            Description = "Order #1001"
        });

        result.Success.ShouldBeTrue();
        result.IntegrationType.ShouldBe(PaymentIntegrationType.Redirect);
        result.SessionId.ShouldBe("tr_WDqYK6vllg");
        result.RedirectUrl.ShouldBe("https://www.mollie.com/checkout/select-method/WDqYK6vllg");

        var sent = handler.Requests.ShouldHaveSingleItem();
        sent.Method.ShouldBe(HttpMethod.Post);
        sent.RequestUri!.ToString().ShouldBe("https://api.mollie.com/v2/payments");
        sent.AuthorizationScheme.ShouldBe("Bearer");
        sent.AuthorizationParameter.ShouldBe(TestApiKey);

        using var doc = JsonDocument.Parse(sent.Body!);
        var root = doc.RootElement;
        root.GetProperty("amount").GetProperty("currency").GetString().ShouldBe("EUR");
        root.GetProperty("amount").GetProperty("value").GetString().ShouldBe("49.50");
        root.GetProperty("description").GetString().ShouldBe("Order #1001");
        root.GetProperty("redirectUrl").GetString()
            .ShouldBe($"https://shop.example.com/checkout/return?lang=nl&invoiceId={invoiceId}&provider=mollie");
        root.GetProperty("cancelUrl").GetString()
            .ShouldBe($"https://shop.example.com/checkout/cancel?step=payment&invoiceId={invoiceId}&provider=mollie");
        root.GetProperty("webhookUrl").GetString()
            .ShouldBe("https://shop.example.com/umbraco/merchello/webhooks/payments/mollie");
        root.GetProperty("profileId").GetString().ShouldBe("pfl_QkEhN94Ba");
        root.GetProperty("metadata").GetProperty("invoiceId").GetString().ShouldBe(invoiceId.ToString());
        root.TryGetProperty("method", out _).ShouldBeFalse();
        root.TryGetProperty("captureMode", out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData("EUR", "10.0", "10.00")]
    [InlineData("JPY", "1500", "1500")]
    [InlineData("KWD", "12.5", "12.500")]
    public async Task CreatePaymentSessionAsync_FormatsCurrencyDecimalPlacesAccurately(
        string currency,
        string amountText,
        string expectedFormattedValue)
    {
        var amount = decimal.Parse(amountText, CultureInfo.InvariantCulture);
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.Created, $$"""
            {
                "id": "tr_curr_test",
                "status": "open",
                "amount": { "currency": "{{currency}}", "value": "{{expectedFormattedValue}}" },
                "_links": { "checkout": { "href": "https://www.mollie.com/checkout/tr_curr_test" } }
            }
            """));

        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            Amount = amount,
            Currency = currency,
            ReturnUrl = "https://shop.example.com/checkout/return",
            CancelUrl = "https://shop.example.com/checkout/cancel"
        });

        result.Success.ShouldBeTrue();
        using var doc = JsonDocument.Parse(handler.Requests.Single().Body!);
        doc.RootElement.GetProperty("amount").GetProperty("currency").GetString().ShouldBe(currency);
        doc.RootElement.GetProperty("amount").GetProperty("value").GetString().ShouldBe(expectedFormattedValue);
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_SpecificMethodAndManualCapture_OmitsLocalhostWebhookUrl()
    {
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.Created, """
            {
                "id": "tr_ideal_123",
                "status": "open",
                "_links": { "checkout": { "href": "https://www.mollie.com/checkout/ideal/tr_ideal_123" } }
            }
            """));

        var provider = await CreateConfiguredProviderAsync(handler, extraConfig: new Dictionary<string, string>
        {
            ["captureMode"] = "manual"
        });

        var result = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            MethodAlias = "ideal",
            Amount = 25m,
            Currency = "EUR",
            ReturnUrl = "https://localhost:44391/checkout/return",
            CancelUrl = "https://localhost:44391/checkout/cancel",
            WebhookUrl = "https://localhost:44391/umbraco/merchello/webhooks/payments/mollie"
        });

        result.Success.ShouldBeTrue();
        using var doc = JsonDocument.Parse(handler.Requests.Single().Body!);
        doc.RootElement.GetProperty("method").GetString().ShouldBe("ideal");
        doc.RootElement.GetProperty("captureMode").GetString().ShouldBe("manual");
        doc.RootElement.TryGetProperty("webhookUrl", out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData("https://[::ffff:10.0.0.1]/webhook", false)]
    [InlineData("https://[::ffff:169.254.169.254]/webhook", false)]
    [InlineData("https://[::]/webhook", false)]
    [InlineData("https://100.64.0.1/webhook", false)]
    [InlineData("https://foo.internal/webhook", false)]
    [InlineData("https://shop.example.com/umbraco/merchello/webhooks/payments/mollie", true)]
    public async Task CreatePaymentSessionAsync_WebhookUrlFiltering_OmitsPrivateAndInternalTargets(
        string webhookUrl,
        bool shouldIncludeWebhookUrl)
    {
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.Created, """
            {
                "id": "tr_ssrf_test",
                "status": "open",
                "_links": { "checkout": { "href": "https://www.mollie.com/checkout/tr_ssrf_test" } }
            }
            """));

        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            Amount = 25m,
            Currency = "EUR",
            ReturnUrl = "https://shop.example.com/checkout/return",
            CancelUrl = "https://shop.example.com/checkout/cancel",
            WebhookUrl = webhookUrl
        });

        result.Success.ShouldBeTrue();
        using var doc = JsonDocument.Parse(handler.Requests.Single().Body!);
        var hasWebhookUrl = doc.RootElement.TryGetProperty("webhookUrl", out var sentWebhookUrl);
        hasWebhookUrl.ShouldBe(shouldIncludeWebhookUrl);
        if (shouldIncludeWebhookUrl)
        {
            sentWebhookUrl.GetString().ShouldBe(webhookUrl);
        }
    }

    // =====================================================
    // 6. ProcessPaymentAsync (Status Mapping & Validation)
    // =====================================================

    [Theory]
    [InlineData("paid", true, PaymentResultStatus.Completed)]
    [InlineData("authorized", true, PaymentResultStatus.Authorized)]
    [InlineData("open", true, PaymentResultStatus.Pending)]
    [InlineData("pending", true, PaymentResultStatus.Pending)]
    [InlineData("canceled", false, PaymentResultStatus.Cancelled)]
    [InlineData("failed", false, PaymentResultStatus.Failed)]
    [InlineData("expired", false, PaymentResultStatus.Failed)]
    public async Task ProcessPaymentAsync_MapsMollieStatusCorrectly(
        string mollieStatus,
        bool expectedSuccess,
        PaymentResultStatus expectedStatus)
    {
        var invoiceId = Guid.NewGuid();
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.OK, $$"""
            {
                "id": "tr_status_123",
                "status": "{{mollieStatus}}",
                "amount": { "currency": "EUR", "value": "39.95" },
                "metadata": { "invoiceId": "{{invoiceId}}" }
            }
            """));

        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "mollie",
            SessionId = "tr_status_123",
            CurrencyCode = "EUR"
        });

        result.Success.ShouldBe(expectedSuccess);
        result.Status.ShouldBe(expectedStatus);
        if (expectedSuccess)
        {
            result.TransactionId.ShouldBe("tr_status_123");
            result.Amount.ShouldBe(39.95m);
        }

        handler.Requests.Single().Method.ShouldBe(HttpMethod.Get);
        handler.Requests.Single().RequestUri!.ToString().ShouldBe("https://api.mollie.com/v2/payments/tr_status_123");
    }

    [Fact]
    public async Task ProcessPaymentAsync_WhenInvoiceIdMismatchesMetadata_FailsClosed()
    {
        var otherInvoiceId = Guid.NewGuid();
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.OK, $$"""
            {
                "id": "tr_mismatch",
                "status": "paid",
                "amount": { "currency": "EUR", "value": "10.00" },
                "metadata": { "invoiceId": "{{otherInvoiceId}}" }
            }
            """));

        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            ProviderAlias = "mollie",
            SessionId = "tr_mismatch"
        });

        result.Success.ShouldBeFalse();
        result.ErrorCode.ShouldBe("invoice_mismatch");
    }

    // =====================================================
    // 7. CapturePaymentAsync (Full & Partial)
    // =====================================================

    [Fact]
    public async Task CapturePaymentAsync_FullCapture_OmitsAmountInRequestBody()
    {
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.Created, """
            {
                "id": "cpt_4qqhO89gsT",
                "status": "succeeded",
                "amount": { "currency": "EUR", "value": "80.00" }
            }
            """));

        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.CapturePaymentAsync("tr_auth_123", amount: null, currencyCode: "EUR");

        result.Success.ShouldBeTrue();
        result.TransactionId.ShouldBe("cpt_4qqhO89gsT");
        result.AmountCaptured.ShouldBe(80.00m);

        var sent = handler.Requests.ShouldHaveSingleItem();
        sent.Method.ShouldBe(HttpMethod.Post);
        sent.RequestUri!.ToString().ShouldBe("https://api.mollie.com/v2/payments/tr_auth_123/captures");
        using var doc = JsonDocument.Parse(sent.Body!);
        doc.RootElement.TryGetProperty("amount", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task CapturePaymentAsync_PartialCaptureWithCurrency_SendsFormattedAmount()
    {
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.Created, """
            {
                "id": "cpt_partial_1",
                "status": "succeeded",
                "amount": { "currency": "EUR", "value": "25.00" }
            }
            """));

        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.CapturePaymentAsync("tr_auth_123", amount: 25m, currencyCode: "EUR");

        result.Success.ShouldBeTrue();
        result.TransactionId.ShouldBe("cpt_partial_1");
        result.AmountCaptured.ShouldBe(25.00m);

        using var doc = JsonDocument.Parse(handler.Requests.Single().Body!);
        doc.RootElement.GetProperty("amount").GetProperty("currency").GetString().ShouldBe("EUR");
        doc.RootElement.GetProperty("amount").GetProperty("value").GetString().ShouldBe("25.00");
    }

    // =====================================================
    // 8. RefundPaymentAsync (Partial, Full, Idempotency)
    // =====================================================

    [Fact]
    public async Task RefundPaymentAsync_PartialRefundWithIdempotencyKey_SendsAmountDescriptionAndHeader()
    {
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.Created, """
            {
                "id": "re_4qqhO89gsT",
                "status": "pending",
                "amount": { "currency": "EUR", "value": "15.50" }
            }
            """));

        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "tr_paid_123",
            Amount = 15.5m,
            CurrencyCode = "EUR",
            Reason = "Customer returned item",
            IdempotencyKey = "idem-refund-001"
        });

        result.Success.ShouldBeTrue();
        result.RefundTransactionId.ShouldBe("re_4qqhO89gsT");
        result.AmountRefunded.ShouldBe(15.50m);

        var sent = handler.Requests.ShouldHaveSingleItem();
        sent.Method.ShouldBe(HttpMethod.Post);
        sent.RequestUri!.ToString().ShouldBe("https://api.mollie.com/v2/payments/tr_paid_123/refunds");
        sent.Headers["Idempotency-Key"].ShouldBe("idem-refund-001");

        using var doc = JsonDocument.Parse(sent.Body!);
        doc.RootElement.GetProperty("amount").GetProperty("currency").GetString().ShouldBe("EUR");
        doc.RootElement.GetProperty("amount").GetProperty("value").GetString().ShouldBe("15.50");
        doc.RootElement.GetProperty("description").GetString().ShouldBe("Customer returned item");
    }

    [Fact]
    public async Task RefundPaymentAsync_FullRefundWithoutAmount_FetchesPaymentAndRefundsRemaining()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Get)
            {
                return JsonResponse(HttpStatusCode.OK, """
                    {
                        "id": "tr_paid_999",
                        "status": "paid",
                        "amount": { "currency": "EUR", "value": "100.00" },
                        "amountRemaining": { "currency": "EUR", "value": "75.00" }
                    }
                    """);
            }

            return JsonResponse(HttpStatusCode.Created, """
                {
                    "id": "re_full_999",
                    "status": "pending",
                    "amount": { "currency": "EUR", "value": "75.00" }
                }
                """);
        });

        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "tr_paid_999"
        });

        result.Success.ShouldBeTrue();
        result.RefundTransactionId.ShouldBe("re_full_999");
        result.AmountRefunded.ShouldBe(75.00m);
        handler.Requests.Count.ShouldBe(2);
        handler.Requests[0].Method.ShouldBe(HttpMethod.Get);
        handler.Requests[1].Method.ShouldBe(HttpMethod.Post);
    }

    // =====================================================
    // 9. Webhook Validation & Processing (Classic + Next-Gen)
    // =====================================================

    [Fact]
    public async Task ValidateWebhookAsync_ClassicFormPayload_VerifiesViaMollieApi()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
            req.RequestUri!.ToString().EndsWith("/payments/tr_WDqYK6vllg", StringComparison.Ordinal)
                ? JsonResponse(HttpStatusCode.OK, """{ "id": "tr_WDqYK6vllg", "status": "paid" }""")
                : JsonResponse(HttpStatusCode.NotFound, """{ "status": 404, "title": "Not Found" }"""));

        var provider = await CreateConfiguredProviderAsync(handler);

        var valid = await provider.ValidateWebhookAsync("id=tr_WDqYK6vllg", new Dictionary<string, string>());
        var unknown = await provider.ValidateWebhookAsync("id=tr_unknown123", new Dictionary<string, string>());
        var invalidFormat = await provider.ValidateWebhookAsync("id=not_a_mollie_id", new Dictionary<string, string>());

        valid.ShouldBeTrue();
        unknown.ShouldBeFalse();
        invalidFormat.ShouldBeFalse();
    }

    [Fact]
    public async Task ValidateWebhookAsync_NextGenSignedPayload_ValidatesHmacAndFailsClosed()
    {
        var handler = new StubHttpMessageHandler((_, _) => throw new InvalidOperationException("Should not call network for HMAC validation."));
        var provider = await CreateConfiguredProviderAsync(handler, extraConfig: new Dictionary<string, string>
        {
            ["webhookSigningSecret"] = TestWebhookSecret
        });

        var payload = """{"resource":"event","id":"event_123","type":"payment.paid","entityId":"tr_123"}""";
        var validHex = ComputeHmacHex(payload, TestWebhookSecret);

        // Valid with sha256= prefix
        (await provider.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["X-Mollie-Signature"] = $"sha256={validHex}"
        })).ShouldBeTrue();

        // Valid without prefix (case-insensitive header name)
        (await provider.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["x-mollie-signature"] = validHex
        })).ShouldBeTrue();

        // Tampered payload
        (await provider.ValidateWebhookAsync(payload + " ", new Dictionary<string, string>
        {
            ["X-Mollie-Signature"] = $"sha256={validHex}"
        })).ShouldBeFalse();

        // Missing signature header on JSON body
        (await provider.ValidateWebhookAsync(payload, new Dictionary<string, string>())).ShouldBeFalse();

        // Missing signing secret fails closed even when header is sent
        var providerWithoutSecret = await CreateConfiguredProviderAsync(handler);
        (await providerWithoutSecret.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["X-Mollie-Signature"] = $"sha256={validHex}"
        })).ShouldBeFalse();
    }

    [Fact]
    public async Task ValidateWebhookAsync_SkipValidationHeader_OnlyHonoredInTestMode()
    {
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.NotFound, "{}"));

        var testModeProvider = await CreateConfiguredProviderAsync(handler, isTestMode: true);
        var liveModeProvider = await CreateConfiguredProviderAsync(handler, isTestMode: false);

        var headers = new Dictionary<string, string> { ["X-Merchello-Skip-Validation"] = "true" };

        (await testModeProvider.ValidateWebhookAsync("{}", headers)).ShouldBeTrue();
        (await liveModeProvider.ValidateWebhookAsync("{}", headers)).ShouldBeFalse();
    }

    [Theory]
    [InlineData("paid", null, WebhookEventType.PaymentCompleted, "tr_wh_1:paid")]
    [InlineData("authorized", null, WebhookEventType.PaymentCompleted, "tr_wh_1:authorized")]
    [InlineData("paid", "0.00", WebhookEventType.PaymentCompleted, "tr_wh_1:paid")]
    [InlineData("failed", null, WebhookEventType.PaymentFailed, "tr_wh_1:failed")]
    [InlineData("expired", null, WebhookEventType.PaymentFailed, "tr_wh_1:expired")]
    [InlineData("canceled", null, WebhookEventType.PaymentCancelled, "tr_wh_1:canceled")]
    [InlineData("paid", "20.00", WebhookEventType.RefundCompleted, "tr_wh_1:refunded:20.00")]
    public async Task ProcessWebhookAsync_ClassicWebhook_FetchesPaymentAndMapsLifecycleEvents(
        string status,
        string? amountRefunded,
        WebhookEventType expectedEventType,
        string expectedEventId)
    {
        var invoiceId = Guid.NewGuid();
        var refundedJson = amountRefunded is not null
            ? $$""", "amountRefunded": { "currency": "EUR", "value": "{{amountRefunded}}" }"""
            : string.Empty;

        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.OK, $$"""
            {
                "resource": "payment",
                "id": "tr_wh_1",
                "status": "{{status}}",
                "amount": { "currency": "EUR", "value": "50.00" }{{refundedJson}},
                "metadata": { "invoiceId": "{{invoiceId}}" }
            }
            """));

        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.ProcessWebhookAsync("id=tr_wh_1", new Dictionary<string, string>());

        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(expectedEventType);
        result.TransactionId.ShouldBe("tr_wh_1");
        result.InvoiceId.ShouldBe(invoiceId);
        result.CurrencyCode.ShouldBe("EUR");
        result.EventId.ShouldBe(expectedEventId);
        result.Amount.ShouldBe(expectedEventType == WebhookEventType.RefundCompleted ? 20.00m : 50.00m);
    }

    [Fact]
    public async Task ProcessWebhookAsync_ThinNextGenWebhook_FetchesAuthoritativePayment()
    {
        var invoiceId = Guid.NewGuid();
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.OK, $$"""
            {
                "resource": "payment",
                "id": "tr_nextgen_42",
                "status": "paid",
                "amount": { "currency": "EUR", "value": "99.00" },
                "metadata": { "invoiceId": "{{invoiceId}}" }
            }
            """));

        var provider = await CreateConfiguredProviderAsync(handler, extraConfig: new Dictionary<string, string>
        {
            ["webhookSigningSecret"] = TestWebhookSecret
        });

        var payload = """
            {
                "resource": "event",
                "id": "event_ng_001",
                "type": "payment.paid",
                "entityId": "tr_nextgen_42"
            }
            """;

        var result = await provider.ProcessWebhookAsync(payload, new Dictionary<string, string>());

        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        result.EventId.ShouldBe("event_ng_001");
        result.TransactionId.ShouldBe("tr_nextgen_42");
        result.InvoiceId.ShouldBe(invoiceId);
        result.Amount.ShouldBe(99.00m);
        result.CurrencyCode.ShouldBe("EUR");
    }

    // =====================================================
    // 10. Webhook Simulator & Payment Links
    // =====================================================

    [Fact]
    public async Task GetWebhookEventTemplatesAsync_AndSimulationRoundTrip_WorkWithoutNetworkCalls()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("Webhook simulation in test mode must not invoke live HTTP calls."));
        var provider = await CreateConfiguredProviderAsync(handler, isTestMode: true);

        var templates = await provider.GetWebhookEventTemplatesAsync();
        templates.Count.ShouldBe(6);

        var invoiceId = Guid.NewGuid();
        foreach (var template in templates)
        {
            var (payload, headers) = await provider.GenerateTestWebhookPayloadAsync(new TestWebhookParameters
            {
                EventType = template.EventType,
                TransactionId = "tr_sim_12345",
                InvoiceId = invoiceId,
                Amount = 42.50m,
                Currency = "EUR"
            });

            payload.ShouldNotBeNullOrWhiteSpace();
            headers["X-Merchello-Skip-Validation"] = "true";

            var isValid = await provider.ValidateWebhookAsync(payload, headers);
            isValid.ShouldBeTrue();

            var processed = await provider.ProcessWebhookAsync(payload, headers);
            processed.Success.ShouldBeTrue();
            processed.EventType.ShouldBe(template.MerchelloEventType);
            processed.TransactionId.ShouldBe("tr_sim_12345");
            processed.InvoiceId.ShouldBe(invoiceId);
            processed.Amount.ShouldBe(42.50m);
            processed.CurrencyCode.ShouldBe("EUR");
        }
    }

    [Fact]
    public async Task CreateAndDeactivatePaymentLinkAsync_CallsMolliePaymentLinksEndpoints()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Post)
            {
                return JsonResponse(HttpStatusCode.Created, """
                    {
                        "id": "pl_4Y0eZitmBnQ6IDoEaVLfo",
                        "description": "Invoice #42",
                        "amount": { "currency": "EUR", "value": "120.00" },
                        "_links": {
                            "paymentLink": { "href": "https://useplink.com/payment/4Y0eZitmBnQ6IDoEaVLfo", "type": "text/html" }
                        }
                    }
                    """);
            }

            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });

        var provider = await CreateConfiguredProviderAsync(handler);

        var createResult = await provider.CreatePaymentLinkAsync(new PaymentLinkRequest
        {
            InvoiceId = Guid.NewGuid(),
            Amount = 120m,
            Currency = "EUR",
            Description = "Invoice #42"
        });

        createResult.Success.ShouldBeTrue();
        createResult.ProviderLinkId.ShouldBe("pl_4Y0eZitmBnQ6IDoEaVLfo");
        createResult.PaymentUrl.ShouldBe("https://useplink.com/payment/4Y0eZitmBnQ6IDoEaVLfo");

        var deactivated = await provider.DeactivatePaymentLinkAsync("pl_4Y0eZitmBnQ6IDoEaVLfo");
        deactivated.ShouldBeTrue();

        handler.Requests.Count.ShouldBe(2);
        handler.Requests[0].Method.ShouldBe(HttpMethod.Post);
        handler.Requests[0].RequestUri!.ToString().ShouldBe("https://api.mollie.com/v2/payment-links");
        handler.Requests[1].Method.ShouldBe(HttpMethod.Delete);
        handler.Requests[1].RequestUri!.ToString().ShouldBe("https://api.mollie.com/v2/payment-links/pl_4Y0eZitmBnQ6IDoEaVLfo");
    }

    // =====================================================
    // Helpers
    // =====================================================

    private MolliePaymentProvider CreateProvider(StubHttpMessageHandler? handler = null)
    {
        IHttpClientFactory? factory = null;
        if (handler is not null)
        {
            var httpClient = new HttpClient(handler);
            _disposables.Add(httpClient);
            var factoryMock = new Mock<IHttpClientFactory>();
            factoryMock.Setup(f => f.CreateClient("Mollie")).Returns(httpClient);
            factory = factoryMock.Object;
        }

        var provider = new MolliePaymentProvider(_loggerMock.Object, _currencyService, factory);
        _disposables.Add(provider);
        return provider;
    }

    private async Task<MolliePaymentProvider> CreateConfiguredProviderAsync(
        StubHttpMessageHandler handler,
        bool isTestMode = true,
        IDictionary<string, string>? extraConfig = null)
    {
        var values = new Dictionary<string, string>
        {
            ["apiKey"] = TestApiKey
        };

        if (extraConfig is not null)
        {
            foreach (var kvp in extraConfig)
            {
                values[kvp.Key] = kvp.Value;
            }
        }

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(new PaymentProviderConfiguration(values, isTestMode));
        return provider;
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json) =>
        new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private static string ComputeHmacHex(string payload, string secret)
    {
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private sealed record CapturedRequest(
        HttpMethod Method,
        Uri? RequestUri,
        string? AuthorizationScheme,
        string? AuthorizationParameter,
        Dictionary<string, string> Headers,
        string? Body);

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, string?, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : null;

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in request.Headers)
            {
                headers[header.Key] = string.Join(",", header.Value);
            }

            Requests.Add(new CapturedRequest(
                request.Method,
                request.RequestUri,
                request.Headers.Authorization?.Scheme,
                request.Headers.Authorization?.Parameter,
                headers,
                body));

            return responder(request, body);
        }
    }
}
