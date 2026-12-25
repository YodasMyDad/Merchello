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

        var voidResult = await provider.VoidPaymentAsync("tr_WDqYK6vllg");
        voidResult.Success.ShouldBeFalse();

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
        sent.Headers.ShouldContainKey("Idempotency-Key");
        sent.Headers["Idempotency-Key"].ShouldNotBeNullOrWhiteSpace();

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
        // Standard test_/live_ API keys are already profile-scoped: profileId and testmode must be omitted to avoid 422
        root.TryGetProperty("profileId", out _).ShouldBeFalse();
        root.TryGetProperty("testmode", out _).ShouldBeFalse();
        root.GetProperty("metadata").GetProperty("invoiceId").GetString().ShouldBe(invoiceId.ToString());
        root.TryGetProperty("method", out _).ShouldBeFalse();
        root.TryGetProperty("captureMode", out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData("test_dHar4XY7LxsDOtmnkVtjNVWXLSlXsM", true, false, false)]
    [InlineData("live_dHar4XY7LxsDOtmnkVtjNVWXLSlXsM", false, false, false)]
    [InlineData("access_oauth_org_token_12345", true, true, true)]
    [InlineData("access_oauth_org_token_12345", false, true, false)]
    public async Task CreatePaymentSessionAsync_ProfileIdAndTestmode_OnlySerializedForOAuthOrOrgTokens(
        string apiKey,
        bool isTestMode,
        bool expectProfileId,
        bool expectTestmode)
    {
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.Created, """
            {
                "id": "tr_oauth_123",
                "status": "open",
                "_links": { "checkout": { "href": "https://www.mollie.com/checkout/tr_oauth_123" } }
            }
            """));

        var provider = await CreateConfiguredProviderAsync(handler, isTestMode: isTestMode, extraConfig: new Dictionary<string, string>
        {
            ["apiKey"] = apiKey,
            ["profileId"] = "pfl_QkEhN94Ba"
        });

        var result = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            Amount = 30m,
            Currency = "EUR",
            ReturnUrl = "https://shop.example.com/checkout/return",
            CancelUrl = "https://shop.example.com/checkout/cancel"
        });

        result.Success.ShouldBeTrue();
        using var doc = JsonDocument.Parse(handler.Requests.Single().Body!);
        doc.RootElement.TryGetProperty("profileId", out var profileEl).ShouldBe(expectProfileId);
        if (expectProfileId)
        {
            profileEl.GetString().ShouldBe("pfl_QkEhN94Ba");
        }

        doc.RootElement.TryGetProperty("testmode", out var testmodeEl).ShouldBe(expectTestmode);
        if (expectTestmode)
        {
            testmodeEl.GetBoolean().ShouldBeTrue();
        }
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
                "id": "tr_card_123",
                "status": "open",
                "_links": { "checkout": { "href": "https://www.mollie.com/checkout/creditcard/tr_card_123" } }
            }
            """));

        var provider = await CreateConfiguredProviderAsync(handler, extraConfig: new Dictionary<string, string>
        {
            ["captureMode"] = "manual"
        });

        var result = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            MethodAlias = "creditcard",
            Amount = 25m,
            Currency = "EUR",
            ReturnUrl = "https://localhost:44391/checkout/return",
            CancelUrl = "https://localhost:44391/checkout/cancel",
            WebhookUrl = "https://localhost:44391/umbraco/merchello/webhooks/payments/mollie"
        });

        result.Success.ShouldBeTrue();
        using var doc = JsonDocument.Parse(handler.Requests.Single().Body!);
        doc.RootElement.GetProperty("method").GetString().ShouldBe("creditcard");
        doc.RootElement.GetProperty("captureMode").GetString().ShouldBe("manual");
        doc.RootElement.TryGetProperty("webhookUrl", out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData("mollie", true)]
    [InlineData("creditcard", true)]
    [InlineData("klarna", true)]
    [InlineData("ideal", false)]
    [InlineData("bancontact", false)]
    [InlineData("banktransfer", false)]
    [InlineData("eps", false)]
    [InlineData("przelewy24", false)]
    public async Task CreatePaymentSessionAsync_ManualCaptureAllowlist_OnlySetsCaptureModeForEligibleMethods(
        string methodAlias,
        bool shouldSetManualCapture)
    {
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.Created, """
            {
                "id": "tr_allowlist_1",
                "status": "open",
                "_links": { "checkout": { "href": "https://www.mollie.com/checkout/tr_allowlist_1" } }
            }
            """));

        var provider = await CreateConfiguredProviderAsync(handler, extraConfig: new Dictionary<string, string>
        {
            ["captureMode"] = "manual"
        });

        var result = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            MethodAlias = methodAlias,
            Amount = 40m,
            Currency = "EUR",
            ReturnUrl = "https://shop.example.com/checkout/return",
            CancelUrl = "https://shop.example.com/checkout/cancel"
        });

        result.Success.ShouldBeTrue();
        using var doc = JsonDocument.Parse(handler.Requests.Single().Body!);
        doc.RootElement.TryGetProperty("captureMode", out var captureModeEl).ShouldBe(shouldSetManualCapture);
        if (shouldSetManualCapture)
        {
            captureModeEl.GetString().ShouldBe("manual");
        }
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_KlarnaMethod_PopulatesLinesAndBillingAddressAndTruncatesDescription()
    {
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.Created, """
            {
                "id": "tr_klarna_1",
                "status": "open",
                "_links": { "checkout": { "href": "https://www.mollie.com/checkout/klarna/tr_klarna_1" } }
            }
            """));

        var provider = await CreateConfiguredProviderAsync(handler);
        var longDescription = new string('A', 300);

        var result = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            MethodAlias = "klarna",
            Amount = 120m,
            Currency = "EUR",
            Description = longDescription,
            CustomerName = "Jane Van Der Berg",
            CustomerEmail = "jane@example.com",
            BillingPhone = "+31612345678",
            BillingAddressOne = "Keizersgracht 126",
            BillingAddressTwo = "Apt 4B",
            BillingTownCity = "Amsterdam",
            BillingPostalCode = "1015 CW",
            BillingRegionCode = "NH",
            BillingCountryCode = "nl",
            ReturnUrl = "https://shop.example.com/checkout/return",
            CancelUrl = "https://shop.example.com/checkout/cancel",
            OrderLines =
            [
                new PaymentRequestLineItem
                {
                    Name = "Nordic Lamp",
                    Sku = "LAMP-01",
                    Quantity = 2,
                    UnitPrice = 50m,
                    TotalAmount = 100m,
                    TaxRate = 21m,
                    TaxAmount = 17.36m,
                    Type = "physical"
                },
                new PaymentRequestLineItem
                {
                    Name = "Express Shipping",
                    Quantity = 1,
                    UnitPrice = 20m,
                    TotalAmount = 20m,
                    TaxRate = 21m,
                    TaxAmount = 3.47m,
                    Type = "shipping_fee"
                }
            ]
        });

        result.Success.ShouldBeTrue();
        using var doc = JsonDocument.Parse(handler.Requests.Single().Body!);
        var root = doc.RootElement;
        root.GetProperty("method").GetString().ShouldBe("klarna");
        root.GetProperty("description").GetString()!.Length.ShouldBe(255);

        var billing = root.GetProperty("billingAddress");
        billing.GetProperty("givenName").GetString().ShouldBe("Jane");
        billing.GetProperty("familyName").GetString().ShouldBe("Van Der Berg");
        billing.GetProperty("email").GetString().ShouldBe("jane@example.com");
        billing.GetProperty("phone").GetString().ShouldBe("+31612345678");
        billing.GetProperty("streetAndNumber").GetString().ShouldBe("Keizersgracht 126");
        billing.GetProperty("streetAdditional").GetString().ShouldBe("Apt 4B");
        billing.GetProperty("postalCode").GetString().ShouldBe("1015 CW");
        billing.GetProperty("city").GetString().ShouldBe("Amsterdam");
        billing.GetProperty("region").GetString().ShouldBe("NH");
        billing.GetProperty("country").GetString().ShouldBe("NL");

        var lines = root.GetProperty("lines");
        lines.GetArrayLength().ShouldBe(2);
        lines[0].GetProperty("type").GetString().ShouldBe("physical");
        lines[0].GetProperty("description").GetString().ShouldBe("Nordic Lamp");
        lines[0].GetProperty("sku").GetString().ShouldBe("LAMP-01");
        lines[0].GetProperty("quantity").GetInt32().ShouldBe(2);
        lines[0].GetProperty("unitPrice").GetProperty("value").GetString().ShouldBe("50.00");
        lines[0].GetProperty("totalAmount").GetProperty("value").GetString().ShouldBe("100.00");
        lines[0].GetProperty("vatRate").GetString().ShouldBe("21.00");
        lines[0].GetProperty("vatAmount").GetProperty("value").GetString().ShouldBe("17.36");
        lines[1].GetProperty("type").GetString().ShouldBe("shipping_fee");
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

    /// <summary>The order changed while the shopper paid. Money that was taken is no failed payment.</summary>
    [Theory]
    [InlineData("paid", 12, "EUR", "amount_mismatch", true)]
    [InlineData("authorized", 10, "GBP", "currency_mismatch", true)]
    [InlineData("expired", 12, "EUR", "amount_mismatch", false)]
    public async Task ProcessPaymentAsync_ForAnotherAmountThanTheOrder_IsUnclearOnlyWhenMoneyWasTaken(
        string status, int amount, string currency, string errorCode, bool isMoneyTaken)
    {
        var invoiceId = Guid.NewGuid();
        var provider = await CreateConfiguredProviderAsync(new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.OK, $$"""
            {
                "id": "tr_other",
                "status": "{{status}}",
                "amount": { "currency": "EUR", "value": "10.00" },
                "metadata": { "invoiceId": "{{invoiceId}}" }
            }
            """)));

        var result = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "mollie",
            SessionId = "tr_other",
            Amount = amount,
            CurrencyCode = currency
        });

        result.Success.ShouldBeFalse();
        result.ErrorCode.ShouldBe(errorCode);
        result.IsTransientFailure.ShouldBe(isMoneyTaken);
        result.TransactionId.ShouldBe(isMoneyTaken ? "tr_other" : null);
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
        sent.Headers.ShouldContainKey("Idempotency-Key");
        using var doc = JsonDocument.Parse(sent.Body!);
        doc.RootElement.TryGetProperty("amount", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task CapturePaymentAsync_WhenCaptureStatusIsFailed_ReturnsFailure()
    {
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.Created, """
            {
                "id": "cpt_failed_1",
                "status": "failed",
                "amount": { "currency": "EUR", "value": "80.00" }
            }
            """));

        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.CapturePaymentAsync("tr_auth_123", amount: 80m, currencyCode: "EUR");

        result.Success.ShouldBeFalse();
        result.ErrorCode.ShouldBe("capture_failed");
    }

    // =====================================================
    // 7b. VoidPaymentAsync (Release Authorization & Open Cancel Fallback)
    // =====================================================

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.Accepted)]
    [InlineData(HttpStatusCode.NoContent)]
    public async Task VoidPaymentAsync_AuthorizedPayment_CallsReleaseAuthorizationWithIdempotencyKey(HttpStatusCode statusCode)
    {
        var handler = new StubHttpMessageHandler((_, _) => new HttpResponseMessage(statusCode));
        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.VoidPaymentAsync("tr_auth_void_1");

        result.Success.ShouldBeTrue();
        result.TransactionId.ShouldBe("tr_auth_void_1");

        var sent = handler.Requests.ShouldHaveSingleItem();
        sent.Method.ShouldBe(HttpMethod.Post);
        sent.RequestUri!.ToString().ShouldBe("https://api.mollie.com/v2/payments/tr_auth_void_1/release-authorization");
        sent.Headers.ShouldContainKey("Idempotency-Key");
        sent.Headers["Idempotency-Key"].ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task VoidPaymentAsync_WhenOpenAndCancelable_FallsBackToDeletePayment()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.EndsWith("/release-authorization", StringComparison.Ordinal))
            {
                return JsonResponse(HttpStatusCode.UnprocessableEntity, """
                    { "status": 422, "title": "Unprocessable Entity", "detail": "The payment is open and cannot be released" }
                    """);
            }

            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v2/payments/tr_open_cancel_1")
            {
                return JsonResponse(HttpStatusCode.OK, """
                    { "id": "tr_open_cancel_1", "status": "open", "isCancelable": true }
                    """);
            }

            if (req.Method == HttpMethod.Delete && req.RequestUri!.AbsolutePath == "/v2/payments/tr_open_cancel_1")
            {
                return JsonResponse(HttpStatusCode.OK, """{ "id": "tr_open_cancel_1", "status": "canceled" }""");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.VoidPaymentAsync("tr_open_cancel_1");

        result.Success.ShouldBeTrue();
        result.TransactionId.ShouldBe("tr_open_cancel_1");
        handler.Requests.Count.ShouldBe(3);
        handler.Requests[0].Method.ShouldBe(HttpMethod.Post);
        handler.Requests[1].Method.ShouldBe(HttpMethod.Get);
        handler.Requests[2].Method.ShouldBe(HttpMethod.Delete);
    }

    [Fact]
    public async Task VoidPaymentAsync_WhenOpenButNotCancelable_FailsWithoutCallingDelete()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Post)
            {
                return JsonResponse(HttpStatusCode.UnprocessableEntity, """
                    { "status": 422, "title": "Unprocessable Entity", "detail": "Cannot release authorization" }
                    """);
            }

            return JsonResponse(HttpStatusCode.OK, """
                { "id": "tr_open_nocancel", "status": "open", "isCancelable": false }
                """);
        });

        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.VoidPaymentAsync("tr_open_nocancel");

        result.Success.ShouldBeFalse();
        handler.Requests.Count.ShouldBe(2);
        handler.Requests.ShouldNotContain(r => r.Method == HttpMethod.Delete);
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

        // Comma-separated rotated signatures: accepts if any candidate matches
        (await provider.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["X-Mollie-Signature"] = $"sha256=0000000000000000000000000000000000000000000000000000000000000000, sha256={validHex}"
        })).ShouldBeTrue();

        (await provider.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["X-Mollie-Signature"] = "sha256=1111, sha256=2222"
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

    [Theory]
    [InlineData("queued", WebhookEventType.RefundCompleted)]
    [InlineData("pending", WebhookEventType.RefundCompleted)]
    [InlineData("processing", WebhookEventType.RefundCompleted)]
    [InlineData("refunded", WebhookEventType.RefundCompleted)]
    [InlineData("failed", WebhookEventType.RefundFailed)]
    [InlineData("canceled", WebhookEventType.RefundFailed)]
    public async Task ProcessWebhookAsync_NextGenRefundEntity_PreservesRefundIdAndFiltersStatuses(
        string refundStatus,
        WebhookEventType expectedEventType)
    {
        var invoiceId = Guid.NewGuid();
        var handler = new StubHttpMessageHandler((_, _) => throw new InvalidOperationException("No HTTP call expected."));
        var provider = await CreateConfiguredProviderAsync(handler);

        var payload = $$"""
            {
                "resource": "event",
                "id": "event_ref_{{refundStatus}}",
                "type": "refund.{{refundStatus}}",
                "entityId": "re_delta_001",
                "_embedded": {
                    "entity": {
                        "resource": "refund",
                        "id": "re_delta_001",
                        "paymentId": "tr_parent_001",
                        "status": "{{refundStatus}}",
                        "amount": { "currency": "EUR", "value": "15.00" },
                        "metadata": { "invoiceId": "{{invoiceId}}" }
                    }
                }
            }
            """;

        var result = await provider.ProcessWebhookAsync(payload, new Dictionary<string, string>());

        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(expectedEventType);
        result.TransactionId.ShouldBe("re_delta_001");
        result.OriginalTransactionId.ShouldBe("tr_parent_001");
        result.IsCumulativeRefundAmount.ShouldBeFalse();
        result.Amount.ShouldBe(15.00m);
        result.CurrencyCode.ShouldBe("EUR");
        result.InvoiceId.ShouldBe(invoiceId);
    }

    [Fact]
    public async Task ProcessWebhookAsync_ChargebackNextGenAndClassic_MapsLostAndWon()
    {
        var invoiceId = Guid.NewGuid();
        var chargebacks = JsonResponse(HttpStatusCode.OK, """{ "count": 0, "_embedded": { "chargebacks": [] } }""");
        var handler = new StubHttpMessageHandler((req, _) => req.RequestUri!.AbsolutePath.EndsWith("/chargebacks")
            ? chargebacks
            : JsonResponse(HttpStatusCode.OK, $$"""
            {
                "resource": "payment",
                "id": "tr_classic_cb_1",
                "status": "paid",
                "amount": { "currency": "EUR", "value": "80.00" },
                "amountChargedBack": { "currency": "EUR", "value": "80.00" },
                "metadata": { "invoiceId": "{{invoiceId}}" }
            }
            """));

        var provider = await CreateConfiguredProviderAsync(handler);

        // 1. Classic id=tr_* webhook with amountChargedBack > 0. Without a chargeback nobody can tell where the money is
        var classicResult = await provider.ProcessWebhookAsync("id=tr_classic_cb_1", new Dictionary<string, string>());
        classicResult.Success.ShouldBeTrue();
        classicResult.EventType.ShouldBe(WebhookEventType.DisputeOpened);
        classicResult.TransactionId.ShouldBe("tr_classic_cb_1");
        classicResult.OriginalTransactionId.ShouldBe("tr_classic_cb_1");
        classicResult.Amount.ShouldBe(80.00m);
        classicResult.InvoiceId.ShouldBe(invoiceId);

        chargebacks = JsonResponse(HttpStatusCode.OK, """
            {
                "count": 2,
                "_embedded": {
                    "chargebacks": [
                        { "resource": "chargeback", "id": "chb_1", "paymentId": "tr_classic_cb_1", "amount": { "currency": "EUR", "value": "50.00" }, "createdAt": "2026-03-01T10:00:00+00:00", "reversedAt": "2026-04-01T10:00:00+00:00" },
                        { "resource": "chargeback", "id": "chb_2", "paymentId": "tr_classic_cb_1", "amount": { "currency": "EUR", "value": "30.00" }, "createdAt": "2026-03-02T10:00:00+00:00", "reversedAt": null }
                    ]
                }
            }
            """);
        classicResult = await provider.ProcessWebhookAsync("id=tr_classic_cb_1", new Dictionary<string, string>());
        classicResult.EventType.ShouldBe(WebhookEventType.DisputeResolved);
        classicResult.OriginalTransactionId.ShouldBe("tr_classic_cb_1");
        classicResult.InvoiceId.ShouldBe(invoiceId);
        classicResult.DisputeEntries!.Select(e => (e.DisputeId, e.Outcome, e.Amount, e.OccurredAtUtc)).ShouldBe(
        [
            ("chb_1", "won", 50m, new DateTime(2026, 4, 1, 10, 0, 0, DateTimeKind.Utc)),
            ("chb_2", "lost", 30m, new DateTime(2026, 3, 2, 10, 0, 0, DateTimeKind.Utc))
        ]);

        // Mollie sends the webhook again when it does not get a 200
        chargebacks = JsonResponse(HttpStatusCode.ServiceUnavailable, "{}");
        (await provider.ProcessWebhookAsync("id=tr_classic_cb_1", new Dictionary<string, string>())).Success.ShouldBeFalse();

        // 2. Next-Gen chargeback.received
        var receivedPayload = $$"""
            {
                "resource": "event",
                "id": "event_chb_1",
                "type": "chargeback.received",
                "entityId": "chb_n9z0tp",
                "_embedded": {
                    "entity": {
                        "resource": "chargeback",
                        "id": "chb_n9z0tp",
                        "paymentId": "tr_pay_cb_1",
                        "amount": { "currency": "EUR", "value": "45.00" },
                        "reason": { "code": "AM04", "description": "Insufficient funds" },
                        "metadata": { "invoiceId": "{{invoiceId}}" }
                    }
                }
            }
            """;

        var receivedResult = await provider.ProcessWebhookAsync(receivedPayload, new Dictionary<string, string>());
        receivedResult.Success.ShouldBeTrue();
        receivedResult.EventType.ShouldBe(WebhookEventType.DisputeResolved);
        receivedResult.TransactionId.ShouldBe("chb_n9z0tp");
        receivedResult.OriginalTransactionId.ShouldBe("tr_pay_cb_1");
        receivedResult.Amount.ShouldBe(45.00m);
        receivedResult.Reason.ShouldBe("AM04: Insufficient funds");
        receivedResult.DisputeOutcome.ShouldBe("lost");

        // 3. Next-Gen chargeback.reversed
        var reversedPayload = $$"""
            {
                "resource": "event",
                "id": "event_chb_2",
                "type": "chargeback.reversed",
                "entityId": "chb_n9z0tp",
                "_embedded": {
                    "entity": {
                        "resource": "chargeback",
                        "id": "chb_n9z0tp",
                        "paymentId": "tr_pay_cb_1",
                        "amount": { "currency": "EUR", "value": "45.00" },
                        "reversedAt": "2026-04-01T10:00:00+00:00"
                    }
                }
            }
            """;

        var reversedResult = await provider.ProcessWebhookAsync(reversedPayload, new Dictionary<string, string>());
        reversedResult.Success.ShouldBeTrue();
        reversedResult.EventType.ShouldBe(WebhookEventType.DisputeResolved);
        reversedResult.TransactionId.ShouldBe("chb_n9z0tp");
        reversedResult.OriginalTransactionId.ShouldBe("tr_pay_cb_1");
        reversedResult.DisputeOutcome.ShouldBe("won");
    }

    [Fact]
    public async Task ValidateAndProcessWebhookAsync_PaymentLinkId_FetchesPaymentsAndResolvesInvoiceId()
    {
        var invoiceId = Guid.NewGuid();
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/v2/payment-links/pl_4Y0eZitmBnQ6IDoEaVLfo")
            {
                return JsonResponse(HttpStatusCode.OK, """
                    { "resource": "payment-link", "id": "pl_4Y0eZitmBnQ6IDoEaVLfo", "description": "Invoice link" }
                    """);
            }

            if (req.RequestUri!.AbsolutePath == "/v2/payment-links/pl_4Y0eZitmBnQ6IDoEaVLfo/payments")
            {
                return JsonResponse(HttpStatusCode.OK, $$"""
                    {
                        "count": 1,
                        "_embedded": {
                            "payments": [
                                {
                                    "resource": "payment",
                                    "id": "tr_from_link_1",
                                    "status": "paid",
                                    "amount": { "currency": "EUR", "value": "120.00" },
                                    "description": "Invoice #{{invoiceId}}"
                                }
                            ]
                        }
                    }
                    """);
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var provider = await CreateConfiguredProviderAsync(handler);

        // Classic id=pl_* validation & processing
        (await provider.ValidateWebhookAsync("id=pl_4Y0eZitmBnQ6IDoEaVLfo", new Dictionary<string, string>())).ShouldBeTrue();

        var classicResult = await provider.ProcessWebhookAsync("id=pl_4Y0eZitmBnQ6IDoEaVLfo", new Dictionary<string, string>());
        classicResult.Success.ShouldBeTrue();
        classicResult.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        classicResult.TransactionId.ShouldBe("tr_from_link_1");
        classicResult.Amount.ShouldBe(120.00m);
        classicResult.CurrencyCode.ShouldBe("EUR");
        classicResult.InvoiceId.ShouldBe(invoiceId);

        // Next-Gen payment-link.paid processing
        var nextGenPayload = """
            {
                "resource": "event",
                "id": "event_pl_1",
                "type": "payment-link.paid",
                "entityId": "pl_4Y0eZitmBnQ6IDoEaVLfo"
            }
            """;

        var nextGenResult = await provider.ProcessWebhookAsync(nextGenPayload, new Dictionary<string, string>());
        nextGenResult.Success.ShouldBeTrue();
        nextGenResult.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        nextGenResult.EventId.ShouldBe("event_pl_1");
        nextGenResult.TransactionId.ShouldBe("tr_from_link_1");
        nextGenResult.InvoiceId.ShouldBe(invoiceId);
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
        templates.Count.ShouldBe(8);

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
            if (template.Category == WebhookEventCategory.Dispute)
            {
                processed.TransactionId.ShouldNotBeNull();
                processed.TransactionId!.StartsWith("chb_", StringComparison.Ordinal).ShouldBeTrue();
                processed.OriginalTransactionId.ShouldBe("tr_sim_12345");
                if (template.EventType == "chargeback.reversed")
                {
                    processed.DisputeOutcome.ShouldBe("won");
                }
            }
            else
            {
                processed.TransactionId.ShouldBe("tr_sim_12345");
            }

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
                        "expiresAt": "2026-06-01T14:00:00+02:00",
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
            Description = new string('B', 280),
            WebhookUrl = "https://shop.example.com/umbraco/merchello/webhooks/payments/mollie",
            ReturnUrl = "https://shop.example.com/checkout/return"
        });

        createResult.Success.ShouldBeTrue();
        createResult.ProviderLinkId.ShouldBe("pl_4Y0eZitmBnQ6IDoEaVLfo");
        createResult.PaymentUrl.ShouldBe("https://useplink.com/payment/4Y0eZitmBnQ6IDoEaVLfo");
        createResult.ExpiresAt.ShouldBe(new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc));

        var deactivated = await provider.DeactivatePaymentLinkAsync("pl_4Y0eZitmBnQ6IDoEaVLfo");
        deactivated.ShouldBeTrue();

        handler.Requests.Count.ShouldBe(2);
        handler.Requests[0].Method.ShouldBe(HttpMethod.Post);
        handler.Requests[0].RequestUri!.ToString().ShouldBe("https://api.mollie.com/v2/payment-links");
        handler.Requests[0].Headers.ShouldContainKey("Idempotency-Key");
        using (var doc = JsonDocument.Parse(handler.Requests[0].Body!))
        {
            doc.RootElement.GetProperty("description").GetString()!.Length.ShouldBe(255);
            doc.RootElement.GetProperty("webhookUrl").GetString()
                .ShouldBe("https://shop.example.com/umbraco/merchello/webhooks/payments/mollie");
            doc.RootElement.GetProperty("redirectUrl").GetString()
                .ShouldBe("https://shop.example.com/checkout/return");
        }

        handler.Requests[1].Method.ShouldBe(HttpMethod.Delete);
        handler.Requests[1].RequestUri!.ToString().ShouldBe("https://api.mollie.com/v2/payment-links/pl_4Y0eZitmBnQ6IDoEaVLfo");
    }

    [Fact]
    public async Task DeactivatePaymentLinkAsync_WhenDeleteReturns422_FallsBackToPatchArchivedTrue()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Delete)
            {
                return JsonResponse(HttpStatusCode.UnprocessableEntity, """
                    { "status": 422, "title": "Unprocessable Entity", "detail": "Payment link already has payments" }
                    """);
            }

            if (req.Method == HttpMethod.Patch)
            {
                return JsonResponse(HttpStatusCode.OK, """{ "id": "pl_used_1", "archived": true }""");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var provider = await CreateConfiguredProviderAsync(handler);

        var deactivated = await provider.DeactivatePaymentLinkAsync("pl_used_1");

        deactivated.ShouldBeTrue();
        handler.Requests.Count.ShouldBe(2);
        handler.Requests[0].Method.ShouldBe(HttpMethod.Delete);
        handler.Requests[1].Method.ShouldBe(HttpMethod.Patch);
        handler.Requests[1].RequestUri!.ToString().ShouldBe("https://api.mollie.com/v2/payment-links/pl_used_1");
        using var patchDoc = JsonDocument.Parse(handler.Requests[1].Body!);
        patchDoc.RootElement.GetProperty("archived").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task CreatePaymentLinkAsync_AppendsCompactInvoiceGuidToken_AndWebhookExtracts32HexGuid()
    {
        var invoiceId = Guid.NewGuid();
        var linkDescription = string.Empty;

        var handler = new StubHttpMessageHandler((req, body) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v2/payment-links")
            {
                using var doc = JsonDocument.Parse(body!);
                linkDescription = doc.RootElement.GetProperty("description").GetString() ?? string.Empty;
                return JsonResponse(HttpStatusCode.Created, $$"""
                    {
                        "id": "pl_corr_1",
                        "description": "{{linkDescription}}",
                        "_links": {
                            "paymentLink": { "href": "https://pay.mollie.com/link/pl_corr_1" }
                        }
                    }
                    """);
            }

            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v2/payments/tr_from_link_1")
            {
                return JsonResponse(HttpStatusCode.OK, $$"""
                    {
                        "id": "tr_from_link_1",
                        "status": "paid",
                        "amount": { "currency": "EUR", "value": "35.00" },
                        "description": "{{linkDescription}}"
                    }
                    """);
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var provider = await CreateConfiguredProviderAsync(handler);

        var linkResult = await provider.CreatePaymentLinkAsync(new PaymentLinkRequest
        {
            InvoiceId = invoiceId,
            Amount = 35.00m,
            Currency = "EUR",
            Description = "Invoice #4042"
        });

        linkResult.Success.ShouldBeTrue();
        linkDescription.ShouldContain($"[{invoiceId:N}]");
        linkDescription.Length.ShouldBeLessThanOrEqualTo(255);

        var webhookResult = await provider.ProcessWebhookAsync("id=tr_from_link_1", new Dictionary<string, string>());
        webhookResult.Success.ShouldBeTrue();
        webhookResult.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        webhookResult.InvoiceId.ShouldBe(invoiceId);
    }

    [Fact]
    public async Task ProcessWebhookAsync_NextGenThinChargebackWebhook_FetchesChargebackResource()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v2/chargebacks")
            {
                return JsonResponse(HttpStatusCode.OK, """
                    {
                        "count": 1,
                        "_embedded": {
                            "chargebacks": [
                                {
                                    "id": "chb_thin_99",
                                    "paymentId": "tr_orig_pay_99",
                                    "amount": { "currency": "EUR", "value": "45.00" },
                                    "reason": { "code": "AM04", "description": "Insufficient funds" }
                                }
                            ]
                        }
                    }
                    """);
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var provider = await CreateConfiguredProviderAsync(handler);
        var thinPayload = """
            {
                "id": "event_chb_thin_1",
                "type": "chargeback.created",
                "entityId": "chb_thin_99"
            }
            """;

        var result = await provider.ProcessWebhookAsync(thinPayload, new Dictionary<string, string>());

        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(WebhookEventType.DisputeResolved);
        result.DisputeOutcome.ShouldBe("lost");
        result.TransactionId.ShouldBe("chb_thin_99");
        result.OriginalTransactionId.ShouldBe("tr_orig_pay_99");
        result.Amount.ShouldBe(45.00m);
        result.CurrencyCode.ShouldBe("EUR");
        result.Reason.ShouldNotBeNull();
        result.Reason!.ShouldContain("Insufficient funds");
        handler.Requests.ShouldContain(r => r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath == "/v2/chargebacks");
    }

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
    public async Task ProcessPaymentAsync_LookupHttpError_OnlyReportsDeclineWhenGatewayAnswered(
        HttpStatusCode statusCode,
        bool expectedTransient)
    {
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(statusCode, "{}"));
        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.ProcessPaymentAsync(CreateLookupRequest());

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBe(expectedTransient);
    }

    [Fact]
    public async Task ProcessPaymentAsync_NetworkErrorTimeoutUnreadableBodyOrUnknownStatus_IsTransient()
    {
        Func<HttpResponseMessage>[] responders =
        [
            () => throw new HttpRequestException("connection reset"),
            () => throw new TaskCanceledException("timed out"),
            () => JsonResponse(HttpStatusCode.OK, "<html>gateway</html>"),
            () => JsonResponse(HttpStatusCode.OK, """{ "id": "tr_lookup_1", "status": "something_new" }""")
        ];

        foreach (var responder in responders)
        {
            var provider = await CreateConfiguredProviderAsync(new StubHttpMessageHandler((_, _) => responder()));

            var result = await provider.ProcessPaymentAsync(CreateLookupRequest());

            result.Success.ShouldBeFalse();
            result.IsTransientFailure.ShouldBeTrue();
        }
    }

    [Fact]
    public async Task ProcessPaymentAsync_WhenCallerCancels_Throws()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var provider = await CreateConfiguredProviderAsync(
            new StubHttpMessageHandler((_, _) => throw new TaskCanceledException()));

        await Should.ThrowAsync<OperationCanceledException>(
            () => provider.ProcessPaymentAsync(CreateLookupRequest(), cts.Token));
    }

    private static ProcessPaymentRequest CreateLookupRequest() => new()
    {
        InvoiceId = Guid.Empty,
        ProviderAlias = "mollie",
        SessionId = "tr_lookup_1"
    };

    // =====================================================
    // Refunds that fail
    // =====================================================

    [Theory]
    [InlineData("failed")]
    [InlineData("canceled")]
    public async Task RefundPaymentAsync_WhenRefundIsReturnedAsFailed_ReturnsFailure(string status)
    {
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.Created, $$"""
            { "id": "re_1", "status": "{{status}}", "amount": { "currency": "EUR", "value": "10.00" } }
            """));
        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "tr_1",
            Amount = 10m,
            CurrencyCode = "EUR"
        });

        result.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task RefundPaymentAsync_FullRefund_NeverExceedsWhatTheCustomerPaid()
    {
        // Figures from Mollie's own sample: amountRemaining includes an extra 25.00 of goodwill allowance.
        string? refundBody = null;
        var handler = new StubHttpMessageHandler((req, body) =>
        {
            if (req.Method == HttpMethod.Get)
            {
                return JsonResponse(HttpStatusCode.OK, """
                    {
                        "id": "tr_1",
                        "status": "paid",
                        "amount": { "currency": "EUR", "value": "35.07" },
                        "amountRefunded": { "currency": "EUR", "value": "5.95" },
                        "amountRemaining": { "currency": "EUR", "value": "54.12" }
                    }
                    """);
            }

            refundBody = body;
            return JsonResponse(HttpStatusCode.Created, """
                { "id": "re_1", "status": "pending", "amount": { "currency": "EUR", "value": "29.12" } }
                """);
        });
        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "tr_1"
        });

        result.AmountRefunded.ShouldBe(29.12m);
        using var doc = JsonDocument.Parse(refundBody!);
        doc.RootElement.GetProperty("amount").GetProperty("value").GetString().ShouldBe("29.12");
        doc.RootElement.GetProperty("metadata").GetProperty("source").GetString().ShouldBe("merchello");
    }

    [Theory]
    // The only refund failed.
    [InlineData("""{ "id": "re_1", "status": "failed", "createdAt": "2026-01-01T10:00:00+00:00" }""", "0.00", "re_1")]
    // An older refund failed after a newer one, made and recorded by Merchello, went through.
    [InlineData("""{ "id": "re_2", "status": "refunded", "createdAt": "2026-01-02T10:00:00+00:00", "metadata": { "source": "merchello" } }, { "id": "re_1", "status": "failed", "createdAt": "2026-01-01T10:00:00+00:00" }""", "5.00", "re_1")]
    // A newer refund made in the Mollie dashboard still has to be recorded.
    [InlineData("""{ "id": "re_2", "status": "refunded", "createdAt": "2026-01-02T10:00:00+00:00" }, { "id": "re_1", "status": "failed", "createdAt": "2026-01-01T10:00:00+00:00" }""", "5.00", null)]
    [InlineData("""{ "id": "re_1", "status": "processing", "createdAt": "2026-01-01T10:00:00+00:00", "metadata": { "source": "merchello" } }""", "5.00", null)]
    public async Task ProcessWebhookAsync_ClassicWebhook_ReportsFailedRefund(
        string refundsJson,
        string amountRefunded,
        string? expectedFailedRefundId)
    {
        var invoiceId = Guid.NewGuid();
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.OK, $$"""
            {
                "resource": "payment",
                "id": "tr_refund_1",
                "status": "paid",
                "amount": { "currency": "EUR", "value": "50.00" },
                "amountRefunded": { "currency": "EUR", "value": "{{amountRefunded}}" },
                "metadata": { "invoiceId": "{{invoiceId}}" },
                "_embedded": { "refunds": [ {{refundsJson}} ] }
            }
            """));
        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.ProcessWebhookAsync("id=tr_refund_1", new Dictionary<string, string>());

        handler.Requests.Single().RequestUri!.Query.ShouldBe("?embed=refunds");
        result.Success.ShouldBeTrue();
        result.InvoiceId.ShouldBe(invoiceId);
        if (expectedFailedRefundId is null)
        {
            result.EventType.ShouldBe(WebhookEventType.RefundCompleted);
            return;
        }

        result.EventType.ShouldBe(WebhookEventType.RefundFailed);
        result.TransactionId.ShouldBe(expectedFailedRefundId);
        result.OriginalTransactionId.ShouldBe("tr_refund_1");
        result.EventId.ShouldBe($"{expectedFailedRefundId}:failed");
    }

    [Fact]
    public async Task ProcessWebhookAsync_ThinNextGenRefundFailed_ReportsFailedRefund()
    {
        var handler = new StubHttpMessageHandler((_, _) => throw new InvalidOperationException("No HTTP call expected."));
        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.ProcessWebhookAsync(
            """{ "resource": "event", "id": "event_1", "type": "refund.failed", "entityId": "re_1" }""",
            new Dictionary<string, string>());

        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(WebhookEventType.RefundFailed);
        result.TransactionId.ShouldBe("re_1");
    }

    // =====================================================
    // Klarna payload rules
    // =====================================================

    [Fact]
    public async Task CreatePaymentSessionAsync_KlarnaPartPayment_SendsOneLineForTheFullAmount()
    {
        var root = await CaptureKlarnaRequestAsync(amount: 80m, taxAmount: null, orderLines: null);

        var lines = root.GetProperty("lines");
        lines.GetArrayLength().ShouldBe(1);
        lines[0].GetProperty("totalAmount").GetProperty("value").GetString().ShouldBe("80.00");
        lines[0].GetProperty("unitPrice").GetProperty("value").GetString().ShouldBe("80.00");
        lines[0].TryGetProperty("vatRate", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_KlarnaLinesNotAddingUp_FallsBackToOneLineWithVat()
    {
        var root = await CaptureKlarnaRequestAsync(
            amount: 121m,
            taxAmount: 21m,
            orderLines: [new PaymentRequestLineItem { Name = "Lamp", UnitPrice = 100m, TotalAmount = 100m }]);

        var lines = root.GetProperty("lines");
        lines.GetArrayLength().ShouldBe(1);
        lines[0].GetProperty("totalAmount").GetProperty("value").GetString().ShouldBe("121.00");
        lines[0].GetProperty("vatRate").GetString().ShouldBe("21.00");
        lines[0].GetProperty("vatAmount").GetProperty("value").GetString().ShouldBe("21.00");
    }

    /// <summary>Mollie works the VAT out again from the rate it gets and refuses the payment when the amount differs.</summary>
    [Theory]
    [InlineData("8.875", "200.00", "16.30", "8.88", "16.31")]
    [InlineData("8.875", "1088.75", "88.75", "8.88", "88.80")]
    [InlineData("21", "100.00", "17.36", "21.00", "17.36")]
    [InlineData("0", "50.00", "0", "0.00", "0.00")]
    public async Task CreatePaymentSessionAsync_KlarnaLineVat_MatchesTheRateThatIsSent(
        string taxRate, string total, string tax, string sentRate, string sentVat)
    {
        var amount = decimal.Parse(total, CultureInfo.InvariantCulture);
        var root = await CaptureKlarnaRequestAsync(
            amount,
            taxAmount: null,
            orderLines:
            [
                new PaymentRequestLineItem
                {
                    Name = "Lamp",
                    UnitPrice = amount,
                    TotalAmount = amount,
                    TaxAmount = decimal.Parse(tax, CultureInfo.InvariantCulture),
                    TaxRate = decimal.Parse(taxRate, CultureInfo.InvariantCulture)
                }
            ]);

        var line = root.GetProperty("lines")[0];
        line.GetProperty("vatRate").GetString().ShouldBe(sentRate);
        line.GetProperty("vatAmount").GetProperty("value").GetString().ShouldBe(sentVat);
        line.GetProperty("totalAmount").GetProperty("value").GetString().ShouldBe(total);
    }

    [Theory]
    [InlineData("+31 6 1234-5678", "+31612345678")]
    [InlineData("0612345678", null)]
    [InlineData(null, null)]
    public async Task CreatePaymentSessionAsync_Klarna_OnlySendsValidPhoneAndAlwaysBothNames(string? phone, string? expectedPhone)
    {
        var root = await CaptureKlarnaRequestAsync(
            amount: 100m,
            taxAmount: null,
            orderLines: [new PaymentRequestLineItem { Name = "Lamp", Sku = new string('S', 80), UnitPrice = 100m, TotalAmount = 100m }],
            phone: phone);

        var billing = root.GetProperty("billingAddress");
        billing.GetProperty("givenName").GetString().ShouldBe("Madonna");
        billing.GetProperty("familyName").GetString().ShouldBe("Madonna");
        (billing.TryGetProperty("phone", out var sentPhone) ? sentPhone.GetString() : null).ShouldBe(expectedPhone);
        root.GetProperty("lines")[0].GetProperty("sku").GetString()!.Length.ShouldBe(64);
    }

    private async Task<JsonElement> CaptureKlarnaRequestAsync(
        decimal amount,
        decimal? taxAmount,
        IReadOnlyList<PaymentRequestLineItem>? orderLines,
        string? phone = null)
    {
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.Created, """
            {
                "id": "tr_klarna_1",
                "status": "open",
                "_links": { "checkout": { "href": "https://www.mollie.com/checkout/klarna/tr_klarna_1" } }
            }
            """));
        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            MethodAlias = "klarna",
            Amount = amount,
            TaxAmount = taxAmount,
            Currency = "EUR",
            CustomerName = "Madonna",
            CustomerEmail = "buyer@example.com",
            BillingPhone = phone,
            BillingAddressOne = "Keizersgracht 126",
            BillingTownCity = "Amsterdam",
            BillingPostalCode = "1015 CW",
            BillingCountryCode = "NL",
            ReturnUrl = "https://shop.example.com/checkout/return",
            CancelUrl = "https://shop.example.com/checkout/cancel",
            OrderLines = orderLines
        });

        result.Success.ShouldBeTrue();
        using var doc = JsonDocument.Parse(handler.Requests.Single().Body!);
        return doc.RootElement.Clone();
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
