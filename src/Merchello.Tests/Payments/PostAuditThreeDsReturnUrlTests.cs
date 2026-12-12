using System.Net;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.Payments;

/// <summary>
/// C-03: the 3DS bridge return URL must point at the host that actually serves the bridge endpoint
/// (the API host the checkout client talks to), never at an arbitrary client URL and never blindly at the
/// Store Website URL (which is the SPA origin on split-origin sites and has no bridge endpoint).
/// </summary>
public class PostAuditThreeDsReturnUrlTests
{
    private const string WorldPay = "worldpay";
    private const string Opayo = Core.Constants.PaymentProviders.Aliases.Opayo;
    private const string WorldPayBridgePath = "/api/merchello/checkout/worldpay/3ds-return";
    private const string OpayoBridgePath = "/api/merchello/checkout/opayo/3ds-return";

    [Fact]
    public async Task C03_SplitOrigin_NoUsableClientUrl_BuildsBridgeUrlFromRequestHostNotWebsiteUrl()
    {
        var worldPay = await ProcessAsync(WorldPay, "https", "api.example.com", "https://shop.example.com", clientUrl: null);
        worldPay.Metadata!["returnUrl"].ShouldBe($"https://api.example.com{WorldPayBridgePath}");

        var opayo = await ProcessAsync(Opayo, "https", "api.example.com", "https://shop.example.com", clientUrl: null);
        opayo.Metadata!["notificationURL"].ShouldBe($"https://api.example.com{OpayoBridgePath}");
    }

    [Theory]
    [InlineData("https")]
    [InlineData("http")] // request seen as http behind a TLS-terminating proxy without forwarded headers
    public async Task C03_ClientSuppliedBridgeUrlOnRequestHost_IsKeptAsIs(string requestScheme)
    {
        var worldPayUrl = $"https://api.example.com{WorldPayBridgePath}";
        var worldPay = await ProcessAsync(WorldPay, requestScheme, "api.example.com", "https://shop.example.com", worldPayUrl);
        worldPay.Metadata!["returnUrl"].ShouldBe(worldPayUrl);

        var opayoUrl = $"https://api.example.com{OpayoBridgePath}";
        var opayo = await ProcessAsync(Opayo, requestScheme, "api.example.com", "https://shop.example.com", opayoUrl);
        opayo.Metadata!["notificationURL"].ShouldBe(opayoUrl);
    }

    [Fact]
    public async Task C03_ClientSuppliedBridgeUrlOnWebsiteUrlHost_IsKept()
    {
        var url = $"https://shop.example.com{WorldPayBridgePath}";
        var worldPay = await ProcessAsync(WorldPay, "https", "internal-node-7.local", "https://shop.example.com/uk", url);
        worldPay.Metadata!["returnUrl"].ShouldBe(url);
    }

    [Theory]
    [InlineData("https://evil.test/api/merchello/checkout/worldpay/3ds-return")]
    [InlineData("https://api.example.com.evil.test/api/merchello/checkout/worldpay/3ds-return")]
    [InlineData("https://api.example.com/api/merchello/checkout/opayo/3ds-return")]
    [InlineData("https://api.example.com/api/merchello/checkout/worldpay/3ds-return/extra")]
    [InlineData("https://api.example.com/redirect?to=/api/merchello/checkout/worldpay/3ds-return")]
    [InlineData("https://api.example.com/api/merchello/checkout/worldpay/3ds-return?next=https://evil.test")]
    [InlineData("https://user:pass@api.example.com/api/merchello/checkout/worldpay/3ds-return")]
    [InlineData("https://api.example.com@evil.test/api/merchello/checkout/worldpay/3ds-return")]
    [InlineData("https://api.example.com:8443/api/merchello/checkout/worldpay/3ds-return")]
    [InlineData("http://api.example.com/api/merchello/checkout/worldpay/3ds-return")]
    [InlineData("//api.example.com/api/merchello/checkout/worldpay/3ds-return")]
    [InlineData("/api/merchello/checkout/worldpay/3ds-return")]
    [InlineData("javascript:alert(1)")]
    public async Task C03_UntrustedClientSuppliedUrl_IsDroppedAndRebuiltFromRequestOrigin(string clientUrl)
    {
        var worldPay = await ProcessAsync(WorldPay, "https", "api.example.com", "https://shop.example.com", clientUrl);
        worldPay.Metadata!["returnUrl"].ShouldBe($"https://api.example.com{WorldPayBridgePath}");

        // The untrusted value must not survive anywhere in the provider request
        worldPay.Metadata.Values.ShouldNotContain(clientUrl);

        var opayoClientUrl = clientUrl.Replace("/worldpay/", "/opayo/", StringComparison.Ordinal);
        var opayo = await ProcessAsync(Opayo, "https", "api.example.com", "https://shop.example.com", opayoClientUrl);
        opayo.Metadata!["notificationURL"].ShouldBe($"https://api.example.com{OpayoBridgePath}");
        opayo.FormData.ShouldNotBeNull();
        opayo.FormData!.ContainsKey("notificationURL").ShouldBeFalse();
    }

    private static async Task<ProcessPaymentRequest> ProcessAsync(
        string providerAlias,
        string requestScheme,
        string requestHost,
        string websiteUrl,
        string? clientUrl)
    {
        var isWorldPay = string.Equals(providerAlias, WorldPay, StringComparison.OrdinalIgnoreCase);
        var methodAlias = isWorldPay ? "cards" : "opayo";
        var invoiceId = Guid.NewGuid();
        var basketId = Guid.NewGuid();
        var invoice = new Invoice
        {
            Id = invoiceId,
            InvoiceNumber = "INV-C03-001",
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
        var methodDefinition = new PaymentMethodDefinition
        {
            Alias = methodAlias,
            DisplayName = methodAlias,
            IntegrationType = PaymentIntegrationType.HostedFields
        };
        providerMock.Setup(p => p.GetAvailablePaymentMethods()).Returns([methodDefinition]);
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
        storeSettingsMock
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Merchello = new MerchelloSettings
                {
                    Store = new StoreSettings { WebsiteUrl = websiteUrl }
                }
            });

        var httpContext = new DefaultHttpContext();
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.10");
        httpContext.Request.Scheme = requestScheme;
        httpContext.Request.Host = new HostString(requestHost);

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
            .Returns((methodDefinition, (string?)null));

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

        // Mirror the real adapters: WorldPay sends metadata.returnUrl, Opayo sends formData.notificationURL
        Dictionary<string, string>? metadata = null;
        Dictionary<string, string>? formData = null;
        if (clientUrl != null)
        {
            if (isWorldPay)
            {
                metadata = new Dictionary<string, string> { ["returnUrl"] = clientUrl, ["challengeWindowSize"] = "390x400" };
            }
            else
            {
                formData = new Dictionary<string, string> { ["notificationURL"] = clientUrl, ["merchantSessionKey"] = "msk_1" };
            }
        }

        await orchestration.ProcessPaymentAsync(new ProcessPaymentDto
        {
            InvoiceId = invoiceId,
            ProviderAlias = providerAlias,
            MethodAlias = methodAlias,
            PaymentMethodToken = "tok_test",
            FormData = formData,
            Metadata = metadata
        });

        capturedRequest.ShouldNotBeNull();
        capturedRequest!.Metadata.ShouldNotBeNull();
        return capturedRequest;
    }
}
