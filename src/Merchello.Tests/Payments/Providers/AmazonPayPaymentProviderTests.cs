using System.Globalization;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Amazon.Pay.API.Exceptions;
using Amazon.Pay.API.Types;
using Amazon.Pay.API.WebStore.Charge;
using Amazon.Pay.API.WebStore.ChargePermission;
using Amazon.Pay.API.WebStore.CheckoutSession;
using Amazon.Pay.API.WebStore.Interfaces;
using Amazon.Pay.API.WebStore.Refund;
using Amazon.Pay.API.WebStore.Types;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.AmazonPay;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Shouldly;
using Xunit;
using MerchelloAddress = Merchello.Core.Locality.Models.Address;

namespace Merchello.Tests.Payments.Providers;

public class AmazonPayPaymentProviderTests
{
    private static readonly string TestPrivateKeyPem = CreateTestRsaPrivateKeyPem();

    private readonly Mock<ILogger<AmazonPayPaymentProvider>> _loggerMock = new();
    private readonly Mock<ICurrencyService> _currencyServiceMock = new();
    private readonly Mock<IInvoiceService> _invoiceServiceMock = new();

    public AmazonPayPaymentProviderTests()
    {
        _currencyServiceMock
            .Setup(c => c.Round(It.IsAny<decimal>(), It.IsAny<string>()))
            .Returns((decimal amount, string currency) =>
            {
                var decimals = string.Equals(currency, "JPY", StringComparison.OrdinalIgnoreCase) ? 0 : 2;
                return Math.Round(amount, decimals, MidpointRounding.AwayFromZero);
            });
    }

    private static string CreateTestRsaPrivateKeyPem()
    {
        using var rsa = RSA.Create(2048);
        return rsa.ExportPkcs8PrivateKeyPem();
    }

    private AmazonPayPaymentProvider CreateProvider(
        Mock<IWebStoreClient>? webStoreClientMock = null,
        StubHttpMessageHandler? httpHandler = null,
        bool useScopeFactory = true)
    {
        IHttpClientFactory? httpFactory = null;
        if (httpHandler is not null)
        {
            var httpClient = new HttpClient(httpHandler);
            var factoryMock = new Mock<IHttpClientFactory>();
            factoryMock.Setup(f => f.CreateClient("AmazonPay")).Returns(httpClient);
            httpFactory = factoryMock.Object;
        }

        AmazonPayPaymentProvider provider;
        if (useScopeFactory)
        {
            var serviceProviderMock = new Mock<IServiceProvider>();
            serviceProviderMock
                .Setup(sp => sp.GetService(typeof(IInvoiceService)))
                .Returns(_invoiceServiceMock.Object);

            var scopeMock = new Mock<IServiceScope>();
            scopeMock.SetupGet(s => s.ServiceProvider).Returns(serviceProviderMock.Object);

            var scopeFactoryMock = new Mock<IServiceScopeFactory>();
            scopeFactoryMock.Setup(f => f.CreateScope()).Returns(scopeMock.Object);

            provider = new AmazonPayPaymentProvider(
                _loggerMock.Object,
                _currencyServiceMock.Object,
                httpFactory,
                scopeFactoryMock.Object);
        }
        else
        {
            provider = new AmazonPayPaymentProvider(
                _invoiceServiceMock.Object,
                _loggerMock.Object,
                _currencyServiceMock.Object,
                httpFactory);
        }

        if (webStoreClientMock is not null)
        {
            provider.WebStoreClientFactory = _ => webStoreClientMock.Object;
        }

        return provider;
    }

    private static PaymentProviderConfiguration CreateConfig(
        string? publicKeyId = "SANDBOX-TESTKEY123",
        string? privateKey = null,
        string? storeId = "amzn1.application-oa2-client.teststore",
        string? region = "NA",
        string? captureMode = "automatic",
        bool isTestMode = true,
        string? snsTopicArn = null)
    {
        var values = new Dictionary<string, string>();
        if (publicKeyId is not null) values["publicKeyId"] = publicKeyId;
        values["privateKey"] = privateKey ?? TestPrivateKeyPem;
        if (storeId is not null) values["storeId"] = storeId;
        if (region is not null) values["region"] = region;
        if (captureMode is not null) values["captureMode"] = captureMode;
        if (snsTopicArn is not null) values["snsTopicArn"] = snsTopicArn;
        return new PaymentProviderConfiguration(values, isTestMode);
    }

    private static void SetProperty(object target, string propertyName, object? value)
    {
        var prop = target.GetType().GetProperty(
            propertyName,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        prop.ShouldNotBeNull($"Property '{propertyName}' was not found on '{target.GetType().Name}'.");
        prop.SetValue(target, value);
    }

    private static CheckoutSessionResponse CreateSessionResponse(
        int status,
        string? checkoutSessionId = "cs-123",
        string? redirectUrl = "https://payments.amazon.com/checkout/redirect",
        string? chargeId = null,
        string? chargePermissionId = null,
        string? rawResponse = null)
    {
        var response = new CheckoutSessionResponse();
        SetProperty(response, "Status", status);
        SetProperty(response, "CheckoutSessionId", checkoutSessionId);
        SetProperty(response, "ChargeId", chargeId);
        SetProperty(response, "ChargePermissionId", chargePermissionId);
        SetProperty(response, "RawResponse", rawResponse);

        var webDetails = new WebCheckoutDetails();
        SetProperty(webDetails, "AmazonPayRedirectUrl", redirectUrl);
        SetProperty(response, "WebCheckoutDetails", webDetails);
        return response;
    }

    private static ChargeResponse CreateChargeResponse(
        int status,
        string chargeId,
        string state,
        decimal chargeAmount,
        Currency currency,
        decimal? captureAmount = null,
        decimal? refundedAmount = null,
        string? merchantReferenceId = null,
        string? reasonCode = null,
        string? reasonDescription = null)
    {
        var response = new ChargeResponse();
        SetProperty(response, "Status", status);
        SetProperty(response, "ChargeId", chargeId);
        SetProperty(response, "ChargeAmount", new Price(chargeAmount, currency));
        if (captureAmount.HasValue)
        {
            SetProperty(response, "CaptureAmount", new Price(captureAmount.Value, currency));
        }

        if (refundedAmount.HasValue)
        {
            SetProperty(response, "RefundedAmount", new Price(refundedAmount.Value, currency));
        }

        var statusDetails = new StatusDetails();
        SetProperty(statusDetails, "State", state);
        SetProperty(statusDetails, "ReasonCode", reasonCode);
        SetProperty(statusDetails, "ReasonDescription", reasonDescription);
        SetProperty(response, "StatusDetails", statusDetails);

        if (!string.IsNullOrWhiteSpace(merchantReferenceId))
        {
            var metadata = new MerchantMetadata { MerchantReferenceId = merchantReferenceId };
            SetProperty(response, "MerchantMetadata", metadata);
        }

        return response;
    }

    private static RefundResponse CreateRefundResponse(
        int status,
        string refundId,
        string chargeId,
        string state,
        decimal refundAmount,
        Currency currency)
    {
        var response = new RefundResponse();
        SetProperty(response, "Status", status);
        SetProperty(response, "RefundId", refundId);
        SetProperty(response, "ChargeId", chargeId);
        SetProperty(response, "RefundAmount", new Price(refundAmount, currency));

        var statusDetails = new StatusDetails();
        SetProperty(statusDetails, "State", state);
        SetProperty(response, "StatusDetails", statusDetails);
        return response;
    }

    [Fact]
    public void Metadata_DeclaresFullEnterpriseCapabilities()
    {
        var provider = CreateProvider();

        provider.Metadata.Alias.ShouldBe("amazonpay");
        provider.Metadata.SupportsAuthAndCapture.ShouldBeTrue();
        provider.Metadata.SupportsRefunds.ShouldBeTrue();
        provider.Metadata.SupportsPartialRefunds.ShouldBeTrue();
        provider.Metadata.RequiresWebhook.ShouldBeTrue();
    }

    [Fact]
    public async Task ConfigureAsync_InvalidPemDoesNotThrowAndMarksProviderUnconfigured()
    {
        var provider = CreateProvider();

        await Should.NotThrowAsync(() => provider.ConfigureAsync(CreateConfig(privateKey: "NOT-A-VALID-PEM")).AsTask());

        var result = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            Amount = 25m,
            Currency = "USD",
            ReturnUrl = "https://store.test/return",
            CancelUrl = "https://store.test/cancel"
        });

        result.Success.ShouldBeFalse();
        result.ErrorMessage!.ShouldContain("not configured");
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_BuildsValidProcessOrderPayloadWithoutReviewUrlAndWithChargeAmountAndIdempotencyKey()
    {
        CreateCheckoutSessionRequest? capturedRequest = null;
        Dictionary<string, string>? capturedHeaders = null;

        var clientMock = new Mock<IWebStoreClient>();
        clientMock
            .Setup(c => c.CreateCheckoutSession(It.IsAny<CreateCheckoutSessionRequest>(), It.IsAny<Dictionary<string, string>>()))
            .Callback<CreateCheckoutSessionRequest, Dictionary<string, string>>((req, headers) =>
            {
                capturedRequest = req;
                capturedHeaders = headers;
            })
            .Returns(CreateSessionResponse(201, "cs_payonly_001", "https://pay.amazon.com/redirect/cs_payonly_001"));

        var invoiceId = Guid.NewGuid();
        // Digital order without usable shipping address/phone -> PayOnly (AddressDetails omitted)
        _invoiceServiceMock
            .Setup(s => s.GetInvoiceAsync(invoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Invoice { Id = invoiceId, ShippingAddress = new MerchelloAddress() });

        var provider = CreateProvider(clientMock);
        await provider.ConfigureAsync(CreateConfig(region: "NA", captureMode: "automatic"));

        var result = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = invoiceId,
            Amount = 49.996m,
            Currency = "USD",
            ReturnUrl = "https://store.test/checkout/return?existing=1&invoiceId=old#step-confirm",
            CancelUrl = "https://store.test/checkout/cancel#top",
            Description = "Order #1001"
        });

        result.Success.ShouldBeTrue();
        result.SessionId.ShouldBe("cs_payonly_001");
        result.RedirectUrl.ShouldBe("https://pay.amazon.com/redirect/cs_payonly_001");

        capturedRequest.ShouldNotBeNull();
        capturedRequest.StoreId.ShouldBe("amzn1.application-oa2-client.teststore");
        capturedRequest.WebCheckoutDetails.CheckoutMode.ShouldBe(CheckoutMode.ProcessOrder);
        capturedRequest.WebCheckoutDetails.CheckoutReviewReturnUrl.ShouldBeNull();
        capturedRequest.WebCheckoutDetails.CheckoutResultReturnUrl!.ShouldContain("existing=1");
        capturedRequest.WebCheckoutDetails.CheckoutResultReturnUrl!.ShouldContain($"invoiceId={invoiceId}");
        capturedRequest.WebCheckoutDetails.CheckoutResultReturnUrl!.ShouldNotContain("invoiceId=old");
        capturedRequest.WebCheckoutDetails.CheckoutResultReturnUrl!.ShouldEndWith("#step-confirm");
        capturedRequest.WebCheckoutDetails.CheckoutCancelUrl!.ShouldEndWith("#top");

        capturedRequest.PaymentDetails.PaymentIntent.ShouldBe(PaymentIntent.AuthorizeWithCapture);
        capturedRequest.PaymentDetails.PresentmentCurrency.ShouldBe(Currency.USD);
        capturedRequest.PaymentDetails.ChargeAmount.Amount.ShouldBe(50.00m);
        capturedRequest.PaymentDetails.ChargeAmount.CurrencyCode.ShouldBe(Currency.USD);
        capturedRequest.PaymentDetails.EstimateOrderTotal.ShouldBeNull();

        // AddressDetails must be omitted from serialized payload when no usable shipping address + phone exists
        var serializedJson = capturedRequest.ToJson();
        serializedJson.ShouldNotContain("checkoutReviewReturnUrl");
        serializedJson.ShouldNotContain("addressDetails");
        serializedJson.ShouldNotContain("estimateOrderTotal");
        serializedJson.ShouldContain("\"chargeAmount\"");

        capturedHeaders.ShouldNotBeNull();
        capturedHeaders.ShouldContainKey("x-amz-pay-idempotency-key");
        capturedHeaders["x-amz-pay-idempotency-key"].Length.ShouldBeLessThanOrEqualTo(32);
        capturedHeaders["x-amz-pay-idempotency-key"].Length.ShouldBeGreaterThan(0);

        // Must never call UpdateCheckoutSession retry loop
        clientMock.Verify(
            c => c.UpdateCheckoutSession(It.IsAny<string>(), It.IsAny<UpdateCheckoutSessionRequest>(), It.IsAny<Dictionary<string, string>>()),
            Times.Never);
    }

    [Fact]
    public async Task CreatePaymentSessionAsync_WithValidShippingAddressAndManualCapture_EnforcesLengthLimitsAndAuthorizeIntent()
    {
        CreateCheckoutSessionRequest? capturedRequest = null;

        var clientMock = new Mock<IWebStoreClient>();
        clientMock
            .Setup(c => c.CreateCheckoutSession(It.IsAny<CreateCheckoutSessionRequest>(), It.IsAny<Dictionary<string, string>>()))
            .Callback<CreateCheckoutSessionRequest, Dictionary<string, string>>((req, _) => capturedRequest = req)
            .Returns(CreateSessionResponse(201, "cs_ship_001", "https://pay.amazon.eu/redirect/cs_ship_001"));

        var invoiceId = Guid.NewGuid();
        _invoiceServiceMock
            .Setup(s => s.GetInvoiceAsync(invoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Invoice
            {
                Id = invoiceId,
                ShippingAddress = new MerchelloAddress
                {
                    Name = new string('A', 75),
                    AddressOne = "10 Downing Street",
                    TownCity = new string('B', 70),
                    PostalCode = new string('9', 30),
                    CountryCode = "gb",
                    Phone = "+4412345678901234567890"
                }
            });

        var provider = CreateProvider(clientMock);
        await provider.ConfigureAsync(CreateConfig(region: "EU", captureMode: "manual"));

        var result = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = invoiceId,
            Amount = 75m,
            Currency = "GBP",
            ReturnUrl = "https://store.test/return",
            CancelUrl = "https://store.test/cancel"
        });

        result.Success.ShouldBeTrue();
        capturedRequest.ShouldNotBeNull();
        capturedRequest.PaymentDetails.PaymentIntent.ShouldBe(PaymentIntent.Authorize);
        capturedRequest.AddressDetails.Name!.Length.ShouldBe(50);
        capturedRequest.AddressDetails.City!.Length.ShouldBe(50);
        capturedRequest.AddressDetails.PostalCode!.Length.ShouldBe(20);
        capturedRequest.AddressDetails.PhoneNumber!.Length.ShouldBe(20);
        capturedRequest.AddressDetails.CountryCode.ShouldBe("GB");
    }

    [Theory]
    [InlineData("NA", "EUR", false)]
    [InlineData("NA", "JPY", false)]
    [InlineData("NA", "USD", true)]
    [InlineData("JP", "USD", false)]
    [InlineData("JP", "JPY", true)]
    [InlineData("EU", "EUR", true)]
    [InlineData("EU", "GBP", true)]
    [InlineData("EU", "JPY", false)]
    public async Task CreatePaymentSessionAsync_ValidatesCurrencyAgainstConfiguredRegion(
        string region,
        string currency,
        bool expectedAllowed)
    {
        var clientMock = new Mock<IWebStoreClient>();
        clientMock
            .Setup(c => c.CreateCheckoutSession(It.IsAny<CreateCheckoutSessionRequest>(), It.IsAny<Dictionary<string, string>>()))
            .Returns(CreateSessionResponse(201, "cs_reg", "https://pay.amazon.com/redirect/reg"));

        var provider = CreateProvider(clientMock);
        await provider.ConfigureAsync(CreateConfig(region: region));

        var result = await provider.CreatePaymentSessionAsync(new PaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            Amount = 100m,
            Currency = currency,
            ReturnUrl = "https://store.test/return",
            CancelUrl = "https://store.test/cancel"
        });

        result.Success.ShouldBe(expectedAllowed);
        if (!expectedAllowed)
        {
            result.ErrorMessage!.ShouldContain("not supported for Amazon Pay region");
            clientMock.Verify(
                c => c.CreateCheckoutSession(It.IsAny<CreateCheckoutSessionRequest>(), It.IsAny<Dictionary<string, string>>()),
                Times.Never);
        }
    }

    [Fact]
    public async Task CapturePaymentAsync_CapturesExplicitAndRemainingChargeAmountsWithIdempotencyKey()
    {
        CaptureChargeRequest? capturedFullReq = null;
        Dictionary<string, string>? capturedHeaders = null;

        var clientMock = new Mock<IWebStoreClient>();
        clientMock
            .Setup(c => c.GetCharge("S01-CHG-001", null))
            .Returns(CreateChargeResponse(200, "S01-CHG-001", "Authorized", 120.00m, Currency.USD, captureAmount: 20.00m));
        clientMock
            .Setup(c => c.CaptureCharge("S01-CHG-001", It.IsAny<CaptureChargeRequest>(), It.IsAny<Dictionary<string, string>>()))
            .Callback<string, CaptureChargeRequest, Dictionary<string, string>>((_, req, hdrs) =>
            {
                capturedFullReq = req;
                capturedHeaders = hdrs;
            })
            .Returns(CreateChargeResponse(200, "S01-CHG-001", "Captured", 120.00m, Currency.USD, captureAmount: 100.00m));

        var provider = CreateProvider(clientMock);
        await provider.ConfigureAsync(CreateConfig(region: "NA"));

        // Capture with amount == null fetches charge and captures remaining 100.00 USD
        var result = await provider.CapturePaymentAsync("S01-CHG-001", amount: null);

        result.Success.ShouldBeTrue();
        result.TransactionId.ShouldBe("S01-CHG-001");
        result.AmountCaptured.ShouldBe(100.00m);

        capturedFullReq.ShouldNotBeNull();
        capturedFullReq.CaptureAmount.Amount.ShouldBe(100.00m);
        capturedFullReq.CaptureAmount.CurrencyCode.ShouldBe(Currency.USD);
        capturedHeaders.ShouldNotBeNull();
        capturedHeaders.ShouldContainKey("x-amz-pay-idempotency-key");
    }

    [Fact]
    public async Task Capture_ARetrySendsTheSameKey_AndNoAnswerIsNotCalledFailed()
    {
        List<string> keys = [];
        var status = 200;
        var clientMock = new Mock<IWebStoreClient>();
        clientMock
            .Setup(c => c.CaptureCharge("CHG-1", It.IsAny<CaptureChargeRequest>(), It.IsAny<Dictionary<string, string>>()))
            .Callback<string, CaptureChargeRequest, Dictionary<string, string>>((_, _, headers) => keys.Add(headers["x-amz-pay-idempotency-key"]))
            .Returns(() => CreateChargeResponse(status, "CHG-1", "Captured", 100m, Currency.USD, captureAmount: 40m));
        var provider = CreateProvider(clientMock);
        await provider.ConfigureAsync(CreateConfig(region: "NA"));
        var request = new PaymentCaptureRequest
        {
            TransactionId = "CHG-1", Amount = 40m, AuthorizedAmount = 100m, CurrencyCode = "USD", IdempotencyKey = "0123456789abcdef0123456789abcdef"
        };

        await provider.CapturePaymentAsync(request);
        await provider.CapturePaymentAsync(request);
        status = 503;
        var unclear = await provider.CapturePaymentAsync(request);

        keys.Distinct().ShouldHaveSingleItem().Length.ShouldBeLessThanOrEqualTo(32);
        unclear.ErrorCode.ShouldBe(PaymentCaptureErrorCodes.OutcomeUnknown);
    }

    [Fact]
    public async Task VoidPaymentAsync_CallsCancelCharge()
    {
        CancelChargeRequest? capturedCancel = null;
        var clientMock = new Mock<IWebStoreClient>();
        clientMock
            .Setup(c => c.CancelCharge("S01-CHG-VOID", It.IsAny<CancelChargeRequest>(), null))
            .Callback<string, CancelChargeRequest, Dictionary<string, string>>((_, req, _) => capturedCancel = req)
            .Returns(CreateChargeResponse(200, "S01-CHG-VOID", "Canceled", 50.00m, Currency.USD));

        var provider = CreateProvider(clientMock);
        await provider.ConfigureAsync(CreateConfig(region: "NA"));

        var result = await provider.VoidPaymentAsync("S01-CHG-VOID");

        result.Success.ShouldBeTrue();
        result.TransactionId.ShouldBe("S01-CHG-VOID");
        capturedCancel.ShouldNotBeNull();
        capturedCancel.CancellationReason.ShouldBe("Cancelled by merchant");
    }

    [Fact]
    public async Task RefundPaymentAsync_RefundsExplicitAndRemainingAmountsWithIdempotencyKey()
    {
        CreateRefundRequest? capturedRefundReq = null;
        Dictionary<string, string>? capturedHeaders = null;

        var clientMock = new Mock<IWebStoreClient>();
        clientMock
            .Setup(c => c.GetCharge("S01-CHG-REF", null))
            .Returns(CreateChargeResponse(200, "S01-CHG-REF", "Captured", 90.00m, Currency.USD, captureAmount: 90.00m, refundedAmount: 30.00m));
        clientMock
            .Setup(c => c.CreateRefund(It.IsAny<CreateRefundRequest>(), It.IsAny<Dictionary<string, string>>()))
            .Callback<CreateRefundRequest, Dictionary<string, string>>((req, hdrs) =>
            {
                capturedRefundReq = req;
                capturedHeaders = hdrs;
            })
            .Returns(CreateRefundResponse(201, "S01-REF-999", "S01-CHG-REF", "Refunded", 60.00m, Currency.USD));

        var provider = CreateProvider(clientMock);
        await provider.ConfigureAsync(CreateConfig(region: "NA"));

        var result = await provider.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "S01-CHG-REF",
            Amount = null,
            CurrencyCode = null,
            Reason = "Customer return #42",
            IdempotencyKey = "idem-amz-ref-1"
        });

        result.Success.ShouldBeTrue();
        result.RefundTransactionId.ShouldBe("S01-REF-999");
        result.AmountRefunded.ShouldBe(60.00m);

        capturedRefundReq.ShouldNotBeNull();
        capturedRefundReq.ChargeId.ShouldBe("S01-CHG-REF");
        capturedRefundReq.RefundAmount.Amount.ShouldBe(60.00m);
        capturedRefundReq.RefundAmount.CurrencyCode.ShouldBe(Currency.USD);
        capturedRefundReq.SoftDescriptor!.Length.ShouldBeLessThanOrEqualTo(16);
        capturedHeaders.ShouldNotBeNull();
        capturedHeaders.ShouldContainKey("x-amz-pay-idempotency-key");
    }

    [Theory]
    [InlineData("http://sns.us-east-1.amazonaws.com/SimpleNotificationService-test.pem", false)]
    [InlineData("https://evil.example.com/cert.pem", false)]
    [InlineData("https://sns.us-east-1.amazonaws.com.evil.com/cert.pem", false)]
    [InlineData("https://169.254.169.254/latest/meta-data/cert.pem", false)]
    [InlineData("https://sns.us-east-1.amazonaws.com/../evil.pem", false)]
    [InlineData("https://sns.us-east-1.amazonaws.com/cert.txt", false)]
    [InlineData("https://sns.us-east-1.amazonaws.com/cert.pem?foo=bar", false)]
    [InlineData("https://sns.us-east-1.amazonaws.com/SimpleNotificationService-abc123.pem", true)]
    [InlineData("https://sns.cn-north-1.amazonaws.com.cn/SimpleNotificationService-abc123.pem", true)]
    public void IsValidSnsSigningCertUrl_PreventsSsrfAndEnforcesStrictAwsSnsHosts(string url, bool expectedValid)
    {
        AmazonPayPaymentProvider.IsValidSnsSigningCertUrl(url).ShouldBe(expectedValid);
    }

    [Fact]
    public async Task ValidateWebhookAsync_VerifiesAwsSnsRsaSha256SignatureAndRejectsTampering()
    {
        AmazonPayPaymentProvider.ClearSigningCertCache();

        using var rsa = RSA.Create(2048);
        var certRequest = new CertificateRequest("CN=sns.us-east-1.amazonaws.com", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = certRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        var certPem = cert.ExportCertificatePem();

        var certFetchCount = 0;
        var certUrl = $"https://sns.us-east-1.amazonaws.com/SimpleNotificationService-{Guid.NewGuid():N}.pem";

        var httpHandler = new StubHttpMessageHandler((req, _) =>
        {
            certFetchCount++;
            req.RequestUri!.ToString().ShouldBe(certUrl);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(certPem, Encoding.UTF8, "application/x-pem-file")
            });
        });

        var message = """{"MerchantID":"M1","ObjectType":"CHARGE","ObjectId":"S01-CHG-1","NotificationType":"STATE_CHANGE"}""";
        var messageId = "sns-msg-001";
        var timestamp = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        var topicArn = "arn:aws:sns:us-east-1:123456789012:amazon-pay-ipn";

        var canonical =
            $"Message\n{message}\n" +
            $"MessageId\n{messageId}\n" +
            $"Timestamp\n{timestamp}\n" +
            $"TopicArn\n{topicArn}\n" +
            $"Type\nNotification\n";

        var signature = Convert.ToBase64String(
            rsa.SignData(Encoding.UTF8.GetBytes(canonical), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

        var validEnvelope = JsonSerializer.Serialize(new
        {
            Type = "Notification",
            MessageId = messageId,
            TopicArn = topicArn,
            Message = message,
            Timestamp = timestamp,
            SignatureVersion = "2",
            Signature = signature,
            SigningCertURL = certUrl
        });

        var provider = CreateProvider(httpHandler: httpHandler);
        await provider.ConfigureAsync(CreateConfig(isTestMode: false));

        (await provider.ValidateWebhookAsync(validEnvelope, new Dictionary<string, string>())).ShouldBeTrue();
        // Second call uses cached cert
        (await provider.ValidateWebhookAsync(validEnvelope, new Dictionary<string, string>())).ShouldBeTrue();
        certFetchCount.ShouldBe(1);

        // Tampered message rejected
        var tamperedEnvelope = validEnvelope.Replace("S01-CHG-1", "S01-CHG-2", StringComparison.Ordinal);
        (await provider.ValidateWebhookAsync(tamperedEnvelope, new Dictionary<string, string>())).ShouldBeFalse();

        // Untrusted SigningCertURL rejected without making any HTTP call
        var ssrfEnvelope = validEnvelope.Replace(certUrl, "https://attacker.example/cert.pem", StringComparison.Ordinal);
        (await provider.ValidateWebhookAsync(ssrfEnvelope, new Dictionary<string, string>())).ShouldBeFalse();
        certFetchCount.ShouldBe(1);
    }

    [Fact]
    public async Task ValidateWebhookAsync_WhenTheSigningCertificateCannotBeDownloaded_ThrowsInsteadOfRejecting()
    {
        AmazonPayPaymentProvider.ClearSigningCertCache();
        var provider = CreateProvider(httpHandler: new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))));
        await provider.ConfigureAsync(CreateConfig(isTestMode: false));
        var envelope = JsonSerializer.Serialize(new
        {
            Type = "Notification",
            MessageId = "sns-msg-cert-down",
            TopicArn = "arn:aws:sns:us-east-1:123456789012:amazon-pay-ipn",
            Message = "{}",
            Timestamp = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
            SignatureVersion = "2",
            Signature = Convert.ToBase64String([1, 2, 3]),
            SigningCertURL = $"https://sns.us-east-1.amazonaws.com/SimpleNotificationService-{Guid.NewGuid():N}.pem"
        });

        await Should.ThrowAsync<HttpRequestException>(
            () => provider.ValidateWebhookAsync(envelope, new Dictionary<string, string>()));
    }

    [Fact]
    public async Task ProcessWebhookAsync_HandlesSubscriptionConfirmationChargeAndRefundIpnsAuthoritatively()
    {
        var invoiceId = Guid.NewGuid();
        var clientMock = new Mock<IWebStoreClient>();
        clientMock
            .Setup(c => c.GetCharge("S01-CHG-CAP", null))
            .Returns(CreateChargeResponse(200, "S01-CHG-CAP", "Captured", 59.99m, Currency.USD, captureAmount: 59.99m, merchantReferenceId: invoiceId.ToString()));
        clientMock
            .Setup(c => c.GetCharge("S01-CHG-AUTH", null))
            .Returns(CreateChargeResponse(200, "S01-CHG-AUTH", "Authorized", 59.99m, Currency.USD, merchantReferenceId: invoiceId.ToString()));
        clientMock
            .Setup(c => c.GetCharge("S01-CHG-DEC", null))
            .Returns(CreateChargeResponse(200, "S01-CHG-DEC", "Declined", 59.99m, Currency.USD, merchantReferenceId: invoiceId.ToString(), reasonCode: "SoftDeclined", reasonDescription: "Card declined"));
        clientMock
            .Setup(c => c.GetCharge("S01-CHG-CAN", null))
            .Returns(CreateChargeResponse(200, "S01-CHG-CAN", "Canceled", 59.99m, Currency.USD, merchantReferenceId: invoiceId.ToString()));
        clientMock
            .Setup(c => c.GetRefund("S01-REF-1", null))
            .Returns(CreateRefundResponse(200, "S01-REF-1", "S01-CHG-CAP", "Refunded", 19.99m, Currency.USD));

        var provider = CreateProvider(clientMock);
        await provider.ConfigureAsync(CreateConfig(region: "NA", isTestMode: false));

        // 1. SubscriptionConfirmation -> Unknown (does not fail)
        var subPayload = JsonSerializer.Serialize(new
        {
            Type = "SubscriptionConfirmation",
            MessageId = "sns-sub-1",
            TopicArn = "arn:aws:sns:us-east-1:123:topic",
            SubscribeURL = "https://sns.us-east-1.amazonaws.com/?Action=ConfirmSubscription&Token=abc",
            Token = "abc",
            Message = "Confirm subscription",
            Timestamp = "2026-01-01T00:00:00Z"
        });
        var subResult = await provider.ProcessWebhookAsync(subPayload, new Dictionary<string, string>());
        subResult.Success.ShouldBeTrue();
        subResult.EventType.ShouldBe(WebhookEventType.Unknown);

        // 2. CHARGE Captured -> PaymentCompleted (isAuthorizedOnly: false)
        var capturedRes = await provider.ProcessWebhookAsync(WrapIpn("CHARGE", "S01-CHG-CAP", "notif-1"), new Dictionary<string, string>());
        capturedRes.Success.ShouldBeTrue();
        capturedRes.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        capturedRes.IsAuthorizedOnly.ShouldBeFalse();
        capturedRes.InvoiceId.ShouldBe(invoiceId);
        capturedRes.Amount.ShouldBe(59.99m);
        capturedRes.CurrencyCode.ShouldBe("USD");

        // 3. CHARGE Authorized -> PaymentCompleted (isAuthorizedOnly: true)
        var authRes = await provider.ProcessWebhookAsync(WrapIpn("CHARGE", "S01-CHG-AUTH", "notif-2"), new Dictionary<string, string>());
        authRes.Success.ShouldBeTrue();
        authRes.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        authRes.IsAuthorizedOnly.ShouldBeTrue();

        // 4. CHARGE Declined -> PaymentFailed
        var decRes = await provider.ProcessWebhookAsync(WrapIpn("CHARGE", "S01-CHG-DEC", "notif-3"), new Dictionary<string, string>());
        decRes.Success.ShouldBeTrue();
        decRes.EventType.ShouldBe(WebhookEventType.PaymentFailed);
        decRes.Reason.ShouldBe("Card declined");

        // 5. CHARGE Canceled -> PaymentCancelled
        var canRes = await provider.ProcessWebhookAsync(WrapIpn("CHARGE", "S01-CHG-CAN", "notif-4"), new Dictionary<string, string>());
        canRes.Success.ShouldBeTrue();
        canRes.EventType.ShouldBe(WebhookEventType.PaymentCancelled);

        // 6. REFUND Refunded -> RefundCompleted with OriginalTransactionId = chargeId
        var refRes = await provider.ProcessWebhookAsync(WrapIpn("REFUND", "S01-REF-1", "notif-5"), new Dictionary<string, string>());
        refRes.Success.ShouldBeTrue();
        refRes.EventType.ShouldBe(WebhookEventType.RefundCompleted);
        refRes.TransactionId.ShouldBe("S01-REF-1");
        refRes.OriginalTransactionId.ShouldBe("S01-CHG-CAP");
        refRes.Amount.ShouldBe(19.99m);
        refRes.CurrencyCode.ShouldBe("USD");
    }

    [Fact]
    public async Task WebhookSimulator_TemplatesAndRoundTrip_WorkInTestMode()
    {
        var provider = CreateProvider();
        await provider.ConfigureAsync(CreateConfig(isTestMode: true));

        var templates = await provider.GetWebhookEventTemplatesAsync();
        templates.Count.ShouldBe(9);
        templates.ShouldContain(t => t.EventType == "CHARGE.CAPTURED");
        templates.ShouldContain(t => t.EventType == "REFUND.REFUNDED");
        templates.ShouldContain(t => t.EventType == "REFUND.DECLINED" && t.MerchelloEventType == WebhookEventType.RefundFailed);
        templates.ShouldContain(t => t.EventType == "CHARGEBACK.ACTION_REQUIRED" && t.MerchelloEventType == WebhookEventType.DisputeOpened);
        templates.ShouldContain(t => t.EventType == "CHARGEBACK.RESOLVED_WON" && t.MerchelloEventType == WebhookEventType.DisputeResolved);
        templates.ShouldContain(t => t.EventType == "CHARGEBACK.RESOLVED_LOST" && t.MerchelloEventType == WebhookEventType.DisputeResolved);

        var invoiceId = Guid.NewGuid();
        var (payload, headers) = await provider.GenerateTestWebhookPayloadAsync(new TestWebhookParameters
        {
            EventType = "CHARGE.CAPTURED",
            TransactionId = "S01-SIM-CHG-1",
            InvoiceId = invoiceId,
            Amount = 88.00m,
            Currency = "USD"
        });

        (await provider.ValidateWebhookAsync(payload, headers)).ShouldBeTrue();
        var processed = await provider.ProcessWebhookAsync(payload, headers);
        processed.Success.ShouldBeTrue();
        processed.EventType.ShouldBe(WebhookEventType.PaymentCompleted);
        processed.TransactionId.ShouldBe("S01-SIM-CHG-1");
        processed.InvoiceId.ShouldBe(invoiceId);
        processed.Amount.ShouldBe(88.00m);
    }

    [Fact]
    public async Task CreatePaymentSessionAndRefund_WithoutExplicitIdempotencyKey_GenerateUniqueKeysPerAttempt()
    {
        var sessionKeys = new List<string>();
        var refundKeys = new List<string>();

        var clientMock = new Mock<IWebStoreClient>();
        clientMock
            .Setup(c => c.CreateCheckoutSession(It.IsAny<CreateCheckoutSessionRequest>(), It.IsAny<Dictionary<string, string>>()))
            .Callback<CreateCheckoutSessionRequest, Dictionary<string, string>>((_, h) => sessionKeys.Add(h["x-amz-pay-idempotency-key"]))
            .Returns(CreateSessionResponse(201, "cs_retry", "https://pay.amazon.com/redirect/retry"));
        clientMock
            .Setup(c => c.CreateRefund(It.IsAny<CreateRefundRequest>(), It.IsAny<Dictionary<string, string>>()))
            .Callback<CreateRefundRequest, Dictionary<string, string>>((_, h) => refundKeys.Add(h["x-amz-pay-idempotency-key"]))
            .Returns(CreateRefundResponse(201, "S01-REF-R1", "S01-CHG-1", "Refunded", 10.00m, Currency.USD));

        var provider = CreateProvider(clientMock);
        await provider.ConfigureAsync(CreateConfig(region: "NA"));

        var invoiceId = Guid.NewGuid();
        var sessionReq = new PaymentRequest
        {
            InvoiceId = invoiceId,
            Amount = 25.00m,
            Currency = "USD",
            ReturnUrl = "https://store.test/return",
            CancelUrl = "https://store.test/cancel"
        };
        (await provider.CreatePaymentSessionAsync(sessionReq)).Success.ShouldBeTrue();
        (await provider.CreatePaymentSessionAsync(sessionReq)).Success.ShouldBeTrue();
        sessionKeys.Count.ShouldBe(2);
        sessionKeys[0].ShouldNotBe(sessionKeys[1]);

        var paymentId = Guid.NewGuid();
        var refundReq = new RefundRequest
        {
            PaymentId = paymentId,
            TransactionId = "S01-CHG-1",
            Amount = 10.00m,
            CurrencyCode = "USD",
            IdempotencyKey = null
        };
        (await provider.RefundPaymentAsync(refundReq)).Success.ShouldBeTrue();
        (await provider.RefundPaymentAsync(refundReq)).Success.ShouldBeTrue();
        refundKeys.Count.ShouldBe(2);
        refundKeys[0].ShouldNotBe(refundKeys[1]);
    }

    [Fact]
    public async Task ValidateWebhookAsync_EnforcesConfiguredStateTimestampReplayWindowAndSnsTopicArn()
    {
        AmazonPayPaymentProvider.ClearSigningCertCache();

        using var rsa = RSA.Create(2048);
        var certRequest = new CertificateRequest("CN=sns.us-east-1.amazonaws.com", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = certRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        var certPem = cert.ExportCertificatePem();
        var certUrl = $"https://sns.us-east-1.amazonaws.com/SimpleNotificationService-{Guid.NewGuid():N}.pem";

        var httpHandler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(certPem, Encoding.UTF8, "application/x-pem-file")
        }));

        string BuildSignedEnvelope(string topicArn, string timestamp)
        {
            const string msg = """{"MerchantID":"M1","ObjectType":"CHARGE","ObjectId":"S01-CHG-1","NotificationType":"STATE_CHANGE"}""";
            const string msgId = "sns-msg-sec";
            var canonical = $"Message\n{msg}\nMessageId\n{msgId}\nTimestamp\n{timestamp}\nTopicArn\n{topicArn}\nType\nNotification\n";
            var sig = Convert.ToBase64String(rsa.SignData(Encoding.UTF8.GetBytes(canonical), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            return JsonSerializer.Serialize(new
            {
                Type = "Notification",
                MessageId = msgId,
                TopicArn = topicArn,
                Message = msg,
                Timestamp = timestamp,
                SignatureVersion = "2",
                Signature = sig,
                SigningCertURL = certUrl
            });
        }

        var expectedTopicArn = "arn:aws:sns:us-east-1:123456789012:expected-topic";
        var freshTimestamp = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        var retriedTimestamp = DateTimeOffset.UtcNow.AddHours(-3).AddMinutes(-10).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        var staleTimestamp = DateTimeOffset.UtcNow.AddHours(-5).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        var futureTimestamp = DateTimeOffset.UtcNow.AddMinutes(20).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

        // 1. Unconfigured provider must fail closed even with X-Merchello-Skip-Validation
        var unconfigured = CreateProvider(httpHandler: httpHandler);
        (await unconfigured.ValidateWebhookAsync(
            BuildSignedEnvelope(expectedTopicArn, freshTimestamp),
            new Dictionary<string, string> { ["X-Merchello-Skip-Validation"] = "true" })).ShouldBeFalse();

        var provider = CreateProvider(httpHandler: httpHandler);
        await provider.ConfigureAsync(CreateConfig(isTestMode: false, snsTopicArn: expectedTopicArn));

        // 2. Valid topic + fresh timestamp succeeds
        (await provider.ValidateWebhookAsync(
            BuildSignedEnvelope(expectedTopicArn, freshTimestamp),
            new Dictionary<string, string>())).ShouldBeTrue();

        // 3. Amazon's last hourly retry is accepted; older or future timestamps are rejected
        (await provider.ValidateWebhookAsync(
            BuildSignedEnvelope(expectedTopicArn, retriedTimestamp),
            new Dictionary<string, string>())).ShouldBeTrue();
        (await provider.ValidateWebhookAsync(
            BuildSignedEnvelope(expectedTopicArn, staleTimestamp),
            new Dictionary<string, string>())).ShouldBeFalse();
        (await provider.ValidateWebhookAsync(
            BuildSignedEnvelope(expectedTopicArn, futureTimestamp),
            new Dictionary<string, string>())).ShouldBeFalse();

        // 4. Mismatched TopicArn rejected
        (await provider.ValidateWebhookAsync(
            BuildSignedEnvelope("arn:aws:sns:us-east-1:999999999999:other-topic", freshTimestamp),
            new Dictionary<string, string>())).ShouldBeFalse();

        // 5. Non-SNS TopicArn rejected even when snsTopicArn is not configured
        var anyTopicProvider = CreateProvider(httpHandler: httpHandler);
        await anyTopicProvider.ConfigureAsync(CreateConfig(isTestMode: false, snsTopicArn: null));
        (await anyTopicProvider.ValidateWebhookAsync(
            BuildSignedEnvelope("not-an-arn", freshTimestamp),
            new Dictionary<string, string>())).ShouldBeFalse();
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(401, true)]
    [InlineData(403, true)]
    [InlineData(500, true)]
    [InlineData(404, false)]
    [InlineData(409, false)]
    [InlineData(422, false)]
    public async Task ProcessPaymentAsync_WhenCompleteCheckoutSessionFails_OnlyReportsKnownRefusalsAsFailed(
        int sdkStatus,
        bool expectedTransient)
    {
        var clientMock = new Mock<IWebStoreClient>();
        clientMock
            .Setup(c => c.CompleteCheckoutSession("cs-123", It.IsAny<CompleteCheckoutSessionRequest>(), It.IsAny<Dictionary<string, string>>()))
            .Returns(CreateSessionResponse(sdkStatus));

        var result = await ProcessReturnAsync(clientMock);

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBe(expectedTransient);
    }

    [Fact]
    public async Task ProcessPaymentAsync_WhenCompleteCheckoutSessionThrows_ReportsUnknownOutcome()
    {
        var clientMock = new Mock<IWebStoreClient>();
        clientMock
            .Setup(c => c.CompleteCheckoutSession("cs-123", It.IsAny<CompleteCheckoutSessionRequest>(), It.IsAny<Dictionary<string, string>>()))
            .Throws(new AmazonPayClientException("The operation has timed out."));

        (await ProcessReturnAsync(clientMock)).IsTransientFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task ProcessPaymentAsync_WhenCallerCancels_Throws()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => ProcessReturnAsync(new Mock<IWebStoreClient>(), cts.Token));
    }

    /// <summary>
    /// The SDK repeats a request by itself, and Amazon refuses to complete a session twice. So the refusal can be about the
    /// repeat, or about a second visit to the return page. The session tells what became of the first.
    /// </summary>
    [Theory]
    [InlineData(1, "422", "Completed", true, false, null)]
    [InlineData(1, "422", "Canceled", false, false, null)]
    [InlineData(1, "422", "Open", false, true, null)]
    [InlineData(1, "422", null, false, true, null)] // The session cannot be looked up either
    [InlineData(0, "InvalidCheckoutSessionStatus", "Completed", true, false, null)]
    [InlineData(0, "InvalidCheckoutSessionStatus", "Canceled", false, false, null)]
    [InlineData(1, "422", "Completed of another order", false, false, "invoice_mismatch")]
    public async Task ProcessPaymentAsync_WhenTheRefusalMayBeAboutARepeat_AsksForTheSession(
        int retries, string reason, string? sessionState, bool isPaid, bool isUnclear, string? errorCode)
    {
        var invoiceId = Guid.NewGuid();
        var refusal = CreateSessionResponse(422, rawResponse: $$"""{"reasonCode":"{{reason}}"}""");
        SetProperty(refusal, "Retries", retries);
        var session = CreateSessionResponse(sessionState == null ? 500 : 200, chargeId: "S01-CHG-1", chargePermissionId: "S01-PERM-1");
        var details = new StatusDetails();
        SetProperty(details, "State", sessionState?.Split(' ')[0]);
        SetProperty(session, "StatusDetails", details);
        SetProperty(session, "MerchantMetadata", new MerchantMetadata
        {
            MerchantReferenceId = (errorCode == null ? invoiceId : Guid.NewGuid()).ToString()
        });
        var clientMock = new Mock<IWebStoreClient>();
        clientMock
            .Setup(c => c.CompleteCheckoutSession("cs-123", It.IsAny<CompleteCheckoutSessionRequest>(), It.IsAny<Dictionary<string, string>>()))
            .Returns(refusal);
        clientMock.Setup(c => c.GetCheckoutSession("cs-123", It.IsAny<Dictionary<string, string>>())).Returns(session);
        clientMock
            .Setup(c => c.GetCharge("S01-CHG-1", It.IsAny<Dictionary<string, string>>()))
            .Returns(CreateChargeResponse(200, "S01-CHG-1", "Captured", 25m, Currency.USD, 25m, merchantReferenceId: invoiceId.ToString()));

        var result = await ProcessReturnAsync(clientMock, invoiceId: invoiceId);

        result.Success.ShouldBe(isPaid, result.ErrorMessage);
        result.IsTransientFailure.ShouldBe(isUnclear);
        result.ErrorCode.ShouldBe(errorCode);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task ProcessPaymentAsync_WhenCreateChargeIsRefusedAfterARepeat_IsUnknown(int retries, bool isUnclear)
    {
        var refusal = CreateChargeResponse(422, "S01-CHG-1", "Declined", 25m, Currency.USD);
        SetProperty(refusal, "Retries", retries);
        var clientMock = new Mock<IWebStoreClient>();
        clientMock
            .Setup(c => c.CompleteCheckoutSession("cs-123", It.IsAny<CompleteCheckoutSessionRequest>(), It.IsAny<Dictionary<string, string>>()))
            .Returns(CreateSessionResponse(200, chargePermissionId: "S01-PERM-1"));
        clientMock.Setup(c => c.CreateCharge(It.IsAny<CreateChargeRequest>(), It.IsAny<Dictionary<string, string>>())).Returns(refusal);

        var result = await ProcessReturnAsync(clientMock);

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBe(isUnclear);
    }

    [Theory]
    [InlineData(0, "Captured", true)]
    [InlineData(404, "Captured", true)]
    [InlineData(200, "SomethingNew", true)]
    [InlineData(200, "Declined", false)]
    public async Task ProcessPaymentAsync_AfterSessionCompleted_OnlyDeclinedChargeIsFailed(
        int chargeStatus,
        string chargeState,
        bool expectedTransient)
    {
        var clientMock = new Mock<IWebStoreClient>();
        clientMock
            .Setup(c => c.CompleteCheckoutSession("cs-123", It.IsAny<CompleteCheckoutSessionRequest>(), It.IsAny<Dictionary<string, string>>()))
            .Returns(CreateSessionResponse(200, chargeId: "S01-CHG-1"));
        clientMock
            .Setup(c => c.GetCharge("S01-CHG-1", It.IsAny<Dictionary<string, string>>()))
            .Returns(CreateChargeResponse(chargeStatus, "S01-CHG-1", chargeState, 25m, Currency.USD));

        var result = await ProcessReturnAsync(clientMock);

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBe(expectedTransient);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(500, true)]
    [InlineData(401, false)]
    [InlineData(422, false)]
    public async Task ProcessPaymentAsync_WhenCreateChargeFails_OnlyAmbiguousStatusIsUnknown(int chargeStatus, bool expectedTransient)
    {
        var clientMock = new Mock<IWebStoreClient>();
        clientMock
            .Setup(c => c.CompleteCheckoutSession("cs-123", It.IsAny<CompleteCheckoutSessionRequest>(), It.IsAny<Dictionary<string, string>>()))
            .Returns(CreateSessionResponse(200, chargePermissionId: "S01-PERM-1"));
        clientMock
            .Setup(c => c.CreateCharge(It.IsAny<CreateChargeRequest>(), It.IsAny<Dictionary<string, string>>()))
            .Returns(CreateChargeResponse(chargeStatus, "S01-CHG-1", "Declined", 25m, Currency.USD));

        var result = await ProcessReturnAsync(clientMock);

        result.Success.ShouldBeFalse();
        result.IsTransientFailure.ShouldBe(expectedTransient);
    }

    [Fact]
    public async Task ProcessWebhookAsync_RefundDeclined_MapsToRefundFailed()
    {
        var clientMock = new Mock<IWebStoreClient>();
        clientMock
            .Setup(c => c.GetRefund("S01-REF-DEC", null))
            .Returns(CreateRefundResponse(200, "S01-REF-DEC", "S01-CHG-CAP", "Declined", 19.99m, Currency.USD));

        var provider = CreateProvider(clientMock);
        await provider.ConfigureAsync(CreateConfig(region: "NA", isTestMode: false));

        var result = await provider.ProcessWebhookAsync(WrapIpn("REFUND", "S01-REF-DEC", "notif-dec"), new Dictionary<string, string>());

        result.Success.ShouldBeTrue();
        result.EventType.ShouldBe(WebhookEventType.RefundFailed);
        result.TransactionId.ShouldBe("S01-REF-DEC");
        result.OriginalTransactionId.ShouldBe("S01-CHG-CAP");
    }

    /// <summary>
    /// Amazon shows a completed session with "merchantMetadata": null.
    /// See https://www.developer.amazon.com/docs/amazon-pay-checkout/v1-verify-and-complete-checkout.html
    /// </summary>
    [Theory]
    [InlineData(1, 422, "422")]
    [InlineData(0, 422, "InvalidCheckoutSessionStatus")]
    [InlineData(0, 0, "none")]
    [InlineData(0, 500, "InternalServerError")]
    [InlineData(0, 503, "ServiceUnavailable")]
    [InlineData(0, 429, "TooManyRequests")]
    public async Task ProcessPaymentAsync_AnswerLost_CompletedSessionHasNoMetadata_IsNotCalledFailed(int retries, int status, string reason)
    {
        var invoiceId = Guid.NewGuid();
        var refusal = CreateSessionResponse(status, rawResponse: $$"""{"reasonCode":"{{reason}}"}""");
        SetProperty(refusal, "Retries", retries);
        var session = CreateSessionResponse(200, chargeId: "S01-CHG-1", chargePermissionId: "S01-PERM-1");
        var details = new StatusDetails();
        SetProperty(details, "State", "Completed");
        SetProperty(session, "StatusDetails", details);
        SetProperty(session, "MerchantMetadata", null);
        var clientMock = new Mock<IWebStoreClient>();
        clientMock
            .Setup(c => c.CompleteCheckoutSession("cs-123", It.IsAny<CompleteCheckoutSessionRequest>(), It.IsAny<Dictionary<string, string>>()))
            .Returns(refusal);
        clientMock.Setup(c => c.GetCheckoutSession("cs-123", It.IsAny<Dictionary<string, string>>())).Returns(session);
        clientMock
            .Setup(c => c.GetCharge("S01-CHG-1", It.IsAny<Dictionary<string, string>>()))
            .Returns(CreateChargeResponse(200, "S01-CHG-1", "Captured", 25m, Currency.USD, 25m, merchantReferenceId: invoiceId.ToString()));

        var result = await ProcessReturnAsync(clientMock, invoiceId: invoiceId);

        (result.Success || result.IsTransientFailure).ShouldBeTrue(
            $"the money was captured, but: {result.Status} '{result.ErrorMessage}' code={result.ErrorCode} definitive={result.IsDefinitive}");
    }

    /// <summary>
    /// The session does not say which order it was for. Then the charge permission does, and without it nobody knows.
    /// </summary>
    [Theory]
    [InlineData("ours", true, false, null)]
    [InlineData("another", false, false, "invoice_mismatch")]
    [InlineData("none", false, true, "invoice_mismatch")]
    [InlineData("lookup-refused", false, true, "invoice_mismatch")]
    [InlineData("lookup-lost", false, true, null)]
    public async Task ProcessPaymentAsync_CompletedSessionWithoutMetadata_AsksTheChargePermission(
        string permission, bool isPaid, bool isUnclear, string? errorCode)
    {
        var invoiceId = Guid.NewGuid();
        var session = CreateSessionResponse(200, chargeId: "S01-CHG-1", chargePermissionId: "S01-PERM-1");
        var details = new StatusDetails();
        SetProperty(details, "State", "Completed");
        SetProperty(session, "StatusDetails", details);
        SetProperty(session, "MerchantMetadata", null);
        var answer = new ChargePermissionResponse();
        SetProperty(answer, "Status", permission == "lookup-refused" ? 503 : 200);
        var reference = permission switch { "ours" => invoiceId.ToString(), "another" => Guid.NewGuid().ToString(), _ => null };
        SetProperty(answer, "MerchantMetadata", reference == null ? null : new MerchantMetadata { MerchantReferenceId = reference });
        var clientMock = new Mock<IWebStoreClient>();
        clientMock
            .Setup(c => c.CompleteCheckoutSession("cs-123", It.IsAny<CompleteCheckoutSessionRequest>(), It.IsAny<Dictionary<string, string>>()))
            .Returns(CreateSessionResponse(422, rawResponse: """{"reasonCode":"InvalidCheckoutSessionStatus"}"""));
        clientMock.Setup(c => c.GetCheckoutSession("cs-123", It.IsAny<Dictionary<string, string>>())).Returns(session);
        clientMock
            .Setup(c => c.GetChargePermission("S01-PERM-1", It.IsAny<Dictionary<string, string>>()))
            .Returns(() => permission == "lookup-lost" ? throw new HttpRequestException("reset") : answer);
        clientMock
            .Setup(c => c.GetCharge("S01-CHG-1", It.IsAny<Dictionary<string, string>>()))
            .Returns(CreateChargeResponse(200, "S01-CHG-1", "Captured", 25m, Currency.USD, 25m));

        var result = await ProcessReturnAsync(clientMock, invoiceId: invoiceId);

        result.Success.ShouldBe(isPaid, result.ErrorMessage);
        result.IsTransientFailure.ShouldBe(isUnclear, result.ErrorMessage);
        if (errorCode != null)
        {
            result.ErrorCode.ShouldBe(errorCode);
            result.TransactionId.ShouldBe(isUnclear ? "S01-CHG-1" : null);
        }
    }

    private async Task<PaymentResult> ProcessReturnAsync(
        Mock<IWebStoreClient> clientMock,
        CancellationToken cancellationToken = default,
        Guid? invoiceId = null)
    {
        var provider = CreateProvider(clientMock);
        await provider.ConfigureAsync(CreateConfig(region: "NA"));

        return await provider.ProcessPaymentAsync(
            new ProcessPaymentRequest
            {
                InvoiceId = invoiceId ?? Guid.NewGuid(),
                ProviderAlias = "amazonpay",
                SessionId = "cs-123",
                Amount = 25m,
                CurrencyCode = "USD"
            },
            cancellationToken);
    }

    private static string WrapIpn(string objectType, string objectId, string notificationId) =>
        JsonSerializer.Serialize(new
        {
            Type = "Notification",
            MessageId = $"msg-{notificationId}",
            TopicArn = "arn:aws:sns:us-east-1:123:topic",
            Message = JsonSerializer.Serialize(new
            {
                MerchantID = "MERCH1",
                ObjectType = objectType,
                ObjectId = objectId,
                NotificationType = "STATE_CHANGE",
                NotificationId = notificationId
            }),
            Timestamp = "2026-01-01T12:00:00Z"
        });

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
