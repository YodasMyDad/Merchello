using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Revolut;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

public class RevolutPaymentProviderTests
{
    private readonly Mock<ILogger<RevolutPaymentProvider>> _loggerMock = new();
    private readonly Mock<ICurrencyService> _currencyServiceMock = new();

    public RevolutPaymentProviderTests()
    {
        _currencyServiceMock
            .Setup(c => c.ToMinorUnits(It.IsAny<decimal>(), It.IsAny<string>()))
            .Returns((decimal amount, string currency) =>
                string.Equals(currency, "JPY", StringComparison.OrdinalIgnoreCase)
                    ? (long)Math.Round(amount, MidpointRounding.AwayFromZero)
                    : (long)Math.Round(amount * 100m, MidpointRounding.AwayFromZero));

        _currencyServiceMock
            .Setup(c => c.FromMinorUnits(It.IsAny<long>(), It.IsAny<string>()))
            .Returns((long minorUnits, string currency) =>
                string.Equals(currency, "JPY", StringComparison.OrdinalIgnoreCase)
                    ? minorUnits
                    : minorUnits / 100m);
    }

    private RevolutPaymentProvider CreateProvider(StubHttpMessageHandler? handler = null)
    {
        if (handler is null)
        {
            return new RevolutPaymentProvider(_loggerMock.Object, _currencyServiceMock.Object);
        }

        var httpClient = new HttpClient(handler);
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient("Revolut")).Returns(httpClient);

        return new RevolutPaymentProvider(_loggerMock.Object, _currencyServiceMock.Object, factoryMock.Object);
    }

    private static PaymentProviderConfiguration CreateConfig(
        string? secretKey = "sk_sandbox_test_key",
        string? webhookSecret = "wsk_test_signing_secret",
        string? captureMode = "automatic",
        string? apiVersion = "2026-10-06",
        bool isTestMode = true)
    {
        var values = new Dictionary<string, string>();
        if (secretKey is not null) values["secretKey"] = secretKey;
        if (webhookSecret is not null) values["webhookSigningSecret"] = webhookSecret;
        if (captureMode is not null) values["captureMode"] = captureMode;
        if (apiVersion is not null) values["apiVersion"] = apiVersion;
        return new PaymentProviderConfiguration(values, isTestMode);
    }

    private static string ComputeRevolutSignature(string secret, string timestamp, string payload)
    {
        var signedPayload = $"v1.{timestamp}.{payload}";
        var hash = HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(secret),
            Encoding.UTF8.GetBytes(signedPayload));
        return $"v1={Convert.ToHexStringLower(hash)}";
    }

    [Fact]
    public void Metadata_HasExpectedValues()
    {
        var provider = CreateProvider();

        provider.Metadata.Alias.ShouldBe("revolut");
        provider.Metadata.DisplayName.ShouldBe("Revolut");
        provider.Metadata.Icon.ShouldBe("icon-credit-card");
        provider.Metadata.IconHtml.ShouldBe(ProviderBrandLogoCatalog.Revolut);
        provider.Metadata.SupportsRefunds.ShouldBeTrue();
        provider.Metadata.SupportsPartialRefunds.ShouldBeTrue();
        provider.Metadata.SupportsAuthAndCapture.ShouldBeTrue();
        provider.Metadata.RequiresWebhook.ShouldBeTrue();
        provider.Metadata.SupportsPaymentLinks.ShouldBeTrue();
        provider.Metadata.SupportsVaultedPayments.ShouldBeFalse();
        provider.Metadata.WebhookPath.ShouldBe("/umbraco/merchello/webhooks/payments/revolut");
    }

    [Fact]
    public void GetAvailablePaymentMethods_ReturnsRevolutCheckoutRedirectMethod()
    {
        var provider = CreateProvider();

        var methods = provider.GetAvailablePaymentMethods();

        methods.Count.ShouldBe(1);
        var method = methods[0];
        method.Alias.ShouldBe("revolut");
        method.DisplayName.ShouldBe("Revolut Checkout");
        method.IntegrationType.ShouldBe(PaymentIntegrationType.Redirect);
        method.ShowInCheckoutByDefault.ShouldBeTrue();
        method.DefaultSortOrder.ShouldBe(10);
        method.MethodType.ShouldBeNull();
        method.IsExpressCheckout.ShouldBeFalse();
        method.IconHtml.ShouldBe(ProviderBrandLogoCatalog.Revolut);
    }

    [Fact]
    public async Task GetConfigurationFieldsAsync_ReturnsExpectedModalSupportedFields()
    {
        var provider = CreateProvider();

        var fields = (await provider.GetConfigurationFieldsAsync()).ToList();

        fields.Count.ShouldBe(4);

        var secretKey = fields.FirstOrDefault(f => f.Key == "secretKey");
        secretKey.ShouldNotBeNull();
        secretKey.FieldType.ShouldBe(ConfigurationFieldType.Password);
        secretKey.IsSensitive.ShouldBeTrue();
        secretKey.IsRequired.ShouldBeTrue();

        var webhookSecret = fields.FirstOrDefault(f => f.Key == "webhookSigningSecret");
        webhookSecret.ShouldNotBeNull();
        webhookSecret.FieldType.ShouldBe(ConfigurationFieldType.Password);
        webhookSecret.IsSensitive.ShouldBeTrue();
        webhookSecret.IsRequired.ShouldBeFalse();

        var captureMode = fields.FirstOrDefault(f => f.Key == "captureMode");
        captureMode.ShouldNotBeNull();
        captureMode.FieldType.ShouldBe(ConfigurationFieldType.Select);
        captureMode.IsRequired.ShouldBeFalse();
        captureMode.DefaultValue.ShouldBe("automatic");
        captureMode.Options.ShouldNotBeNull();
        captureMode.Options.Select(o => o.Value).ShouldBe(["automatic", "manual"]);

        var apiVersion = fields.FirstOrDefault(f => f.Key == "apiVersion");
        apiVersion.ShouldNotBeNull();
        apiVersion.FieldType.ShouldBe(ConfigurationFieldType.Text);
        apiVersion.IsRequired.ShouldBeFalse();
        apiVersion.DefaultValue.ShouldBe("2026-10-06");
        apiVersion.Placeholder.ShouldBe("2026-10-06");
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
            Currency = "GBP",
            ReturnUrl = "https://store.example/checkout/return",
            CancelUrl = "https://store.example/checkout/cancel"
        });
        sessionResult.Success.ShouldBeFalse();
        sessionResult.ErrorMessage.ShouldNotBeNullOrEmpty();

        var processResult = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "revolut",
            SessionId = "ord_123"
        });
        processResult.Success.ShouldBeFalse();

        var captureResult = await provider.CapturePaymentAsync("ord_123", 10m, "GBP");
        captureResult.Success.ShouldBeFalse();

        var voidResult = await provider.VoidPaymentAsync("ord_123");
        voidResult.Success.ShouldBeFalse();

        var refundResult = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "ord_123",
            Amount = 10m,
            CurrencyCode = "GBP"
        });
        refundResult.Success.ShouldBeFalse();

        var linkResult = await provider.CreatePaymentLinkAsync(new PaymentLinkRequest
        {
            InvoiceId = invoiceId,
            Amount = 25m,
            Currency = "GBP"
        });
        linkResult.Success.ShouldBeFalse();

        var deactivateResult = await provider.DeactivatePaymentLinkAsync("ord_123");
        deactivateResult.ShouldBeFalse();

        var webhookValid = await provider.ValidateWebhookAsync("{}", new Dictionary<string, string>());
        webhookValid.ShouldBeFalse();
    }

    [Theory]
    [InlineData(true, "https://sandbox-merchant.revolut.com/api/orders")]
    [InlineData(false, "https://merchant.revolut.com/api/orders")]
    public async Task CreatePaymentSessionAsync_SendsExpectedRequestAndReturnsRedirect(
        bool isTestMode,
        string expectedUrl)
    {
        HttpRequestMessage? capturedRequest = null;
        string? capturedBody = null;

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            capturedRequest = req;
            capturedBody = req.Content is not null ? await req.Content.ReadAsStringAsync() : null;
            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.Created, """
                {
                  "id": "rev_order_123",
                  "state": "pending",
                  "amount": 4999,
                  "currency": "GBP",
                  "checkout_url": "https://checkout.revolut.com/pay/rev_order_123"
                }
                """);
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig(
            secretKey: "sk_live_or_test",
            captureMode: "manual",
            apiVersion: null,
            isTestMode: isTestMode));

        var invoiceId = Guid.NewGuid();
        var result = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = invoiceId,
            Amount = 49.99m,
            Currency = "gbp",
            CustomerEmail = "buyer@example.com",
            Description = "Order #1001",
            ReturnUrl = "https://store.example/checkout/return#summary",
            CancelUrl = "https://store.example/checkout/cancel",
            Metadata = new Dictionary<string, string> { ["channel"] = "web" }
        });

        result.Success.ShouldBeTrue();
        result.IntegrationType.ShouldBe(PaymentIntegrationType.Redirect);
        result.SessionId.ShouldBe("rev_order_123");
        result.RedirectUrl.ShouldBe("https://checkout.revolut.com/pay/rev_order_123");

        capturedRequest.ShouldNotBeNull();
        capturedRequest.Method.ShouldBe(HttpMethod.Post);
        capturedRequest.RequestUri!.ToString().ShouldBe(expectedUrl);
        capturedRequest.Headers.Authorization!.Scheme.ShouldBe("Bearer");
        capturedRequest.Headers.Authorization.Parameter.ShouldBe("sk_live_or_test");
        capturedRequest.Headers.GetValues("Revolut-Api-Version").Single().ShouldBe("2026-10-06");

        capturedBody.ShouldNotBeNull();
        using var doc = JsonDocument.Parse(capturedBody);
        doc.RootElement.GetProperty("amount").GetInt64().ShouldBe(4999L);
        doc.RootElement.GetProperty("currency").GetString().ShouldBe("GBP");
        doc.RootElement.GetProperty("capture_mode").GetString().ShouldBe("manual");
        doc.RootElement.GetProperty("merchant_order_data").GetProperty("reference").GetString().ShouldBe(invoiceId.ToString());
        doc.RootElement.TryGetProperty("merchant_order_ext_ref", out _).ShouldBeFalse();
        doc.RootElement.GetProperty("customer").GetProperty("email").GetString().ShouldBe("buyer@example.com");
        doc.RootElement.GetProperty("redirect_url").GetString()
            .ShouldBe($"https://store.example/checkout/return?invoiceId={invoiceId}&provider=revolut#summary");
        doc.RootElement.GetProperty("metadata").GetProperty("channel").GetString().ShouldBe("web");
    }

    [Theory]
    [InlineData("JPY", "1500", 1500L)]
    [InlineData("KWD", "12.500", 12500L)]
    public async Task CreatePaymentSessionAsync_WithoutCurrencyService_UsesIso4217FallbackTable(
        string currency,
        string amountText,
        long expectedMinorUnits)
    {
        var amount = decimal.Parse(amountText, CultureInfo.InvariantCulture);
        string? capturedBody = null;
        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            capturedBody = req.Content is not null ? await req.Content.ReadAsStringAsync() : null;
            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.Created, """
                {
                  "id": "rev_fallback_curr",
                  "state": "pending",
                  "checkout_url": "https://checkout.revolut.com/pay/rev_fallback_curr"
                }
                """);
        });

        using var httpClient = new HttpClient(handler);
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient("Revolut")).Returns(httpClient);
        var provider = new RevolutPaymentProvider(_loggerMock.Object, currencyService: null, factoryMock.Object);
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            Amount = amount,
            Currency = currency,
            ReturnUrl = "https://store.example/return",
            CancelUrl = "https://store.example/cancel"
        });

        result.Success.ShouldBeTrue();
        using var doc = JsonDocument.Parse(capturedBody!);
        doc.RootElement.GetProperty("amount").GetInt64().ShouldBe(expectedMinorUnits);
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_WhenRevolutReturnsError_ReturnsFailedWithCode()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(StubHttpMessageHandler.JsonResponse(
                HttpStatusCode.BadRequest,
                """{ "code": 1004, "message": "Invalid currency code" }""")));

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            Amount = 10m,
            Currency = "XXX",
            ReturnUrl = "https://store.example/return",
            CancelUrl = "https://store.example/cancel"
        });

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldBe("Invalid currency code");
        result.ErrorCode.ShouldBe("1004");
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-10.50")]
    public async Task CreatePaymentSessionAsync_AndCreatePaymentLinkAsync_RejectNonPositiveAmountWithoutHttpCalls(
        string invalidAmountText)
    {
        var invalidAmount = decimal.Parse(invalidAmountText, CultureInfo.InvariantCulture);
        var httpCalled = false;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            httpCalled = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var sessionResult = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            Amount = invalidAmount,
            Currency = "GBP",
            ReturnUrl = "https://store.example/return",
            CancelUrl = "https://store.example/cancel"
        });
        sessionResult.Success.ShouldBeFalse();
        sessionResult.ErrorMessage.ShouldNotBeNullOrEmpty();

        var linkResult = await provider.CreatePaymentLinkAsync(new PaymentLinkRequest
        {
            InvoiceId = Guid.NewGuid(),
            Amount = invalidAmount,
            Currency = "GBP"
        });
        linkResult.Success.ShouldBeFalse();
        linkResult.ErrorMessage.ShouldNotBeNullOrEmpty();

        httpCalled.ShouldBeFalse();
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("22222222-2222-2222-2222-222222222222")]
    public async Task ProcessPaymentAsync_WhenMerchantOrderExtRefDoesNotMatchInvoice_FailsClosed(
        string returnedMerchantOrderExtRef)
    {
        var requestedInvoiceId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, $$"""
                {
                  "id": "rev_ord_replay_1",
                  "state": "completed",
                  "amount": 2500,
                  "currency": "GBP",
                  "merchant_order_ext_ref": "{{returnedMerchantOrderExtRef}}"
                }
                """)));

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = requestedInvoiceId,
            ProviderAlias = "revolut",
            SessionId = "rev_ord_replay_1",
            Amount = 25m,
            CurrencyCode = "GBP"
        });

        result.Success.ShouldBeFalse();
        result.Status.ShouldBe(PaymentResultStatus.Failed);
        result.ErrorMessage.ShouldBe("Order does not match the requested invoice.");
    }

    [Fact]
    public async Task ProcessPaymentAsync_ReadsMerchantOrderDataReferenceAndRejectsMismatch()
    {
        var invoiceId = Guid.NewGuid();
        var otherInvoiceId = Guid.NewGuid();
        var responses = new Queue<string>(
        [
            $$"""
              {
                "id": "rev_ord_data_ok",
                "state": "completed",
                "amount": 3500,
                "currency": "GBP",
                "merchant_order_data": { "reference": "{{invoiceId}}" }
              }
              """,
            $$"""
              {
                "id": "rev_ord_data_bad",
                "state": "completed",
                "amount": 3500,
                "currency": "GBP",
                "merchant_order_data": { "reference": "{{otherInvoiceId}}" }
              }
              """
        ]);

        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, responses.Dequeue())));

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var okResult = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "revolut",
            SessionId = "rev_ord_data_ok",
            CurrencyCode = "GBP"
        });
        okResult.Success.ShouldBeTrue();
        okResult.Status.ShouldBe(PaymentResultStatus.Completed);

        var mismatchResult = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "revolut",
            SessionId = "rev_ord_data_bad",
            CurrencyCode = "GBP"
        });
        mismatchResult.Success.ShouldBeFalse();
        mismatchResult.ErrorMessage.ShouldBe("Order does not match the requested invoice.");
    }

    [Theory]
    [InlineData("completed", true)]
    [InlineData("failed", false)]
    public async Task ProcessPaymentAsync_WhenOrderCurrencyDiffersFromRequestCurrency_FailsClosed(string state, bool isMoneyTaken)
    {
        var invoiceId = Guid.NewGuid();
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, $$"""
                {
                  "id": "rev_ord_currency_1",
                  "state": "{{state}}",
                  "amount": 2500,
                  "currency": "JPY",
                  "merchant_order_ext_ref": "{{invoiceId}}"
                }
                """)));

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "revolut",
            SessionId = "rev_ord_currency_1",
            Amount = 25m,
            CurrencyCode = "USD"
        });

        result.Success.ShouldBeFalse();
        result.Status.ShouldBe(PaymentResultStatus.Failed);
        result.ErrorMessage.ShouldBe("Order currency does not match the requested invoice currency.");
        result.IsTransientFailure.ShouldBe(isMoneyTaken);
    }

    [Theory]
    [InlineData("completed", true, PaymentResultStatus.Completed)]
    [InlineData("authorised", true, PaymentResultStatus.Authorized)]
    [InlineData("pending", true, PaymentResultStatus.Pending)]
    [InlineData("processing", true, PaymentResultStatus.Pending)]
    [InlineData("cancelled", false, PaymentResultStatus.Cancelled)]
    [InlineData("failed", false, PaymentResultStatus.Failed)]
    public async Task ProcessPaymentAsync_MapsRevolutOrderStates(
        string revolutState,
        bool expectedSuccess,
        PaymentResultStatus expectedStatus)
    {
        HttpRequestMessage? capturedRequest = null;

        var invoiceId = Guid.NewGuid();
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            capturedRequest = req;
            var body = $$"""
                {
                  "id": "rev_ord_status_1",
                  "state": "{{revolutState}}",
                  "merchant_order_ext_ref": "{{invoiceId}}",
                  "amount": 2500,
                  "currency": "EUR"
                }
                """;
            return Task.FromResult(StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, body));
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "revolut",
            SessionId = "rev_ord_status_1",
            Amount = 25m,
            CurrencyCode = "EUR"
        });

        capturedRequest.ShouldNotBeNull();
        capturedRequest.Method.ShouldBe(HttpMethod.Get);
        capturedRequest.RequestUri!.ToString().ShouldBe("https://sandbox-merchant.revolut.com/api/orders/rev_ord_status_1");

        result.Success.ShouldBe(expectedSuccess);
        result.Status.ShouldBe(expectedStatus);
        if (expectedSuccess)
        {
            result.TransactionId.ShouldBe("rev_ord_status_1");
            result.Amount.ShouldBe(25m);
        }
    }

    [Fact]
    public async Task CapturePaymentAsync_PartialAndFullCapture_SendsExpectedPayloads()
    {
        List<string> bodies = [];
        List<string> urls = [];

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            urls.Add(req.RequestUri!.ToString());
            bodies.Add(req.Content is not null ? await req.Content.ReadAsStringAsync() : string.Empty);
            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                {
                  "id": "rev_ord_cap_1",
                  "state": "completed",
                  "amount": 1500,
                  "currency": "GBP"
                }
                """);
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var partialResult = await provider.CapturePaymentAsync("rev_ord_cap_1", 15m, "GBP");
        partialResult.Success.ShouldBeTrue();
        partialResult.TransactionId.ShouldBe("rev_ord_cap_1");
        partialResult.AmountCaptured.ShouldBe(15m);

        var fullResult = await provider.CapturePaymentAsync("rev_ord_cap_1", null, "GBP");
        fullResult.Success.ShouldBeTrue();

        urls[0].ShouldBe("https://sandbox-merchant.revolut.com/api/orders/rev_ord_cap_1/capture");
        using (var partialDoc = JsonDocument.Parse(bodies[0]))
        {
            partialDoc.RootElement.GetProperty("amount").GetInt64().ShouldBe(1500L);
        }

        bodies[1].ShouldBe("{}");
    }

    [Fact]
    public async Task CapturePaymentAsync_WithoutCurrencyCode_ResolvesZeroDecimalCurrencyFromOrderBeforeCapturing()
    {
        List<(HttpMethod Method, string Url, string Body)> requests = [];

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            var url = req.RequestUri!.ToString();
            var body = req.Content is not null ? await req.Content.ReadAsStringAsync() : string.Empty;
            requests.Add((req.Method, url, body));

            if (req.Method == HttpMethod.Get)
            {
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                    {
                      "id": "rev_ord_jpy_1",
                      "state": "authorised",
                      "amount": 3000,
                      "currency": "JPY"
                    }
                    """);
            }

            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                {
                  "id": "rev_ord_jpy_1",
                  "state": "completed",
                  "amount": 1500,
                  "currency": "JPY"
                }
                """);
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.CapturePaymentAsync("rev_ord_jpy_1", amount: 1500m);

        result.Success.ShouldBeTrue();
        result.TransactionId.ShouldBe("rev_ord_jpy_1");
        result.AmountCaptured.ShouldBe(1500m);

        requests.Count.ShouldBe(2);
        requests[0].Method.ShouldBe(HttpMethod.Get);
        requests[0].Url.ShouldBe("https://sandbox-merchant.revolut.com/api/orders/rev_ord_jpy_1");
        requests[1].Method.ShouldBe(HttpMethod.Post);
        requests[1].Url.ShouldBe("https://sandbox-merchant.revolut.com/api/orders/rev_ord_jpy_1/capture");

        using var captureDoc = JsonDocument.Parse(requests[1].Body);
        captureDoc.RootElement.GetProperty("amount").GetInt64().ShouldBe(1500L);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, """{"message":"Order not found"}""")]
    [InlineData(HttpStatusCode.OK, """{"id":"rev_ord_nocurr","state":"authorised"}""")]
    public async Task CapturePaymentAsync_WithoutCurrencyCode_WhenOrderCurrencyCannotBeResolved_FailsClosedWithoutCapturing(
        HttpStatusCode lookupStatusCode,
        string lookupResponseJson)
    {
        var captureCalled = false;

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Post)
            {
                captureCalled = true;
            }

            return Task.FromResult(StubHttpMessageHandler.JsonResponse(lookupStatusCode, lookupResponseJson));
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.CapturePaymentAsync("rev_ord_nocurr", amount: 1500m);

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldBe("Unable to determine order currency for partial capture.");
        captureCalled.ShouldBeFalse();
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public async Task CapturePaymentAsync_WhenOrderReturnsFailedOrCancelledState_ReturnsFailure(string terminalState)
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, $$"""
                {
                  "id": "rev_ord_cap_fail",
                  "state": "{{terminalState}}",
                  "amount": 1500,
                  "currency": "GBP"
                }
                """)));

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.CapturePaymentAsync("rev_ord_cap_fail", 15m, "GBP");

        result.Success.ShouldBeFalse();
        result.ErrorCode.ShouldBe(terminalState);
    }

    [Fact]
    public async Task VoidPaymentAsync_CallsRevolutCancelOrderEndpoint()
    {
        HttpRequestMessage? capturedRequest = null;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            capturedRequest = req;
            return Task.FromResult(StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                {
                  "id": "rev_ord_void_1",
                  "state": "cancelled"
                }
                """));
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.VoidPaymentAsync("rev_ord_void_1");

        result.Success.ShouldBeTrue();
        result.TransactionId.ShouldBe("rev_ord_void_1");
        capturedRequest.ShouldNotBeNull();
        capturedRequest!.Method.ShouldBe(HttpMethod.Post);
        capturedRequest.RequestUri!.ToString().ShouldBe("https://sandbox-merchant.revolut.com/api/orders/rev_ord_void_1/cancel");
    }

    [Fact]
    public async Task RefundPaymentAsync_SendsExpectedBodyAndIdempotencyKeyHeader()
    {
        HttpRequestMessage? capturedRequest = null;
        string? capturedBody = null;

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            capturedRequest = req;
            capturedBody = req.Content is not null ? await req.Content.ReadAsStringAsync() : null;
            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                {
                  "id": "rev_ref_987",
                  "state": "completed",
                  "amount": 1250,
                  "currency": "GBP"
                }
                """);
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "rev_ord_987",
            Amount = 12.50m,
            CurrencyCode = "GBP",
            Reason = "Damaged item",
            IdempotencyKey = "idem-refund-1"
        });

        result.Success.ShouldBeTrue();
        result.RefundTransactionId.ShouldBe("rev_ref_987");
        result.AmountRefunded.ShouldBe(12.50m);

        capturedRequest.ShouldNotBeNull();
        capturedRequest.Method.ShouldBe(HttpMethod.Post);
        capturedRequest.RequestUri!.ToString().ShouldBe("https://sandbox-merchant.revolut.com/api/orders/rev_ord_987/refund");
        capturedRequest.Headers.GetValues("Idempotency-Key").Single().ShouldBe("idem-refund-1");

        capturedBody.ShouldNotBeNull();
        using var doc = JsonDocument.Parse(capturedBody);
        doc.RootElement.GetProperty("amount").GetInt64().ShouldBe(1250L);
        doc.RootElement.GetProperty("currency").GetString().ShouldBe("GBP");
        doc.RootElement.GetProperty("description").GetString().ShouldBe("Damaged item");
        doc.RootElement.GetProperty("merchant_order_data").GetProperty("reference").GetString().ShouldBe("idem-refund-1");
        doc.RootElement.TryGetProperty("merchant_order_ext_ref", out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData("""{ "id": "rev_ref_declined", "state": "completed", "amount": 1000, "currency": "GBP", "payments": [{ "id": "pay_1", "state": "declined", "decline_reason": "insufficient_funds" }] }""", "insufficient_funds")]
    [InlineData("""{ "id": "rev_ref_failed_pay", "state": "processing", "amount": 1000, "currency": "GBP", "payments": [{ "id": "pay_2", "state": "failed" }] }""", "failed")]
    [InlineData("""{ "id": "rev_ref_failed_ord", "state": "failed", "amount": 1000, "currency": "GBP" }""", "failed")]
    [InlineData("""{ "id": "rev_ref_cancelled", "state": "cancelled", "amount": 1000, "currency": "GBP" }""", "cancelled")]
    public async Task RefundPaymentAsync_WhenHttp200ContainsDeclinedOrFailedRefund_ReturnsFailure(
        string responseJson,
        string expectedErrorCode)
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, responseJson)));

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "rev_ord_rpay_1",
            Amount = 10m,
            CurrencyCode = "GBP"
        });

        result.Success.ShouldBeFalse();
        result.ErrorCode.ShouldBe(expectedErrorCode);
    }

    [Fact]
    public async Task RefundPaymentAsync_WhenAmountAndCurrencyOmitted_FetchesOrderToResolveFullRefund()
    {
        List<(HttpMethod Method, string Url, string Body)> requests = [];

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            var body = req.Content is not null ? await req.Content.ReadAsStringAsync() : string.Empty;
            requests.Add((req.Method, req.RequestUri!.ToString(), body));

            if (req.Method == HttpMethod.Get)
            {
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                    {
                      "id": "rev_ord_fullref",
                      "state": "completed",
                      "amount": 3000,
                      "currency": "JPY"
                    }
                    """);
            }

            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                {
                  "id": "rev_ref_full_jpy",
                  "state": "completed",
                  "amount": 3000,
                  "currency": "JPY"
                }
                """);
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "rev_ord_fullref"
        });

        result.Success.ShouldBeTrue();
        result.RefundTransactionId.ShouldBe("rev_ref_full_jpy");
        result.AmountRefunded.ShouldBe(3000m);

        requests.Count.ShouldBe(2);
        requests[0].Method.ShouldBe(HttpMethod.Get);
        requests[0].Url.ShouldBe("https://sandbox-merchant.revolut.com/api/orders/rev_ord_fullref");
        requests[1].Method.ShouldBe(HttpMethod.Post);
        requests[1].Url.ShouldBe("https://sandbox-merchant.revolut.com/api/orders/rev_ord_fullref/refund");

        using var doc = JsonDocument.Parse(requests[1].Body);
        doc.RootElement.GetProperty("amount").GetInt64().ShouldBe(3000L);
        doc.RootElement.GetProperty("currency").GetString().ShouldBe("JPY");
    }

    [Fact]
    public async Task PaymentLinks_CreateAndDeactivate_CallExpectedRevolutEndpoints()
    {
        List<string> requestedUrls = [];

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var url = req.RequestUri!.ToString();
            requestedUrls.Add(url);

            if (url.EndsWith("/cancel", StringComparison.Ordinal))
            {
                return Task.FromResult(StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """{ "id": "rev_link_1", "state": "cancelled" }"""));
            }

            return Task.FromResult(StubHttpMessageHandler.JsonResponse(HttpStatusCode.Created, """
                {
                  "id": "rev_link_1",
                  "checkout_url": "https://checkout.revolut.com/pay/rev_link_1"
                }
                """));
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var createResult = await provider.CreatePaymentLinkAsync(new PaymentLinkRequest
        {
            InvoiceId = Guid.NewGuid(),
            Amount = 75m,
            Currency = "EUR",
            CustomerEmail = "link@example.com",
            Description = "Invoice link"
        });

        createResult.Success.ShouldBeTrue();
        createResult.ProviderLinkId.ShouldBe("rev_link_1");
        createResult.PaymentUrl.ShouldBe("https://checkout.revolut.com/pay/rev_link_1");

        var deactivated = await provider.DeactivatePaymentLinkAsync("rev_link_1");
        deactivated.ShouldBeTrue();

        requestedUrls.Count.ShouldBe(2);
        requestedUrls[0].ShouldBe("https://sandbox-merchant.revolut.com/api/orders");
        requestedUrls[1].ShouldBe("https://sandbox-merchant.revolut.com/api/orders/rev_link_1/cancel");
    }

    [Fact]
    public async Task ValidateWebhookAsync_VerifiesValidMillisecondsSecondsAndRotatedSignatures()
    {
        const string secret = "wsk_revolut_signing_secret";
        const string payload = """{"event":"ORDER_COMPLETED","order_id":"ord_1"}""";

        var provider = CreateProvider();
        await provider.ConfigureAsync(CreateConfig(webhookSecret: secret, isTestMode: false));

        // 1. Milliseconds timestamp
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var sigMs = ComputeRevolutSignature(secret, nowMs, payload);
        var validMs = await provider.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["revolut-signature"] = sigMs,
            ["revolut-request-timestamp"] = nowMs
        });
        validMs.ShouldBeTrue();

        // 2. Seconds timestamp
        var nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var sigSec = ComputeRevolutSignature(secret, nowSec, payload);
        var validSec = await provider.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["Revolut-Signature"] = sigSec,
            ["Revolut-Request-Timestamp"] = nowSec
        });
        validSec.ShouldBeTrue();

        // 3. Comma-separated rotated signatures
        var rotatedHeader = $"v1=0000000000000000000000000000000000000000000000000000000000000000, {sigMs}";
        var validRotated = await provider.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["Revolut-Signature"] = rotatedHeader,
            ["Revolut-Request-Timestamp"] = nowMs
        });
        validRotated.ShouldBeTrue();
    }

    [Fact]
    public async Task ValidateWebhookAsync_RejectsTamperedOrStaleOrMissingHeadersOrProdSkip()
    {
        const string secret = "wsk_revolut_signing_secret";
        const string payload = """{"event":"ORDER_COMPLETED","order_id":"ord_1"}""";

        var provider = CreateProvider();
        await provider.ConfigureAsync(CreateConfig(webhookSecret: secret, isTestMode: false));

        // Expired timestamp (> 5 minutes old)
        var staleMs = DateTimeOffset.UtcNow.AddMinutes(-6).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var staleSig = ComputeRevolutSignature(secret, staleMs, payload);
        (await provider.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["Revolut-Signature"] = staleSig,
            ["Revolut-Request-Timestamp"] = staleMs
        })).ShouldBeFalse();

        // Tampered payload
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var validSig = ComputeRevolutSignature(secret, nowMs, payload);
        (await provider.ValidateWebhookAsync(payload + " ", new Dictionary<string, string>
        {
            ["Revolut-Signature"] = validSig,
            ["Revolut-Request-Timestamp"] = nowMs
        })).ShouldBeFalse();

        // Missing timestamp header
        (await provider.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["Revolut-Signature"] = validSig
        })).ShouldBeFalse();

        // X-Merchello-Skip-Validation rejected in production mode
        (await provider.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["X-Merchello-Skip-Validation"] = "true"
        })).ShouldBeFalse();

        // X-Merchello-Skip-Validation allowed ONLY in test mode
        await provider.ConfigureAsync(CreateConfig(webhookSecret: null, isTestMode: true));
        (await provider.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["X-Merchello-Skip-Validation"] = "true"
        })).ShouldBeTrue();
    }

    [Theory]
    [InlineData("ORDER_COMPLETED", "completed", WebhookEventType.PaymentCompleted)]
    [InlineData("ORDER_AUTHORISED", "authorised", WebhookEventType.PaymentCompleted)]
    [InlineData("ORDER_PAYMENT_DECLINED", "pending", WebhookEventType.PaymentFailed)]
    [InlineData("ORDER_PAYMENT_FAILED", "pending", WebhookEventType.PaymentFailed)]
    [InlineData("ORDER_FAILED", "failed", WebhookEventType.PaymentFailed)]
    [InlineData("ORDER_CANCELLED", "cancelled", WebhookEventType.PaymentCancelled)]
    // "The details of all the payments that have been made towards this order (successful or unsuccessful)", so a decline can be of an earlier attempt:
    // https://github.com/revolut-engineering/revolut-openapi, merchant-2024-09-01.yaml (read 2026-12-24)
    [InlineData("ORDER_PAYMENT_DECLINED", "completed", WebhookEventType.PaymentCompleted)]
    [InlineData("ORDER_PAYMENT_FAILED", "completed", WebhookEventType.PaymentCompleted)]
    public async Task ProcessWebhookAsync_FetchesAuthoritativeOrderDetailsAndMapsEvents(
        string eventName,
        string orderState,
        WebhookEventType expectedEventType)
    {
        var invoiceId = Guid.NewGuid();
        var fetchedOrderCount = 0;

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            fetchedOrderCount++;
            req.Method.ShouldBe(HttpMethod.Get);
            req.RequestUri!.ToString().ShouldBe("https://sandbox-merchant.revolut.com/api/orders/rev_ord_wh_1");
            var orderJson = $$"""
                {
                  "id": "rev_ord_wh_1",
                  "state": "{{orderState}}",
                  "amount": 8995,
                  "currency": "GBP",
                  "merchant_order_ext_ref": "{{invoiceId}}"
                }
                """;
            return Task.FromResult(StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, orderJson));
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var payload = $$"""
            {
              "event": "{{eventName}}",
              "order_id": "rev_ord_wh_1",
              "merchant_order_ext_ref": "{{invoiceId}}"
            }
            """;

        var result = await provider.ProcessWebhookAsync(payload, new Dictionary<string, string>());

        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(expectedEventType);
        result.EventId.ShouldBe($"rev_ord_wh_1:{eventName}");
        result.TransactionId.ShouldBe("rev_ord_wh_1");
        result.InvoiceId.ShouldBe(invoiceId);
        result.Amount.ShouldBe(89.95m);
        result.CurrencyCode.ShouldBe("GBP");
        fetchedOrderCount.ShouldBe(1);
    }

    [Theory]
    [InlineData("DISPUTE_ACTION_REQUIRED", WebhookEventType.DisputeOpened, null)]
    [InlineData("DISPUTE_UNDER_REVIEW", WebhookEventType.DisputeOpened, null)]
    [InlineData("DISPUTE_WON", WebhookEventType.DisputeResolved, "won")]
    [InlineData("DISPUTE_LOST", WebhookEventType.DisputeResolved, "lost")]
    public async Task ProcessWebhookAsync_DisputeEvents_MapsDisputeOpenedAndResolved(
        string disputeEvent,
        WebhookEventType expectedEventType,
        string? expectedOutcome)
    {
        var invoiceId = Guid.NewGuid();
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, $$"""
                {
                  "id": "rev_ord_disp_1",
                  "state": "completed",
                  "amount": 5500,
                  "currency": "GBP",
                  "merchant_order_data": { "reference": "{{invoiceId}}" }
                }
                """)));

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var payload = $$"""
            {
              "event": "{{disputeEvent}}",
              "timestamp": "2026-04-01T12:00:00Z",
              "dispute_id": "rev_disp_99",
              "order_id": "rev_ord_disp_1",
              "reason": "fraudulent",
              "due_by": "2026-04-08T12:00:00Z"
            }
            """;

        var result = await provider.ProcessWebhookAsync(payload, new Dictionary<string, string>());

        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(expectedEventType);
        result.TransactionId.ShouldBe("rev_disp_99");
        result.OriginalTransactionId.ShouldBe("rev_ord_disp_1");
        result.Reason.ShouldBe("fraudulent");
        result.DisputeOutcome.ShouldBe(expectedOutcome);
        result.InvoiceId.ShouldBe(invoiceId);
        result.Amount.ShouldBe(55.00m);
        result.CurrencyCode.ShouldBe("GBP");
    }

    [Theory]
    [InlineData("""{"event":"PAYOUT_INITIATED","payout_id":"po_12345","timestamp":"2026-04-01T10:00:00Z"}""")]
    [InlineData("""{"event":"ORDER_PAYMENT_AUTHENTICATED","order_id":"rev_ord_auth_1","timestamp":"2026-04-01T10:05:00Z"}""")]
    public async Task ProcessWebhookAsync_RecognizedNonOrderEvents_ReturnsSuccessUnknown(string payload)
    {
        var httpCalled = false;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            httpCalled = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.ProcessWebhookAsync(payload, new Dictionary<string, string>());

        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(WebhookEventType.Unknown);
        httpCalled.ShouldBeFalse();
    }

    [Fact]
    public async Task ProcessWebhookAsync_DeclinedAndFailedEvents_AppendsTimestampToEventId()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                { "id": "rev_ord_retry", "state": "pending", "amount": 2000, "currency": "GBP" }
                """)));

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var first = await provider.ProcessWebhookAsync(
            """{"event":"ORDER_PAYMENT_DECLINED","order_id":"rev_ord_retry","timestamp":"2026-04-01T10:00:00.000Z"}""",
            new Dictionary<string, string>());
        var second = await provider.ProcessWebhookAsync(
            """{"event":"ORDER_PAYMENT_DECLINED","order_id":"rev_ord_retry","timestamp":"2026-04-01T10:01:00.000Z"}""",
            new Dictionary<string, string>());

        first.Success.ShouldBeTrue();
        second.Success.ShouldBeTrue();
        first.EventId.ShouldBe("rev_ord_retry:ORDER_PAYMENT_DECLINED:2026-04-01T10:00:00.000Z");
        second.EventId.ShouldBe("rev_ord_retry:ORDER_PAYMENT_DECLINED:2026-04-01T10:01:00.000Z");
        first.EventId.ShouldNotBe(second.EventId);
    }

    [Theory]
    [InlineData("ORDER_COMPLETED", "pending", false)]
    [InlineData("ORDER_COMPLETED", "authorised", false)]
    [InlineData("ORDER_COMPLETED", "failed", false)]
    [InlineData("ORDER_AUTHORISED", "pending", false)]
    [InlineData("ORDER_AUTHORISED", "cancelled", true)]
    [InlineData("ORDER_AUTHORISED", "authorised", true)]
    public async Task ProcessWebhookAsync_VerifiesAuthoritativeOrderStateAlignment(
        string webhookEventName,
        string authoritativeState,
        bool expectedSuccess)
    {
        var invoiceId = Guid.NewGuid();
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, $$"""
                {
                  "id": "rev_ord_state_check",
                  "state": "{{authoritativeState}}",
                  "amount": 5000,
                  "currency": "GBP",
                  "merchant_order_data": { "reference": "{{invoiceId}}" }
                }
                """)));

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.ProcessWebhookAsync(
            $$"""{"event":"{{webhookEventName}}","order_id":"rev_ord_state_check"}""",
            new Dictionary<string, string>());

        result.Success.ShouldBe(expectedSuccess);
        if (expectedSuccess && webhookEventName == "ORDER_AUTHORISED" && authoritativeState == "authorised")
        {
            result.IsAuthorizedOnly.ShouldBeTrue();
        }

        if (authoritativeState == "cancelled")
        {
            result.EventType.ShouldBe(WebhookEventType.PaymentCancelled, "the event is late, and the order counts");
        }
    }

    [Fact]
    public async Task WebhookSimulator_TemplatesAndOfflineRoundTrip_WorkWithoutNetworkCalls()
    {
        var httpCalled = false;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            httpCalled = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig(webhookSecret: "wsk_sim_secret", isTestMode: true));

        var templates = await provider.GetWebhookEventTemplatesAsync();
        templates.Count.ShouldBe(9);
        templates.ShouldContain(t => t.EventType == "ORDER_COMPLETED" && t.MerchelloEventType == WebhookEventType.PaymentCompleted);
        templates.ShouldContain(t => t.EventType == "ORDER_AUTHORISED" && t.MerchelloEventType == WebhookEventType.PaymentCompleted);
        templates.ShouldContain(t => t.EventType == "ORDER_PAYMENT_DECLINED" && t.MerchelloEventType == WebhookEventType.PaymentFailed);
        templates.ShouldContain(t => t.EventType == "ORDER_PAYMENT_FAILED" && t.MerchelloEventType == WebhookEventType.PaymentFailed);
        templates.ShouldContain(t => t.EventType == "ORDER_CANCELLED" && t.MerchelloEventType == WebhookEventType.PaymentCancelled);
        templates.ShouldContain(t => t.EventType == "DISPUTE_ACTION_REQUIRED" && t.MerchelloEventType == WebhookEventType.DisputeOpened);
        templates.ShouldContain(t => t.EventType == "DISPUTE_UNDER_REVIEW" && t.MerchelloEventType == WebhookEventType.DisputeOpened);
        templates.ShouldContain(t => t.EventType == "DISPUTE_WON" && t.MerchelloEventType == WebhookEventType.DisputeResolved);
        templates.ShouldContain(t => t.EventType == "DISPUTE_LOST" && t.MerchelloEventType == WebhookEventType.DisputeResolved);

        var invoiceId = Guid.NewGuid();
        var (payload, headers) = await provider.GenerateTestWebhookPayloadAsync(new TestWebhookParameters
        {
            EventType = "ORDER_COMPLETED",
            TransactionId = "rev_sim_ord_1",
            InvoiceId = invoiceId,
            Amount = 42.50m,
            Currency = "EUR"
        });

        // Generated headers should pass real signature verification
        (await provider.ValidateWebhookAsync(payload, headers)).ShouldBeTrue();

        // With X-Merchello-Skip-Validation in test mode, processing runs offline without HTTP call
        headers["X-Merchello-Skip-Validation"] = "true";
        var result = await provider.ProcessWebhookAsync(payload, headers);

        httpCalled.ShouldBeFalse();
        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        result.TransactionId.ShouldBe("rev_sim_ord_1");
        result.InvoiceId.ShouldBe(invoiceId);
        result.Amount.ShouldBe(42.50m);
        result.CurrencyCode.ShouldBe("EUR");
        result.EventId.ShouldBe("rev_sim_ord_1:ORDER_COMPLETED");

        // Also round-trip a simulated dispute event offline
        var (disputePayload, disputeHeaders) = await provider.GenerateTestWebhookPayloadAsync(new TestWebhookParameters
        {
            EventType = "DISPUTE_WON",
            TransactionId = "rev_sim_ord_2",
            InvoiceId = invoiceId,
            Amount = 42.50m,
            Currency = "EUR"
        });
        (await provider.ValidateWebhookAsync(disputePayload, disputeHeaders)).ShouldBeTrue();
        disputeHeaders["X-Merchello-Skip-Validation"] = "true";
        var disputeResult = await provider.ProcessWebhookAsync(disputePayload, disputeHeaders);
        httpCalled.ShouldBeFalse();
        disputeResult.Success.ShouldBeTrue();
        disputeResult.EventType.ShouldBe(WebhookEventType.DisputeResolved);
        disputeResult.DisputeOutcome.ShouldBe("won");
        disputeResult.OriginalTransactionId.ShouldBe("rev_sim_ord_2");
        disputeResult.TransactionId.ShouldNotBeNull();
        disputeResult.TransactionId!.StartsWith("rev_disp_", StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public async Task CapturePaymentAsync_AndOrderCompletedWebhook_PreferCapturedAmountOverFullAuthorizedOrderAmount()
    {
        var invoiceId = Guid.NewGuid();
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.EndsWith("/capture", StringComparison.Ordinal))
            {
                return Task.FromResult(StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                    {
                      "id": "rev_ord_partial_cap",
                      "state": "completed",
                      "amount": 5000,
                      "captured_amount": 1500,
                      "currency": "GBP"
                    }
                    """));
            }

            return Task.FromResult(StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, $$"""
                {
                  "id": "rev_ord_partial_cap",
                  "state": "completed",
                  "amount": 5000,
                  "captured_amount": 1500,
                  "currency": "GBP",
                  "merchant_order_data": { "reference": "{{invoiceId}}" }
                }
                """));
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var captureResult = await provider.CapturePaymentAsync("rev_ord_partial_cap", 15.00m, "GBP");
        captureResult.Success.ShouldBeTrue();
        captureResult.AmountCaptured.ShouldBe(15.00m);

        var webhookResult = await provider.ProcessWebhookAsync(
            """{"event":"ORDER_COMPLETED","order_id":"rev_ord_partial_cap"}""",
            new Dictionary<string, string>());
        webhookResult.Success.ShouldBeTrue();
        webhookResult.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        webhookResult.Amount.ShouldBe(15.00m);
        webhookResult.InvoiceId.ShouldBe(invoiceId);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "{}", true)]
    [InlineData(HttpStatusCode.TooManyRequests, "{}", true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "{}", true)]
    [InlineData(HttpStatusCode.OK, "<html>proxy</html>", true)]
    [InlineData(HttpStatusCode.NotFound, "{}", false)]
    public async Task ProcessPaymentAsync_WhenLookupFails_OnlyMissingOrderIsFailed(
        HttpStatusCode statusCode,
        string body,
        bool expectedTransient)
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(StubHttpMessageHandler.JsonResponse(statusCode, body)));

        var result = await LookupOrderAsync(handler, Guid.NewGuid());

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBe(expectedTransient);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessPaymentAsync_WhenLookupDoesNotComplete_ReportsUnknownOutcome(bool timedOut)
    {
        var handler = new StubHttpMessageHandler((_, _) => throw (timedOut
            ? (Exception)new TaskCanceledException("The request timed out.")
            : new HttpRequestException("Connection reset.")));

        (await LookupOrderAsync(handler, Guid.NewGuid())).IsTransientFailure.ShouldBeTrue();
    }

    [Theory]
    [InlineData("something_new", true)]
    [InlineData("failed", false)]
    public async Task ProcessPaymentAsync_WhenOrderIsNotPaid_OnlyUnrecognisedStateIsUnknown(string state, bool expectedTransient)
    {
        var invoiceId = Guid.NewGuid();
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, $$"""
                {
                  "id": "rev_ord_state",
                  "state": "{{state}}",
                  "amount": 2500,
                  "currency": "GBP",
                  "merchant_order_data": { "reference": "{{invoiceId}}" }
                }
                """)));

        var result = await LookupOrderAsync(handler, invoiceId);

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBe(expectedTransient);
    }

    [Theory]
    [InlineData("ORDER_COMPLETED", "completed", WebhookEventType.RefundCompleted)]
    [InlineData("ORDER_FAILED", "failed", WebhookEventType.RefundFailed)]
    [InlineData("ORDER_PAYMENT_FAILED", "failed", WebhookEventType.RefundFailed)]
    [InlineData("ORDER_PAYMENT_DECLINED", "failed", WebhookEventType.RefundFailed)]
    public async Task ProcessWebhookAsync_ForRefundOrder_MapsRefundOutcomeInsteadOfPayment(
        string eventName,
        string orderState,
        WebhookEventType expectedEventType)
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, $$"""
                {
                  "id": "rev_refund_1",
                  "type": "refund",
                  "state": "{{orderState}}",
                  "amount": 1500,
                  "currency": "GBP",
                  "related_order_id": "rev_ord_paid_1"
                }
                """)));

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.ProcessWebhookAsync(
            $$"""{"event":"{{eventName}}","order_id":"rev_refund_1"}""",
            new Dictionary<string, string>());

        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(expectedEventType);
        result.TransactionId.ShouldBe("rev_refund_1");
        result.OriginalTransactionId.ShouldBe("rev_ord_paid_1");
        result.Amount.ShouldBe(15.00m);
        result.CurrencyCode.ShouldBe("GBP");
    }

    [Fact]
    public async Task ProcessWebhookAsync_WhenFailedOrderCannotBeRead_FailsSoRevolutRedelivers()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(StubHttpMessageHandler.JsonResponse(HttpStatusCode.ServiceUnavailable, "{}")));

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.ProcessWebhookAsync(
            """{"event":"ORDER_FAILED","order_id":"rev_refund_1"}""",
            new Dictionary<string, string>());

        result.Success.ShouldBeFalse();
    }

    [Fact]
    public async Task RefundPaymentAsync_ShortensIdempotencyKeyToRevolutLimit()
    {
        List<string> sentKeys = [];
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.Headers.TryGetValues("Idempotency-Key", out var values))
            {
                sentKeys.Add(values.Single());
            }

            return Task.FromResult(StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                { "id": "rev_refund_2", "type": "refund", "state": "completed", "amount": 1000, "currency": "GBP" }
                """));
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var request = new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "rev_ord_paid_1",
            Amount = 10m,
            CurrencyCode = "GBP",
            IdempotencyKey = $"refund-{Guid.NewGuid():N}-{Guid.NewGuid():N}"
        };
        await provider.RefundPaymentAsync(request);
        await provider.RefundPaymentAsync(request);

        sentKeys.Count.ShouldBe(2);
        sentKeys[0].Length.ShouldBeLessThanOrEqualTo(50);
        sentKeys[1].ShouldBe(sentKeys[0]);
    }

    private async Task<PaymentResult> LookupOrderAsync(StubHttpMessageHandler handler, Guid invoiceId)
    {
        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        return await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "revolut",
            SessionId = "rev_ord_state",
            Amount = 25m,
            CurrencyCode = "GBP"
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
