using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.TrueLayer;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Providers;

public class TrueLayerPaymentProviderTests : IDisposable
{
    private readonly Mock<ILogger<TrueLayerPaymentProvider>> _loggerMock = new();
    private readonly Mock<ICurrencyService> _currencyServiceMock = new();
    private readonly ECDsa _signingKey;
    private readonly string _signingPrivateKeyPem;
    private readonly ECDsa _webhookKey;
    private readonly string _webhookKeyId = "tl-webhook-kid-1";
    private readonly string _webhookJwksJson;

    public TrueLayerPaymentProviderTests()
    {
        _currencyServiceMock
            .Setup(c => c.ToMinorUnits(It.IsAny<decimal>(), It.IsAny<string>()))
            .Returns((decimal amount, string _) => (long)Math.Round(amount * 100m, MidpointRounding.AwayFromZero));

        _currencyServiceMock
            .Setup(c => c.FromMinorUnits(It.IsAny<long>(), It.IsAny<string>()))
            .Returns((long minorUnits, string _) => minorUnits / 100m);

        _signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP521);
        _signingPrivateKeyPem = _signingKey.ExportPkcs8PrivateKeyPem();

        _webhookKey = ECDsa.Create(ECCurve.NamedCurves.nistP521);
        _webhookJwksJson = BuildJwksJson((_webhookKeyId, _webhookKey));
    }

    public void Dispose()
    {
        _signingKey.Dispose();
        _webhookKey.Dispose();
        GC.SuppressFinalize(this);
    }

    private TrueLayerPaymentProvider CreateProvider(StubHttpMessageHandler? handler = null)
    {
        if (handler is null)
        {
            return new TrueLayerPaymentProvider(_loggerMock.Object, _currencyServiceMock.Object);
        }

        var httpClient = new HttpClient(handler);
        var factoryMock = new Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient("TrueLayer")).Returns(httpClient);

        return new TrueLayerPaymentProvider(_loggerMock.Object, _currencyServiceMock.Object, factoryMock.Object);
    }

    private PaymentProviderConfiguration CreateConfig(
        string? clientId = "sandbox-merchello-1234",
        string? clientSecret = "tl_secret_test",
        string? signingKeyId = "kid-merchant-1234",
        string? privateKeyPem = null,
        string? merchantAccountId = "11111111-2222-3333-4444-555555555555",
        string? accountHolderName = "Merchello UK Ltd",
        string? returnUri = null,
        string? settlementTrigger = "settled",
        bool isTestMode = true)
    {
        var values = new Dictionary<string, string>();
        if (clientId is not null) values["clientId"] = clientId;
        if (clientSecret is not null) values["clientSecret"] = clientSecret;
        if (signingKeyId is not null) values["signingKeyId"] = signingKeyId;
        values["privateKey"] = privateKeyPem ?? _signingPrivateKeyPem;
        if (merchantAccountId is not null) values["merchantAccountId"] = merchantAccountId;
        if (accountHolderName is not null) values["accountHolderName"] = accountHolderName;
        if (returnUri is not null) values["returnUri"] = returnUri;
        if (settlementTrigger is not null) values["settlementTrigger"] = settlementTrigger;
        return new PaymentProviderConfiguration(values, isTestMode);
    }

    private static string BuildJwksJson(params (string Kid, ECDsa Key)[] keys)
    {
        var entries = keys.Select(item =>
        {
            var parameters = item.Key.ExportParameters(includePrivateParameters: false);
            return new
            {
                kty = "EC",
                crv = "P-521",
                kid = item.Kid,
                use = "sig",
                alg = "ES512",
                x = TrueLayerRequestSigner.Base64UrlEncode(parameters.Q.X!),
                y = TrueLayerRequestSigner.Base64UrlEncode(parameters.Q.Y!)
            };
        });

        return JsonSerializer.Serialize(new { keys = entries });
    }

    private static string SignWebhook(
        ECDsa key,
        string kid,
        string jku,
        string path,
        string body,
        string timestamp,
        string? tlHeadersOverride = null)
    {
        var tlHeaders = tlHeadersOverride ?? "X-TL-Webhook-Timestamp";
        var jose = new Dictionary<string, string>
        {
            ["alg"] = "ES512",
            ["kid"] = kid,
            ["tl_version"] = "2",
            ["jku"] = jku,
            ["tl_headers"] = tlHeaders
        };

        var encodedHeader = TrueLayerRequestSigner.Base64UrlEncode(
            Encoding.UTF8.GetBytes(JsonSerializer.Serialize(jose)));

        var headerPairs = new List<(string Name, string Value)>();
        if (!string.IsNullOrWhiteSpace(tlHeaders))
        {
            foreach (var h in tlHeaders.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (string.Equals(h, "X-TL-Webhook-Timestamp", StringComparison.OrdinalIgnoreCase))
                {
                    headerPairs.Add((h, timestamp));
                }
            }
        }

        var canonical = TrueLayerRequestSigner.BuildCanonicalPayload("POST", path, headerPairs, body);
        var encodedPayload = TrueLayerRequestSigner.Base64UrlEncode(Encoding.UTF8.GetBytes(canonical));
        var signingInput = Encoding.ASCII.GetBytes($"{encodedHeader}.{encodedPayload}");
        var signature = key.SignData(
            signingInput,
            HashAlgorithmName.SHA512,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        return $"{encodedHeader}..{TrueLayerRequestSigner.Base64UrlEncode(signature)}";
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json)
        => new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    [Fact]
    public void Metadata_HasExpectedValues()
    {
        var provider = CreateProvider();

        provider.Metadata.Alias.ShouldBe(Constants.PaymentProviders.Aliases.TrueLayer);
        provider.Metadata.DisplayName.ShouldBe("TrueLayer");
        provider.Metadata.Icon.ShouldBe("icon-bank");
        provider.Metadata.IconHtml.ShouldBe(ProviderBrandLogoCatalog.TrueLayer);
        provider.Metadata.SupportsRefunds.ShouldBeTrue();
        provider.Metadata.SupportsPartialRefunds.ShouldBeTrue();
        provider.Metadata.SupportsAuthAndCapture.ShouldBeFalse();
        provider.Metadata.RequiresWebhook.ShouldBeTrue();
        provider.Metadata.SupportsPaymentLinks.ShouldBeFalse();
        provider.Metadata.SupportsVaultedPayments.ShouldBeFalse();
        provider.Metadata.WebhookPath.ShouldBe("/umbraco/merchello/webhooks/payments/truelayer");
    }

    [Fact]
    public void GetAvailablePaymentMethods_ReturnsPayByBankRedirectMethodWithoutSubscriptions()
    {
        var provider = CreateProvider();

        var methods = provider.GetAvailablePaymentMethods();

        methods.Count.ShouldBe(1);
        var method = methods[0];
        method.Alias.ShouldBe(Constants.PaymentProviders.MethodAliases.TrueLayerPayByBank);
        method.DisplayName.ShouldBe("Pay by Bank");
        method.IntegrationType.ShouldBe(PaymentIntegrationType.Redirect);
        method.ShowInCheckoutByDefault.ShouldBeTrue();
        method.IsExpressCheckout.ShouldBeFalse();
        method.MethodType.ShouldBe(PaymentMethodTypes.BankTransfer);
        method.SupportsSubscriptions.ShouldBeFalse();
        method.IconHtml.ShouldBe(ProviderBrandLogoCatalog.TrueLayer);
        method.CheckoutIconHtml.ShouldBe(ProviderBrandLogoCatalog.PayByBank);
        method.SupportedRegions.ShouldNotBeNull();
        method.SupportedRegions.Select(r => r.Code).ShouldContain("GB");
        method.SupportedRegions.Select(r => r.Code).ShouldContain("IE");
    }

    [Fact]
    public async Task GetConfigurationFieldsAsync_ReturnsExpectedFields()
    {
        var provider = CreateProvider();

        var fields = (await provider.GetConfigurationFieldsAsync()).ToList();

        fields.ShouldContain(f => f.Key == "clientId" && f.IsRequired);
        fields.ShouldContain(f => f.Key == "clientSecret" && f.IsRequired && f.IsSensitive);
        fields.ShouldContain(f => f.Key == "signingKeyId" && f.IsRequired);
        fields.ShouldContain(f => f.Key == "privateKey" && f.IsRequired && f.IsSensitive && f.FieldType == ConfigurationFieldType.Textarea);
        fields.ShouldContain(f => f.Key == "merchantAccountId" && !f.IsRequired);
        fields.ShouldContain(f => f.Key == "accountHolderName" && !f.IsRequired);
        fields.ShouldContain(f => f.Key == "returnUri" && !f.IsRequired);
        fields.ShouldContain(f => f.Key == "settlementTrigger" && f.FieldType == ConfigurationFieldType.Select && f.DefaultValue == "settled");
    }

    [Fact]
    public void RequestSigner_ProducesVerifiableDetachedEs512JwsSignature()
    {
        const string path = "/v3/payments/";
        const string idempotencyKey = "idem-12345";
        const string body = """{"amount_in_minor":4999,"currency":"GBP"}""";

        var signature = TrueLayerRequestSigner.SignRequest(
            _signingPrivateKeyPem,
            "kid-test-1",
            "POST",
            path,
            idempotencyKey,
            body);

        var parts = signature.Split('.');
        parts.Length.ShouldBe(3);
        parts[1].ShouldBeEmpty();

        TrueLayerRequestSigner.TryBase64UrlDecode(parts[0], out var headerBytes).ShouldBeTrue();
        using var headerDoc = JsonDocument.Parse(headerBytes);
        headerDoc.RootElement.GetProperty("alg").GetString().ShouldBe("ES512");
        headerDoc.RootElement.GetProperty("kid").GetString().ShouldBe("kid-test-1");
        headerDoc.RootElement.GetProperty("tl_version").GetString().ShouldBe("2");
        headerDoc.RootElement.GetProperty("tl_headers").GetString().ShouldBe("Idempotency-Key");

        // Verify cryptographic signature against the public half of _signingKey using canonical v2 payload (no trailing slash)
        var expectedCanonical = $"POST /v3/payments\nIdempotency-Key: {idempotencyKey}\n{body}";
        var encodedPayload = TrueLayerRequestSigner.Base64UrlEncode(Encoding.UTF8.GetBytes(expectedCanonical));
        var signingInput = Encoding.ASCII.GetBytes($"{parts[0]}.{encodedPayload}");
        TrueLayerRequestSigner.TryBase64UrlDecode(parts[2], out var sigBytes).ShouldBeTrue();
        sigBytes.Length.ShouldBe(132); // P-521 IEEE P1363 r || s = 66 + 66 bytes

        _signingKey.VerifyData(
            signingInput,
            sigBytes,
            HashAlgorithmName.SHA512,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation).ShouldBeTrue();
    }

    [Fact]
    public void RequestSigner_RejectsNonP521Key()
    {
        using var p256 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pem = p256.ExportPkcs8PrivateKeyPem();

        Should.Throw<InvalidOperationException>(() =>
            TrueLayerRequestSigner.SignRequest(pem, "kid-1", "POST", "/v3/payments", "idem-1", "{}"));
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_CreatesSignedPaymentAndBuildsCleanHostedPageUrl()
    {
        var invoiceId = Guid.NewGuid();
        var tlPaymentId = Guid.NewGuid().ToString();
        var handler = new StubHttpMessageHandler((req, body) =>
        {
            if (req.RequestUri!.AbsoluteUri == "https://auth.truelayer-sandbox.com/connect/token")
            {
                return JsonResponse(HttpStatusCode.OK, """{"access_token":"tl_access_1","expires_in":3600,"token_type":"Bearer"}""");
            }

            if (req.RequestUri.AbsoluteUri == "https://api.truelayer-sandbox.com/v3/payments")
            {
                req.Headers.Authorization.ShouldNotBeNull().Parameter.ShouldBe("tl_access_1");
                req.Headers.Contains("Idempotency-Key").ShouldBeTrue();
                req.Headers.Contains("Tl-Signature").ShouldBeTrue();

                using var doc = JsonDocument.Parse(body!);
                doc.RootElement.GetProperty("amount_in_minor").GetInt64().ShouldBe(4999);
                doc.RootElement.GetProperty("currency").GetString().ShouldBe("GBP");
                var beneficiary = doc.RootElement.GetProperty("payment_method").GetProperty("beneficiary");
                beneficiary.GetProperty("type").GetString().ShouldBe("merchant_account");
                beneficiary.GetProperty("merchant_account_id").GetString().ShouldBe("11111111-2222-3333-4444-555555555555");
                beneficiary.GetProperty("account_holder_name").GetString().ShouldBe("Merchello UK Ltd");
                beneficiary.GetProperty("statement_reference").GetString()!.Length.ShouldBeLessThanOrEqualTo(18);
                doc.RootElement.GetProperty("metadata").GetProperty("invoiceId").GetString().ShouldBe(invoiceId.ToString());

                return JsonResponse(HttpStatusCode.Created, $$"""
                {
                  "id": "{{tlPaymentId}}",
                  "resource_token": "eyJhbGciOiJFUzUxMiJ9.resource.token",
                  "status": "authorization_required"
                }
                """);
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = invoiceId,
            MethodAlias = "pay-by-bank",
            Amount = 49.99m,
            Currency = "GBP",
            ReturnUrl = "https://shop.example.co.uk/checkout/return?invoiceId=dynamic-should-strip",
            CancelUrl = "https://shop.example.co.uk/checkout/cancel",
            CustomerName = "Alex Morgan",
            CustomerEmail = "alex@example.co.uk",
            BillingCountryCode = "GB",
            Metadata = new Dictionary<string, string> { ["invoiceNumber"] = "INV-2026-0042" }
        });

        result.Success.ShouldBeTrue();
        result.IntegrationType.ShouldBe(PaymentIntegrationType.Redirect);
        result.SessionId.ShouldBe(tlPaymentId);
        result.RedirectUrl.ShouldNotBeNullOrWhiteSpace();
        result.RedirectUrl.ShouldStartWith("https://payment.truelayer-sandbox.com/payments#");
        result.RedirectUrl.ShouldContain($"payment_id={tlPaymentId}");
        result.RedirectUrl.ShouldContain("resource_token=eyJhbGciOiJFUzUxMiJ9.resource.token");
        // Verify dynamic query string was stripped so return_uri matches TrueLayer Console exact redirect URI
        result.RedirectUrl.ShouldContain($"return_uri={Uri.EscapeDataString("https://shop.example.co.uk/checkout/return")}");
        result.RedirectUrl.ShouldNotContain("dynamic-should-strip");
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_AutoDiscoversMerchantAccountByCurrencyAndCachesToken()
    {
        var tokenCalls = 0;
        var merchantAccountCalls = 0;
        var handler = new StubHttpMessageHandler((req, body) =>
        {
            if (req.RequestUri!.AbsolutePath == "/connect/token")
            {
                tokenCalls++;
                return JsonResponse(HttpStatusCode.OK, """{"access_token":"cached_token","expires_in":3600}""");
            }

            if (req.RequestUri.AbsolutePath == "/v3/merchant-accounts")
            {
                merchantAccountCalls++;
                return JsonResponse(HttpStatusCode.OK, """
                {
                  "items": [
                    { "id": "ma-gbp-001", "currency": "GBP", "account_holder_name": "Store UK" },
                    { "id": "ma-eur-002", "currency": "EUR", "account_holder_name": "Store EU" }
                  ]
                }
                """);
            }

            if (req.RequestUri.AbsolutePath == "/v3/payments")
            {
                using var doc = JsonDocument.Parse(body!);
                var currency = doc.RootElement.GetProperty("currency").GetString();
                var maId = doc.RootElement.GetProperty("payment_method").GetProperty("beneficiary").GetProperty("merchant_account_id").GetString();
                if (currency == "EUR")
                {
                    maId.ShouldBe("ma-eur-002");
                }
                else
                {
                    maId.ShouldBe("ma-gbp-001");
                }

                return JsonResponse(HttpStatusCode.Created, """{"id":"pay-auto-1","resource_token":"tok-1","status":"authorization_required"}""");
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig(merchantAccountId: null));

        var gbp = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            Amount = 20m,
            Currency = "GBP",
            CustomerEmail = "buyer@example.co.uk",
            ReturnUrl = "https://shop.example.co.uk/checkout/return",
            CancelUrl = "https://shop.example.co.uk/checkout/cancel"
        });
        var eur = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            Amount = 30m,
            Currency = "EUR",
            CustomerEmail = "buyer@example.co.uk",
            ReturnUrl = "https://shop.example.co.uk/checkout/return",
            CancelUrl = "https://shop.example.co.uk/checkout/cancel"
        });

        gbp.Success.ShouldBeTrue();
        eur.Success.ShouldBeTrue();
        tokenCalls.ShouldBe(1);
        merchantAccountCalls.ShouldBe(1);
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_UnsupportedCurrency_FailsBeforeApiCall()
    {
        var handler = new StubHttpMessageHandler((_, _) => throw new InvalidOperationException("Should not call API"));
        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            Amount = 25m,
            Currency = "USD",
            ReturnUrl = "https://shop.example.com/checkout/return",
            CancelUrl = "https://shop.example.com/checkout/cancel"
        });

        result.Success.ShouldBeFalse();
        result.ErrorCode.ShouldBe("unsupported_currency");
    }

    [Theory]
    [InlineData("settled", "settled", PaymentResultStatus.Completed, true)]
    [InlineData("executed", "settled", PaymentResultStatus.Pending, true)]
    [InlineData("executed", "executed", PaymentResultStatus.Completed, true)]
    [InlineData("authorized", "settled", PaymentResultStatus.Pending, true)]
    [InlineData("authorizing", "settled", PaymentResultStatus.Pending, true)]
    [InlineData("failed", "settled", PaymentResultStatus.Failed, false)]
    public async Task ProcessPaymentAsync_MapsLifecycleStatusesAccordingToSettlementTrigger(
        string tlStatus,
        string settlementTrigger,
        PaymentResultStatus expectedStatus,
        bool expectedSuccess)
    {
        var invoiceId = Guid.NewGuid();
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/connect/token")
            {
                return JsonResponse(HttpStatusCode.OK, """{"access_token":"tok","expires_in":3600}""");
            }

            if (req.RequestUri.AbsolutePath == "/v3/payments/tl-pay-1")
            {
                return JsonResponse(HttpStatusCode.OK, $$"""
                {
                  "id": "tl-pay-1",
                  "amount_in_minor": 7500,
                  "currency": "GBP",
                  "status": "{{tlStatus}}",
                  "failure_reason": "{{(tlStatus == "failed" ? "canceled" : "")}}",
                  "metadata": { "invoiceId": "{{invoiceId}}" }
                }
                """);
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig(settlementTrigger: settlementTrigger));

        var result = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = invoiceId,
            ProviderAlias = "truelayer",
            SessionId = "tl-pay-1",
            Amount = 75.00m,
            CurrencyCode = "GBP"
        });

        result.Success.ShouldBe(expectedSuccess);
        result.Status.ShouldBe(expectedStatus);
        if (expectedSuccess)
        {
            result.TransactionId.ShouldBe("tl-pay-1");
            result.Amount.ShouldBe(75.00m);
        }
    }

    [Theory]
    [InlineData("settled", true)]
    [InlineData("authorizing", true)]
    [InlineData("failed", false)]
    public async Task ProcessPaymentAsync_RejectsMismatchedInvoiceCurrencyOrAmount(string status, bool isMoneyTaken)
    {
        var realInvoiceId = Guid.NewGuid();
        var otherInvoiceId = Guid.NewGuid();
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/connect/token")
            {
                return JsonResponse(HttpStatusCode.OK, """{"access_token":"tok","expires_in":3600}""");
            }

            return JsonResponse(HttpStatusCode.OK, $$"""
            {
              "id": "tl-pay-tamper",
              "amount_in_minor": 5000,
              "currency": "GBP",
              "status": "{{status}}",
              "metadata": { "invoiceId": "{{realInvoiceId}}" }
            }
            """);
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var wrongInvoice = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = otherInvoiceId,
            ProviderAlias = "truelayer",
            SessionId = "tl-pay-tamper",
            Amount = 50m,
            CurrencyCode = "GBP"
        });
        wrongInvoice.Success.ShouldBeFalse();
        wrongInvoice.ErrorCode.ShouldBe("invoice_mismatch");

        var wrongCurrency = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = realInvoiceId,
            ProviderAlias = "truelayer",
            SessionId = "tl-pay-tamper",
            Amount = 50m,
            CurrencyCode = "EUR"
        });
        wrongCurrency.Success.ShouldBeFalse();
        wrongCurrency.ErrorCode.ShouldBe("currency_mismatch");
        wrongCurrency.IsTransientFailure.ShouldBe(isMoneyTaken);

        var wrongAmount = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = realInvoiceId,
            ProviderAlias = "truelayer",
            SessionId = "tl-pay-tamper",
            Amount = 99m,
            CurrencyCode = "GBP"
        });
        wrongAmount.Success.ShouldBeFalse();
        wrongAmount.ErrorCode.ShouldBe("amount_mismatch");
        wrongAmount.IsTransientFailure.ShouldBe(isMoneyTaken);
    }

    [Fact]
    public async Task RefundPaymentAsync_SignsRequestAndSupportsPartialAndFullRefunds()
    {
        string? capturedPartialBody = null;
        string? capturedFullBody = null;

        var handler = new StubHttpMessageHandler((req, body) =>
        {
            if (req.RequestUri!.AbsolutePath == "/connect/token")
            {
                return JsonResponse(HttpStatusCode.OK, """{"access_token":"tok","expires_in":3600}""");
            }

            if (req.Method == HttpMethod.Get && req.RequestUri.AbsolutePath == "/v3/payments/tl-pay-ref")
            {
                return JsonResponse(HttpStatusCode.OK, """{"id":"tl-pay-ref","amount_in_minor":10000,"currency":"GBP","status":"settled"}""");
            }

            if (req.Method == HttpMethod.Post && req.RequestUri.AbsolutePath == "/v3/payments/tl-pay-ref/refunds")
            {
                req.Headers.Contains("Tl-Signature").ShouldBeTrue();
                req.Headers.Contains("Idempotency-Key").ShouldBeTrue();

                if (capturedPartialBody is null)
                {
                    capturedPartialBody = body;
                    return JsonResponse(HttpStatusCode.Accepted, """{"id":"ref-partial-1"}""");
                }

                capturedFullBody = body;
                return JsonResponse(HttpStatusCode.Accepted, """{"id":"ref-full-2"}""");
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var partial = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "tl-pay-ref",
            Amount = 25.50m,
            CurrencyCode = "GBP",
            Reason = "Customer return #1234567890"
        });

        partial.Success.ShouldBeTrue();
        partial.RefundTransactionId.ShouldBe("ref-partial-1");
        partial.AmountRefunded.ShouldBe(25.50m);
        capturedPartialBody.ShouldNotBeNull();
        using (var doc = JsonDocument.Parse(capturedPartialBody!))
        {
            doc.RootElement.GetProperty("amount_in_minor").GetInt64().ShouldBe(2550);
            doc.RootElement.GetProperty("reference").GetString()!.Length.ShouldBeLessThanOrEqualTo(18);
        }

        var full = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "tl-pay-ref",
            Amount = null,
            Reason = "Full refund"
        });

        full.Success.ShouldBeTrue();
        full.RefundTransactionId.ShouldBe("ref-full-2");
        full.AmountRefunded.ShouldBe(100.00m);
        capturedFullBody.ShouldNotBeNull();
        using (var doc = JsonDocument.Parse(capturedFullBody!))
        {
            doc.RootElement.TryGetProperty("amount_in_minor", out _).ShouldBeFalse();
        }
    }

    [Fact]
    public async Task ValidateAndProcessWebhookAsync_VerifiesJwksEs512SignatureAndHydratesPaymentAmount()
    {
        var invoiceId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var timestamp = now.ToString("O");
        const string webhookPath = "/umbraco/merchello/webhooks/payments/truelayer/uk-store";

        var payload = $$"""
        {
          "type": "payment_settled",
          "event_version": 1,
          "event_id": "evt-tl-1",
          "payment_id": "tl-pay-webhook-1",
          "settled_at": "{{timestamp}}",
          "metadata": { "invoiceId": "{{invoiceId}}" }
        }
        """;

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsoluteUri == TrueLayerWebhookVerifier.SandboxJwksUrl)
            {
                return JsonResponse(HttpStatusCode.OK, _webhookJwksJson);
            }

            if (req.RequestUri.AbsolutePath == "/connect/token")
            {
                return JsonResponse(HttpStatusCode.OK, """{"access_token":"tok","expires_in":3600}""");
            }

            if (req.RequestUri.AbsolutePath == "/v3/payments/tl-pay-webhook-1")
            {
                return JsonResponse(HttpStatusCode.OK, $$"""
                {
                  "id": "tl-pay-webhook-1",
                  "amount_in_minor": 8450,
                  "currency": "GBP",
                  "status": "settled",
                  "metadata": { "invoiceId": "{{invoiceId}}" }
                }
                """);
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var provider = CreateProvider(handler);
        provider.UtcNowProvider = () => now;
        await provider.ConfigureAsync(CreateConfig(isTestMode: true));

        var signature = SignWebhook(
            _webhookKey,
            _webhookKeyId,
            TrueLayerWebhookVerifier.SandboxJwksUrl,
            webhookPath,
            payload,
            timestamp);

        var headers = new Dictionary<string, string>
        {
            ["Tl-Signature"] = signature,
            ["X-TL-Webhook-Timestamp"] = timestamp,
            ["X-Merchello-Internal-Request-Path"] = webhookPath
        };

        (await provider.ValidateWebhookAsync(payload, headers)).ShouldBeTrue();

        var processed = await provider.ProcessWebhookAsync(payload, headers);
        processed.Success.ShouldBeTrue();
        processed.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        processed.TransactionId.ShouldBe("tl-pay-webhook-1");
        processed.InvoiceId.ShouldBe(invoiceId);
        processed.Amount.ShouldBe(84.50m);
        processed.CurrencyCode.ShouldBe("GBP");
        processed.EventId.ShouldBe("evt-tl-1");
    }

    [Fact]
    public async Task ValidateWebhookAsync_BlocksUntrustedJkuCrossEnvironmentSpoofingAndStaleTimestamps()
    {
        var now = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        const string webhookPath = "/umbraco/merchello/webhooks/payments/truelayer";
        const string payload = """{"type":"payment_settled","event_id":"evt-1","payment_id":"pay-1"}""";

        var jwksFetched = false;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            jwksFetched = true;
            return JsonResponse(HttpStatusCode.OK, _webhookJwksJson);
        });

        var liveProvider = CreateProvider(handler);
        liveProvider.UtcNowProvider = () => now;
        await liveProvider.ConfigureAsync(CreateConfig(clientId: "live-merchello-1234", isTestMode: false));

        // 1. SSRF attacker jku must be rejected BEFORE any HTTP request
        var ssrfSig = SignWebhook(_webhookKey, _webhookKeyId, "https://attacker.example/jwks", webhookPath, payload, now.ToString("O"));
        (await liveProvider.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["Tl-Signature"] = ssrfSig,
            ["X-TL-Webhook-Timestamp"] = now.ToString("O"),
            ["X-Merchello-Internal-Request-Path"] = webhookPath
        })).ShouldBeFalse();
        jwksFetched.ShouldBeFalse();

        // 2. Sandbox jku sent to a Live-mode provider must be rejected BEFORE any HTTP request
        var sandboxJkuSig = SignWebhook(_webhookKey, _webhookKeyId, TrueLayerWebhookVerifier.SandboxJwksUrl, webhookPath, payload, now.ToString("O"));
        (await liveProvider.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["Tl-Signature"] = sandboxJkuSig,
            ["X-TL-Webhook-Timestamp"] = now.ToString("O"),
            ["X-Merchello-Internal-Request-Path"] = webhookPath
        })).ShouldBeFalse();
        jwksFetched.ShouldBeFalse();

        // 3. A timestamp older than TrueLayer's 72-hour retry window must be rejected BEFORE any HTTP request
        var staleTimestamp = now.AddHours(-73).ToString("O");
        var staleSig = SignWebhook(_webhookKey, _webhookKeyId, TrueLayerWebhookVerifier.ProductionJwksUrl, webhookPath, payload, staleTimestamp);
        (await liveProvider.ValidateWebhookAsync(payload, new Dictionary<string, string>
        {
            ["Tl-Signature"] = staleSig,
            ["X-TL-Webhook-Timestamp"] = staleTimestamp,
            ["X-Merchello-Internal-Request-Path"] = webhookPath
        })).ShouldBeFalse();
        jwksFetched.ShouldBeFalse();

        // 4. A retry delivered inside the window with its original timestamp must still be accepted
        var retryTimestamp = now.AddHours(-20).ToString("O");
        var retrySig = SignWebhook(_webhookKey, _webhookKeyId, TrueLayerWebhookVerifier.ProductionJwksUrl, webhookPath, payload, retryTimestamp);
        var retryHeaders = new Dictionary<string, string>
        {
            ["Tl-Signature"] = retrySig,
            ["X-TL-Webhook-Timestamp"] = retryTimestamp,
            ["X-Merchello-Internal-Request-Path"] = webhookPath
        };
        (await liveProvider.ValidateWebhookAsync(payload, retryHeaders)).ShouldBeTrue();

        // 5. Dropping a signed timestamp must not bypass the replay check
        retryHeaders.Remove("X-TL-Webhook-Timestamp");
        (await liveProvider.ValidateWebhookAsync(payload, retryHeaders)).ShouldBeFalse();
    }

    [Theory]
    [InlineData("/tl-webhook", null, true)]
    [InlineData("/tl-webhook/", null, true)]
    [InlineData("/another-webhook", null, false)]
    [InlineData("/tl-webhook", "2021-11-29T11:42:56Z", false)]
    public async Task ValidateWebhookAsync_VerifiesTrueLayersPublishedSignatureVector(
        string path,
        string? tamperedTimestamp,
        bool expected)
    {
        // Published test vector from https://github.com/TrueLayer/truelayer-signing (test-resources)
        const string signature =
            "eyJhbGciOiJFUzUxMiIsImtpZCI6IjQ1ZmM3NWNmLTU2NDktNDEzNC04NGIzLTE5MmMyYzc4ZTk5MCIsInRsX3ZlcnNpb24iOiIyIiwidGxfaGVhZGVycyI6IlgtVGwtV2ViaG9vay1UaW1lc3RhbXAsQ29udGVudC1UeXBlIiwiamt1IjoiaHR0cHM6Ly93ZWJob29rcy50cnVlbGF5ZXIuY29tLy53ZWxsLWtub3duL2p3a3MifQ..AB9S1dzZTmw0tofUjJNGO7Kt_jZsahPyIrBTdhfxBWOI3KoLALkMy6ka1MjpZQx06_hQUJnanu9K_LS6V9lNaNGiAX5Cos5RWQfbeBCZWqAvIpXO3FvIzyJKRaTYK8FBG4lfJYPi76_pIkCLGKWeq8__7ElpMVRcLTM5IBKWL8isVZn_";
        const string jwks =
            """
            {"keys":[
              {"kty":"RSA","alg":"RS512","kid":"db2e0bb4-e33d-4fc6-a8c5-645e70331127","n":"piC9","e":"AQAB"},
              {"kty":"EC","alg":"ES512","kid":"45fc75cf-5649-4134-84b3-192c2c78e990","crv":"P-521",
               "x":"oLuW4nFqoUuR8d7FVsUoI62libYdQlWGtLStnqdudLY92bQ0ra5eZAbkunrGTR9-w9mr4o2Etyb6pC7YB2-23WM",
               "y":"AX1cjkGMiltikPrkX49qwuJDdcETaTsj-kyFP8jsF9W5XAB3Z4tBiQtc72DQnJYeKyAV_T6qZTtFKFr-Tp4iu-j7"}
            ]}
            """;
        const string body = """{"event_type":"example","event_id":"18b2842b-a57b-4887-a0a6-d3c7c36f1020"}""";

        var provider = CreateProvider(new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.OK, jwks)));
        provider.UtcNowProvider = () => new DateTimeOffset(2021, 11, 29, 11, 43, 0, TimeSpan.Zero);
        await provider.ConfigureAsync(CreateConfig(clientId: "live-merchello-1234", isTestMode: false));

        var valid = await provider.ValidateWebhookAsync(body, new Dictionary<string, string>
        {
            ["tl-signature"] = signature,
            ["x-tl-webhook-timestamp"] = tamperedTimestamp ?? "2021-11-29T11:42:55Z",
            ["content-type"] = "application/json",
            ["X-Merchello-Internal-Request-Path"] = path
        });

        valid.ShouldBe(expected);
    }

    [Fact]
    public async Task ValidateWebhookAsync_MalformedSignatureBytes_ReturnsFalse()
    {
        const string webhookPath = "/umbraco/merchello/webhooks/payments/truelayer";
        const string payload = """{"type":"payment_settled","event_id":"evt-1","payment_id":"pay-1"}""";
        var provider = CreateProvider(new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.OK, _webhookJwksJson)));
        await provider.ConfigureAsync(CreateConfig(isTestMode: true));

        var signature = SignWebhook(
            _webhookKey, _webhookKeyId, TrueLayerWebhookVerifier.SandboxJwksUrl, webhookPath, payload, string.Empty, tlHeadersOverride: string.Empty);
        var headers = new Dictionary<string, string>
        {
            ["Tl-Signature"] = signature,
            ["X-Merchello-Internal-Request-Path"] = webhookPath
        };
        (await provider.ValidateWebhookAsync(payload, headers)).ShouldBeTrue();

        headers["Tl-Signature"] = signature[..^8];
        (await provider.ValidateWebhookAsync(payload, headers)).ShouldBeFalse();
    }

    [Fact]
    public void RequestSigner_PublicKeyPem_ExplainsThatThePrivateKeyIsNeeded()
    {
        var exception = Should.Throw<InvalidOperationException>(() => TrueLayerRequestSigner.SignRequest(
            _signingKey.ExportSubjectPublicKeyInfoPem(), "kid-1", "POST", "/v3/payments", "key-1", "{}"));

        exception.Message.ShouldContain("private key");
    }

    [Theory]
    [InlineData("GBP", "FR", "GB")]
    [InlineData("EUR", "FR", "FR")]
    [InlineData("EUR", "GB", null)]
    [InlineData("EUR", "US", null)]
    [InlineData("PLN", "DE", "PL")]
    [InlineData("NOK", null, "NO")]
    public async Task CreatePaymentSessionAsync_FiltersBanksByTheCurrencyTheyCanPay(
        string currency,
        string? billingCountry,
        string? expectedBankCountry)
    {
        var body = await CapturePaymentBodyAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            Amount = 10m,
            Currency = currency,
            CustomerEmail = "buyer@example.com",
            BillingCountryCode = billingCountry,
            ReturnUrl = "https://shop.example.com/checkout/return",
            CancelUrl = "https://shop.example.com/checkout/cancel"
        });

        var selection = body.GetProperty("payment_method").GetProperty("provider_selection");
        if (expectedBankCountry is null)
        {
            selection.TryGetProperty("filter", out _).ShouldBeFalse();
            return;
        }

        selection.GetProperty("filter").GetProperty("countries")[0].GetString().ShouldBe(expectedBankCountry);
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_OnlySendsCustomerDetailsTrueLayerAccepts()
    {
        static PaymentRequest CreateRequest(string phone, string? postalCode) => new()
        {
            InvoiceId = Guid.NewGuid(),
            Amount = 10m,
            Currency = "GBP",
            CustomerEmail = "buyer@example.com",
            CustomerName = "Sam (Office) Buyer",
            BillingPhone = phone,
            BillingPostalCode = postalCode,
            BillingAddressOne = new string('a', 80),
            BillingTownCity = "Dublin",
            BillingCountryCode = "IE",
            ReturnUrl = "https://shop.example.com/checkout/return",
            CancelUrl = "https://shop.example.com/checkout/cancel"
        };

        // No postcode: TrueLayer rejects partial addresses. National phone format: not E.164.
        var user = (await CapturePaymentBodyAsync(CreateRequest("020 7946 0000", null))).GetProperty("user");
        user.GetProperty("name").GetString().ShouldBe("Sam Office Buyer");
        user.TryGetProperty("address", out _).ShouldBeFalse();
        user.TryGetProperty("phone", out _).ShouldBeFalse();

        user = (await CapturePaymentBodyAsync(CreateRequest("+44 20 7946 0000", "D02 X285"))).GetProperty("user");
        user.GetProperty("address").GetProperty("address_line1").GetString()!.Length.ShouldBe(50);
        user.GetProperty("address").GetProperty("zip").GetString().ShouldBe("D02 X285");
        user.GetProperty("phone").GetString().ShouldBe("+442079460000");
    }

    private async Task<JsonElement> CapturePaymentBodyAsync(PaymentRequest request)
    {
        string? captured = null;
        var provider = CreateProvider(new StubHttpMessageHandler((req, body) =>
        {
            if (req.RequestUri!.AbsolutePath == "/connect/token")
            {
                return JsonResponse(HttpStatusCode.OK, """{"access_token":"tok","expires_in":3600}""");
            }

            captured = body;
            return JsonResponse(HttpStatusCode.Created, """{"id":"tl-pay-1","resource_token":"rt"}""");
        }));
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.CreatePaymentSessionAsync(request);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        return JsonDocument.Parse(captured!).RootElement;
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.NotFound, false)]
    public async Task ProcessPaymentAsync_ApiErrors_DistinguishUnknownOutcomesFromMissingPayments(
        HttpStatusCode statusCode,
        bool isTransient)
    {
        var provider = CreateProvider(new StubHttpMessageHandler((req, _) =>
            req.RequestUri!.AbsolutePath == "/connect/token"
                ? JsonResponse(HttpStatusCode.OK, """{"access_token":"tok","expires_in":3600}""")
                : JsonResponse(statusCode, "{}")));
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            ProviderAlias = "truelayer",
            SessionId = "tl-pay-1"
        });

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBe(isTransient);
        if (!isTransient)
        {
            result.ErrorCode.ShouldBe("payment_not_found");
        }
    }

    [Fact]
    public async Task RefundPaymentAsync_FullRefundWithUnknownPaymentAmount_FailsWithoutRefunding()
    {
        var isRefundSent = false;
        var provider = CreateProvider(new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/connect/token")
            {
                return JsonResponse(HttpStatusCode.OK, """{"access_token":"tok","expires_in":3600}""");
            }

            isRefundSent |= req.Method == HttpMethod.Post;
            return JsonResponse(HttpStatusCode.InternalServerError, "{}");
        }));
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.RefundPaymentAsync(new RefundRequest { PaymentId = Guid.NewGuid(), TransactionId = "tl-pay-1" });

        result.Success.ShouldBeFalse();
        isRefundSent.ShouldBeFalse();
    }

    [Fact]
    public async Task ProcessWebhookAsync_RefundFailed_MapsToRefundFailure()
    {
        var provider = CreateProvider();
        await provider.ConfigureAsync(CreateConfig(isTestMode: true));

        var (payload, headers) = await provider.GenerateTestWebhookPayloadAsync(new TestWebhookParameters
        {
            EventType = "refund_failed",
            TransactionId = "tl-pay-1"
        });
        headers["X-Merchello-Skip-Validation"] = "true";
        var result = await provider.ProcessWebhookAsync(payload, headers);

        result.EventType.ShouldBe(WebhookEventType.RefundFailed);
        result.OriginalTransactionId.ShouldBe("tl-pay-1");
        result.TransactionId.ShouldNotBeNullOrWhiteSpace();
        result.Reason.ShouldBe("insufficient_funds");
    }

    [Fact]
    public async Task ProcessWebhookAsync_RefundExecutedAndPaymentFailed_MapCorrectly()
    {
        var invoiceId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var timestamp = now.ToString("O");
        const string webhookPath = "/umbraco/merchello/webhooks/payments/truelayer";

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.RequestUri!.AbsoluteUri == TrueLayerWebhookVerifier.SandboxJwksUrl)
            {
                return JsonResponse(HttpStatusCode.OK, _webhookJwksJson);
            }

            if (req.RequestUri.AbsolutePath == "/connect/token")
            {
                return JsonResponse(HttpStatusCode.OK, """{"access_token":"tok","expires_in":3600}""");
            }

            if (req.RequestUri.AbsolutePath == "/v3/payments/tl-pay-1/refunds/tl-ref-1")
            {
                return JsonResponse(HttpStatusCode.OK, $$"""
                {
                  "id": "tl-ref-1",
                  "amount_in_minor": 1500,
                  "currency": "GBP",
                  "status": "executed",
                  "metadata": { "invoiceId": "{{invoiceId}}" }
                }
                """);
            }

            if (req.RequestUri.AbsolutePath == "/v3/payments/tl-pay-2")
            {
                return JsonResponse(HttpStatusCode.OK, $$"""
                { "id": "tl-pay-2", "status": "failed", "metadata": { "invoiceId": "{{invoiceId}}" } }
                """);
            }

            return JsonResponse(HttpStatusCode.NotFound, "{}");
        });

        var provider = CreateProvider(handler);
        provider.UtcNowProvider = () => now;
        await provider.ConfigureAsync(CreateConfig(isTestMode: true));

        var refundPayload = """{"type":"refund_executed","event_id":"evt-ref-1","payment_id":"tl-pay-1","refund_id":"tl-ref-1"}""";
        var refundSig = SignWebhook(_webhookKey, _webhookKeyId, TrueLayerWebhookVerifier.SandboxJwksUrl, webhookPath, refundPayload, timestamp);
        var refundResult = await provider.ProcessWebhookAsync(refundPayload, new Dictionary<string, string>
        {
            ["Tl-Signature"] = refundSig,
            ["X-TL-Webhook-Timestamp"] = timestamp,
            ["X-Merchello-Internal-Request-Path"] = webhookPath
        });

        refundResult.Success.ShouldBeTrue();
        refundResult.EventType.ShouldBe(WebhookEventType.RefundCompleted);
        refundResult.TransactionId.ShouldBe("tl-ref-1");
        refundResult.OriginalTransactionId.ShouldBe("tl-pay-1");
        refundResult.Amount.ShouldBe(15.00m);
        refundResult.CurrencyCode.ShouldBe("GBP");
        refundResult.IsCumulativeRefundAmount.ShouldBeFalse();

        var failedPayload = $$$"""{"type":"payment_failed","event_id":"evt-fail-1","payment_id":"tl-pay-2","failure_reason":"authorization_failed","metadata":{"invoiceId":"{{{invoiceId}}}"}}""";
        var failedSig = SignWebhook(_webhookKey, _webhookKeyId, TrueLayerWebhookVerifier.SandboxJwksUrl, webhookPath, failedPayload, timestamp);
        var failedResult = await provider.ProcessWebhookAsync(failedPayload, new Dictionary<string, string>
        {
            ["Tl-Signature"] = failedSig,
            ["X-TL-Webhook-Timestamp"] = timestamp,
            ["X-Merchello-Internal-Request-Path"] = webhookPath
        });

        failedResult.Success.ShouldBeTrue();
        failedResult.EventType.ShouldBe(WebhookEventType.PaymentFailed);
        failedResult.TransactionId.ShouldBe("tl-pay-2");
        failedResult.InvoiceId.ShouldBe(invoiceId);
        failedResult.Reason.ShouldBe("authorization_failed");
    }

    /// <summary>
    /// TrueLayer signs the webhooks of all its customers with the same keys. Another customer can send us a genuine event
    /// about their own payment, with the ID of one of our invoices in it.
    /// </summary>
    [Theory]
    [InlineData("payment_failed", HttpStatusCode.NotFound, true)]
    [InlineData("payment_reversed", HttpStatusCode.NotFound, true)]
    [InlineData("refund_failed", HttpStatusCode.NotFound, true)]
    [InlineData("payment_settled", HttpStatusCode.NotFound, false)]
    [InlineData("payment_failed", HttpStatusCode.ServiceUnavailable, false)]
    [InlineData("payment_reversed", HttpStatusCode.ServiceUnavailable, false)]
    [InlineData("refund_failed", HttpStatusCode.ServiceUnavailable, false)]
    [InlineData("payment_settled", HttpStatusCode.ServiceUnavailable, false)]
    public async Task ProcessWebhookAsync_PaymentThatIsNotOurs_HasNoEffect(string eventType, HttpStatusCode lookup, bool isAcknowledged)
    {
        var (provider, headers, payload) = await SignedPaymentEventAsync(eventType, Guid.NewGuid(), () => JsonResponse(lookup, "{}"));

        var result = await provider.ProcessWebhookAsync(payload, headers);

        // A failure makes TrueLayer send the event again
        result.Success.ShouldBe(isAcknowledged);
        result.InvoiceId.ShouldBeNull();
        result.EventType.ShouldBe(isAcknowledged ? WebhookEventType.Unknown : default(WebhookEventType?));
    }

    [Theory]
    [InlineData("payment_failed", WebhookEventType.PaymentFailed)]
    [InlineData("payment_reversed", WebhookEventType.RefundCompleted)]
    [InlineData("refund_failed", WebhookEventType.RefundFailed)]
    [InlineData("payment_settled", WebhookEventType.PaymentCompleted)]
    public async Task ProcessWebhookAsync_TakesTheInvoiceAndAmountFromOurOwnPayment(string eventType, WebhookEventType expected)
    {
        var ownInvoiceId = Guid.NewGuid();
        var (provider, headers, payload) = await SignedPaymentEventAsync(eventType, Guid.NewGuid(), () => JsonResponse(HttpStatusCode.OK, $$"""
            { "id": "tl-pay-9", "amount_in_minor": 1234, "currency": "GBP", "metadata": { "invoiceId": "{{ownInvoiceId}}" } }
            """));

        var result = await provider.ProcessWebhookAsync(payload, headers);

        result.Success.ShouldBeTrue(result.ErrorMessage);
        result.EventType.ShouldBe(expected);
        result.InvoiceId.ShouldBe(ownInvoiceId);
        if (expected == WebhookEventType.PaymentCompleted)
        {
            result.Amount.ShouldBe(12.34m);
        }
    }

    private async Task<(TrueLayerPaymentProvider Provider, Dictionary<string, string> Headers, string Payload)> SignedPaymentEventAsync(
        string eventType,
        Guid invoiceId,
        Func<HttpResponseMessage> paymentLookup)
    {
        var now = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        var timestamp = now.ToString("O");
        const string webhookPath = "/umbraco/merchello/webhooks/payments/truelayer";
        var provider = CreateProvider(new StubHttpMessageHandler((req, _) => req.RequestUri!.AbsolutePath switch
        {
            "/connect/token" => JsonResponse(HttpStatusCode.OK, """{"access_token":"tok","expires_in":3600}"""),
            "/v3/payments/tl-pay-9" => paymentLookup(),
            _ => JsonResponse(HttpStatusCode.OK, _webhookJwksJson)
        }));
        provider.UtcNowProvider = () => now;
        await provider.ConfigureAsync(CreateConfig(isTestMode: true));

        var payload = $$"""
            {
              "type": "{{eventType}}", "event_id": "evt-9", "payment_id": "tl-pay-9", "amount_in_minor": 999900, "currency": "GBP",
              "metadata": { "invoiceId": "{{invoiceId}}" }
            }
            """;
        return (provider, new Dictionary<string, string>
        {
            ["Tl-Signature"] = SignWebhook(_webhookKey, _webhookKeyId, TrueLayerWebhookVerifier.SandboxJwksUrl, webhookPath, payload, timestamp),
            ["X-TL-Webhook-Timestamp"] = timestamp,
            ["X-Merchello-Internal-Request-Path"] = webhookPath
        }, payload);
    }

    [Fact]
    public async Task WebhookSimulationTemplates_GenerateAndProcessInTestMode()
    {
        var invoiceId = Guid.NewGuid();
        var provider = CreateProvider();
        await provider.ConfigureAsync(CreateConfig(isTestMode: true));

        var templates = await provider.GetWebhookEventTemplatesAsync();
        templates.Select(t => t.EventType).ShouldContain("payment_settled");
        templates.Select(t => t.EventType).ShouldContain("payment_failed");
        templates.Select(t => t.EventType).ShouldContain("refund_executed");

        var (payload, headers) = await provider.GenerateTestWebhookPayloadAsync(new TestWebhookParameters
        {
            EventType = "payment_settled",
            InvoiceId = invoiceId,
            TransactionId = "tl-sim-1",
            Amount = 42.00m,
            Currency = "GBP"
        });
        headers["X-Merchello-Skip-Validation"] = "true";

        var result = await provider.ProcessWebhookAsync(payload, headers);
        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        result.TransactionId.ShouldBe("tl-sim-1");
        result.InvoiceId.ShouldBe(invoiceId);
        result.Amount.ShouldBe(42.00m);
        result.CurrencyCode.ShouldBe("GBP");
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, string?, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : null;
            return responder(request, body);
        }
    }
}
