using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.WorldPay;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

public class WorldPayPaymentProviderTests
{
    private readonly Mock<ILogger<WorldPayPaymentProvider>> _loggerMock = new();
    private readonly Mock<ICurrencyService> _currencyServiceMock = new();

    public WorldPayPaymentProviderTests()
    {
        _currencyServiceMock
            .Setup(c => c.GetDecimalPlaces(It.IsAny<string>()))
            .Returns((string currency) => string.Equals(currency, "JPY", StringComparison.OrdinalIgnoreCase) ? 0 : 2);

        _currencyServiceMock
            .Setup(c => c.ToMinorUnits(It.IsAny<decimal>(), It.IsAny<string>()))
            .Returns((decimal amount, string currency) =>
            {
                var factor = string.Equals(currency, "JPY", StringComparison.OrdinalIgnoreCase) ? 1m : 100m;
                return (long)Math.Round(amount * factor, MidpointRounding.AwayFromZero);
            });

        _currencyServiceMock
            .Setup(c => c.FromMinorUnits(It.IsAny<long>(), It.IsAny<string>()))
            .Returns((long minor, string currency) =>
            {
                var factor = string.Equals(currency, "JPY", StringComparison.OrdinalIgnoreCase) ? 1m : 100m;
                return minor / factor;
            });
    }

    private WorldPayPaymentProvider CreateProvider(StubHttpMessageHandler? handler = null)
    {
        if (handler is null)
        {
            return new WorldPayPaymentProvider(_loggerMock.Object, _currencyServiceMock.Object);
        }

        var httpClient = new HttpClient(handler);
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient("WorldPay")).Returns(httpClient);

        return new WorldPayPaymentProvider(_loggerMock.Object, _currencyServiceMock.Object, factoryMock.Object);
    }

    private static PaymentProviderConfiguration CreateConfig(
        string? serviceKey = "svc_key",
        string? clientKey = "cli_key",
        string? merchantEntity = "default-entity",
        string? merchantId = "access-checkout-id",
        string? webhookSecret = "wp_hmac_secret",
        string? captureMode = "automatic",
        string? narrativeLine1 = "Merchello Store",
        string? appleMerchantId = "merchant.com.merchello",
        string? appleMerchantDomain = "shop.merchello.test",
        string? applePayMerchantCertPem = null,
        string? applePayMerchantKeyPem = null,
        string? googleMerchantId = "wp_gw_merchant",
        string? googlePayBusinessMerchantId = "BCR2DN_BUSINESS",
        bool isTestMode = true)
    {
        var values = new Dictionary<string, string>();
        if (serviceKey is not null) values["serviceKey"] = serviceKey;
        if (clientKey is not null) values["clientKey"] = clientKey;
        if (merchantEntity is not null) values["merchantEntity"] = merchantEntity;
        if (merchantId is not null) values["merchantId"] = merchantId;
        if (webhookSecret is not null) values["webhookSecret"] = webhookSecret;
        if (captureMode is not null) values["captureMode"] = captureMode;
        if (narrativeLine1 is not null) values["narrativeLine1"] = narrativeLine1;
        if (appleMerchantId is not null) values["appleMerchantId"] = appleMerchantId;
        if (appleMerchantDomain is not null) values["appleMerchantDomain"] = appleMerchantDomain;
        if (applePayMerchantCertPem is not null) values["applePayMerchantCertPem"] = applePayMerchantCertPem;
        if (applePayMerchantKeyPem is not null) values["applePayMerchantKeyPem"] = applePayMerchantKeyPem;
        if (googleMerchantId is not null) values["googleMerchantId"] = googleMerchantId;
        if (googlePayBusinessMerchantId is not null) values["googlePayBusinessMerchantId"] = googlePayBusinessMerchantId;
        return new PaymentProviderConfiguration(values, isTestMode);
    }

    private static string SignEventSignature(string secret, string payload, string keyId = "1")
    {
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(payload));
        return $"{keyId}/SHA256/{Convert.ToHexString(mac).ToLowerInvariant()}";
    }

    [Fact]
    public async Task ProcessPaymentAsync_SendsSessionHrefSettlementAutoAndAcceptsSentForSettlement()
    {
        List<string> paths = [];
        List<string> bodies = [];
        List<HttpRequestMessage> requests = [];

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            paths.Add(req.RequestUri!.AbsolutePath);
            requests.Add(req);
            bodies.Add(req.Content is not null ? await req.Content.ReadAsStringAsync() : string.Empty);

            if (req.RequestUri.AbsolutePath.Contains("3ds/authentication", StringComparison.Ordinal))
            {
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                    {
                      "outcome": "authenticated",
                      "authentication": {
                        "version": "2.2.0",
                        "eci": "05",
                        "value": "cavv_123",
                        "transactionId": "3ds_tx_1"
                      }
                    }
                    """);
            }

            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.Created, """
                {
                  "outcome": "sentForSettlement",
                  "_links": {
                    "payments:refund": { "href": "https://try.access.worldpay.com/payments/settlements/refunds/full/linkDataToken123" }
                  }
                }
                """);
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig(
            captureMode: "automatic",
            narrativeLine1: "Very Long Store Narrative Descriptor Exceeding 25 Chars"));

        var invoiceId = Guid.NewGuid();
        var result = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "worldpay",
            PaymentMethodToken = "https://try.access.worldpay.com/sessions/abc123",
            Amount = 49.99m,
            CurrencyCode = "GBP",
            IdempotencyKey = "idem-wp-1"
        });

        result.Success.ShouldBeTrue();
        result.Status.ShouldBe(PaymentResultStatus.Completed);
        result.TransactionId.ShouldBe("linkDataToken123");
        result.Amount.ShouldBe(49.99m);

        paths.Count.ShouldBe(2);
        paths[0].ShouldBe("/verifications/customers/3ds/authentication");
        paths[1].ShouldBe("/payments/authorizations");

        // Verify WP-Api-Version is NOT 2025-01-01 (Account Payouts)
        requests[1].Headers.GetValues("WP-Api-Version").Single().ShouldBe("2024-06-01");
        requests[1].Headers.GetValues("Idempotency-Key").Single().ShouldBe("idem-wp-1");
        requests[1].Headers.GetValues("WP-CorrelationId").Single().ShouldBe(invoiceId.ToString());

        // Verify sessionHref (NOT sessionState) in BOTH 3DS and Authorization requests
        using var threeDsDoc = JsonDocument.Parse(bodies[0]);
        var threeDsInstrument = threeDsDoc.RootElement.GetProperty("instruction").GetProperty("paymentInstrument");
        threeDsInstrument.GetProperty("sessionHref").GetString().ShouldBe("https://try.access.worldpay.com/sessions/abc123");
        threeDsInstrument.TryGetProperty("sessionState", out _).ShouldBeFalse();

        using var authDoc = JsonDocument.Parse(bodies[1]);
        var instruction = authDoc.RootElement.GetProperty("instruction");
        var authInstrument = instruction.GetProperty("paymentInstrument");
        authInstrument.GetProperty("sessionHref").GetString().ShouldBe("https://try.access.worldpay.com/sessions/abc123");
        authInstrument.TryGetProperty("sessionState", out _).ShouldBeFalse();
        instruction.GetProperty("settlement").GetProperty("auto").GetBoolean().ShouldBeTrue();
        instruction.GetProperty("narrative").GetProperty("line1").GetString()!.Length.ShouldBeLessThanOrEqualTo(25);
    }

    [Fact]
    public async Task ProcessPaymentAsync_ManualCaptureMode_SendsSettlementAutoFalseAndReturnsAuthorized()
    {
        string? authBody = null;
        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("3ds/authentication", StringComparison.Ordinal))
            {
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """{"outcome":"authenticationUnavailable"}""");
            }

            authBody = await req.Content!.ReadAsStringAsync();
            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.Created, """
                {
                  "outcome": "authorized",
                  "_links": {
                    "payments:settle": { "href": "https://try.access.worldpay.com/payments/settlements/full/authLink456" }
                  }
                }
                """);
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig(captureMode: "manual"));

        var result = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            ProviderAlias = "worldpay",
            PaymentMethodToken = "https://try.access.worldpay.com/sessions/manual1",
            Amount = 100.00m,
            CurrencyCode = "GBP"
        });

        result.Success.ShouldBeTrue();
        result.Status.ShouldBe(PaymentResultStatus.Authorized);
        result.TransactionId.ShouldBe("authLink456");

        authBody.ShouldNotBeNull();
        using var doc = JsonDocument.Parse(authBody);
        doc.RootElement.GetProperty("instruction").GetProperty("settlement").GetProperty("auto").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task ProcessPaymentAsync_IgnoresUntrustedClientThreeDsMetadataAndAlwaysCallsServer3ds()
    {
        var called3dsAuth = false;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("3ds/authentication", StringComparison.Ordinal))
            {
                called3dsAuth = true;
                return Task.FromResult(StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                    { "outcome": "authenticationFailed" }
                    """));
            }

            throw new InvalidOperationException("Authorization should not be called after failed 3DS.");
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        // Malicious client injects forged threeDSAuthentication JSON trying to bypass 3DS
        var result = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            ProviderAlias = "worldpay",
            PaymentMethodToken = "https://try.access.worldpay.com/sessions/forged",
            Amount = 50m,
            CurrencyCode = "GBP",
            Metadata = new Dictionary<string, string>
            {
                ["threeDSAuthentication"] = """{"version":"2.2.0","eci":"05","value":"FORGED_CAVV","transactionId":"forged"}"""
            }
        });

        called3dsAuth.ShouldBeTrue();
        result.Success.ShouldBeFalse();
        result.ErrorCode.ShouldBe("3ds_authentication_failed");
    }

    [Fact]
    public async Task ProcessPaymentAsync_3dsChallengeVerification_IncludesMerchantEntity()
    {
        string? verifyBody = null;
        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("3ds/verification", StringComparison.Ordinal))
            {
                verifyBody = await req.Content!.ReadAsStringAsync();
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """
                    {
                      "outcome": "authenticated",
                      "authentication": { "version": "2.2.0", "eci": "05", "value": "real_cavv", "transactionId": "tx_9" }
                    }
                    """);
            }

            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.Created, """
                {
                  "outcome": "sentForSettlement",
                  "_links": { "payments:events": { "href": "/payments/events/tx_after_3ds" } }
                }
                """);
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig(merchantEntity: "my-merchant-entity"));

        var result = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            ProviderAlias = "worldpay",
            PaymentMethodToken = "https://try.access.worldpay.com/sessions/chal1",
            Amount = 25m,
            CurrencyCode = "GBP",
            Metadata = new Dictionary<string, string>
            {
                ["threeDSChallengeReference"] = "chal-ref-789"
            }
        });

        result.Success.ShouldBeTrue();
        verifyBody.ShouldNotBeNull();
        using var verifyDoc = JsonDocument.Parse(verifyBody);
        verifyDoc.RootElement.GetProperty("merchant").GetProperty("entity").GetString().ShouldBe("my-merchant-entity");
        verifyDoc.RootElement.GetProperty("challenge").GetProperty("reference").GetString().ShouldBe("chal-ref-789");
    }

    [Fact]
    public async Task CapturePaymentAsync_UsesFullAndPartialSettlementEndpointsCorrectly()
    {
        List<string> paths = [];
        List<string?> bodies = [];

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            paths.Add(req.RequestUri!.AbsolutePath);
            bodies.Add(req.Content is not null ? await req.Content.ReadAsStringAsync() : null);
            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.Accepted, """{"commandId":"cmd_settle_1"}""");
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        // 1. Full capture: POST payments/settlements/full/{linkData} with NO body
        var fullResult = await provider.CapturePaymentAsync("linkDataFull", amount: null);
        fullResult.Success.ShouldBeTrue();
        paths[0].ShouldBe("/payments/settlements/full/linkDataFull");
        bodies[0].ShouldBeNull();

        // 2. Partial capture: POST payments/settlements/partials/{linkData} with { value, reference, sequence }
        var partialResult = await provider.CapturePaymentAsync("linkDataPartial", 35.50m, "GBP");
        partialResult.Success.ShouldBeTrue();
        partialResult.AmountCaptured.ShouldBe(35.50m);
        paths[1].ShouldBe("/payments/settlements/partials/linkDataPartial");
        bodies[1].ShouldNotBeNull();
        using var doc = JsonDocument.Parse(bodies[1]!);
        doc.RootElement.GetProperty("value").GetProperty("currency").GetString().ShouldBe("GBP");
        doc.RootElement.GetProperty("value").GetProperty("amount").GetInt64().ShouldBe(3550);
        doc.RootElement.GetProperty("reference").GetString().ShouldNotBeNullOrWhiteSpace();
        doc.RootElement.GetProperty("sequence").GetProperty("number").GetInt32().ShouldBe(1);
        doc.RootElement.GetProperty("sequence").GetProperty("total").GetInt32().ShouldBe(1);
    }

    [Fact]
    public async Task VoidPaymentAsync_CallsAuthorizationsCancellationsEndpoint()
    {
        string? capturedPath = null;
        string? capturedBody = null;

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            capturedPath = req.RequestUri!.AbsolutePath;
            capturedBody = req.Content is not null ? await req.Content.ReadAsStringAsync() : null;
            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.Accepted, """{"commandId":"cmd_void_99"}""");
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.VoidPaymentAsync("authLinkToVoid");

        result.Success.ShouldBeTrue();
        result.TransactionId.ShouldBe("cmd_void_99");
        capturedPath.ShouldBe("/payments/authorizations/cancellations/authLinkToVoid");
        capturedBody.ShouldBeNull();
    }

    [Fact]
    public async Task RefundPaymentAsync_CallsFullAndPartialSettlementRefundEndpointsAndExtractsCommandId()
    {
        List<string> paths = [];
        List<string?> bodies = [];

        var handler = new StubHttpMessageHandler(async (req, _) =>
        {
            paths.Add(req.RequestUri!.AbsolutePath);
            bodies.Add(req.Content is not null ? await req.Content.ReadAsStringAsync() : null);

            if (req.RequestUri.AbsolutePath.Contains("unsettledLink", StringComparison.Ordinal) &&
                req.RequestUri.AbsolutePath.Contains("refunds/full", StringComparison.Ordinal))
            {
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.Conflict, """{"errorName":"actionNotAvailable","message":"Payment not yet settled"}""");
            }

            if (req.RequestUri.AbsolutePath.Contains("cancellations/unsettledLink", StringComparison.Ordinal))
            {
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.Accepted, """{"commandId":"cmd_cancel_fallback_1"}""");
            }

            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.Accepted, """{"commandId":"cmd_refund_real_42"}""");
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        // 1. Full settled refund -> payments/settlements/refunds/full/{linkData}
        var fullRefund = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "settledLink1",
            Amount = null,
            OriginalAmount = 80m,
            CurrencyCode = "GBP"
        });
        fullRefund.Success.ShouldBeTrue();
        fullRefund.RefundTransactionId.ShouldBe("cmd_refund_real_42");
        paths[0].ShouldBe("/payments/settlements/refunds/full/settledLink1");
        bodies[0].ShouldBeNull();

        // 2. Partial refund -> payments/settlements/refunds/partials/{linkData}
        var partialRefund = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "settledLink2",
            Amount = 15.25m,
            OriginalAmount = 80m,
            IsPartialRefund = true,
            CurrencyCode = "GBP"
        });
        partialRefund.Success.ShouldBeTrue();
        partialRefund.RefundTransactionId.ShouldBe("cmd_refund_real_42");
        partialRefund.AmountRefunded.ShouldBe(15.25m);
        paths[1].ShouldBe("/payments/settlements/refunds/partials/settledLink2");
        using (var doc = JsonDocument.Parse(bodies[1]!))
        {
            doc.RootElement.GetProperty("value").GetProperty("amount").GetInt64().ShouldBe(1525);
            doc.RootElement.GetProperty("value").GetProperty("currency").GetString().ShouldBe("GBP");
            doc.RootElement.GetProperty("reference").GetString().ShouldNotBeNullOrWhiteSpace();
        }

        // 3. Full refund on unsettled payment falls back to authorizations/cancellations/{linkData}
        var unsettledRefund = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "unsettledLink",
            Amount = 50m,
            OriginalAmount = 50m,
            IsPartialRefund = false,
            CurrencyCode = "GBP"
        });
        unsettledRefund.Success.ShouldBeTrue();
        unsettledRefund.RefundTransactionId.ShouldBe("cmd_cancel_fallback_1");
        paths[2].ShouldBe("/payments/settlements/refunds/full/unsettledLink");
        paths[3].ShouldBe("/payments/authorizations/cancellations/unsettledLink");
    }

    [Fact]
    public async Task ProcessPaymentAsync_NonJsonHtmlErrorResponse_ReturnsCleanFailureWithoutThrowing()
    {
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("3ds/authentication", StringComparison.Ordinal))
            {
                return Task.FromResult(StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """{"outcome":"authenticationUnavailable"}"""));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
            {
                Content = new StringContent("<html><body>502 Bad Gateway</body></html>", Encoding.UTF8, "text/html")
            });
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            ProviderAlias = "worldpay",
            PaymentMethodToken = "https://try.access.worldpay.com/sessions/html502",
            Amount = 20m,
            CurrencyCode = "GBP"
        });

        result.Success.ShouldBeFalse();
        result.ErrorMessage.ShouldNotBeNullOrWhiteSpace();
        result.ErrorMessage!.ShouldContain("502");
    }

    [Fact]
    public async Task ValidateWebhookAsync_VerifiesEventSignatureWithKeyRotationAndLegacyFallback()
    {
        const string secret = "wp_rotation_secret_key";
        var freshTimestamp = DateTimeOffset.UtcNow.ToString("O");
        var payload = $$"""
            {
              "eventId": "evt-001",
              "eventTimestamp": "{{freshTimestamp}}",
              "eventDetails": {
                "classification": "information",
                "type": "sentForSettlement",
                "transactionReference": "11111111-1111-1111-1111-111111111111",
                "paymentId": "pay-001"
              }
            }
            """;

        var provider = CreateProvider();
        await provider.ConfigureAsync(CreateConfig(webhookSecret: secret));

        var validSig = SignEventSignature(secret, payload, keyId: "2");
        var rotatedHeader = $"1/SHA256/{new string('a', 64)}, {validSig}";

        (await provider.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["Event-Signature"] = rotatedHeader
        })).ShouldBeTrue();

        // Invalid Event-Signature MUST fail even if a valid legacy header is also present
        (await provider.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["Event-Signature"] = $"1/SHA256/{new string('0', 64)}",
            ["X-Worldpay-Webhook-Secret"] = secret
        })).ShouldBeFalse();

        // Legacy fallback works ONLY when Event-Signature is absent
        (await provider.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["X-Worldpay-Webhook-Secret"] = secret
        })).ShouldBeTrue();
    }

    [Theory]
    [InlineData("authorized", WebhookEventType.PaymentCompleted, true)]
    [InlineData("sentForSettlement", WebhookEventType.PaymentCompleted, false)]
    [InlineData("sentForRefund", WebhookEventType.RefundCompleted, false)]
    [InlineData("refunded", WebhookEventType.RefundCompleted, false)]
    [InlineData("cancelled", WebhookEventType.PaymentCancelled, false)]
    [InlineData("sentForCancellation", WebhookEventType.PaymentCancelled, false)]
    [InlineData("refused", WebhookEventType.PaymentFailed, false)]
    [InlineData("chargedBack", WebhookEventType.DisputeOpened, false)]
    [InlineData("refundFailed", WebhookEventType.Unknown, false)]
    public async Task ProcessWebhookAsync_MapsOfficialEventDetailsTypeAccurately(
        string worldPayEventType,
        WebhookEventType expectedEventType,
        bool expectedAuthorizedOnly)
    {
        var invoiceId = Guid.NewGuid();
        var payload = $$"""
            {
              "eventId": "evt-{{worldPayEventType}}",
              "eventTimestamp": "2026-01-01T12:00:00Z",
              "eventDetails": {
                "classification": "information",
                "type": "{{worldPayEventType}}",
                "transactionReference": "{{invoiceId}}",
                "paymentId": "pay_orig_123",
                "commandId": "cmd_act_456",
                "amount": {
                  "value": 4999,
                  "currencyCode": "GBP",
                  "exponent": 2
                }
              }
            }
            """;

        var provider = CreateProvider();
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.ProcessWebhookAsync(payload, new Dictionary<string, string>());

        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(expectedEventType);
        result.IsAuthorizedOnly.ShouldBe(expectedAuthorizedOnly);
        result.InvoiceId.ShouldBe(invoiceId);
        result.Amount.ShouldBe(49.99m);
        result.CurrencyCode.ShouldBe("GBP");

        if (expectedEventType is WebhookEventType.RefundCompleted or WebhookEventType.DisputeOpened)
        {
            result.OriginalTransactionId.ShouldBe("pay_orig_123");
            result.TransactionId.ShouldBe("cmd_act_456");
        }
    }

    [Fact]
    public async Task WebhookSimulator_EmitsEventDetailsTypeAndSignedEventSignatureAndTemplates()
    {
        var provider = CreateProvider();
        await provider.ConfigureAsync(CreateConfig(webhookSecret: "sim_secret_wp"));

        var templates = await provider.GetWebhookEventTemplatesAsync();
        templates.ShouldContain(t => t.EventType == "sentForRefund" && t.MerchelloEventType == WebhookEventType.RefundCompleted);
        templates.ShouldContain(t => t.EventType == "cancelled" && t.MerchelloEventType == WebhookEventType.PaymentCancelled);
        templates.ShouldContain(t => t.EventType == "chargedBack" && t.MerchelloEventType == WebhookEventType.DisputeOpened);
        templates.ShouldContain(t => t.EventType == "refundFailed" && t.MerchelloEventType == WebhookEventType.Unknown);

        var invoiceId = Guid.NewGuid();
        var (payload, headers) = await provider.GenerateTestWebhookPayloadAsync(new TestWebhookParameters
        {
            EventType = "sentForSettlement",
            InvoiceId = invoiceId,
            TransactionId = "pay_sim_1",
            Amount = 64.50m,
            Currency = "GBP"
        });

        headers.ShouldContainKey("Event-Signature");
        headers["Event-Signature"].ShouldStartWith("1/SHA256/");
        (await provider.ValidateWebhookAsync(payload, headers)).ShouldBeTrue();

        var processed = await provider.ProcessWebhookAsync(payload, headers);
        processed.Success.ShouldBeTrue();
        processed.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        processed.IsAuthorizedOnly.ShouldBeFalse();
        processed.InvoiceId.ShouldBe(invoiceId);
        processed.Amount.ShouldBe(64.50m);
    }

    [Fact]
    public async Task ValidateApplePayMerchantAsync_RequiresMtlsCertAndCallsAppleDirectlyWhenConfigured()
    {
        var worldPayCalled = false;
        var worldPayHandler = new StubHttpMessageHandler((_, _) =>
        {
            worldPayCalled = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        // 1. Without PEM cert/key configured: logs diagnostic error and NEVER calls nonexistent wallets/applepay/sessions
        var providerWithoutCert = CreateProvider(worldPayHandler);
        await providerWithoutCert.ConfigureAsync(CreateConfig(
            applePayMerchantCertPem: null,
            applePayMerchantKeyPem: null));

        var missingCertSession = await providerWithoutCert.ValidateApplePayMerchantAsync(
            "https://apple-pay-gateway.apple.com/paymentservices/startSession",
            "My Store");

        missingCertSession.ShouldBeNull();
        worldPayCalled.ShouldBeFalse();

        // 2. With PEM cert/key configured: posts directly to Apple validation URL with client certificate
        using var rsa = RSA.Create(2048);
        var certReq = new CertificateRequest("CN=merchant.com.merchello", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var selfSigned = certReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        var certPem = selfSigned.ExportCertificatePem();
        var keyPem = rsa.ExportPkcs8PrivateKeyPem();

        string? postedUrl = null;
        string? postedBody = null;
        var passedCert = false;
        var passedHasPrivateKey = false;

        var mtlsHandler = new StubHttpMessageHandler(async (req, _) =>
        {
            postedUrl = req.RequestUri!.ToString();
            postedBody = await req.Content!.ReadAsStringAsync();
            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.OK, """{"merchantSessionIdentifier":"apple_sess_123"}""");
        });

        var providerWithCert = CreateProvider(worldPayHandler);
        providerWithCert.ApplePayMtlsClientFactory = cert =>
        {
            passedCert = cert is not null;
            passedHasPrivateKey = cert?.HasPrivateKey == true;
            return new HttpClient(mtlsHandler);
        };

        await providerWithCert.ConfigureAsync(CreateConfig(
            applePayMerchantCertPem: certPem,
            applePayMerchantKeyPem: keyPem));

        var session = await providerWithCert.ValidateApplePayMerchantAsync(
            "https://apple-pay-gateway.apple.com/paymentservices/startSession",
            "Merchello Shop");

        session.ShouldNotBeNull();
        passedCert.ShouldBeTrue();
        passedHasPrivateKey.ShouldBeTrue();
        postedUrl.ShouldBe("https://apple-pay-gateway.apple.com/paymentservices/startSession");
        postedBody.ShouldNotBeNull();
        using var doc = JsonDocument.Parse(postedBody);
        doc.RootElement.GetProperty("merchantIdentifier").GetString().ShouldBe("merchant.com.merchello");
        doc.RootElement.GetProperty("displayName").GetString().ShouldBe("Merchello Shop");
        doc.RootElement.GetProperty("initiative").GetString().ShouldBe("web");
        doc.RootElement.GetProperty("initiativeContext").GetString().ShouldBe("shop.merchello.test");
    }

    [Fact]
    public async Task ConfigureAsync_Null_ClearsConfigurationCompletely()
    {
        var provider = CreateProvider();
        await provider.ConfigureAsync(CreateConfig(webhookSecret: "sec"));

        var sessionBefore = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            MethodAlias = "cards",
            Amount = 10m,
            Currency = "GBP",
            ReturnUrl = "https://store.test/return",
            CancelUrl = "https://store.test/cancel"
        });
        sessionBefore.Success.ShouldBeTrue();

        // Reset configuration to null
        await provider.ConfigureAsync(null);

        var sessionAfter = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            MethodAlias = "cards",
            Amount = 10m,
            Currency = "GBP",
            ReturnUrl = "https://store.test/return",
            CancelUrl = "https://store.test/cancel"
        });
        sessionAfter.Success.ShouldBeFalse();

        var webhookAfter = await provider.ValidateWebhookAsync("{}", new Dictionary<string, string>());
        webhookAfter.ShouldBeFalse();
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_RejectsExpressOnlyWalletsAndExpressConfigExposesSeparateGooglePayIds()
    {
        var provider = CreateProvider();
        await provider.ConfigureAsync(CreateConfig(
            googleMerchantId: "wp_gateway_id",
            googlePayBusinessMerchantId: "BCR2DN_CONSOLE_ID",
            isTestMode: false));

        var appleSession = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            MethodAlias = "applepay",
            Amount = 25m,
            Currency = "GBP",
            ReturnUrl = "https://store.test/return",
            CancelUrl = "https://store.test/cancel"
        });
        appleSession.Success.ShouldBeFalse();

        var googleExpressConfig = await provider.GetExpressCheckoutClientConfigAsync("googlepay", 25m, "GBP");
        googleExpressConfig.ShouldNotBeNull();
        googleExpressConfig.SdkConfig["googleMerchantId"].ShouldBe("wp_gateway_id");
        googleExpressConfig.SdkConfig["googlePayBusinessMerchantId"].ShouldBe("BCR2DN_CONSOLE_ID");
        googleExpressConfig.SdkConfig["environment"].ShouldBe("PRODUCTION");
    }

    [Fact]
    public async Task RefundPaymentAsync_MultiplePartialRefunds_ExtractCommandIdAndNeverCollideOnSharedPaymentId()
    {
        var callCount = 0;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            callCount++;
            if (callCount == 1)
            {
                // Response returns shared paymentId plus a unique commandId
                return Task.FromResult(StubHttpMessageHandler.JsonResponse(HttpStatusCode.Accepted, """
                    {
                      "paymentId": "pay_shared_123",
                      "commandId": "cmd_ref_001"
                    }
                    """));
            }

            // Response omits commandId and only echoes shared paymentId -> must generate unique ID, never reuse paymentId
            return Task.FromResult(StubHttpMessageHandler.JsonResponse(HttpStatusCode.Accepted, """
                {
                  "paymentId": "pay_shared_123"
                }
                """));
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var ref1 = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "link_data_token_1",
            Amount = 10.00m,
            CurrencyCode = "GBP"
        });
        var ref2 = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "link_data_token_1",
            Amount = 10.00m,
            CurrencyCode = "GBP"
        });

        ref1.Success.ShouldBeTrue();
        ref2.Success.ShouldBeTrue();
        ref1.RefundTransactionId.ShouldBe("cmd_ref_001");
        ref2.RefundTransactionId.ShouldNotBeNullOrWhiteSpace();
        ref2.RefundTransactionId.ShouldNotBe("pay_shared_123");
        ref2.RefundTransactionId.ShouldNotBe(ref1.RefundTransactionId);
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
