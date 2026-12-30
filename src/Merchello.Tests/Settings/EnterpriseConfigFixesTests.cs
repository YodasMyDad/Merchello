using System.IO;
using System.Text.Encodings.Web;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Caching.Refreshers;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Data;
using Merchello.Core.DigitalProducts.Factories;
using Merchello.Core.DigitalProducts.Services.Parameters;
using Merchello.Core.Email;
using Merchello.Core.Email.Attachments;
using Merchello.Core.Email.Interfaces;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Base;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.BuiltIn;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Factories;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Warehouses.Factories;
using Merchello.Core.Warehouses.Services;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Core.Webhooks.Dtos;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Models.Enums;
using Merchello.Core.Webhooks.Services;
using Merchello.Core.Webhooks.Services.Interfaces;
using Merchello.Core.Webhooks.Services.Parameters;
using Merchello.Email.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Mail;
using Umbraco.Cms.Core.Models.Email;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Settings;

[Collection("Integration Tests")]
public class EnterpriseConfigFixesTests
{
    private readonly ServiceTestFixture _fixture;

    public EnterpriseConfigFixesTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public void CurrencyService_NegativeAmounts_PlaceMinusSignBeforeSymbol()
    {
        var service = new CurrencyService(Options.Create(new MerchelloSettings()));

        service.FormatWithSymbol(-10.50m, "$", 2).ShouldBe("-$10.50");
        service.FormatWithSymbol(-1000m, "¥", 0).ShouldBe("-¥1,000");
        // Unknown currency has no culture (SymbolBefore = false), so minus stays before the number
        service.FormatAmount(-25.40m, "ZZZ").ShouldBe("-25.40ZZZ");
    }

    [Fact]
    public void EmailSettings_DefaultTemplateViewLocations_CheckHostViewsBeforeRclDefaults()
    {
        var settings = new EmailSettings();

        settings.TemplateViewLocations.Length.ShouldBeGreaterThanOrEqualTo(2);
        settings.TemplateViewLocations[0].ShouldBe("/Views/Emails/{0}.cshtml");
        settings.TemplateViewLocations[1].ShouldBe("/App_Plugins/Merchello/Views/Emails/{0}.cshtml");
    }

    [Fact]
    public async Task EmailService_AppliesDefaultFromName_NullSmtpFallback_AndStoreAddress()
    {
        var configServiceMock = new Mock<IEmailConfigurationService>();
        var tokenResolverMock = new Mock<IEmailTokenResolver>();
        var attachmentResolverMock = new Mock<IEmailAttachmentResolver>();
        var attachmentStorageMock = new Mock<IEmailAttachmentStorageService>();
        var templateRendererMock = new Mock<IEmailTemplateRenderer>();
        var emailSenderMock = new Mock<IEmailSender>();
        emailSenderMock.Setup(x => x.CanSendRequiredEmail()).Returns(true);
        var sampleFactoryMock = new Mock<ISampleNotificationFactory>();

        EmailModel<DummyEmailNotification>? capturedModel = null;
        tokenResolverMock
            .Setup(x => x.ResolveTokens<DummyEmailNotification>(It.IsAny<string>(), It.IsAny<EmailModel<DummyEmailNotification>>()))
            .Returns((string template, EmailModel<DummyEmailNotification> model) =>
            {
                capturedModel = model;
                return template;
            });
        templateRendererMock
            .Setup(x => x.RenderAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<p>Hello</p>");

        EmailMessage? sentMessage = null;
        emailSenderMock
            .Setup(x => x.SendAsync(It.IsAny<EmailMessage>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<TimeSpan?>()))
            .Callback<EmailMessage, string, bool, TimeSpan?>((msg, _, _, _) => sentMessage = msg)
            .Returns(Task.CompletedTask);

        // Case 1: DefaultFromAddress + DefaultFromName formatted properly and Store.Address populated
        var serviceWithFromName = new EmailService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            configServiceMock.Object,
            tokenResolverMock.Object,
            attachmentResolverMock.Object,
            attachmentStorageMock.Object,
            templateRendererMock.Object,
            emailSenderMock.Object,
            sampleFactoryMock.Object,
            Options.Create(new EmailSettings
            {
                DefaultFromAddress = "orders@acme.example",
                DefaultFromName = "Acme Commerce"
            }),
            Options.Create(new MerchelloSettings
            {
                Store = new StoreSettings
                {
                    Name = "Acme Commerce",
                    Address = "10 High Street\nLondon"
                }
            }),
            NullLogger<EmailService>.Instance);

        var config = new EmailConfiguration
        {
            Id = Guid.NewGuid(),
            Name = "Order Confirmation",
            Topic = Constants.EmailTopics.OrderCreated,
            ToExpression = "buyer@example.com",
            SubjectExpression = "Thanks",
            TemplatePath = "OrderConfirmation.cshtml",
            Enabled = true
        };

        var delivery = await serviceWithFromName.QueueDeliveryAsync(config, new DummyEmailNotification());
        delivery.ShouldNotBeNull();
        delivery!.EmailFrom.ShouldBe("\"Acme Commerce\" <orders@acme.example>");
        capturedModel.ShouldNotBeNull();
        capturedModel!.Store.Address.ShouldNotBeNull();
        capturedModel.Store.Address!.AddressOne.ShouldBe("10 High Street, London");

        // Case 2: All From fields blank -> EmailFrom is null so Umbraco SMTP From fallback works
        var serviceWithBlankFrom = new EmailService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            configServiceMock.Object,
            tokenResolverMock.Object,
            attachmentResolverMock.Object,
            attachmentStorageMock.Object,
            templateRendererMock.Object,
            emailSenderMock.Object,
            sampleFactoryMock.Object,
            Options.Create(new EmailSettings { DefaultFromAddress = null, DefaultFromName = null }),
            Options.Create(new MerchelloSettings { Store = new StoreSettings { Name = "Blank From Store", Email = null } }),
            NullLogger<EmailService>.Instance);

        var blankFromDelivery = await serviceWithBlankFrom.QueueDeliveryAsync(config, new DummyEmailNotification());
        blankFromDelivery.ShouldNotBeNull();
        blankFromDelivery!.EmailFrom.ShouldBeNull();

        await serviceWithBlankFrom.DeliverAsync(blankFromDelivery.Id);
        sentMessage.ShouldNotBeNull();
        sentMessage!.From.ShouldBeNull();
    }

    [Fact]
    public void MjmlHelper_ResolvesRelativeLogoAgainstWebsiteUrl_AndRendersAddressTwoAndCountry()
    {
        var services = new ServiceCollection()
            .AddSingleton<IOptions<MerchelloSettings>>(Options.Create(new MerchelloSettings
            {
                Store = new StoreSettings { WebsiteUrl = "https://shop.example.com" }
            }))
            .AddSingleton<IOptions<EmailSettings>>(Options.Create(new EmailSettings()))
            .BuildServiceProvider();

        var httpContext = new DefaultHttpContext { RequestServices = services };
        var htmlHelperMock = new Mock<IHtmlHelper>();
        htmlHelperMock.SetupGet(h => h.ViewContext).Returns(new ViewContext { HttpContext = httpContext });

        var helper = new MjmlHelper(htmlHelperMock.Object);
        var store = new EmailStoreContext
        {
            Name = "My Shop",
            LogoUrl = "/media/logo.png",
            WebsiteUrl = "https://shop.example.com",
            Address = new Address
            {
                AddressOne = "Suite 200",
                AddressTwo = "100 Commerce Way",
                Country = "United Kingdom"
            }
        };

        using var headerWriter = new StringWriter();
        helper.Header(store).WriteTo(headerWriter, HtmlEncoder.Default);
        headerWriter.ToString().ShouldContain("src=\"https://shop.example.com/media/logo.png\"");

        using var footerWriter = new StringWriter();
        helper.Footer(store).WriteTo(footerWriter, HtmlEncoder.Default);
        var footerMjml = footerWriter.ToString();
        footerMjml.ShouldContain("Suite 200");
        footerMjml.ShouldContain("100 Commerce Way");
        footerMjml.ShouldContain("United Kingdom");
    }

    [Fact]
    public void MerchelloCacheRefresher_ResolvePrefixForTag_MapsMismatchedTags()
    {
        MerchelloCacheRefresher.ResolvePrefixForTag(Constants.CacheTags.ExchangeRates)
            .ShouldBe(Constants.CacheKeys.ExchangeRatesPrefix);
        MerchelloCacheRefresher.ResolvePrefixForTag(Constants.CacheTags.ShippingQuotes)
            .ShouldBe(Constants.CacheKeys.ShippingQuotePrefix);
        MerchelloCacheRefresher.ResolvePrefixForTag("protocols")
            .ShouldBe("merchello:protocols:");
        MerchelloCacheRefresher.ResolvePrefixForTag(Constants.CacheTags.StoreSettings)
            .ShouldBeNull();
    }

    [Fact]
    public void DownloadLinkFactory_WhenMaxDownloadsIsNull_UsesDefaultMaxDownloadsPerLink()
    {
        var factory = new DownloadLinkFactory(Options.Create(new MerchelloSettings
        {
            DownloadTokenSecret = "0123456789abcdef0123456789abcdef",
            DefaultMaxDownloadsPerLink = 5,
            DefaultDownloadLinkExpiryDays = 7
        }));

        var link = factory.Create(new CreateDownloadLinkParameters
        {
            InvoiceId = Guid.NewGuid(),
            LineItemId = Guid.NewGuid(),
            CustomerId = Guid.NewGuid(),
            MediaId = Guid.NewGuid().ToString(),
            FileName = "guide.pdf",
            MaxDownloads = null
        });

        link.MaxDownloads.ShouldBe(5);
    }

    [Fact]
    public async Task WebhookService_EncryptsSecretsAtRest_ReadsLegacyPlaintext_AndControllerExposesSecretOnCreateOnly()
    {
        var protectorMock = new Mock<IProviderSettingsProtector>();
        protectorMock.Setup(p => p.IsProtected(It.IsAny<string>())).Returns((string v) => v.StartsWith("enc::"));
        protectorMock.Setup(p => p.Protect(It.IsAny<string>())).Returns((string v) => v.StartsWith("enc::") ? v : $"enc::{v}");
        protectorMock.Setup(p => p.Unprotect(It.IsAny<string>())).Returns((string v) => v.StartsWith("enc::") ? v["enc::".Length..] : v);

        var service = new Merchello.Core.Webhooks.Services.WebhookService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IWebhookTopicRegistry>(),
            new Mock<IWebhookDispatcher>().Object,
            Options.Create(new WebhookSettings()),
            NullLogger<Merchello.Core.Webhooks.Services.WebhookService>.Instance,
            protectorMock.Object);

        var created = await service.CreateSubscriptionAsync(new CreateWebhookSubscriptionParameters
        {
            Name = "Encrypted Hook",
            Topic = Constants.WebhookTopics.OrderCreated,
            TargetUrl = "https://hooks.example.com/orders",
            AuthType = WebhookAuthType.ApiKey,
            AuthHeaderName = "X-Api-Key",
            AuthHeaderValue = "super-secret-token",
            Headers = new Dictionary<string, string> { ["X-Custom"] = "secret-header-val" }
        });

        created.Success.ShouldBeTrue();
        var sub = created.ResultObject!;
        sub.Secret.ShouldNotBeNullOrWhiteSpace();
        sub.Secret.ShouldNotStartWith("enc::");
        sub.AuthHeaderValue.ShouldBe("super-secret-token");
        sub.Headers["X-Custom"].ShouldBe("secret-header-val");

        // Verify persisted DB columns are encrypted at rest
        _fixture.DbContext.ChangeTracker.Clear();
        var rawRow = await _fixture.DbContext.WebhookSubscriptions.AsNoTracking().SingleAsync(w => w.Id == sub.Id);
        rawRow.Secret.ShouldStartWith("enc::");
        rawRow.AuthHeaderValue!.ShouldStartWith("enc::");
        rawRow.Headers["X-Custom"].ShouldStartWith("enc::");

        // Verify legacy plaintext rows remain readable without error
        var legacyRow = new WebhookSubscription
        {
            Id = Guid.NewGuid(),
            Name = "Legacy Plaintext Hook",
            Topic = Constants.WebhookTopics.OrderCreated,
            TargetUrl = "https://hooks.example.com/legacy",
            Secret = "legacy-plain-secret",
            AuthType = WebhookAuthType.BearerToken,
            AuthHeaderValue = "legacy-bearer",
            Headers = new Dictionary<string, string> { ["X-Legacy"] = "plain-val" }
        };
        _fixture.DbContext.WebhookSubscriptions.Add(legacyRow);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var loadedLegacy = await service.GetSubscriptionAsync(legacyRow.Id);
        loadedLegacy.ShouldNotBeNull();
        loadedLegacy!.Secret.ShouldBe("legacy-plain-secret");
        loadedLegacy.AuthHeaderValue.ShouldBe("legacy-bearer");
        loadedLegacy.Headers["X-Legacy"].ShouldBe("plain-val");

        // Verify controller exposes Secret ONCE on create and hides it on list
        var controller = new WebhooksApiController(service, _fixture.GetService<IWebhookTopicRegistry>());
        var createActionResult = await controller.CreateSubscription(new CreateWebhookSubscriptionDto
        {
            Name = "API Created Hook",
            Topic = Constants.WebhookTopics.OrderCreated,
            TargetUrl = "https://hooks.example.com/created"
        }, CancellationToken.None);

        var createdObj = createActionResult.ShouldBeOfType<CreatedResult>();
        var createdDto = createdObj.Value.ShouldBeOfType<WebhookSubscriptionDto>();
        createdDto.Secret.ShouldNotBeNullOrWhiteSpace();

        var listResult = await controller.GetSubscriptions(topic: null, isActive: null, searchTerm: null, ct: CancellationToken.None);
        listResult.Items.ShouldAllBe(i => i.Secret == null);
    }

    [Fact]
    public void PaymentProviderManager_ValidateTestModeKeyConsistency_RejectsMismatchedStripeAndMollieKeys()
    {
        PaymentProviderManager.ValidateTestModeKeyConsistency(
            Constants.PaymentProviders.Aliases.Stripe,
            isTestMode: true,
            """{"secretKey":"sk_live_123"}""").ShouldNotBeNull();

        PaymentProviderManager.ValidateTestModeKeyConsistency(
            Constants.PaymentProviders.Aliases.Stripe,
            isTestMode: false,
            """{"publishableKey":"pk_test_123"}""").ShouldNotBeNull();

        PaymentProviderManager.ValidateTestModeKeyConsistency(
            Constants.PaymentProviders.Aliases.Stripe,
            isTestMode: true,
            """{"secretKey":"sk_test_123","publishableKey":"pk_test_123"}""").ShouldBeNull();

        PaymentProviderManager.ValidateTestModeKeyConsistency(
            "mollie",
            isTestMode: true,
            """{"apiKey":"live_abc123"}""").ShouldNotBeNull();

        PaymentProviderManager.ValidateTestModeKeyConsistency(
            "mollie",
            isTestMode: false,
            """{"apiKey":"test_abc123"}""").ShouldNotBeNull();

        PaymentProviderManager.ValidateTestModeKeyConsistency(
            "mollie",
            isTestMode: false,
            """{"apiKey":"live_abc123"}""").ShouldBeNull();

        PaymentProviderManager.ValidateTestModeKeyConsistency(
            Constants.PaymentProviders.Aliases.TrueLayer,
            isTestMode: true,
            """{"clientId":"live-store-1234"}""").ShouldNotBeNull();

        PaymentProviderManager.ValidateTestModeKeyConsistency(
            Constants.PaymentProviders.Aliases.TrueLayer,
            isTestMode: false,
            """{"clientId":"sandbox-store-1234"}""").ShouldNotBeNull();

        PaymentProviderManager.ValidateTestModeKeyConsistency(
            Constants.PaymentProviders.Aliases.TrueLayer,
            isTestMode: true,
            """{"clientId":"sandbox-store-1234"}""").ShouldBeNull();

        PaymentProviderManager.ValidateTestModeKeyConsistency(
            Constants.PaymentProviders.Aliases.TrueLayer,
            isTestMode: false,
            """{"clientId":"live-store-1234"}""").ShouldBeNull();
    }

    [Fact]
    public void ManualPaymentProvider_KeepsPurchaseOrderVisibleInCheckoutByDefault()
    {
        var provider = new ManualPaymentProvider(new Mock<IInvoiceService>().Object);
        var methods = provider.GetAvailablePaymentMethods();

        var po = methods.Single(m => m.Alias == Constants.PaymentProviders.Aliases.PurchaseOrder);
        po.ShowInCheckoutByDefault.ShouldBeTrue();
    }

    [Fact]
    public async Task ProductService_AndWarehouseService_FilterByProductTypeAlias_AndUseStoreLowStockThreshold()
    {
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var cacheMock = new Mock<ICacheService>();
        cacheMock
            .Setup(x => x.RemoveByTagAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        cacheMock
            .Setup(x => x.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<MerchelloStore?>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((string _, Func<CancellationToken, Task<MerchelloStore?>> factory, TimeSpan? _, IEnumerable<string>? _, CancellationToken ct) => factory(ct));

        var merchelloSettings = new MerchelloSettings();
        var storeSettings = new MerchelloStoreSettingsService(
            scopeProvider,
            cacheMock.Object,
            CreateOptionsMonitor(merchelloSettings),
            CreateOptionsMonitor(new CheckoutSettings()),
            CreateOptionsMonitor(new AbandonedCheckoutSettings()),
            CreateOptionsMonitor(new Merchello.Core.Accounting.InvoiceReminderSettings()),
            CreateOptionsMonitor(new EmailSettings()),
            new Mock<IHttpContextAccessor>().Object,
            new Mock<IMediaUrlResolver>().Object,
            NullLogger<MerchelloStoreSettingsService>.Instance,
            CreateOptionsMonitor(new ProtocolSettings()));

        await storeSettings.SaveStoreConfigurationAsync(new Merchello.Core.Settings.Dtos.StoreConfigurationDto
        {
            Store = new Merchello.Core.Settings.Dtos.StoreConfigurationStorePanelDto
            {
                Name = "Threshold Test Store",
                LowStockThreshold = 8
            }
        });

        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main Hub");
        var shirtsType = builder.CreateProductType("Shirts", "shirts");
        var mugsType = builder.CreateProductType("Mugs", "mugs");
        var shirtRoot = builder.CreateProductRoot("Cotton Shirt", productType: shirtsType);
        builder.AddWarehouseToProductRoot(shirtRoot, warehouse);
        var shirt = builder.CreateProduct("Cotton Shirt M", shirtRoot, price: 25m);
        builder.CreateProductWarehouse(shirt, warehouse, stock: 7, trackStock: true); // <= 8 => LowStock!
        var mugRoot = builder.CreateProductRoot("Coffee Mug", productType: mugsType);
        builder.AddWarehouseToProductRoot(mugRoot, warehouse);
        var mug = builder.CreateProduct("Coffee Mug", mugRoot, price: 12m);
        builder.CreateProductWarehouse(mug, warehouse, stock: 50, trackStock: true);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var productService = new ProductService(
            scopeProvider,
            _fixture.GetService<ProductRootFactory>(),
            _fixture.GetService<ProductFactory>(),
            _fixture.GetService<ProductOptionFactory>(),
            _fixture.GetService<SlugHelper>(),
            _fixture.GetService<IContentTypeService>(),
            _fixture.GetService<ApplicationPartManager>(),
            _fixture.GetService<IWebHostEnvironment>(),
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            Options.Create(merchelloSettings),
            NullLogger<ProductService>.Instance,
            storeSettings);

        var byType = await productService.QueryProducts(new ProductQueryParameters
        {
            ProductTypeAlias = "shirts"
        });
        byType.Items.ShouldHaveSingleItem().Id.ShouldBe(shirt.Id);

        var lowStockProducts = await productService.QueryProducts(new ProductQueryParameters
        {
            StockStatusFilter = ProductStockStatusFilter.LowStock
        });
        lowStockProducts.Items.Select(p => p.Id).ShouldContain(shirt.Id);
        lowStockProducts.Items.Select(p => p.Id).ShouldNotContain(mug.Id);

        var warehouseService = new WarehouseService(
            scopeProvider,
            _fixture.GetService<WarehouseFactory>(),
            _fixture.GetService<ShippingOptionFactory>(),
            productService,
            _fixture.GetService<IMerchelloNotificationPublisher>(),
            NullLogger<WarehouseService>.Instance,
            cacheMock.Object,
            storeSettings);

        var lowStockInventory = await warehouseService.GetWarehouseInventory(warehouse.Id, lowStockOnly: true);
        lowStockInventory.Select(i => i.ProductId).ShouldContain(shirt.Id);
        lowStockInventory.Select(i => i.ProductId).ShouldNotContain(mug.Id);

        var lowStockAcrossStore = await warehouseService.GetLowStockProducts(warehouse.Id);
        lowStockAcrossStore.Select(i => i.ProductId).ShouldContain(shirt.Id);
        lowStockAcrossStore.Select(i => i.ProductId).ShouldNotContain(mug.Id);
    }

    private static IOptionsMonitor<T> CreateOptionsMonitor<T>(T value) where T : class
    {
        var monitor = new Mock<IOptionsMonitor<T>>();
        monitor.Setup(x => x.CurrentValue).Returns(value);
        monitor.Setup(x => x.Get(It.IsAny<string>())).Returns(value);
        return monitor.Object;
    }

    private sealed class DummyEmailNotification : MerchelloNotification
    {
    }
}
