using System.Net;
using System.Text;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Providers.Opayo;
using Merchello.Core.Payments.Providers.WorldPay;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.Payments;

public class AuditBatchB12ThreeDsAndOpayoIdempotencyTests
{
    private static ICurrencyService CreateCurrencyService() =>
        new CurrencyService(Options.Create(new MerchelloSettings { StoreCurrencyCode = "GBP" }));

    private static IHttpClientFactory CreateMockHttpClientFactory(
        Func<HttpRequestMessage, string?, HttpResponseMessage> handler)
    {
        var client = new HttpClient(new DelegateHttpMessageHandler(handler));
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(client);
        return factory.Object;
    }

    [Fact]
    public async Task XB_05_And_S06_04_ProcessPayment_OverwritesSpoofedIpAndReplacesUntrusted3dsReturnUrls()
    {
        await VerifyOrchestration3dsSanitizationAsync(
            providerAlias: "worldpay",
            methodAlias: "cards",
            expectedMetadataKey: "returnUrl",
            expectedUrl: "https://shop.example.com/api/merchello/checkout/worldpay/3ds-return");

        await VerifyOrchestration3dsSanitizationAsync(
            providerAlias: Core.Constants.PaymentProviders.Aliases.Opayo,
            methodAlias: "opayo",
            expectedMetadataKey: "notificationURL",
            expectedUrl: "https://shop.example.com/api/merchello/checkout/opayo/3ds-return");
    }

    private static async Task VerifyOrchestration3dsSanitizationAsync(
        string providerAlias,
        string methodAlias,
        string expectedMetadataKey,
        string expectedUrl)
    {
        var invoiceId = Guid.NewGuid();
        var basketId = Guid.NewGuid();
        var invoice = new Invoice
        {
            Id = invoiceId,
            InvoiceNumber = "INV-B12-001",
            BasketId = basketId,
            Total = 100m,
            CurrencyCode = "GBP",
            StoreCurrencyCode = "GBP",
            BillingAddress = new Core.Locality.Models.Address { Email = "buyer@example.com", Name = "Jane Doe" }
        };

        var basket = new Basket { Id = basketId };

        var providerMock = new Mock<IPaymentProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = providerAlias,
            DisplayName = providerAlias,
            SupportsVaultedPayments = false
        });
        providerMock.Setup(p => p.GetAvailablePaymentMethods()).Returns(
        [
            new PaymentMethodDefinition
            {
                Alias = methodAlias,
                DisplayName = methodAlias,
                IntegrationType = PaymentIntegrationType.HostedFields
            }
        ]);
        var registeredProvider = new RegisteredPaymentProvider(
            providerMock.Object,
            new PaymentProviderSetting { ProviderAlias = providerAlias, IsEnabled = true });

        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock
            .Setup(m => m.GetProviderAsync(providerAlias, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(registeredProvider);

        ProcessPaymentRequest? capturedRequest = null;
        var paymentServiceMock = new Mock<IPaymentService>();
        paymentServiceMock
            .Setup(p => p.ProcessPaymentAsync(It.IsAny<ProcessPaymentRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ProcessPaymentRequest, CancellationToken>((r, _) => capturedRequest = r)
            .ReturnsAsync(new CrudResult<Payment>
            {
                ResultObject = new Payment { Id = Guid.NewGuid(), InvoiceId = invoiceId, Amount = 100m, PaymentSuccess = true }
            });
        paymentServiceMock
            .Setup(p => p.CalculatePaymentStatus(It.IsAny<Core.Payments.Services.Parameters.CalculatePaymentStatusParameters>()))
            .Returns(new PaymentStatusDetails { Status = InvoicePaymentStatus.Unpaid, BalanceDue = 100m });

        var checkoutServiceMock = new Mock<ICheckoutService>();
        checkoutServiceMock
            .Setup(c => c.GetBasket(It.IsAny<GetBasketParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(basket);

        var invoiceServiceMock = new Mock<IInvoiceService>();
        invoiceServiceMock
            .Setup(i => i.GetInvoiceAsync(invoiceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(invoice);

        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        var runtimeSettings = new MerchelloStoreRuntimeSettings
        {
            Merchello = new MerchelloSettings
            {
                Store = new StoreSettings { WebsiteUrl = "https://shop.example.com/uk" }
            }
        };
        storeSettingsMock
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(runtimeSettings);

        var httpContext = new DefaultHttpContext();
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.10");
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new HostString("shop.example.com");

        var accessorMock = new Mock<IHttpContextAccessor>();
        accessorMock.Setup(a => a.HttpContext).Returns(httpContext);

        var guardMock = new Mock<ICheckoutPaymentGuardService>();
        guardMock
            .Setup(g => g.ValidateInvoiceCheckoutOwnershipAsync(
                invoice,
                invoiceId,
                It.IsAny<string>(),
                basket,
                It.IsAny<CheckoutSession?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((true, string.Empty));
        guardMock
            .Setup(g => g.ResolveAuthorizedStorefrontMethod(registeredProvider, methodAlias, It.IsAny<bool>()))
            .Returns((
                new PaymentMethodDefinition
                {
                    Alias = methodAlias,
                    DisplayName = methodAlias,
                    IntegrationType = PaymentIntegrationType.HostedFields
                },
                (string?)null));

        var orchestration = new CheckoutPaymentsOrchestrationService(
            providerManagerMock.Object,
            paymentServiceMock.Object,
            new Mock<ISavedPaymentMethodService>().Object,
            invoiceServiceMock.Object,
            checkoutServiceMock.Object,
            new Mock<ICheckoutSessionService>().Object,
            new Mock<ICustomerService>().Object,
            new Mock<IStorefrontContextService>().Object,
            new Mock<IMerchelloNotificationPublisher>().Object,
            new Mock<IMemberManager>().Object,
            accessorMock.Object,
            guardMock.Object,
            new Mock<ICheckoutExpressPaymentService>().Object,
            new Mock<ICheckoutSavedPaymentService>().Object,
            NullLogger<CheckoutPaymentsOrchestrationService>.Instance,
            storeSettingsService: storeSettingsMock.Object);

        await orchestration.ProcessPaymentAsync(new ProcessPaymentDto
        {
            InvoiceId = invoiceId,
            ProviderAlias = providerAlias,
            MethodAlias = methodAlias,
            PaymentMethodToken = "tok_test",
            FormData = new Dictionary<string, string>
            {
                ["browserIP"] = "8.8.8.8",
                ["notificationURL"] = "https://evil.example/hijack-form",
                ["returnUrl"] = "https://evil.example/hijack-form-ret"
            },
            Metadata = new Dictionary<string, string>
            {
                ["ipAddress"] = "8.8.8.8",
                ["browserIP"] = "8.8.4.4",
                ["returnUrl"] = "https://evil.example/hijack-meta",
                ["notificationURL"] = "https://evil.example/hijack-meta-notif"
            }
        });

        capturedRequest.ShouldNotBeNull();
        capturedRequest!.Metadata.ShouldNotBeNull();
        capturedRequest.Metadata!["ipAddress"].ShouldBe("198.51.100.10");
        capturedRequest.Metadata.ContainsKey("browserIP").ShouldBeFalse();
        capturedRequest.Metadata[expectedMetadataKey].ShouldBe(expectedUrl);

        capturedRequest.FormData.ShouldNotBeNull();
        capturedRequest.FormData!.ContainsKey("browserIP").ShouldBeFalse();
        capturedRequest.FormData.ContainsKey("ipAddress").ShouldBeFalse();
        capturedRequest.FormData.ContainsKey("notificationURL").ShouldBeFalse();
        capturedRequest.FormData.ContainsKey("returnUrl").ShouldBeFalse();
    }

    [Fact]
    public async Task S06_04_OpayoProvider_IgnoresFormDataBrowserIpAndNonHttpsNotificationUrl()
    {
        string? capturedTransactionBody = null;
        using var opayo = new OpayoPaymentProvider(
            NullLogger<OpayoPaymentProvider>.Instance,
            CreateCurrencyService(),
            CreateMockHttpClientFactory((_, body) =>
            {
                capturedTransactionBody = body;
                return JsonResponse(new { transactionId = "opayo_tx_99", status = "Ok" });
            }));

        await opayo.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["vendorName"] = "testvendor",
            ["integrationKey"] = "key1",
            ["integrationPassword"] = "pass1"
        }));

        var res = await opayo.ProcessPaymentAsync(new ProcessPaymentRequest
        {
            InvoiceId = Guid.NewGuid(),
            ProviderAlias = "opayo",
            Amount = 40m,
            CurrencyCode = "GBP",
            PaymentMethodToken = "card_tok_1",
            FormData = new Dictionary<string, string>
            {
                ["merchantSessionKey"] = "msk_1",
                ["browserIP"] = "8.8.8.8",
                ["notificationURL"] = "https://evil.example/form-notif",
                ["browserColorDepth"] = "24",
                ["browserScreenHeight"] = "1080",
                ["browserScreenWidth"] = "1920",
                ["browserLanguage"] = "en-GB"
            },
            Metadata = new Dictionary<string, string>
            {
                ["ipAddress"] = "203.0.113.42",
                ["notificationURL"] = "http://insecure.example/cb"
            }
        });

        res.Success.ShouldBeTrue();
        capturedTransactionBody.ShouldNotBeNull();
        using var doc = JsonDocument.Parse(capturedTransactionBody!);
        var sca = doc.RootElement.GetProperty("strongCustomerAuthentication");
        sca.GetProperty("browserIP").GetString().ShouldBe("203.0.113.42");
        sca.TryGetProperty("notificationURL", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task S06_06_OpayoRefund_DerivesDeterministicVendorTxCodeFromIdempotencyKey()
    {
        var seenVendorTxCodes = new List<string>();
        using var opayo = new OpayoPaymentProvider(
            NullLogger<OpayoPaymentProvider>.Instance,
            CreateCurrencyService(),
            CreateMockHttpClientFactory((_, body) =>
            {
                if (!string.IsNullOrWhiteSpace(body))
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("vendorTxCode", out var codeEl))
                    {
                        seenVendorTxCodes.Add(codeEl.GetString()!);
                    }
                }

                return JsonResponse(new { transactionId = "opayo_ref_1", status = "Ok" });
            }));

        await opayo.ConfigureAsync(new PaymentProviderConfiguration(new Dictionary<string, string>
        {
            ["vendorName"] = "testvendor",
            ["integrationKey"] = "key1",
            ["integrationPassword"] = "pass1"
        }));

        await opayo.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "orig_tx_1",
            Amount = 25m,
            CurrencyCode = "GBP",
            IdempotencyKey = "refund-attempt-abc-123"
        });

        await opayo.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "orig_tx_1",
            Amount = 25m,
            CurrencyCode = "GBP",
            IdempotencyKey = "refund-attempt-abc-123"
        });

        await opayo.RefundPaymentAsync(new RefundRequest
        {
            PaymentId = Guid.NewGuid(),
            TransactionId = "orig_tx_1",
            Amount = 25m,
            CurrencyCode = "GBP",
            IdempotencyKey = "refund-attempt-xyz-999"
        });

        seenVendorTxCodes.Count.ShouldBe(3);
        seenVendorTxCodes[0].ShouldBe(seenVendorTxCodes[1]);
        seenVendorTxCodes[0].ShouldNotBe(seenVendorTxCodes[2]);
        seenVendorTxCodes.ShouldAllBe(code => code.Length <= 40 && code.StartsWith("REF-", StringComparison.Ordinal));
    }

    private static HttpResponseMessage JsonResponse(object payload) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, string?, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : null;
            return handler(request, body);
        }
    }
}
