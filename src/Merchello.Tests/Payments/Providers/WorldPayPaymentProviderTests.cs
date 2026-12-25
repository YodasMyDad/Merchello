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
        string? mismatchAction = null,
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
        if (mismatchAction is not null) values["mismatchAction"] = mismatchAction;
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
    public async Task ProcessPaymentAsync_SendsDocumentedPaymentsApiRequest()
    {
        HttpRequestMessage? sent = null;
        string? body = null;
        var provider = CreateProvider(new StubHttpMessageHandler(async (req, _) =>
        {
            sent = req;
            body = await req.Content!.ReadAsStringAsync();
            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.Created, DeviceDataRequiredResponse);
        }));
        await provider.ConfigureAsync(CreateConfig(narrativeLine1: "Café & Co's Très Long Store Name, London"));

        var request = CreateCardRequest(
            new Dictionary<string, string>
            {
                ["userAgent"] = "Mozilla/5.0 Test",
                ["acceptHeader"] = "text/html",
                ["ipAddress"] = "::ffff:203.0.113.7",
                ["screenHeight"] = "1080",
                ["screenWidth"] = "1920",
                ["colorDepth"] = "30",
                ["timeZone"] = "-60",
                ["challengeWindowSize"] = "9x9"
            },
            idempotencyKey: "key-1");
        await provider.ProcessPaymentAsync(request);

        sent!.Method.ShouldBe(HttpMethod.Post);
        sent.RequestUri!.ToString().ShouldBe("https://try.access.worldpay.com/api/payments");
        sent.Headers.GetValues("WP-Api-Version").Single().ShouldBe("2024-06-01");
        sent.Headers.Accept.Single().MediaType.ShouldBe("application/json");
        sent.Content!.Headers.ContentType!.MediaType.ShouldBe("application/json");

        using var doc = JsonDocument.Parse(body!);
        var root = doc.RootElement;
        root.GetProperty("transactionReference").GetString().ShouldStartWith($"{request.InvoiceId}-");
        root.GetProperty("transactionReference").GetString()!.Length.ShouldBeLessThanOrEqualTo(64);
        root.GetProperty("orderReference").GetString().ShouldBe(request.InvoiceId.ToString());
        root.GetProperty("merchant").GetProperty("entity").GetString().ShouldBe("default-entity");
        root.GetProperty("channel").GetString().ShouldBe("ecom");

        var instruction = root.GetProperty("instruction");
        instruction.GetProperty("method").GetString().ShouldBe("card");
        instruction.GetProperty("narrative").GetProperty("line1").GetString().ShouldBe("Cafe  Cos Tres Long Stor");
        instruction.GetProperty("value").GetProperty("amount").GetInt64().ShouldBe(2000);
        instruction.GetProperty("value").GetProperty("currency").GetString().ShouldBe("GBP");
        instruction.GetProperty("paymentInstrument").GetProperty("type").GetString().ShouldBe("checkout");
        instruction.GetProperty("paymentInstrument").GetProperty("sessionHref").GetString().ShouldBe(request.PaymentMethodToken);
        instruction.GetProperty("paymentInstrument").GetProperty("cardHolderName").GetString().ShouldBe("Test Shopper");
        instruction.GetProperty("customer").GetProperty("email").GetString().ShouldBe("shopper@example.com");
        instruction.GetProperty("customer").GetProperty("ipAddress").GetString().ShouldBe("203.0.113.7");
        instruction.GetProperty("settlement").GetProperty("auto").GetBoolean().ShouldBeTrue();
        instruction.GetProperty("settlement").GetProperty("cancelOn").GetProperty("cvcNotMatched").GetString().ShouldBe("disabled");
        instruction.GetProperty("settlement").GetProperty("cancelOn").GetProperty("avsNotMatched").GetString().ShouldBe("disabled");

        var threeDs = instruction.GetProperty("threeDS");
        threeDs.GetProperty("type").GetString().ShouldBe("integrated");
        threeDs.GetProperty("mode").GetString().ShouldBe("always");
        threeDs.GetProperty("challenge").GetProperty("returnUrl").GetString().ShouldBe(ThreeDsReturnUrl);
        threeDs.GetProperty("challenge").GetProperty("windowSize").GetString().ShouldBe("390x400");
        threeDs.GetProperty("deviceData").GetProperty("userAgentHeader").GetString().ShouldBe("Mozilla/5.0 Test");
        threeDs.GetProperty("deviceData").GetProperty("browserColorDepth").GetString().ShouldBe("24");
        threeDs.GetProperty("deviceData").GetProperty("timeZone").GetString().ShouldBe("-60");
        threeDs.GetProperty("deviceData").GetProperty("channel").GetString().ShouldBe("browser");
    }

    [Fact]
    public async Task ProcessPaymentAsync_TransactionReference_IsUniquePerAttemptAndStablePerIdempotencyKey()
    {
        List<string> references = [];
        var provider = CreateProvider(new StubHttpMessageHandler(async (req, _) =>
        {
            using var doc = JsonDocument.Parse(await req.Content!.ReadAsStringAsync());
            references.Add(doc.RootElement.GetProperty("transactionReference").GetString()!);
            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.Created, """{"outcome":"refused"}""");
        }));
        await provider.ConfigureAsync(CreateConfig());

        var invoiceId = Guid.NewGuid();
        foreach (var key in new[] { "attempt-1", "attempt-1", "attempt-2", null, null })
        {
            await provider.ProcessPaymentAsync(CreateCardRequest(invoiceId: invoiceId, idempotencyKey: key));
        }

        references[1].ShouldBe(references[0]);
        references.Distinct().Count().ShouldBe(4);
    }

    [Fact]
    public async Task ProcessPaymentAsync_RunsDeviceDataThenChallengeThenCompletes()
    {
        List<(string Path, string? Body)> calls = [];
        var provider = CreateProvider(CreateThreeDsHandler(calls));
        await provider.ConfigureAsync(CreateConfig());
        var invoiceId = Guid.NewGuid();

        var first = await provider.ProcessPaymentAsync(CreateCardRequest(invoiceId: invoiceId));
        first.Success.ShouldBeFalse();
        first.Status.ShouldBe(PaymentResultStatus.RequiresAction);
        first.ActionRequired!.Type.ShouldBe("3ds_device_data");
        first.ActionRequired.ChallengeUrl.ShouldBe("https://ddc.test/collect");
        first.ActionRequired.ChallengeData!["jwt"].ShouldBe("ddc-jwt");
        first.ActionRequired.ChallengeData["bin"].ShouldBe("400000");

        var second = await provider.ProcessPaymentAsync(CreateCardRequest(
            new Dictionary<string, string>
            {
                ["threeDSContinuation"] = first.ActionRequired.ChallengeData["continuation"]!,
                ["ddcCollectionReference"] = "0_session"
            },
            invoiceId));
        second.Status.ShouldBe(PaymentResultStatus.RequiresAction);
        second.ActionRequired!.Type.ShouldBe("3ds_challenge");
        second.ActionRequired.ChallengeUrl.ShouldBe("https://challenge.test/step-up");
        second.ActionRequired.ChallengeData!["jwt"].ShouldBe("challenge-jwt");
        second.ActionRequired.ChallengeData["reference"].ShouldBe("challenge-ref");

        var third = await provider.ProcessPaymentAsync(CreateCardRequest(
            new Dictionary<string, string> { ["threeDSContinuation"] = second.ActionRequired.ChallengeData["continuation"]! },
            invoiceId));
        third.Success.ShouldBeTrue();
        third.Status.ShouldBe(PaymentResultStatus.Completed);
        third.TransactionId.ShouldBe("api:settledLink==");
        third.Amount.ShouldBe(20m);

        calls.Select(c => c.Path).ShouldBe(
        [
            "/api/payments",
            "/api/payments/ddc%2FLink%3D%3D/3dsDeviceData",
            "/api/payments/challengeLink/3dsChallenges"
        ]);
        calls[1].Body.ShouldBe("""{"collectionReference":"0_session"}""");
        calls[2].Body.ShouldBeNull();
    }

    [Fact]
    public async Task ProcessPaymentAsync_DeviceDataWithoutCollectionReference_StillContinues()
    {
        List<(string Path, string? Body)> calls = [];
        var provider = CreateProvider(CreateThreeDsHandler(calls));
        await provider.ConfigureAsync(CreateConfig());
        var invoiceId = Guid.NewGuid();
        var continuation = await StartThreeDsAsync(provider, invoiceId);

        await provider.ProcessPaymentAsync(CreateCardRequest(
            new Dictionary<string, string> { ["threeDSContinuation"] = continuation, ["ddcCollectionReference"] = "" },
            invoiceId));

        calls[1].Body.ShouldBe("{}");
    }

    [Theory]
    [InlineData("invoice")]
    [InlineData("amount")]
    [InlineData("currency")]
    [InlineData("credentials")]
    [InlineData("link")]
    [InlineData("step")]
    [InlineData("signature")]
    [InlineData("unsigned")]
    public async Task ProcessPaymentAsync_RejectsContinuationThatDoesNotMatchThePayment(string tampered)
    {
        List<(string Path, string? Body)> calls = [];
        var provider = CreateProvider(CreateThreeDsHandler(calls));
        await provider.ConfigureAsync(CreateConfig());
        var invoiceId = Guid.NewGuid();
        var continuation = await StartThreeDsAsync(provider, invoiceId);

        if (tampered == "credentials")
        {
            await provider.ConfigureAsync(CreateConfig(clientKey: "another_key"));
        }

        continuation = tampered switch
        {
            "link" => continuation.Replace("ddc/Link==", "otherLink", StringComparison.Ordinal),
            "step" => continuation.Replace("3dsDeviceData", "3dsChallenges", StringComparison.Ordinal),
            "signature" => continuation[..^1] + (continuation[^1] == '0' ? '1' : '0'),
            "unsigned" => "3dsDeviceData.ddc/Link==",
            _ => continuation
        };

        var result = await provider.ProcessPaymentAsync(CreateCardRequest(
            new Dictionary<string, string> { ["threeDSContinuation"] = continuation },
            tampered == "invoice" ? Guid.NewGuid() : invoiceId,
            amount: tampered == "amount" ? 19.99m : 20m,
            currency: tampered == "currency" ? "EUR" : "GBP"));

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBeFalse();
        result.ErrorCode.ShouldBe("3ds_continuation_invalid");
        calls.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ProcessPaymentAsync_IgnoresClientSupplied3dsResults()
    {
        string? body = null;
        var provider = CreateProvider(new StubHttpMessageHandler(async (req, _) =>
        {
            body = await req.Content!.ReadAsStringAsync();
            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.Created, DeviceDataRequiredResponse);
        }));
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.ProcessPaymentAsync(CreateCardRequest(new Dictionary<string, string>
        {
            ["threeDSAuthentication"] = """{"version":"2.2.0","eci":"05","value":"FORGED_CAVV"}""",
            ["challengeReference"] = "FORGED_REFERENCE"
        }));

        result.Status.ShouldBe(PaymentResultStatus.RequiresAction);
        body.ShouldNotBeNull();
        body.ShouldNotContain("FORGED");
        body.ShouldContain("\"type\":\"integrated\"");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("http://shop.example.com/3ds-return")]
    public async Task ProcessPaymentAsync_WithoutSecure3dsReturnUrl_FailsBeforeCallingWorldPay(string? returnUrl)
    {
        var provider = CreateProvider(new StubHttpMessageHandler((_, _) => throw new InvalidOperationException("No call expected.")));
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.ProcessPaymentAsync(CreateCardRequest(returnUrl: returnUrl));

        result.IsTransientFailure.ShouldBeFalse();
        result.ErrorCode.ShouldBe("3ds_return_url_missing");
    }

    [Theory]
    [InlineData("automatic", "sentForSettlement", PaymentResultStatus.Completed)]
    [InlineData("automatic", "authorized", PaymentResultStatus.Authorized)]
    [InlineData("manual", "authorized", PaymentResultStatus.Authorized)]
    public async Task Payment_Success_RecordsWhatWorldPayReported(string captureMode, string outcome, PaymentResultStatus expected)
    {
        List<string> bodies = [];
        var provider = CreateProvider(new StubHttpMessageHandler(async (req, _) =>
        {
            bodies.Add(await req.Content!.ReadAsStringAsync());
            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.Created, $$"""
                {
                  "outcome": "{{outcome}}",
                  "paymentId": "payI-1",
                  "_links": { "self": { "href": "https://try.access.worldpay.com/api/payments/link123" } }
                }
                """);
        }));
        await provider.ConfigureAsync(CreateConfig(captureMode: captureMode));

        var card = await provider.ProcessPaymentAsync(CreateCardRequest());
        card.Success.ShouldBeTrue();
        card.Status.ShouldBe(expected);
        card.TransactionId.ShouldBe("api:link123");

        var express = await provider.ProcessExpressCheckoutAsync(CreateGooglePayRequest());
        express.Success.ShouldBeTrue();
        express.Status.ShouldBe(expected);
        express.TransactionId.ShouldBe("api:link123");
        express.Amount.ShouldBe(20m);

        foreach (var body in bodies)
        {
            using var doc = JsonDocument.Parse(body);
            var settlement = doc.RootElement.GetProperty("instruction").GetProperty("settlement");
            settlement.GetProperty("auto").GetBoolean().ShouldBe(captureMode == "automatic");
            settlement.TryGetProperty("cancelOn", out _).ShouldBe(captureMode == "automatic");
        }
    }

    [Theory]
    [InlineData("accept", "disabled", "disabled")]
    [InlineData("cancelSecurityCode", "enabled", "disabled")]
    [InlineData("cancelAny", "enabled", "enabled")]
    public async Task Payment_MismatchAction_DecidesWhatWorldPayCancels(string mismatchAction, string cvcNotMatched, string avsNotMatched)
    {
        List<string> bodies = [];
        var provider = CreateProvider(new StubHttpMessageHandler(async (req, _) =>
        {
            bodies.Add(await req.Content!.ReadAsStringAsync());
            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.Created, """{ "outcome": "sentForCancellation", "paymentId": "payI-1" }""");
        }));
        await provider.ConfigureAsync(CreateConfig(mismatchAction: mismatchAction));

        var card = await provider.ProcessPaymentAsync(CreateCardRequest());
        var express = await provider.ProcessExpressCheckoutAsync(CreateGooglePayRequest());

        card.Success.ShouldBeFalse();
        card.IsTransientFailure.ShouldBeFalse();
        express.Success.ShouldBeFalse();
        express.IsTransientFailure.ShouldBeFalse();
        bodies.Count.ShouldBe(2);
        foreach (var body in bodies)
        {
            using var doc = JsonDocument.Parse(body);
            var cancelOn = doc.RootElement.GetProperty("instruction").GetProperty("settlement").GetProperty("cancelOn");
            cancelOn.GetProperty("cvcNotMatched").GetString().ShouldBe(cvcNotMatched);
            cancelOn.GetProperty("avsNotMatched").GetString().ShouldBe(avsNotMatched);
        }
    }

    [Fact]
    public async Task Payment_ResponseForAnotherTransaction_IsNeverReportedAsPaid()
    {
        var provider = CreateProvider(new StubHttpMessageHandler((_, _) => Task.FromResult(
            StubHttpMessageHandler.JsonResponse(HttpStatusCode.Accepted, $$"""
                { "outcome": "sentForSettlement", "transactionReference": "{{Guid.NewGuid()}}-0123456789abcdef" }
                """))));
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.ProcessPaymentAsync(CreateCardRequest());

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBeTrue();
    }

    [Theory]
    [InlineData("applepay")]
    [InlineData("googlepay")]
    public async Task ProcessExpressCheckoutAsync_SendsEncryptedWalletToken(string methodAlias)
    {
        string? path = null;
        string? body = null;
        var provider = CreateProvider(new StubHttpMessageHandler(async (req, _) =>
        {
            path = req.RequestUri!.AbsolutePath;
            body = await req.Content!.ReadAsStringAsync();
            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.Accepted, """{"outcome":"sentForSettlement"}""");
        }));
        await provider.ConfigureAsync(CreateConfig());
        var invoiceId = Guid.NewGuid();

        await provider.ProcessExpressCheckoutAsync(CreateGooglePayRequest(methodAlias, invoiceId));

        path.ShouldBe("/api/payments");
        using var doc = JsonDocument.Parse(body!);
        doc.RootElement.GetProperty("transactionReference").GetString().ShouldStartWith(invoiceId.ToString());
        var instruction = doc.RootElement.GetProperty("instruction");
        instruction.GetProperty("method").GetString().ShouldBe(methodAlias);
        instruction.GetProperty("paymentInstrument").GetProperty("type").GetString().ShouldBe("encrypted");
        instruction.GetProperty("paymentInstrument").GetProperty("walletToken").GetString().ShouldBe("wallet-token");
        instruction.TryGetProperty("threeDS", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task ProcessExpressCheckoutAsync_3dsRequired_IsADefiniteFailure()
    {
        var provider = CreateProvider(new StubHttpMessageHandler((_, _) => Task.FromResult(
            StubHttpMessageHandler.JsonResponse(HttpStatusCode.Created, DeviceDataRequiredResponse))));
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.ProcessExpressCheckoutAsync(CreateGooglePayRequest());

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBeFalse();
    }

    [Fact]
    public async Task CapturePaymentAsync_UsesSettlementActionsAndKeepsTheSettledLinkForRefunds()
    {
        List<(string Path, string? Body)> calls = [];
        var provider = CreateProvider(new StubHttpMessageHandler(async (req, _) =>
        {
            calls.Add((req.RequestUri!.AbsolutePath, req.Content is null ? null : await req.Content.ReadAsStringAsync()));
            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.Accepted, """
                {
                  "outcome": "sentForSettlement",
                  "paymentId": "payI-1",
                  "_actions": { "refundPayment": { "href": "https://try.access.worldpay.com/api/payments/settledLink/refunds", "method": "POST" } }
                }
                """);
        }));
        await provider.ConfigureAsync(CreateConfig());

        var full = await provider.CapturePaymentAsync("api:authorizedLink");
        full.Success.ShouldBeTrue();
        full.TransactionId.ShouldBe("api:settledLink");
        full.ReplacePaymentTransactionId.ShouldBeTrue();
        calls[0].ShouldBe(("/api/payments/authorizedLink/settlements", null));

        var partial = await provider.CapturePaymentAsync("api:authorizedLink", 35.50m, "GBP");
        partial.Success.ShouldBeTrue();
        partial.AmountCaptured.ShouldBe(35.50m);
        calls[1].Path.ShouldBe("/api/payments/authorizedLink/partialSettlements");
        using var doc = JsonDocument.Parse(calls[1].Body!);
        doc.RootElement.GetProperty("value").GetProperty("currency").GetString().ShouldBe("GBP");
        doc.RootElement.GetProperty("value").GetProperty("amount").GetInt64().ShouldBe(3550);
        doc.RootElement.GetProperty("reference").GetString().ShouldNotBeNullOrWhiteSpace();
        doc.RootElement.GetProperty("sequence").GetProperty("number").GetInt32().ShouldBe(1);
        doc.RootElement.GetProperty("sequence").GetProperty("total").GetInt32().ShouldBe(1);
    }

    [Fact]
    public async Task CapturePaymentAsync_ResponseWithoutLink_KeepsTheOriginalTransactionId()
    {
        var provider = CreateProvider(new StubHttpMessageHandler((_, _) => Task.FromResult(
            StubHttpMessageHandler.JsonResponse(HttpStatusCode.Accepted, """{"outcome":"sentForSettlement"}"""))));
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.CapturePaymentAsync("api:authorizedLink");

        result.Success.ShouldBeTrue();
        result.TransactionId.ShouldBe("api:authorizedLink");
        result.ReplacePaymentTransactionId.ShouldBeFalse();
    }

    [Fact]
    public async Task VoidPaymentAsync_CallsCancellationsAction()
    {
        string? path = null;
        string? body = null;
        var provider = CreateProvider(new StubHttpMessageHandler(async (req, _) =>
        {
            path = req.RequestUri!.AbsolutePath;
            body = await req.Content!.ReadAsStringAsync();
            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.Accepted, """{"outcome":"sentForCancellation"}""");
        }));
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.VoidPaymentAsync("api:authorizedLink");

        result.Success.ShouldBeTrue();
        path.ShouldBe("/api/payments/authorizedLink/cancellations");
        body.ShouldBe("{}");
    }

    [Fact]
    public async Task RefundPaymentAsync_UsesRefundActionsAndCancelsUnsettledPayments()
    {
        List<(string Path, string? Body)> calls = [];
        var provider = CreateProvider(new StubHttpMessageHandler(async (req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            calls.Add((path, req.Content is null ? null : await req.Content.ReadAsStringAsync()));
            return path == "/api/payments/unsettledLink/refunds"
                ? StubHttpMessageHandler.JsonResponse(HttpStatusCode.Conflict, """{"errorName":"actionNotAvailable","message":"Payment not yet settled"}""")
                : StubHttpMessageHandler.JsonResponse(HttpStatusCode.Accepted, """{"outcome":"sentForRefund","paymentId":"payI-1"}""");
        }));
        await provider.ConfigureAsync(CreateConfig());

        var full = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "api:settledLink",
            OriginalAmount = 80m,
            CurrencyCode = "GBP"
        });
        full.Success.ShouldBeTrue();
        full.AmountRefunded.ShouldBe(80m);
        full.RefundTransactionId.ShouldNotBeNullOrWhiteSpace();
        full.RefundTransactionId.ShouldNotBe("payI-1");
        calls[0].ShouldBe(("/api/payments/settledLink/refunds", null));

        var partial = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "api:settledLink",
            Amount = 15.25m,
            OriginalAmount = 80m,
            IsPartialRefund = true,
            CurrencyCode = "GBP"
        });
        partial.Success.ShouldBeTrue();
        partial.AmountRefunded.ShouldBe(15.25m);
        calls[1].Path.ShouldBe("/api/payments/settledLink/partialRefunds");
        using (var doc = JsonDocument.Parse(calls[1].Body!))
        {
            doc.RootElement.GetProperty("value").GetProperty("amount").GetInt64().ShouldBe(1525);
            doc.RootElement.GetProperty("value").GetProperty("currency").GetString().ShouldBe("GBP");
            doc.RootElement.GetProperty("reference").GetString().ShouldBe(partial.RefundTransactionId);
        }

        var unsettled = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "api:unsettledLink",
            Amount = 50m,
            OriginalAmount = 50m,
            CurrencyCode = "GBP"
        });
        unsettled.Success.ShouldBeTrue();
        calls[2].Path.ShouldBe("/api/payments/unsettledLink/refunds");
        calls[3].ShouldBe(("/api/payments/unsettledLink/cancellations", "{}"));
    }

    [Fact]
    public async Task ProcessPaymentAsync_NonJsonHtmlErrorResponse_ReturnsCleanFailureWithoutThrowing()
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent("<html><body>502 Bad Gateway</body></html>", Encoding.UTF8, "text/html")
        }));

        var provider = CreateProvider(handler);
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.ProcessPaymentAsync(CreateCardRequest());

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
    [InlineData("chargedBack", WebhookEventType.DisputeResolved, false)]
    [InlineData("chargebackOpened", WebhookEventType.DisputeOpened, false)]
    [InlineData("refundFailed", WebhookEventType.RefundFailed, false)]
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

        result.DisputeOutcome.ShouldBe(expectedEventType == WebhookEventType.DisputeResolved ? "lost" : null);
        if (expectedEventType is WebhookEventType.RefundCompleted or WebhookEventType.RefundFailed or WebhookEventType.DisputeOpened or WebhookEventType.DisputeResolved)
        {
            result.OriginalTransactionId.ShouldBe("pay_orig_123");
            result.TransactionId.ShouldBe("cmd_act_456");
        }
    }

    [Theory]
    [InlineData("chargeback", WebhookEventType.DisputeOpened)]
    [InlineData("payment", WebhookEventType.Unknown)]
    public async Task ProcessWebhookAsync_InformationRequested_IsAnOpenDisputeOnlyForAChargeback(string classification, WebhookEventType expected)
    {
        var provider = CreateProvider();
        await provider.ConfigureAsync(CreateConfig());

        var result = await provider.ProcessWebhookAsync($$"""
            {
              "eventId": "evt-info",
              "eventTimestamp": "2026-01-01T12:00:00Z",
              "eventDetails": { "classification": "{{classification}}", "type": "informationRequested", "transactionReference": "{{Guid.NewGuid()}}", "paymentId": "pay_1" }
            }
            """, new Dictionary<string, string>());

        result.EventType.ShouldBe(expected);
        result.DisputeOutcome.ShouldBeNull();
    }

    [Fact]
    public async Task WebhookSimulator_EmitsEventDetailsTypeAndSignedEventSignatureAndTemplates()
    {
        var provider = CreateProvider();
        await provider.ConfigureAsync(CreateConfig(webhookSecret: "sim_secret_wp"));

        var templates = await provider.GetWebhookEventTemplatesAsync();
        templates.ShouldContain(t => t.EventType == "sentForRefund" && t.MerchelloEventType == WebhookEventType.RefundCompleted);
        templates.ShouldContain(t => t.EventType == "cancelled" && t.MerchelloEventType == WebhookEventType.PaymentCancelled);
        templates.ShouldContain(t => t.EventType == "chargedBack" && t.MerchelloEventType == WebhookEventType.DisputeResolved);
        templates.ShouldContain(t => t.EventType == "refundFailed" && t.MerchelloEventType == WebhookEventType.RefundFailed);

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
    public async Task RefundPaymentAsync_PartialRefundReference_IsUniqueAndMatchesTheWebhook()
    {
        var provider = CreateProvider(new StubHttpMessageHandler((_, _) => Task.FromResult(
            StubHttpMessageHandler.JsonResponse(HttpStatusCode.Accepted, """{"outcome":"sentForPartialRefund","paymentId":"payI-1"}"""))));
        await provider.ConfigureAsync(CreateConfig());

        async Task<string> RefundAsync() => (await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "api:settledLink",
            Amount = 10m,
            CurrencyCode = "GBP"
        })).RefundTransactionId!;
        var firstRefundId = await RefundAsync();
        (await RefundAsync()).ShouldNotBe(firstRefundId);

        foreach (var type in new[] { "sentForRefund", "refundFailed" })
        {
            var webhook = await provider.ProcessWebhookAsync($$"""
                {
                  "eventId": "evt-{{type}}",
                  "eventDetails": { "type": "{{type}}", "paymentId": "payI-1", "commandId": "cmd-1", "reference": "{{firstRefundId}}" }
                }
                """, new Dictionary<string, string>());
            webhook.TransactionId.ShouldBe(firstRefundId);
            webhook.OriginalTransactionId.ShouldBe("payI-1");
        }
    }

    [Fact]
    public async Task ProcessWebhookAsync_ReadsTheInvoiceFromAPerAttemptReference()
    {
        var provider = CreateProvider();
        await provider.ConfigureAsync(CreateConfig());
        var invoiceId = Guid.NewGuid();

        async Task<Guid?> ReadInvoiceAsync(string reference) => (await provider.ProcessWebhookAsync(
            $$$"""{"eventId":"evt-1","eventDetails":{"type":"sentForSettlement","transactionReference":"{{{reference}}}"}}""",
            new Dictionary<string, string>())).InvoiceId;

        (await ReadInvoiceAsync($"{invoiceId}-0123456789abcdef")).ShouldBe(invoiceId);
        (await ReadInvoiceAsync(invoiceId.ToString())).ShouldBe(invoiceId);
        (await ReadInvoiceAsync($"{invoiceId}0123")).ShouldBeNull();
        (await ReadInvoiceAsync("dashboard-order-1")).ShouldBeNull();
    }

    [Theory]
    [InlineData(400, """{"errorName":"bodyDoesNotMatchSchema","message":"Invalid"}""", false)]
    [InlineData(401, """{"errorName":"accessDenied","message":"Denied"}""", false)]
    [InlineData(429, "", false)]
    [InlineData(408, "", true)]
    [InlineData(500, """{"errorName":"internalErrorOccurred","message":"Error"}""", true)]
    [InlineData(503, "<html></html>", true)]
    [InlineData(201, """{"outcome":"refused"}""", false)]
    [InlineData(201, """{"outcome":"fraudHighRisk"}""", false)]
    [InlineData(201, """{"outcome":"3dsAuthenticationFailed"}""", false)]
    [InlineData(201, """{"outcome":"3dsUnavailable"}""", false)]
    [InlineData(202, """{"outcome":"sentForCancellation","paymentId":"payI-1"}""", false)]
    [InlineData(400, """{"errorName":"transactionReferenceIsADuplicate","message":"The transaction reference is a duplicate"}""", true)]
    [InlineData(201, """{"outcome":"somethingNew"}""", true)]
    [InlineData(201, "<html></html>", true)]
    public async Task Authorization_Responses_AreTransientOnlyWhenTheShopperMayHaveBeenCharged(
        int statusCode,
        string body,
        bool expectedTransient)
    {
        var provider = CreateProvider(CreatePaymentCallHandler(() =>
            StubHttpMessageHandler.JsonResponse((HttpStatusCode)statusCode, body)));
        await provider.ConfigureAsync(CreateConfig());

        foreach (var payment in await RunCardPaymentCallsAsync(provider))
        {
            payment.Success.ShouldBeFalse();
            payment.Status.ShouldBe(PaymentResultStatus.Failed);
            payment.IsTransientFailure.ShouldBe(expectedTransient);
        }

        var express = await provider.ProcessExpressCheckoutAsync(CreateGooglePayRequest());
        express.Success.ShouldBeFalse();
        express.IsTransientFailure.ShouldBe(expectedTransient);
    }

    [Theory]
    [InlineData("timeout", true)]
    [InlineData("connection_lost", true)]
    [InlineData("connection_refused", false)]
    public async Task Authorization_TransportFailures_AreTransientOnlyWhenTheRequestMayHaveArrived(
        string failure,
        bool expectedTransient)
    {
        var provider = CreateProvider(CreatePaymentCallHandler(() => throw CreateTransportException(failure)));
        await provider.ConfigureAsync(CreateConfig());

        (await RunCardPaymentCallsAsync(provider)).ShouldAllBe(payment => payment.IsTransientFailure == expectedTransient);
        (await provider.ProcessExpressCheckoutAsync(CreateGooglePayRequest())).IsTransientFailure.ShouldBe(expectedTransient);
    }

    [Fact]
    public async Task ProcessPaymentAsync_KeepsRequestFieldsWithinWorldPayLimits()
    {
        var instruction = await CaptureCardInstructionAsync(new Dictionary<string, string>
        {
            ["billingAddress1"] = new string('a', 90),
            ["billingCity"] = new string('c', 60),
            ["billingPostalCode"] = "NE1 1AA",
            ["billingCountryCode"] = "gb",
            ["browserLanguage"] = "zh-Hans-CN",
            ["timeZone"] = "not-a-number"
        });

        var billing = instruction.GetProperty("paymentInstrument").GetProperty("billingAddress");
        billing.GetProperty("address1").GetString()!.Length.ShouldBe(80);
        billing.GetProperty("city").GetString()!.Length.ShouldBe(50);
        billing.GetProperty("countryCode").GetString().ShouldBe("GB");
        var deviceData = instruction.GetProperty("threeDS").GetProperty("deviceData");
        deviceData.GetProperty("browserLanguage").GetString().ShouldBe("zh");
        deviceData.TryGetProperty("timeZone", out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData("billingAddress1", false)]
    [InlineData("billingCity", false)]
    [InlineData("billingCountryCode", false)]
    [InlineData("billingPostalCode", false)]
    [InlineData("billingPostalCode", true, "IE")]
    public async Task ProcessPaymentAsync_OmitsIncompleteBillingAddress(string missingField, bool isSent, string country = "GB")
    {
        var metadata = new Dictionary<string, string>
        {
            ["billingAddress1"] = "1 Main Street",
            ["billingCity"] = "Dublin",
            ["billingPostalCode"] = "D01",
            ["billingCountryCode"] = country
        };
        metadata.Remove(missingField);

        var instruction = await CaptureCardInstructionAsync(metadata);

        instruction.GetProperty("paymentInstrument").TryGetProperty("billingAddress", out _).ShouldBe(isSent);
    }

    private const string ThreeDsReturnUrl = "https://shop.example.com/api/merchello/checkout/worldpay/3ds-return";

    private const string DeviceDataRequiredResponse = """
        {
          "outcome": "3dsDeviceDataRequired",
          "deviceDataCollection": { "jwt": "ddc-jwt", "url": "https://ddc.test/collect", "bin": "400000" },
          "_actions": {
            "supply3dsDeviceData": { "href": "https://try.access.worldpay.com/api/payments/ddc%2FLink==/3dsDeviceData", "method": "POST" }
          }
        }
        """;

    private const string ChallengedResponse = """
        {
          "outcome": "3dsChallenged",
          "authentication": { "version": "2.1.0" },
          "challenge": { "reference": "challenge-ref", "url": "https://challenge.test/step-up", "jwt": "challenge-jwt", "payload": "p" },
          "_actions": {
            "complete3dsChallenge": { "href": "https://try.access.worldpay.com/api/payments/challengeLink/3dsChallenges", "method": "POST" }
          }
        }
        """;

    private static StubHttpMessageHandler CreateThreeDsHandler(List<(string Path, string? Body)> calls) => new(async (req, _) =>
    {
        var path = req.RequestUri!.AbsolutePath;
        calls.Add((path, req.Content is null ? null : await req.Content.ReadAsStringAsync()));
        return StubHttpMessageHandler.JsonResponse(HttpStatusCode.Created, path switch
        {
            "/api/payments" => DeviceDataRequiredResponse,
            _ when path.EndsWith("/3dsDeviceData", StringComparison.Ordinal) => ChallengedResponse,
            _ => """
                {
                  "outcome": "sentForSettlement",
                  "paymentId": "payI-1",
                  "_links": { "self": { "href": "https://try.access.worldpay.com/api/payments/settledLink==" } }
                }
                """
        });
    });

    private static async Task<string> StartThreeDsAsync(WorldPayPaymentProvider provider, Guid invoiceId) =>
        (await provider.ProcessPaymentAsync(CreateCardRequest(invoiceId: invoiceId))).ActionRequired!.ChallengeData!["continuation"]!;

    private async Task<JsonElement> CaptureCardInstructionAsync(Dictionary<string, string> metadata)
    {
        string? body = null;
        var provider = CreateProvider(new StubHttpMessageHandler(async (req, _) =>
        {
            body = await req.Content!.ReadAsStringAsync();
            return StubHttpMessageHandler.JsonResponse(HttpStatusCode.Created, DeviceDataRequiredResponse);
        }));
        await provider.ConfigureAsync(CreateConfig());

        await provider.ProcessPaymentAsync(CreateCardRequest(metadata));

        using var doc = JsonDocument.Parse(body!);
        return doc.RootElement.GetProperty("instruction").Clone();
    }

    // Answers each card payment call in turn with the given response, after the steps that lead up to it
    private static StubHttpMessageHandler CreatePaymentCallHandler(Func<HttpResponseMessage> respond)
    {
        var paymentCalls = 0;
        return new StubHttpMessageHandler(async (req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var isCard = req.Content is null || !(await req.Content.ReadAsStringAsync()).Contains("googlepay", StringComparison.Ordinal);
            if (isCard && path == "/api/payments" && paymentCalls++ > 0)
            {
                return StubHttpMessageHandler.JsonResponse(HttpStatusCode.Created, DeviceDataRequiredResponse);
            }

            return isCard && path.EndsWith("/3dsDeviceData", StringComparison.Ordinal) && paymentCalls == 3
                ? StubHttpMessageHandler.JsonResponse(HttpStatusCode.Created, ChallengedResponse)
                : respond();
        });
    }

    private static async Task<List<PaymentResult>> RunCardPaymentCallsAsync(WorldPayPaymentProvider provider)
    {
        var initial = await provider.ProcessPaymentAsync(CreateCardRequest());

        var deviceDataInvoiceId = Guid.NewGuid();
        var deviceData = await ContinueAsync(deviceDataInvoiceId, await StartThreeDsAsync(provider, deviceDataInvoiceId));

        var challengeInvoiceId = Guid.NewGuid();
        var challenged = await ContinueAsync(challengeInvoiceId, await StartThreeDsAsync(provider, challengeInvoiceId));
        var challenge = await ContinueAsync(challengeInvoiceId, challenged.ActionRequired!.ChallengeData!["continuation"]!);

        return [initial, deviceData, challenge];

        Task<PaymentResult> ContinueAsync(Guid invoiceId, string continuation) => provider.ProcessPaymentAsync(CreateCardRequest(
            new Dictionary<string, string> { ["threeDSContinuation"] = continuation },
            invoiceId));
    }

    private static Exception CreateTransportException(string failure) => failure switch
    {
        "timeout" => new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"),
        "connection_lost" => new HttpRequestException(HttpRequestError.ResponseEnded),
        "connection_refused" => new HttpRequestException(HttpRequestError.ConnectionError),
        _ => throw new ArgumentOutOfRangeException(nameof(failure))
    };

    private static ProcessPaymentRequest CreateCardRequest(
        Dictionary<string, string>? metadata = null,
        Guid? invoiceId = null,
        string? idempotencyKey = null,
        decimal amount = 20m,
        string currency = "GBP",
        string? returnUrl = ThreeDsReturnUrl)
    {
        metadata ??= [];
        if (returnUrl is not null)
        {
            metadata["returnUrl"] = returnUrl;
        }

        return new ProcessPaymentRequest
        {
            InvoiceId = invoiceId ?? Guid.NewGuid(),
            ProviderAlias = "worldpay",
            PaymentMethodToken = "https://try.access.worldpay.com/sessions/outcome",
            Amount = amount,
            CurrencyCode = currency,
            CustomerEmail = "shopper@example.com",
            CustomerName = "Test Shopper",
            IdempotencyKey = idempotencyKey,
            Metadata = metadata
        };
    }

    private static ExpressCheckoutRequest CreateGooglePayRequest(string methodAlias = "googlepay", Guid? invoiceId = null) => new()
    {
        BasketId = Guid.NewGuid(),
        MethodAlias = methodAlias,
        PaymentToken = "wallet-token",
        Amount = 20m,
        Currency = "GBP",
        CustomerData = new ExpressCheckoutCustomerData { Email = "shopper@example.com", FullName = "Test Shopper" },
        ProviderData = invoiceId is { } id ? new Dictionary<string, string> { ["invoiceId"] = id.ToString() } : null
    };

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
