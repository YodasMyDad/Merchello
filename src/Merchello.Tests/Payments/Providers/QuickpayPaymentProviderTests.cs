using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Quickpay;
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

public class QuickpayPaymentProviderTests : IDisposable
{
    private const string TestApiKey = "qp_api_key_0123456789abcdef";
    private const string TestPrivateKey = "qp_private_key_fedcba9876543210";

    private readonly Mock<ILogger<QuickpayPaymentProvider>> _loggerMock = new();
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

        provider.Metadata.Alias.ShouldBe("quickpay");
        provider.Metadata.DisplayName.ShouldBe("Quickpay");
        provider.Metadata.Icon.ShouldBe("icon-credit-card");
        provider.Metadata.IconHtml.ShouldBe(ProviderBrandLogoCatalog.Quickpay);
        provider.Metadata.SupportsRefunds.ShouldBeTrue();
        provider.Metadata.SupportsPartialRefunds.ShouldBeTrue();
        provider.Metadata.SupportsAuthAndCapture.ShouldBeTrue();
        provider.Metadata.RequiresWebhook.ShouldBeTrue();
        provider.Metadata.SupportsPaymentLinks.ShouldBeTrue();
        provider.Metadata.SupportsVaultedPayments.ShouldBeFalse();
        provider.Metadata.WebhookPath.ShouldBe("/umbraco/merchello/webhooks/payments/quickpay");
    }

    // =====================================================
    // 2. Available Payment Methods
    // =====================================================

    [Fact]
    public void GetAvailablePaymentMethods_ReturnsExpectedRedirectMethods()
    {
        var provider = CreateProvider();

        var methods = provider.GetAvailablePaymentMethods().ToList();

        methods.Count.ShouldBe(5);
        methods.ShouldAllBe(m => m.IntegrationType == PaymentIntegrationType.Redirect);
        methods.ShouldAllBe(m => !m.IsExpressCheckout);

        var quickpay = methods.FirstOrDefault(m => m.Alias == "quickpay");
        quickpay.ShouldNotBeNull();
        quickpay!.DisplayName.ShouldBe("Quickpay");
        quickpay.ShowInCheckoutByDefault.ShouldBeTrue();
        quickpay.DefaultSortOrder.ShouldBe(10);
        quickpay.MethodType.ShouldBeNull();
        quickpay.IconHtml.ShouldBe(ProviderBrandLogoCatalog.Quickpay);

        var shortcuts = methods.Where(m => m.Alias != "quickpay").ToList();
        shortcuts.ShouldAllBe(m => !m.ShowInCheckoutByDefault);

        methods.First(m => m.Alias == "creditcard").MethodType.ShouldBe(PaymentMethodTypes.Cards);
        methods.First(m => m.Alias == "mobilepay").MethodType.ShouldBeNull();

        var klarna = methods.First(m => m.Alias == "klarna");
        klarna.MethodType.ShouldBe(PaymentMethodTypes.BuyNowPayLater);
        klarna.IconHtml.ShouldBe(ProviderBrandLogoCatalog.Klarna);

        methods.First(m => m.Alias == "viabill").MethodType.ShouldBeNull();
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

        fields.Count.ShouldBe(5);
        fields.ShouldAllBe(f => allowedFieldTypes.Contains(f.FieldType));

        var apiKey = fields.First(f => f.Key == "apiKey");
        apiKey.FieldType.ShouldBe(ConfigurationFieldType.Password);
        apiKey.IsSensitive.ShouldBeTrue();
        apiKey.IsRequired.ShouldBeTrue();

        var privateKey = fields.First(f => f.Key == "privateKey");
        privateKey.FieldType.ShouldBe(ConfigurationFieldType.Password);
        privateKey.IsSensitive.ShouldBeTrue();
        privateKey.IsRequired.ShouldBeTrue();

        var autoCapture = fields.First(f => f.Key == "autoCapture");
        autoCapture.FieldType.ShouldBe(ConfigurationFieldType.Checkbox);
        autoCapture.IsRequired.ShouldBeFalse();
        autoCapture.DefaultValue.ShouldBe("true");

        var language = fields.First(f => f.Key == "language");
        language.FieldType.ShouldBe(ConfigurationFieldType.Text);
        language.IsRequired.ShouldBeFalse();
        language.DefaultValue.ShouldBe("en");

        var paymentMethods = fields.First(f => f.Key == "paymentMethods");
        paymentMethods.FieldType.ShouldBe(ConfigurationFieldType.Text);
        paymentMethods.IsRequired.ShouldBeFalse();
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
            Amount = 100m,
            Currency = "DKK",
            ReturnUrl = "https://shop.example.com/checkout/return",
            CancelUrl = "https://shop.example.com/checkout/cancel"
        });
        sessionResult.Success.ShouldBeFalse();
        sessionResult.ErrorMessage.ShouldNotBeNullOrEmpty();

        var processResult = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "quickpay",
            SessionId = "99685196"
        });
        processResult.Success.ShouldBeFalse();

        var captureResult = await provider.CapturePaymentAsync("99685196", 50m, "DKK");
        captureResult.Success.ShouldBeFalse();

        var voidResult = await provider.VoidPaymentAsync("99685196");
        voidResult.Success.ShouldBeFalse();

        var refundResult = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "99685196",
            Amount = 50m,
            CurrencyCode = "DKK"
        });
        refundResult.Success.ShouldBeFalse();

        var validateResult = await provider.ValidateWebhookAsync("{}", new Dictionary<string, string>());
        validateResult.ShouldBeFalse();

        var skipBypassWhenUnconfigured = await provider.ValidateWebhookAsync(
            "{}",
            new Dictionary<string, string> { ["X-Merchello-Skip-Validation"] = "true" });
        skipBypassWhenUnconfigured.ShouldBeFalse();

        var webhookResult = await provider.ProcessWebhookAsync("{}", new Dictionary<string, string>());
        webhookResult.Success.ShouldBeFalse();

        var linkResult = await provider.CreatePaymentLinkAsync(new PaymentLinkRequest
        {
            InvoiceId = invoiceId,
            Amount = 100m,
            Currency = "DKK"
        });
        linkResult.Success.ShouldBeFalse();

        var deactivateResult = await provider.DeactivatePaymentLinkAsync("99685196");
        deactivateResult.ShouldBeFalse();
    }

    // =====================================================
    // 5. CreatePaymentSessionAsync (2-Step, Auth, URLs, Minor Units)
    // =====================================================

    [Fact]
    public async Task CreatePaymentSessionAsync_CreatesPaymentAndLinkWithExpectedHeadersAndUrls()
    {
        var invoiceId = Guid.NewGuid();
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/payments")
            {
                return JsonResponse(HttpStatusCode.Created, """
                    {
                        "id": 99685196,
                        "state": "initial",
                        "currency": "DKK"
                    }
                    """);
            }

            if (req.Method == HttpMethod.Put && req.RequestUri!.AbsolutePath == "/payments/99685196/link")
            {
                return JsonResponse(HttpStatusCode.OK, """
                    {
                        "url": "https://payment.quickpay.net/payments/abc123token"
                    }
                    """);
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var provider = await CreateConfiguredProviderAsync(handler, extraConfig: new Dictionary<string, string>
        {
            ["autoCapture"] = "true",
            ["language"] = "da"
        });

        var result = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = invoiceId,
            MethodAlias = "quickpay",
            Amount = 199.50m,
            Currency = "dkk",
            ReturnUrl = "https://shop.example.com/checkout/return?source=web",
            CancelUrl = "https://shop.example.com/checkout/cancel?step=pay",
            WebhookUrl = "https://shop.example.com/umbraco/merchello/webhooks/payments/quickpay",
            CustomerEmail = "buyer@example.com"
        });

        result.Success.ShouldBeTrue();
        result.IntegrationType.ShouldBe(PaymentIntegrationType.Redirect);
        result.SessionId.ShouldBe("99685196");
        result.RedirectUrl.ShouldBe("https://payment.quickpay.net/payments/abc123token");

        handler.Requests.Count.ShouldBe(2);

        var expectedBasicAuth = Convert.ToBase64String(Encoding.UTF8.GetBytes($":{TestApiKey}"));

        // Verify Step 1: POST /payments
        var createReq = handler.Requests[0];
        createReq.Method.ShouldBe(HttpMethod.Post);
        createReq.RequestUri!.ToString().ShouldBe("https://api.quickpay.net/payments");
        createReq.AuthorizationScheme.ShouldBe("Basic");
        createReq.AuthorizationParameter.ShouldBe(expectedBasicAuth);
        createReq.Headers["Accept-Version"].ShouldBe("v10");

        using (var createDoc = JsonDocument.Parse(createReq.Body!))
        {
            var root = createDoc.RootElement;
            root.GetProperty("currency").GetString().ShouldBe("DKK");

            var orderId = root.GetProperty("order_id").GetString();
            orderId.ShouldNotBeNullOrWhiteSpace();
            orderId!.Length.ShouldBeInRange(4, 20);
            orderId.All(char.IsAsciiLetterOrDigit).ShouldBeTrue();
            orderId.StartsWith(invoiceId.ToString("N")[..16], StringComparison.Ordinal).ShouldBeTrue();

            root.GetProperty("variables").GetProperty("invoice_id").GetString().ShouldBe(invoiceId.ToString());
        }

        // Verify Step 2: PUT /payments/99685196/link
        var linkReq = handler.Requests[1];
        linkReq.Method.ShouldBe(HttpMethod.Put);
        linkReq.RequestUri!.ToString().ShouldBe("https://api.quickpay.net/payments/99685196/link");
        linkReq.Headers["Accept-Version"].ShouldBe("v10");

        using (var linkDoc = JsonDocument.Parse(linkReq.Body!))
        {
            var root = linkDoc.RootElement;
            root.GetProperty("amount").GetInt64().ShouldBe(19950L);
            root.GetProperty("continue_url").GetString()
                .ShouldBe($"https://shop.example.com/checkout/return?source=web&invoiceId={invoiceId}&provider=quickpay");
            root.GetProperty("cancel_url").GetString()
                .ShouldBe($"https://shop.example.com/checkout/cancel?step=pay&invoiceId={invoiceId}&provider=quickpay");
            root.GetProperty("callback_url").GetString()
                .ShouldBe("https://shop.example.com/umbraco/merchello/webhooks/payments/quickpay");
            root.GetProperty("auto_capture").GetBoolean().ShouldBeTrue();
            root.GetProperty("language").GetString().ShouldBe("da");
            root.GetProperty("customer_email").GetString().ShouldBe("buyer@example.com");
            root.TryGetProperty("payment_methods", out _).ShouldBeFalse();
        }
    }

    [Theory]
    [InlineData("creditcard", "creditcard")]
    [InlineData("mobilepay", "mobilepay")]
    [InlineData("klarna", "klarna-payments")]
    [InlineData("viabill", "viabill")]
    public async Task CreatePaymentSessionAsync_MethodShortcut_MapsPaymentMethodsAndOmitsLocalhostCallback(
        string methodAlias,
        string expectedPaymentMethods)
    {
        var handler = new StubHttpMessageHandler((req, _) =>
            req.Method == HttpMethod.Post
                ? JsonResponse(HttpStatusCode.Created, """{ "id": 12345, "state": "initial" }""")
                : JsonResponse(HttpStatusCode.OK, """{ "url": "https://payment.quickpay.net/payments/tok" }"""));

        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            MethodAlias = methodAlias,
            Amount = 50m,
            Currency = "EUR",
            ReturnUrl = "https://localhost:44391/checkout/return",
            CancelUrl = "https://localhost:44391/checkout/cancel",
            WebhookUrl = "https://localhost:44391/umbraco/merchello/webhooks/payments/quickpay"
        });

        result.Success.ShouldBeTrue();
        using var linkDoc = JsonDocument.Parse(handler.Requests[1].Body!);
        linkDoc.RootElement.GetProperty("payment_methods").GetString().ShouldBe(expectedPaymentMethods);
        linkDoc.RootElement.TryGetProperty("callback_url", out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData("https://[::ffff:10.0.0.1]/webhook", false)]
    [InlineData("https://[::ffff:169.254.169.254]/webhook", false)]
    [InlineData("https://[::]/webhook", false)]
    [InlineData("https://100.64.0.1/webhook", false)]
    [InlineData("https://foo.internal/webhook", false)]
    [InlineData("https://shop.example.com/umbraco/merchello/webhooks/payments/quickpay", true)]
    public async Task CreatePaymentSessionAsync_CallbackUrlFiltering_OmitsPrivateAndInternalTargets(
        string webhookUrl,
        bool shouldIncludeCallbackUrl)
    {
        var handler = new StubHttpMessageHandler((req, _) =>
            req.Method == HttpMethod.Post
                ? JsonResponse(HttpStatusCode.Created, """{ "id": 54321, "state": "initial" }""")
                : JsonResponse(HttpStatusCode.OK, """{ "url": "https://payment.quickpay.net/payments/tok_ssrf" }"""));

        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            Amount = 50m,
            Currency = "EUR",
            ReturnUrl = "https://shop.example.com/checkout/return",
            CancelUrl = "https://shop.example.com/checkout/cancel",
            WebhookUrl = webhookUrl
        });

        result.Success.ShouldBeTrue();
        using var linkDoc = JsonDocument.Parse(handler.Requests[1].Body!);
        var hasCallbackUrl = linkDoc.RootElement.TryGetProperty("callback_url", out var sentCallbackUrl);
        hasCallbackUrl.ShouldBe(shouldIncludeCallbackUrl);
        if (shouldIncludeCallbackUrl)
        {
            sentCallbackUrl.GetString().ShouldBe(webhookUrl);
        }
    }

    [Theory]
    [InlineData("DKK", "100.50", 10050L)]
    [InlineData("JPY", "1500", 1500L)]
    [InlineData("KWD", "12.500", 12500L)]
    public async Task CreatePaymentSessionAsync_ConvertsMinorUnitsForMultiDecimalCurrencies(
        string currency,
        string amountText,
        long expectedMinorUnits)
    {
        var amount = decimal.Parse(amountText, CultureInfo.InvariantCulture);
        var handler = new StubHttpMessageHandler((req, _) =>
            req.Method == HttpMethod.Post
                ? JsonResponse(HttpStatusCode.Created, $$"""{ "id": 777, "currency": "{{currency}}" }""")
                : JsonResponse(HttpStatusCode.OK, """{ "url": "https://payment.quickpay.net/payments/777" }"""));

        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            Amount = amount,
            Currency = currency,
            ReturnUrl = "https://shop.example.com/return",
            CancelUrl = "https://shop.example.com/cancel"
        });

        result.Success.ShouldBeTrue();
        using var linkDoc = JsonDocument.Parse(handler.Requests[1].Body!);
        linkDoc.RootElement.GetProperty("amount").GetInt64().ShouldBe(expectedMinorUnits);
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_WithoutPrivateKey_FailsForCheckoutButAllowsTestSimulation()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
            req.Method == HttpMethod.Post
                ? JsonResponse(HttpStatusCode.Created, """{ "id": 778, "currency": "DKK" }""")
                : JsonResponse(HttpStatusCode.OK, """{ "url": "https://payment.quickpay.net/payments/778" }"""));

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["apiKey"] = TestApiKey
        }, isTestMode: true));

        var liveCheckoutResult = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            Amount = 50m,
            Currency = "DKK",
            ReturnUrl = "https://shop.example.com/return",
            CancelUrl = "https://shop.example.com/cancel",
            IsTestMode = false
        });

        liveCheckoutResult.Success.ShouldBeFalse();
        handler.Requests.ShouldBeEmpty();

        var simulationResult = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            Amount = 50m,
            Currency = "DKK",
            ReturnUrl = "https://shop.example.com/return",
            CancelUrl = "https://shop.example.com/cancel",
            IsTestMode = true
        });

        simulationResult.Success.ShouldBeTrue();
    }

    // =====================================================
    // 6. ProcessPaymentAsync (State & Operations Mapping)
    // =====================================================

    [Fact]
    public async Task ProcessPaymentAsync_ApprovedCapture_ReturnsCompleted()
    {
        var invoiceId = Guid.NewGuid();
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.OK, $$"""
            {
                "id": 99685196,
                "accepted": true,
                "state": "processed",
                "currency": "DKK",
                "balance": 15000,
                "variables": { "invoice_id": "{{invoiceId}}" },
                "operations": [
                    { "id": 1, "type": "authorize", "amount": 15000, "pending": false, "qp_status_code": "20000", "qp_status_msg": "Approved" },
                    { "id": 2, "type": "capture", "amount": 15000, "pending": false, "qp_status_code": "20000", "qp_status_msg": "Approved" }
                ]
            }
            """));

        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "quickpay",
            SessionId = "99685196",
            CurrencyCode = "DKK"
        });

        result.Success.ShouldBeTrue();
        result.Status.ShouldBe(PaymentResultStatus.Completed);
        result.TransactionId.ShouldBe("99685196");
        result.Amount.ShouldBe(150.00m);
    }

    [Fact]
    public async Task ProcessPaymentAsync_ApprovedAuthorizeWithoutCapture_ReturnsAuthorized()
    {
        var invoiceId = Guid.NewGuid();
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.OK, $$"""
            {
                "id": 99685197,
                "accepted": true,
                "state": "new",
                "currency": "EUR",
                "balance": 0,
                "variables": { "invoice_id": "{{invoiceId}}" },
                "operations": [
                    { "id": 1, "type": "authorize", "amount": 5000, "pending": false, "qp_status_code": "20000", "qp_status_msg": "Approved" }
                ]
            }
            """));

        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "quickpay",
            SessionId = "99685197"
        });

        result.Success.ShouldBeTrue();
        result.Status.ShouldBe(PaymentResultStatus.Authorized);
        result.Amount.ShouldBe(50.00m);
    }

    [Fact]
    public async Task ProcessPaymentAsync_RejectedCancelledAndInitialStates_MapCorrectly()
    {
        var invoiceId = Guid.NewGuid();
        var responses = new Queue<string>(
        [
            $$"""{ "id": 1, "accepted": false, "state": "rejected", "currency": "DKK", "variables": { "invoice_id": "{{invoiceId}}" }, "operations": [{ "id": 1, "type": "authorize", "amount": 1000, "pending": false, "qp_status_code": "40000", "qp_status_msg": "Rejected By Acquirer" }] }""",
            $$"""{ "id": 2, "accepted": false, "state": "cancelled", "currency": "DKK", "variables": { "invoice_id": "{{invoiceId}}" }, "operations": [{ "id": 1, "type": "cancel", "amount": 1000, "pending": false, "qp_status_code": "20000", "qp_status_msg": "Approved" }] }""",
            $$"""{ "id": 3, "accepted": false, "state": "initial", "currency": "DKK", "variables": { "invoice_id": "{{invoiceId}}" }, "operations": [] }"""
        ]);

        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.OK, responses.Dequeue()));
        var provider = await CreateConfiguredProviderAsync(handler);

        var rejected = await provider.ProcessPaymentAsync(new ProcessPaymentRequest { InvoiceId = invoiceId, ProviderAlias = "quickpay", SessionId = "1" });
        rejected.Success.ShouldBeFalse();
        rejected.Status.ShouldBe(PaymentResultStatus.Failed);
        rejected.ErrorCode.ShouldBe("40000");

        var cancelled = await provider.ProcessPaymentAsync(new ProcessPaymentRequest { InvoiceId = invoiceId, ProviderAlias = "quickpay", SessionId = "2" });
        cancelled.Success.ShouldBeFalse();
        cancelled.Status.ShouldBe(PaymentResultStatus.Cancelled);

        var initial = await provider.ProcessPaymentAsync(new ProcessPaymentRequest { InvoiceId = invoiceId, ProviderAlias = "quickpay", SessionId = "3", Amount = 10m });
        initial.Success.ShouldBeTrue();
        initial.Status.ShouldBe(PaymentResultStatus.Pending);
    }

    [Fact]
    public async Task ProcessPaymentAsync_MultiplePartialCaptures_SumsAllApprovedCaptures()
    {
        var invoiceId = Guid.NewGuid();
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.OK, $$"""
            {
                "id": 99685200,
                "accepted": true,
                "test_mode": false,
                "state": "processed",
                "currency": "DKK",
                "balance": 10000,
                "variables": { "invoice_id": "{{invoiceId}}" },
                "operations": [
                    { "id": 1, "type": "authorize", "amount": 10000, "pending": false, "qp_status_code": "20000" },
                    { "id": 2, "type": "capture", "amount": 4000, "pending": false, "qp_status_code": "20000" },
                    { "id": 3, "type": "capture", "amount": 6000, "pending": false, "qp_status_code": "20000" }
                ]
            }
            """));

        var provider = await CreateConfiguredProviderAsync(handler, isTestMode: false);

        var result = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "quickpay",
            SessionId = "99685200",
            CurrencyCode = "DKK"
        });

        result.Success.ShouldBeTrue();
        result.Status.ShouldBe(PaymentResultStatus.Completed);
        result.Amount.ShouldBe(100.00m);
    }

    [Fact]
    public async Task ProcessPaymentAsync_TestModePaymentOnLiveStore_RejectsAsFraud()
    {
        var invoiceId = Guid.NewGuid();
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.OK, $$"""
            {
                "id": 99685201,
                "accepted": true,
                "test_mode": true,
                "state": "processed",
                "currency": "DKK",
                "balance": 15000,
                "variables": { "invoice_id": "{{invoiceId}}" },
                "operations": [
                    { "id": 1, "type": "authorize", "amount": 15000, "pending": false, "qp_status_code": "20000" },
                    { "id": 2, "type": "capture", "amount": 15000, "pending": false, "qp_status_code": "20000" }
                ]
            }
            """));

        var liveProvider = await CreateConfiguredProviderAsync(handler, isTestMode: false);
        var liveResult = await liveProvider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "quickpay",
            SessionId = "99685201"
        });

        liveResult.Success.ShouldBeFalse();
        liveResult.ErrorCode.ShouldBe("test_mode_mismatch");

        var testProvider = await CreateConfiguredProviderAsync(handler, isTestMode: true);
        var testResult = await testProvider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "quickpay",
            SessionId = "99685201"
        });

        testResult.Success.ShouldBeTrue();
    }

    // =====================================================
    // 7. CapturePaymentAsync & VoidPaymentAsync (?synchronized)
    // =====================================================

    [Fact]
    public async Task CapturePaymentAsync_PartialCapture_SendsSynchronizedQueryParamAndMinorUnits()
    {
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.Accepted, """
            {
                "id": 99685196,
                "currency": "DKK",
                "balance": 4000,
                "operations": [
                    { "id": 1, "type": "authorize", "amount": 10000, "pending": false, "qp_status_code": "20000" },
                    { "id": 2, "type": "capture", "amount": 4000, "pending": false, "qp_status_code": "20000" }
                ]
            }
            """));

        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.CapturePaymentAsync("99685196", amount: 40m, currencyCode: "DKK");

        result.Success.ShouldBeTrue();
        result.TransactionId.ShouldBe("99685196:2");
        result.AmountCaptured.ShouldBe(40.00m);

        var sent = handler.Requests.ShouldHaveSingleItem();
        sent.Method.ShouldBe(HttpMethod.Post);
        sent.RequestUri!.ToString().ShouldBe("https://api.quickpay.net/payments/99685196/capture?synchronized");
        sent.Headers.ShouldNotContainKey("Synchronize");
        sent.Headers["Accept-Version"].ShouldBe("v10");

        using var doc = JsonDocument.Parse(sent.Body!);
        doc.RootElement.GetProperty("amount").GetInt64().ShouldBe(4000L);
    }

    [Fact]
    public async Task CapturePaymentAsync_FullCapture_FetchesAuthorizedRemainingBalanceFirst()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Get)
            {
                return JsonResponse(HttpStatusCode.OK, """
                    {
                        "id": 99685196,
                        "currency": "DKK",
                        "balance": 3000,
                        "operations": [
                            { "id": 1, "type": "authorize", "amount": 10000, "pending": false, "qp_status_code": "20000" },
                            { "id": 2, "type": "capture", "amount": 3000, "pending": false, "qp_status_code": "20000" }
                        ]
                    }
                    """);
            }

            return JsonResponse(HttpStatusCode.Accepted, """
                {
                    "id": 99685196,
                    "currency": "DKK",
                    "balance": 10000,
                    "operations": [
                        { "id": 3, "type": "capture", "amount": 7000, "pending": false, "qp_status_code": "20000" }
                    ]
                }
                """);
        });

        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.CapturePaymentAsync("99685196", amount: null);

        result.Success.ShouldBeTrue();
        result.AmountCaptured.ShouldBe(70.00m);
        handler.Requests.Count.ShouldBe(2);
        handler.Requests[0].Method.ShouldBe(HttpMethod.Get);
        handler.Requests[1].Method.ShouldBe(HttpMethod.Post);
        handler.Requests[1].RequestUri!.ToString().ShouldBe("https://api.quickpay.net/payments/99685196/capture?synchronized");
        handler.Requests[1].Headers.ShouldNotContainKey("Synchronize");

        using var doc = JsonDocument.Parse(handler.Requests[1].Body!);
        doc.RootElement.GetProperty("amount").GetInt64().ShouldBe(7000L);
    }

    [Fact]
    public async Task CapturePaymentAsync_FullCaptureWithNoApprovedAuthorization_ReturnsFailureWithoutUsingCapturedBalance()
    {
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.OK, """
            {
                "id": 99685198,
                "currency": "DKK",
                "balance": 5000,
                "operations": []
            }
            """));

        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.CapturePaymentAsync("99685198", amount: null);

        result.Success.ShouldBeFalse();
        handler.Requests.ShouldHaveSingleItem().Method.ShouldBe(HttpMethod.Get);
    }

    [Fact]
    public async Task VoidPaymentAsync_SendsSynchronizedCancelAndVerifiesOperationStatus()
    {
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.Accepted, """
            {
                "id": 99685196,
                "state": "cancelled",
                "currency": "DKK",
                "operations": [
                    { "id": 1, "type": "authorize", "amount": 10000, "pending": false, "qp_status_code": "20000" },
                    { "id": 2, "type": "cancel", "amount": 10000, "pending": false, "qp_status_code": "20000", "qp_status_msg": "Approved" }
                ]
            }
            """));

        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.VoidPaymentAsync("99685196");

        result.Success.ShouldBeTrue();
        result.TransactionId.ShouldBe("99685196");

        var sent = handler.Requests.ShouldHaveSingleItem();
        sent.Method.ShouldBe(HttpMethod.Post);
        sent.RequestUri!.ToString().ShouldBe("https://api.quickpay.net/payments/99685196/cancel?synchronized");
        sent.Headers.ShouldNotContainKey("Synchronize");
    }

    [Fact]
    public async Task CaptureAndVoid_WhenOperationRemainsPending_ReturnsFailure()
    {
        var captureHandler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.Accepted, """
            {
                "id": 99685196,
                "currency": "DKK",
                "operations": [
                    { "id": 2, "type": "capture", "amount": 4000, "pending": true, "qp_status_code": "20000" }
                ]
            }
            """));
        var captureProvider = await CreateConfiguredProviderAsync(captureHandler);
        var captureResult = await captureProvider.CapturePaymentAsync("99685196", 40m, "DKK");
        captureResult.Success.ShouldBeFalse();
        captureResult.ErrorCode.ShouldBe(PaymentCaptureErrorCodes.OutcomeUnknown, "a pending capture can still take the money");

        var voidHandler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.Accepted, """
            {
                "id": 99685196,
                "currency": "DKK",
                "operations": [
                    { "id": 2, "type": "cancel", "amount": 4000, "pending": true, "qp_status_code": "20000" }
                ]
            }
            """));
        var voidProvider = await CreateConfiguredProviderAsync(voidHandler);
        var voidResult = await voidProvider.VoidPaymentAsync("99685196");
        voidResult.Success.ShouldBeFalse();
        voidResult.ErrorCode.ShouldBe("operation_pending");
    }

    [Fact]
    public async Task Refund_WhenOperationRemainsPending_IsAccepted()
    {
        var refundHandler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.Accepted, """
            {
                "id": 99685196,
                "currency": "DKK",
                "operations": [
                    { "id": 3, "type": "refund", "amount": 4000, "pending": true, "qp_status_code": "20000" }
                ]
            }
            """));
        var refundProvider = await CreateConfiguredProviderAsync(refundHandler);
        var refundResult = await refundProvider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "99685196",
            Amount = 40m,
            CurrencyCode = "DKK"
        });
        refundResult.Success.ShouldBeTrue("Quickpay accepted it, and a second refund would pay twice");
        refundResult.RefundTransactionId.ShouldNotBeNullOrWhiteSpace();
        refundResult.AmountRefunded.ShouldBe(40m);
    }

    // =====================================================
    // 8. RefundPaymentAsync (Partial & Full)
    // =====================================================

    [Fact]
    public async Task RefundPaymentAsync_PartialRefund_SendsSynchronizedQueryParamAndMinorUnits()
    {
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.Accepted, """
            {
                "id": 99685196,
                "currency": "EUR",
                "balance": 7500,
                "operations": [
                    { "id": 3, "type": "refund", "amount": 2500, "pending": false, "qp_status_code": "20000" }
                ]
            }
            """));

        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "99685196",
            Amount = 25m,
            CurrencyCode = "EUR"
        });

        result.Success.ShouldBeTrue();
        result.RefundTransactionId.ShouldBe("99685196:3");
        result.AmountRefunded.ShouldBe(25.00m);

        var sent = handler.Requests.ShouldHaveSingleItem();
        sent.Method.ShouldBe(HttpMethod.Post);
        sent.RequestUri!.ToString().ShouldBe("https://api.quickpay.net/payments/99685196/refund?synchronized");
        sent.Headers.ShouldNotContainKey("Synchronize");

        using var doc = JsonDocument.Parse(sent.Body!);
        doc.RootElement.GetProperty("amount").GetInt64().ShouldBe(2500L);
    }

    [Fact]
    public async Task RefundPaymentAsync_FullRefundWithoutAmount_FetchesBalanceAndRefunds()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Get)
            {
                return JsonResponse(HttpStatusCode.OK, """
                    {
                        "id": 99685196,
                        "currency": "DKK",
                        "balance": 12500,
                        "operations": [
                            { "id": 2, "type": "capture", "amount": 12500, "pending": false, "qp_status_code": "20000" }
                        ]
                    }
                    """);
            }

            return JsonResponse(HttpStatusCode.Accepted, """
                {
                    "id": 99685196,
                    "currency": "DKK",
                    "balance": 0,
                    "operations": [
                        { "id": 3, "type": "refund", "amount": 12500, "pending": false, "qp_status_code": "20000" }
                    ]
                }
                """);
        });

        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "99685196"
        });

        result.Success.ShouldBeTrue();
        result.AmountRefunded.ShouldBe(125.00m);
        handler.Requests.Count.ShouldBe(2);
    }

    // =====================================================
    // 9. Webhook Validation & Processing
    // =====================================================

    [Fact]
    public async Task ValidateWebhookAsync_VerifiesQuickpayHmacChecksumAndSkipValidationPolicy()
    {
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.OK, "{}"));
        var provider = await CreateConfiguredProviderAsync(handler, isTestMode: true);
        var liveProvider = await CreateConfiguredProviderAsync(handler, isTestMode: false);

        var payload = """{"id":99685196,"state":"processed","currency":"DKK"}""";
        var validChecksum = ComputeHmacHex(payload, TestPrivateKey);

        // Valid checksum (exact header casing)
        (await provider.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["QuickPay-Checksum-Sha256"] = validChecksum
        })).ShouldBeTrue();

        // Valid checksum (case-insensitive header name & uppercase hex)
        (await provider.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["quickpay-checksum-sha256"] = validChecksum.ToUpperInvariant()
        })).ShouldBeTrue();

        // Tampered body
        (await provider.ValidateWebhookAsync(payload + " ", new Dictionary<string, string>
        {
            ["QuickPay-Checksum-Sha256"] = validChecksum
        })).ShouldBeFalse();

        // Missing header
        (await provider.ValidateWebhookAsync(payload, new Dictionary<string, string>())).ShouldBeFalse();

        // Skip-validation allowed in test mode, denied in live mode
        var skipHeaders = new Dictionary<string, string> { ["X-Merchello-Skip-Validation"] = "true" };
        (await provider.ValidateWebhookAsync(payload, skipHeaders)).ShouldBeTrue();
        (await liveProvider.ValidateWebhookAsync(payload, skipHeaders)).ShouldBeFalse();

        // Missing privateKey fails closed
        var noPrivateKeyProvider = CreateProvider(handler);
        await noPrivateKeyProvider.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["apiKey"] = TestApiKey
        }, isTestMode: false));
        (await noPrivateKeyProvider.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["QuickPay-Checksum-Sha256"] = validChecksum
        })).ShouldBeFalse();
    }

    [Theory]
    [InlineData("capture", true, "20000", WebhookEventType.PaymentCompleted, "99685196", null)]
    [InlineData("authorize", true, "20000", WebhookEventType.PaymentCompleted, "99685196", null)]
    [InlineData("refund", true, "20000", WebhookEventType.RefundCompleted, "99685196:10", "99685196")]
    [InlineData("cancel", false, "20000", WebhookEventType.PaymentCancelled, "99685196", null)]
    [InlineData("chargeback", true, "20000", WebhookEventType.DisputeOpened, "99685196:10", "99685196")]
    [InlineData("authorize", false, "40000", WebhookEventType.PaymentFailed, "99685196", null)]
    [InlineData("capture", true, "40000", WebhookEventType.PaymentFailed, "99685196", null)]
    [InlineData("session", false, "40000", WebhookEventType.PaymentFailed, "99685196", null)]
    [InlineData("refund", true, "40000", WebhookEventType.RefundFailed, "99685196:10", "99685196")]
    [InlineData("refund", true, "50000", WebhookEventType.RefundUnclear, "99685196:10", "99685196")]
    [InlineData("refund", true, "50300", WebhookEventType.RefundUnclear, "99685196:10", "99685196")]
    [InlineData("cancel", true, "40000", WebhookEventType.Unknown, "99685196", null)]
    public async Task ProcessWebhookAsync_InspectsLatestCompletedOperation(
        string opType,
        bool accepted,
        string qpStatusCode,
        WebhookEventType expectedEventType,
        string expectedTransactionId,
        string? expectedOriginalTransactionId)
    {
        var invoiceId = Guid.NewGuid();
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.OK, "{}"));
        var provider = await CreateConfiguredProviderAsync(handler);

        var payload = $$"""
            {
                "id": 99685196,
                "accepted": {{(accepted ? "true" : "false")}},
                "state": "processed",
                "currency": "DKK",
                "variables": { "invoice_id": "{{invoiceId}}" },
                "operations": [
                    { "id": 10, "type": "{{opType}}", "amount": 24950, "pending": false, "qp_status_code": "{{qpStatusCode}}", "qp_status_msg": "Status" },
                    { "id": 11, "type": "capture", "amount": 24950, "pending": true, "qp_status_code": "20000", "qp_status_msg": "Pending" }
                ]
            }
            """;

        var result = await provider.ProcessWebhookAsync(payload, new Dictionary<string, string>());

        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(expectedEventType);
        result.TransactionId.ShouldBe(expectedTransactionId);
        result.OriginalTransactionId.ShouldBe(expectedOriginalTransactionId);
        result.EventId.ShouldBe("99685196:10");
        result.InvoiceId.ShouldBe(invoiceId);
        result.Amount.ShouldBe(249.50m);
        result.CurrencyCode.ShouldBe("DKK");
    }

    [Fact]
    public async Task ProcessWebhookAsync_TestModeCallbackOnLiveStore_RejectsAsFraud()
    {
        var invoiceId = Guid.NewGuid();
        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.OK, "{}"));
        var liveProvider = await CreateConfiguredProviderAsync(handler, isTestMode: false);

        var payload = $$"""
            {
                "id": 99685199,
                "accepted": true,
                "test_mode": true,
                "state": "processed",
                "currency": "DKK",
                "variables": { "invoice_id": "{{invoiceId}}" },
                "operations": [
                    { "id": 1, "type": "capture", "amount": 10000, "pending": false, "qp_status_code": "20000", "qp_status_msg": "Approved" }
                ]
            }
            """;

        var result = await liveProvider.ProcessWebhookAsync(payload, new Dictionary<string, string>());
        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNullOrEmpty();
    }

    // =====================================================
    // 10. Webhook Simulator & Payment Links
    // =====================================================

    [Fact]
    public async Task GetWebhookEventTemplatesAsync_AndSimulationRoundTrip_WorkEndToEnd()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("Quickpay webhook simulation should not perform HTTP calls."));
        var provider = await CreateConfiguredProviderAsync(handler, isTestMode: true);

        var templates = await provider.GetWebhookEventTemplatesAsync();
        templates.Count.ShouldBe(6);

        var invoiceId = Guid.NewGuid();
        foreach (var template in templates)
        {
            var (payload, headers) = await provider.GenerateTestWebhookPayloadAsync(new TestWebhookParameters
            {
                EventType = template.EventType,
                TransactionId = "55443322",
                InvoiceId = invoiceId,
                Amount = 88.25m,
                Currency = "DKK"
            });

            payload.ShouldNotBeNullOrWhiteSpace();
            headers.ShouldContainKey("QuickPay-Checksum-Sha256");

            // Authentic generated checksum validates without even needing skip-validation!
            (await provider.ValidateWebhookAsync(payload, headers)).ShouldBeTrue();

            // Also works with backoffice skip-validation header
            headers["X-Merchello-Skip-Validation"] = "true";
            var processed = await provider.ProcessWebhookAsync(payload, headers);
            processed.Success.ShouldBeTrue();
            processed.EventType.ShouldBe(template.MerchelloEventType);
            if (template.EventType is "refund" or "chargeback")
            {
                processed.TransactionId.ShouldBe("55443322:3");
                processed.OriginalTransactionId.ShouldBe("55443322");
            }
            else
            {
                processed.TransactionId.ShouldBe("55443322");
            }

            processed.InvoiceId.ShouldBe(invoiceId);
            processed.Amount.ShouldBe(88.25m);
            processed.CurrencyCode.ShouldBe("DKK");
        }
    }

    [Fact]
    public async Task CreateAndDeactivatePaymentLinkAsync_CallsQuickpayPaymentLinkEndpoints()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/payments")
            {
                return JsonResponse(HttpStatusCode.Created, """{ "id": 88776655, "state": "initial" }""");
            }

            if (req.Method == HttpMethod.Put && req.RequestUri!.AbsolutePath == "/payments/88776655/link")
            {
                return JsonResponse(HttpStatusCode.OK, """{ "url": "https://payment.quickpay.net/payments/link8877" }""");
            }

            if (req.Method == HttpMethod.Delete && req.RequestUri!.AbsolutePath == "/payments/88776655/link")
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var provider = await CreateConfiguredProviderAsync(handler);

        var createResult = await provider.CreatePaymentLinkAsync(new PaymentLinkRequest
        {
            InvoiceId = Guid.NewGuid(),
            Amount = 320m,
            Currency = "DKK",
            CustomerEmail = "customer@example.com",
            WebhookUrl = "https://shop.example.com/umbraco/merchello/webhooks/payments/quickpay",
            ReturnUrl = "https://shop.example.com/checkout/return"
        });

        createResult.Success.ShouldBeTrue();
        createResult.ProviderLinkId.ShouldBe("88776655");
        createResult.PaymentUrl.ShouldBe("https://payment.quickpay.net/payments/link8877");

        var deactivated = await provider.DeactivatePaymentLinkAsync("88776655");
        deactivated.ShouldBeTrue();

        handler.Requests.Count.ShouldBe(3);
        handler.Requests[0].Method.ShouldBe(HttpMethod.Post);
        handler.Requests[1].Method.ShouldBe(HttpMethod.Put);
        using (var linkDoc = JsonDocument.Parse(handler.Requests[1].Body!))
        {
            linkDoc.RootElement.GetProperty("callback_url").GetString()
                .ShouldBe("https://shop.example.com/umbraco/merchello/webhooks/payments/quickpay");
            linkDoc.RootElement.GetProperty("continue_url").GetString()
                .ShouldBe("https://shop.example.com/checkout/return");
        }

        handler.Requests[2].Method.ShouldBe(HttpMethod.Delete);
        handler.Requests[2].RequestUri!.ToString().ShouldBe("https://api.quickpay.net/payments/88776655/link");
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
            () => JsonResponse(HttpStatusCode.OK, """{ "id": 12345, "state": "something_new", "currency": "DKK", "operations": [ { "id": 1, "type": "refund", "amount": 100, "pending": false, "qp_status_code": "20000" } ] }""")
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
        ProviderAlias = "quickpay",
        SessionId = "12345"
    };

    // =====================================================
    // Klarna basket
    // =====================================================

    [Fact]
    public async Task CreatePaymentSessionAsync_Klarna_SendsBasketMatchingThePaymentAmount()
    {
        var root = await CaptureCreatePaymentRequestAsync("klarna", 150m, null,
        [
            new PaymentRequestLineItem { Name = "Lamp", Sku = "LAMP", Quantity = 2, UnitPrice = 62.50m, TotalAmount = 125m, TaxAmount = 25m, TaxRate = 25m },
            new PaymentRequestLineItem { Name = "Shipping", UnitPrice = 25m, TotalAmount = 25m, TaxAmount = 5m, TaxRate = 25m, Type = "shipping_fee" }
        ]);

        var basket = root.GetProperty("basket");
        basket.GetArrayLength().ShouldBe(2);
        basket[0].GetProperty("qty").GetInt32().ShouldBe(2);
        basket[0].GetProperty("item_no").GetString().ShouldBe("LAMP");
        basket[0].GetProperty("item_name").GetString().ShouldBe("Lamp");
        basket[0].GetProperty("item_price").GetInt64().ShouldBe(6250);
        basket[0].GetProperty("vat_rate").GetDecimal().ShouldBe(0.25m);
        basket[1].GetProperty("item_no").GetString().ShouldBe("2");
        basket[1].GetProperty("item_price").GetInt64().ShouldBe(2500);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreatePaymentSessionAsync_KlarnaWithDiscountOrNoLines_SendsOneBasketLine(bool withDiscount)
    {
        IReadOnlyList<PaymentRequestLineItem>? lines = withDiscount
            ?
            [
                new PaymentRequestLineItem { Name = "Lamp", UnitPrice = 125m, TotalAmount = 125m, TaxAmount = 25m, TaxRate = 25m },
                new PaymentRequestLineItem { Name = "Voucher", UnitPrice = -25m, TotalAmount = -25m, TaxAmount = -5m, TaxRate = 25m, Type = "discount" }
            ]
            : null;

        var root = await CaptureCreatePaymentRequestAsync("klarna", 100m, 20m, lines);

        var basket = root.GetProperty("basket");
        basket.GetArrayLength().ShouldBe(1);
        basket[0].GetProperty("qty").GetInt32().ShouldBe(1);
        basket[0].GetProperty("item_price").GetInt64().ShouldBe(10000);
        basket[0].GetProperty("vat_rate").GetDecimal().ShouldBe(0.25m);
    }

    [Theory]
    [InlineData("creditcard")]
    [InlineData("mobilepay")]
    [InlineData("viabill")]
    public async Task CreatePaymentSessionAsync_OtherMethods_OmitBasket(string methodAlias)
    {
        var root = await CaptureCreatePaymentRequestAsync(methodAlias, 100m, null, null);

        root.TryGetProperty("basket", out _).ShouldBeFalse();
    }

    private async Task<JsonElement> CaptureCreatePaymentRequestAsync(
        string methodAlias,
        decimal amount,
        decimal? taxAmount,
        IReadOnlyList<PaymentRequestLineItem>? orderLines)
    {
        var handler = new StubHttpMessageHandler((req, _) => req.Method == HttpMethod.Post
            ? JsonResponse(HttpStatusCode.Created, """{ "id": 12345, "state": "initial", "currency": "DKK" }""")
            : JsonResponse(HttpStatusCode.OK, """{ "url": "https://payment.quickpay.net/payments/12345" }"""));
        var provider = await CreateConfiguredProviderAsync(handler);

        var result = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            MethodAlias = methodAlias,
            Amount = amount,
            TaxAmount = taxAmount,
            Currency = "DKK",
            ReturnUrl = "https://shop.example.com/checkout/return",
            CancelUrl = "https://shop.example.com/checkout/cancel",
            OrderLines = orderLines
        });

        result.Success.ShouldBeTrue();
        using var doc = JsonDocument.Parse(handler.Requests[0].Body!);
        return doc.RootElement.Clone();
    }

    // =====================================================
    // Helpers
    // =====================================================

    private QuickpayPaymentProvider CreateProvider(StubHttpMessageHandler? handler = null)
    {
        IHttpClientFactory? factory = null;
        if (handler is not null)
        {
            var httpClient = new HttpClient(handler);
            _disposables.Add(httpClient);
            var factoryMock = new Mock<IHttpClientFactory>();
            factoryMock.Setup(f => f.CreateClient("Quickpay")).Returns(httpClient);
            factory = factoryMock.Object;
        }

        var provider = new QuickpayPaymentProvider(_loggerMock.Object, _currencyService, factory);
        _disposables.Add(provider);
        return provider;
    }

    private async Task<QuickpayPaymentProvider> CreateConfiguredProviderAsync(
        StubHttpMessageHandler handler,
        bool isTestMode = true,
        IDictionary<string, string>? extraConfig = null)
    {
        var values = new Dictionary<string, string>
        {
            ["apiKey"] = TestApiKey,
            ["privateKey"] = TestPrivateKey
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
