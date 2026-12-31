using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.DigitalProducts.Services;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.DraftOrders.Dtos;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.DraftOrders.Services.Parameters;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Notifications.CheckoutNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.ProductFeeds.Services;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.UCP.Models;
using Merchello.Core.Protocols.UCP.Services;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Routing;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Routing;
using Xunit;

namespace Merchello.Tests.MultiStore;

[Collection("Integration Tests")]
public class AuditBatchB28PathPrefixMultiStoreUrlTests
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB28PathPrefixMultiStoreUrlTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.MockHttpContext.ClearSession();
    }

    [Fact]
    public void XB06_StoreUrlHelper_DistinguishesOriginRootAndStorefrontUrls()
    {
        const string euStore = "https://shop.example.com/eu";

        // Host-root endpoints MUST strip /eu
        StoreUrlHelper.BuildOriginRootUrl(euStore, "/umbraco/merchello/webhooks/payments/stripe/eu")
            .ShouldBe("https://shop.example.com/umbraco/merchello/webhooks/payments/stripe/eu");
        StoreUrlHelper.BuildOriginRootUrl(euStore, "/api/merchello/downloads/tok-123")
            .ShouldBe("https://shop.example.com/api/merchello/downloads/tok-123");
        StoreUrlHelper.BuildOriginRootUrl(euStore, "/media/abc/shoe.jpg")
            .ShouldBe("https://shop.example.com/media/abc/shoe.jpg");

        // Storefront endpoints MUST preserve /eu without double prefixing
        StoreUrlHelper.BuildStorefrontUrl(euStore, "/checkout/recover/tok-123")
            .ShouldBe("https://shop.example.com/eu/checkout/recover/tok-123");
        StoreUrlHelper.BuildStorefrontUrl(euStore, "/eu/checkout/recover/tok-123")
            .ShouldBe("https://shop.example.com/eu/checkout/recover/tok-123");
        StoreUrlHelper.BuildStorefrontUrl(euStore, "/products/widget")
            .ShouldBe("https://shop.example.com/eu/products/widget");
        StoreUrlHelper.ExtractPathPrefix(euStore).ShouldBe("/eu");
        StoreUrlHelper.ExtractPathPrefix("https://shop.example.com").ShouldBe(string.Empty);
    }

    [Fact]
    public void XB06_McpUrlHelper_StripsStorePathPrefixFromFallbackStoreWebsiteUrl()
    {
        var runtime = new MerchelloStoreRuntimeSettings
        {
            Merchello = new MerchelloSettings
            {
                Store = new StoreSettings { WebsiteUrl = "https://shop.example.com/eu" }
            },
            Ucp = new MerchelloStoreUcpSettings { PublicBaseUrl = "https://shop.example.com/eu" },
            Mcp = new MerchelloStoreMcpSettings { PublicBaseUrl = null }
        };

        var baseUrl = McpUrlHelper.ResolveBaseUrl(runtime, "https", "shop.example.com", "");
        baseUrl.ShouldBe("https://shop.example.com");
        $"{baseUrl}{McpUrlHelper.McpEndpointPath}".ShouldBe("https://shop.example.com/merchello/mcp");
        $"{baseUrl}{McpUrlHelper.OAuthIssuerPath}".ShouldBe("https://shop.example.com/merchello/oauth");

        // Explicit IIS virtual application PathBase is preserved
        McpUrlHelper.ResolveBaseUrl(runtime, "https", "shop.example.com", "/subapp")
            .ShouldBe("https://shop.example.com/subapp");
    }

    [Fact]
    public void XB06_ProductFeedCatalogPipeline_ToAbsoluteUrl_PreservesPathPrefix()
    {
        ProductFeedCatalogPipeline.ToAbsoluteUrl("https://shop.example.com/eu", "/products/widget")
            .ShouldBe("https://shop.example.com/eu/products/widget");
        ProductFeedCatalogPipeline.ToAbsoluteUrl("https://shop.example.com/eu/", "products/widget")
            .ShouldBe("https://shop.example.com/eu/products/widget");
        ProductFeedCatalogPipeline.ToAbsoluteUrl("https://shop.example.com/eu", "/eu/products/widget")
            .ShouldBe("https://shop.example.com/eu/products/widget");
    }

    [Fact]
    public async Task XB06_PaymentLinkService_UsesOriginRootForWebhookAndStorefrontPrefixForReturnUrl()
    {
        var euStoreId = Guid.NewGuid();
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice(total: 100m);
        invoice.StoreId = euStoreId;
        await dataBuilder.SaveChangesAsync();

        PaymentLinkRequest? capturedRequest = null;
        var providerMock = new Mock<IPaymentProvider>();
        providerMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "stripe",
            DisplayName = "Stripe",
            SupportsPaymentLinks = true
        });
        providerMock
            .Setup(p => p.CreatePaymentLinkAsync(It.IsAny<PaymentLinkRequest>(), It.IsAny<CancellationToken>()))
            .Callback<PaymentLinkRequest, CancellationToken>((req, _) => capturedRequest = req)
            .ReturnsAsync(PaymentLinkResult.Created("https://pay.stripe.com/link/1", "plink_1"));

        var registeredProvider = new RegisteredPaymentProvider(providerMock.Object, setting: null);
        var providerManagerMock = new Mock<IPaymentProviderManager>();
        providerManagerMock
            .Setup(m => m.GetProviderAsync("stripe", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(registeredProvider);

        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Merchello = new MerchelloSettings
                {
                    Store = new StoreSettings { WebsiteUrl = "https://shop.example.com/eu" }
                }
            });

        var storeContext = _fixture.GetService<IStoreContext>();
        var service = new PaymentLinkService(
            _fixture.GetService<Umbraco.Cms.Persistence.EFCore.Scoping.IEFCoreScopeProvider<Core.Data.MerchelloDbContext>>(),
            providerManagerMock.Object,
            _fixture.GetService<IPaymentService>(),
            NullLogger<PaymentLinkService>.Instance,
            storeSettingsService: storeSettingsMock.Object,
            storeContext: storeContext,
            merchelloSettings: Options.Create(new MerchelloSettings()));

        using (storeContext.BeginScope(euStoreId, "eu", isDefaultStore: false, isMultiStoreActive: true))
        {
            var result = await service.CreatePaymentLinkAsync(invoice.Id, "stripe");

            result.Success.ShouldBeTrue();
        }

        capturedRequest.ShouldNotBeNull();
        capturedRequest!.WebhookUrl.ShouldBe("https://shop.example.com/umbraco/merchello/webhooks/payments/stripe/eu");
        capturedRequest.ReturnUrl.ShouldBe($"https://shop.example.com/eu/checkout/return?invoiceId={invoice.Id}&provider=stripe&source=link");
    }

    [Fact]
    public async Task S04_05_AbandonedCheckoutService_PreservesStorePathPrefixInRecoveryAndUnsubscribeLinks()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var storeSettingsService = _fixture.GetService<IMerchelloStoreSettingsService>();

        CheckoutAbandonedFirstNotification? captured = null;
        var notificationPublisherMock = new Mock<IMerchelloNotificationPublisher>();
        notificationPublisherMock
            .Setup(p => p.PublishAsync(It.IsAny<CheckoutAbandonedFirstNotification>(), It.IsAny<CancellationToken>()))
            .Callback<CheckoutAbandonedFirstNotification, CancellationToken>((n, _) => captured = n)
            .Returns(Task.CompletedTask);

        var abandonedService = new AbandonedCheckoutService(
            _fixture.GetService<Umbraco.Cms.Persistence.EFCore.Scoping.IEFCoreScopeProvider<Core.Data.MerchelloDbContext>>(),
            notificationPublisherMock.Object,
            Options.Create(new AbandonedCheckoutSettings()),
            Options.Create(new MerchelloSettings()),
            NullLogger<AbandonedCheckoutService>.Instance,
            storeSettingsService: storeSettingsService,
            currencyService: _fixture.GetService<ICurrencyService>(),
            dataProtectionProvider: new EphemeralDataProtectionProvider(),
            storeContext: storeContext);

        var ukStoreResult = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "uk-b28",
            DisplayName = "UK Store B28"
        });
        ukStoreResult.Success.ShouldBeTrue();
        var ukStore = ukStoreResult.ResultObject!;

        using (storeContext.BeginScope(ukStore.Id, ukStore.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync();
            var prevWebsiteUrl = runtime.Merchello.Store.WebsiteUrl;
            var prevRecoveryBase = runtime.AbandonedCheckout.RecoveryUrlBase;
            try
            {
                runtime.Merchello.Store.WebsiteUrl = "https://shop.example.com/uk";
                runtime.AbandonedCheckout.RecoveryUrlBase = "/checkout/recover";

                var basket = new Basket { Id = Guid.NewGuid(), StoreId = ukStore.Id, Currency = "GBP", CurrencySymbol = "£" };
                _fixture.DbContext.Baskets.Add(basket);
                var abandoned = new AbandonedCheckout
                {
                    Id = Guid.NewGuid(),
                    StoreId = ukStore.Id,
                    BasketId = basket.Id,
                    Email = "uk-buyer@example.com",
                    Status = AbandonedCheckoutStatus.Abandoned,
                    DateCreated = DateTime.UtcNow.AddHours(-3),
                    LastActivityUtc = DateTime.UtcNow.AddHours(-2),
                    DateAbandoned = DateTime.UtcNow.AddHours(-2),
                    BasketTotal = 50m,
                    CurrencyCode = "GBP",
                    CurrencySymbol = "£"
                };
                _fixture.DbContext.AbandonedCheckouts.Add(abandoned);
                await _fixture.DbContext.SaveChangesAsync();

                var recoveryLink = await abandonedService.GenerateRecoveryLinkAsync(abandoned.Id, forceRegenerate: true);
                recoveryLink.ShouldStartWith("https://shop.example.com/uk/checkout/recover/");

                var emailConfig = new Core.Email.Models.EmailConfiguration
                {
                    Id = Guid.NewGuid(),
                    StoreId = ukStore.Id,
                    Name = "UK Abandoned First",
                    Topic = Constants.EmailTopics.CheckoutAbandonedFirst,
                    TemplatePath = "AbandonedCartFirst.cshtml",
                    ToExpression = "{{notification.customerEmail}}",
                    SubjectExpression = "Come back",
                    Enabled = true
                };
                _fixture.DbContext.EmailConfigurations.Add(emailConfig);
                await _fixture.DbContext.SaveChangesAsync();

                var resend = await abandonedService.ResendRecoveryEmailAsync(abandoned.Id);
                resend.Success.ShouldBeTrue();
                captured.ShouldNotBeNull();
                captured!.RecoveryLink.ShouldStartWith("https://shop.example.com/uk/checkout/recover/");
                captured.UnsubscribeLink.ShouldNotBeNull();
                captured.UnsubscribeLink!.ShouldStartWith("https://shop.example.com/uk/checkout/recovery/unsubscribe?token=");
            }
            finally
            {
                runtime.Merchello.Store.WebsiteUrl = prevWebsiteUrl;
                runtime.AbandonedCheckout.RecoveryUrlBase = prevRecoveryBase;
            }
        }
    }

    [Fact]
    public async Task S07_08_DraftOrderPaymentLinkAndDigitalDownloadUrl_HandlePathPrefixMultiStoreCorrectly()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var storeSettingsService = _fixture.GetService<IMerchelloStoreSettingsService>();
        var draftOrderService = _fixture.GetService<IDraftOrderService>();
        var digitalProductService = _fixture.GetService<IDigitalProductService>();

        var ukStoreResult = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "uk-draft-b28",
            DisplayName = "UK Draft Store B28"
        });
        ukStoreResult.Success.ShouldBeTrue();
        var ukStore = ukStoreResult.ResultObject!;

        using (storeContext.BeginScope(ukStore.Id, ukStore.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync();
            var prevWebsiteUrl = runtime.Merchello.Store.WebsiteUrl;
            try
            {
                runtime.Merchello.Store.WebsiteUrl = "https://shop.example.com/uk";

                var createResult = await draftOrderService.CreateAsync(new CreateDraftOrderDto
                {
                    CustomerEmail = "buyer@uk.example.com",
                    CurrencyCode = "GBP",
                    LineItems =
                    [
                        new CreateDraftOrderLineItemDto
                        {
                            Name = "Custom Widget",
                            Sku = "UK-WIDGET-1",
                            Quantity = 1,
                            UnitPrice = 25m
                        }
                    ]
                });
                createResult.Success.ShouldBeTrue();
                var draft = createResult.ResultObject!;

                // Even if backoffice passes admin host as BaseOriginUrl, Store B's configured WebsiteUrl with /uk MUST win
                var linkResult = await draftOrderService.GeneratePaymentLinkAsync(new GenerateDraftPaymentLinkParameters
                {
                    DraftOrderId = draft.Id,
                    BaseOriginUrl = "https://admin.example.com"
                });
                linkResult.Success.ShouldBeTrue();
                linkResult.ResultObject!.PaymentLinkUrl.ShouldBe($"https://shop.example.com/uk/checkout/draft/{linkResult.ResultObject.Token}");

                // Verify DraftOrderCheckoutController redirects to /uk/checkout when path prefix is stashed
                var httpContext = new DefaultHttpContext();
                httpContext.Items[StoreRoutingHelper.StashedPathPrefixItemKey] = "/uk";
                var draftController = new DraftOrderCheckoutController(
                    draftOrderService,
                    _fixture.GetService<ICheckoutService>(),
                    _fixture.GetService<ICheckoutSessionService>(),
                    _fixture.GetService<Core.Accounting.Factories.LineItemFactory>(),
                    _fixture.GetService<ICurrencyService>(),
                    Options.Create(new MerchelloSettings { EnableCheckout = true }),
                    storeSettingsService: storeSettingsService,
                    storeContext: storeContext)
                {
                    ControllerContext = new ControllerContext { HttpContext = httpContext }
                };

                var previewResult = await draftController.GetDraftPreview(linkResult.ResultObject.Token);
                var okPreview = previewResult.ShouldBeOfType<OkObjectResult>();
                var landingUrl = okPreview.Value!.GetType().GetProperty("landingUrl")!.GetValue(okPreview.Value)!.ToString();
                landingUrl.ShouldBe("/uk/checkout");

                // Digital download URL MUST use origin root (/api/merchello/downloads/{token}), never /uk/api/merchello/downloads/{token}
                var dataBuilder = _fixture.CreateDataBuilder();
                var invoice = dataBuilder.CreateInvoice(total: 10m);
                invoice.StoreId = ukStore.Id;
                await dataBuilder.SaveChangesAsync();

                var dlLink = new Core.DigitalProducts.Models.DownloadLink
                {
                    Id = Guid.NewGuid(),
                    InvoiceId = invoice.Id,
                    LineItemId = Guid.NewGuid(),
                    CustomerId = invoice.CustomerId,
                    MediaId = Guid.NewGuid().ToString(),
                    FileName = "guide.pdf",
                    Token = "signed-token-abc"
                };
                _fixture.DbContext.DownloadLinks.Add(dlLink);
                await _fixture.DbContext.SaveChangesAsync();

                var fetchedLinks = await digitalProductService.GetInvoiceDownloadsAsync(invoice.Id);
                fetchedLinks.Count.ShouldBe(1);
                fetchedLinks[0].DownloadUrl.ShouldBe("https://shop.example.com/api/merchello/downloads/signed-token-abc");
            }
            finally
            {
                runtime.Merchello.Store.WebsiteUrl = prevWebsiteUrl;
            }
        }
    }

    [Fact]
    public async Task S11_12_UcpUrls_PreserveStorePrefixForStorefrontLinksWhileKeepingRestApiHostRooted()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var storeSettingsService = _fixture.GetService<IMerchelloStoreSettingsService>();
        var adapter = _fixture.GetService<ICommerceProtocolAdapter>();
        var orderMapper = _fixture.GetService<Core.Protocols.UCP.Services.Interfaces.IUcpOrderMapper>();

        var ukStoreResult = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "uk-ucp-b28",
            DisplayName = "UK UCP Store B28"
        });
        ukStoreResult.Success.ShouldBeTrue();
        var ukStore = ukStoreResult.ResultObject!;

        using (storeContext.BeginScope(ukStore.Id, ukStore.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync();
            var prevWebsiteUrl = runtime.Merchello.Store.WebsiteUrl;
            var prevUcpBaseUrl = runtime.Ucp.PublicBaseUrl;
            try
            {
                runtime.Merchello.Store.WebsiteUrl = "https://shop.example.com/uk";
                runtime.Ucp.PublicBaseUrl = "https://shop.example.com/uk";

                // Manifest REST endpoint stays host-rooted (/api/v1) matching Ucp*Controller route templates
                var manifest = await adapter.GenerateManifestAsync() as UcpManifest;
                manifest.ShouldNotBeNull();
                manifest!.Ucp.Services[UcpServiceNames.Shopping][0].Endpoint
                    .ShouldBe("https://shop.example.com/api/v1");

                // Order permalink preserves /uk path prefix
                var dataBuilder = _fixture.CreateDataBuilder();
                var invoice = dataBuilder.CreateInvoice(total: 50m);
                invoice.StoreId = ukStore.Id;
                await dataBuilder.SaveChangesAsync();

                var mappedOrder = orderMapper.MapInvoiceToUcpOrder(invoice, ProtocolVersions.CurrentUcpVersion, "https://shop.example.com/uk");
                var mappedNode = System.Text.Json.JsonSerializer.SerializeToNode(mappedOrder);
                var permalink = mappedNode?["permalink_url"]?.GetValue<string>();
                permalink.ShouldBe($"https://shop.example.com/uk/order/{invoice.Id}");

                // CheckoutProtocolStateService emits /uk/checkout/{basketId} for ContinueUrl
                var protocolStateService = _fixture.GetService<ICheckoutProtocolStateService>();
                var checkoutService = _fixture.GetService<ICheckoutService>();
                var basket = checkoutService.CreateBasket("GBP", "£");
                await checkoutService.SaveBasketAsync(new Core.Checkout.Services.Parameters.SaveBasketParameters { Basket = basket });
                var state = await protocolStateService.GetSessionStateAsync(new GetSessionStateParameters { BasketId = basket.Id });
                state.ShouldNotBeNull();
                state!.ContinueUrl.ShouldBe($"/uk/checkout/{basket.Id}");
            }
            finally
            {
                runtime.Merchello.Store.WebsiteUrl = prevWebsiteUrl;
                runtime.Ucp.PublicBaseUrl = prevUcpBaseUrl;
            }
        }
    }

    [Fact]
    public async Task S04_13_And_CheckoutContentFinder_HandlePrefixedPostPurchaseAndExcludedSubRoutes()
    {
        StoreRoutingHelper.IsPostPurchaseRedirect("/checkout/post-purchase/123").ShouldBeTrue();
        StoreRoutingHelper.IsPostPurchaseRedirect("/uk/checkout/post-purchase/123").ShouldBeTrue();
        StoreRoutingHelper.IsPostPurchaseRedirect("/en/uk/checkout/post-purchase/123?x=1").ShouldBeTrue();
        StoreRoutingHelper.IsPostPurchaseRedirect("/uk/checkout/confirmation/123").ShouldBeFalse();
        StoreRoutingHelper.IsPostPurchaseRedirect("//evil.com/checkout/post-purchase/123").ShouldBeFalse();
        StoreRoutingHelper.IsPostPurchaseRedirect("https://evil.com/checkout/post-purchase/123").ShouldBeFalse();

        // CheckoutContentFinder must NOT swallow /eu/checkout/reset-password, /eu/checkout/draft/{tok}, or /eu/checkout/recovery/unsubscribe
        var finder = new CheckoutContentFinder(NullLogger<CheckoutContentFinder>.Instance);
        foreach (var excludedPath in new[]
        {
            "checkout/reset-password",
            "checkout/draft/abc123",
            "checkout/recovery/unsubscribe"
        })
        {
            var reqMock = new Mock<IPublishedRequestBuilder>();
            reqMock.Setup(r => r.AbsolutePathDecoded).Returns(excludedPath);
            var matched = await finder.TryFindContent(reqMock.Object);
            matched.ShouldBeFalse($"CheckoutContentFinder should not intercept {excludedPath}");
        }
    }
}
