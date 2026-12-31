using System.IO;
using System.Linq;
using System.Net.Http;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Handlers;
using Merchello.Core.Accounting.Handlers.Interfaces;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.ApiKeys.Factories;
using Merchello.Core.ApiKeys.Services;
using Merchello.Core.ApiKeys.Services.Interfaces;
using Merchello.Core.Auditing.Factories;
using Merchello.Core.Auditing.Handlers;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Auditing.Services;
using Merchello.Core.Auditing.Services.Interfaces;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.BackInStock.Factories;
using Merchello.Core.BackInStock.Handlers;
using Merchello.Core.BackInStock.Services;
using Merchello.Core.BackInStock.Services.Interfaces;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.Payments;
using Merchello.Core.Protocols.Payments.Interfaces;
using Merchello.Core.Protocols.Services;
using Merchello.Core.Protocols.Services.Interfaces;
using Merchello.Core.Protocols.Webhooks;
using Merchello.Core.Protocols.Webhooks.Interfaces;
using Merchello.Core.Protocols.UCP;
using Merchello.Core.Protocols.UCP.Handlers;
using Merchello.Core.Protocols.UCP.Services;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
using Merchello.Core.Shared.Reflection;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Handlers;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Strategies;
using Merchello.Core.Checkout.Strategies.Interfaces;
using Merchello.Core.Checkout.Strategies.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Factories;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.DigitalProducts.Factories;
using Merchello.Core.DigitalProducts.Handlers;
using Merchello.Core.DigitalProducts.Models;
using Merchello.Core.DigitalProducts.Services;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.Discounts.Factories;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services;
using Merchello.Core.Discounts.Services.Calculators;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.DraftOrders.Handlers;
using Merchello.Core.DraftOrders.Factories;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.DraftOrders.Services;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.GiftCards.Factories;
using Merchello.Testing.Host;
using Merchello.Tests.TestInfrastructure.Databases;
using Merchello.Core.GiftCards.Handlers;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.GiftCards.Services;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.DataSync;
using Merchello.Core.DataSync.Adapters;
using Merchello.Core.DataSync.Adapters.Interfaces;
using Merchello.Core.DataSync.Factories;
using Merchello.Core.DataSync.Services;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Processors;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Tests.DataSync;
using Merchello.Core.Email;
using Merchello.Core.Email.Attachments;
using Merchello.Core.Email.Handlers;
using Merchello.Core.Email.Interfaces;
using Merchello.Core.Email.Models;
using Merchello.Core.Email.Services;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Services;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Localization.Dtos;
using Merchello.Core.Localization.Factories;
using Merchello.Core.Localization.Models;
using Merchello.Core.Localization.Services;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Markets.Factories;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Mcp.Factories;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Handlers;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Handlers;
using Merchello.Core.Products.Models;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Reporting.Services;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Returns.Factories;
using Merchello.Core.Returns.Services;
using Merchello.Core.Returns.Services.Interfaces;
using Merchello.Core.Seo.Factories;
using Merchello.Core.Seo.Handlers;
using Merchello.Core.Seo.Models;
using Merchello.Core.Seo.Services;
using Merchello.Core.Seo.Services.Interfaces;
using Merchello.Core.Reviews.Dtos;
using Merchello.Core.Reviews.Factories;
using Merchello.Core.Reviews.Providers;
using Merchello.Core.Reviews.Providers.Interfaces;
using Merchello.Core.Reviews.Services;
using Merchello.Core.Reviews.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Dtos;
using Merchello.Core.Shipping.Factories;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Storefront.Dtos.Catalog;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Suppliers.Models;
using Merchello.Core.Tax.Services;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Upsells.Factories;
using Merchello.Core.Upsells.Dtos;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.RateLimiting.Models;
using Merchello.Core.Warehouses.Dtos;
using Merchello.Core.Warehouses.Factories;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Locality.Services.Interfaces;
using Microsoft.AspNetCore.Http;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Services;
using Merchello.Core.Webhooks.Handlers;
using Merchello.Core.Webhooks.Services.Interfaces;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Handlers;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Scoping;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// Shared test fixture providing a DI container of real services over an isolated database.
/// The database is SQLite set up as a live store runs it (<see cref="SqliteTestDatabase"/>), so scopes overlap and
/// races are real. <see cref="SqlServerServiceTestFixture"/> runs the same services on SQL Server. To run every
/// test on SQL Server, set <see cref="DatabaseVariable"/> to <c>sqlserver</c>.
/// </summary>
public class ServiceTestFixture : IDisposable
{
    /// <summary>Environment variable that picks the database of this fixture: <c>sqlite</c> (default) or <c>sqlserver</c>.</summary>
    public const string DatabaseVariable = "MERCHELLO_TEST_DATABASE";

    private readonly TestDatabase _database;
    private readonly string _dataSyncFolder = Path.Combine(Path.GetTempPath(), $"merchello-datasync-tests-{Guid.NewGuid():N}");

    private readonly ServiceProvider _serviceProvider;
    private readonly IServiceScope _rootTestScope;
    private readonly MaxLengthEnforcingSaveChangesInterceptor _maxLengthInterceptor = new();
    private MockHttpContextAccessor _mockHttpContextAccessor = null!;

    // Configurable exchange rate cache mock for multi-currency testing
    private Mock<IExchangeRateCache> _exchangeRateCacheMock = null!;

    // Configurable fulfilment provider manager mock for fulfilment testing
    private Mock<IFulfilmentProviderManager> _fulfilmentProviderManagerMock = null!;

    // Configurable payment provider manager mock for payment testing
    private Mock<IPaymentProviderManager> _paymentProviderManagerMock = null!;

    // Configurable tax provider manager mock for tax orchestration testing
    private Mock<ITaxProviderManager> _taxProviderManagerMock = null!;

    // Cache service mock used by services that rely on tagged invalidation.
    private Mock<ICacheService> _cacheServiceMock = null!;

    // Configurable shipping quote service mock for basket shipping quote testing.
    private Mock<IShippingQuoteService> _shippingQuoteServiceMock = null!;

    /// <summary>Notification handlers of the customer's own site. Only <see cref="SiteHandlersFixture"/> runs them.</summary>
    private protected SiteHandlers SiteHandlers => _serviceProvider.GetRequiredService<SiteHandlers>();

    public MerchelloDbContext DbContext { get; private set; } = null!;
    public IServiceProvider ServiceProvider => _rootTestScope.ServiceProvider;

    /// <summary>
    /// Gets the mock HTTP context accessor for test configuration.
    /// Use this to set up session data before tests that require HTTP context.
    /// </summary>
    public MockHttpContextAccessor MockHttpContext => _mockHttpContextAccessor;

    /// <summary>
    /// Gets the mock fulfilment provider manager for test configuration.
    /// Use this to configure fulfilment provider behavior per-test.
    /// </summary>
    public Mock<IFulfilmentProviderManager> FulfilmentProviderManagerMock => _fulfilmentProviderManagerMock;

    /// <summary>
    /// Gets the mock payment provider manager for test configuration.
    /// Use this to configure payment provider behavior per-test.
    /// </summary>
    public Mock<IPaymentProviderManager> PaymentProviderManagerMock => _paymentProviderManagerMock;

    /// <summary>
    /// Gets the mock tax provider manager for tax orchestration test configuration.
    /// </summary>
    public Mock<ITaxProviderManager> TaxProviderManagerMock => _taxProviderManagerMock;

    /// <summary>
    /// Gets the cache service mock for cache-invalidation assertions.
    /// </summary>
    public Mock<ICacheService> CacheServiceMock => _cacheServiceMock;

    /// <summary>
    /// Gets the shipping quote service mock for configuring basket shipping quote responses.
    /// </summary>
    public Mock<IShippingQuoteService> ShippingQuoteServiceMock => _shippingQuoteServiceMock;

    public ServiceTestFixture()
        : this(CreateDefaultDatabase())
    {
    }

    private protected ServiceTestFixture(TestDatabase database, bool hasSiteHandlers = false)
    {
        _database = database;

        var services = new ServiceCollection();

        // Logging
        services.AddLogging(builder => builder.AddDebug().SetMinimumLevel(LogLevel.Debug));
        services.AddMemoryCache();

        // DbContext with SQLite + SQL Server MaxLength parity enforcement
        services.AddDbContext<MerchelloDbContext>(ConfigureDbContext);
        services.AddDbContextFactory<MerchelloDbContext>(ConfigureDbContext);

        DbContext = CreateDbContext();

        // Real transactional + ambient-nested scope provider (S14-02 / S12-10)
        var scopeProvider = _database.CreateScopeProvider(CreateDbContext);
        services.AddSingleton(scopeProvider);

        // Factories
        services.AddSingleton<WarehouseFactory>();
        services.AddSingleton<TaxGroupFactory>();
        services.AddSingleton<ProductTypeFactory>();
        services.AddSingleton<ProductRootFactory>();
        services.AddSingleton<ProductFactory>();
        services.AddSingleton<ProductOptionFactory>();
        services.AddSingleton<ProductTagFactory>();
        services.AddSingleton<ProductCollectionFactory>();
        services.AddSingleton<ShippingOptionFactory>();
        services.AddSingleton<ShipmentFactory>();
        services.AddSingleton<LineItemFactory>();
        services.AddSingleton<AddressFactory>();
        services.AddSingleton<CustomerSegmentFactory>();
        services.AddSingleton<CustomOrderStatusFactory>();
        services.AddSingleton<DocumentTemplateFactory>();
        services.AddSingleton<GiftCardFactory>();
        services.AddSingleton<DraftOrderFactory>();
        services.AddSingleton<MerchelloStoreFactory>();
        services.AddSingleton<MarketFactory>();
        services.AddSingleton<LocalizationTranslationFactory>();

        // Utilities
        services.AddSingleton<SlugHelper>();

        // Settings
        var merchelloSettings = new MerchelloSettings
        {
            StoreCurrencyCode = "USD",
            DefaultShippingCountry = "US",
            DefaultRounding = MidpointRounding.AwayFromZero,
            Store = new StoreSettings
            {
                WebsiteUrl = "https://test.example.com",
                TermsUrl = "https://test.example.com/terms",
                PrivacyUrl = "https://test.example.com/privacy"
            },
            DownloadTokenSecret = "test-download-token-secret-32-chars"
        };
        services.AddSingleton(Options.Create(merchelloSettings));
        services.AddSingleton<IOptionsMonitor<MerchelloSettings>>(
            _ => Mock.Of<IOptionsMonitor<MerchelloSettings>>(m => m.CurrentValue == merchelloSettings));
        services.AddScoped<IStoreContext, StoreContext>();
        services.AddScoped<IMerchelloMultiStoreService, MerchelloMultiStoreService>();

        var upsellSettings = new UpsellSettings
        {
            MaxSuggestionsPerLocation = 3,
            CacheDurationSeconds = 60,
            EventRetentionDays = 30,
            EnablePostPurchase = true,
            PostPurchaseFulfillmentHoldMinutes = 5
        };
        services.AddSingleton(Options.Create(upsellSettings));

        // Currency services (Singleton matching production MerchelloBuilderExtensions.Services.cs)
        services.AddSingleton<ICurrencyService, CurrencyService>();

        // Mock exchange rate cache for testing (default: 1:1 rates, configurable via SetExchangeRate)
        _exchangeRateCacheMock = new Mock<IExchangeRateCache>();
        _exchangeRateCacheMock
            .Setup(x => x.GetRateQuoteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExchangeRateQuote(1m, DateTime.UtcNow, "mock"));
        _exchangeRateCacheMock
            .Setup(x => x.GetRateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(1m);
        services.AddSingleton(_exchangeRateCacheMock.Object);

        // Services
        services.AddScoped<IOrderStatusHandler, DefaultOrderStatusHandler>();
        services.AddScoped<ICustomOrderStatusService, CustomOrderStatusService>();
        services.AddScoped<IDocumentTemplateService, DocumentTemplateService>();
        services.AddScoped<IDocumentHtmlToPdfRenderer, DocumentHtmlToPdfRenderer>();
        services.AddScoped<IOrderDocumentRenderer, PdfOrderDocumentRenderer>();
        services.AddScoped<IOrderExportRenderer, DefaultOrderExportRenderer>();
        services.AddScoped<IPriceFreezerService, PriceFreezerService>();
        services.AddSingleton<IInvoiceNumberGenerator, SequentialInvoiceNumberGenerator>();
        services.AddScoped<IInventoryService, InventoryService>();
        services.AddScoped<IBackorderPromotionService, BackorderPromotionService>();
        services.AddScoped<IWarehouseService, WarehouseService>();
        services.AddScoped<IProductService, ProductService>();
        services.AddScoped<IProductCatalogOpsService, ProductCatalogOpsService>();
        services.AddScoped<IProductTypeService, ProductTypeService>();
        services.AddScoped<IProductCollectionService, ProductCollectionService>();
        services.AddScoped<ISmartCollectionService, SmartCollectionService>();

        // Customer segment services
        services.AddScoped<ISegmentCriteriaEvaluator, SegmentCriteriaEvaluator>();
        services.AddScoped<ICustomerSegmentService, CustomerSegmentService>();

        // Shipping service and its dependencies
        services.AddScoped<IOrderGroupingStrategy, DefaultOrderGroupingStrategy>();

        // Strategy resolver that retains its owning DI scope until disposal (S14-02)
        services.AddSingleton<IOrderGroupingStrategyResolver, FixtureOrderGroupingStrategyResolver>();

        // Notification publisher + handlers (close to production behavior)
        services.AddSingleton<IMerchelloNotificationPublisher, MerchelloNotificationPublisher>();
        RegisterNotificationHandler<InvoiceTimelineHandler>(services);
        RegisterNotificationHandler<AuditTrailHandler>(services);
        RegisterNotificationHandler<EmailNotificationHandler>(services);
        RegisterNotificationHandler<WebhookNotificationHandler>(services);
        RegisterNotificationHandler<DigitalProductPaymentHandler>(services);
        RegisterNotificationHandler<FulfilmentOrderSubmissionHandler>(services);
        RegisterNotificationHandler<FulfilmentHoldReleaseHandler>(services);
        RegisterNotificationHandler<FulfilmentAutoShipmentHandler>(services);
        RegisterNotificationHandler<FulfilmentCancellationHandler>(services);
        RegisterNotificationHandler<FailedRefundFulfilmentHandler>(services);
        RegisterNotificationHandler<AbandonedCheckoutConversionHandler>(services);
        RegisterNotificationHandler<UcpOrderWebhookHandler>(services);
        RegisterNotificationHandler<UcpOrderPlacedHandler>(services);
        RegisterNotificationHandler<UpsellEmailEnrichmentHandler>(services);
        RegisterNotificationHandler<UpsellConversionHandler>(services);
        RegisterNotificationHandler<AutoAddUpsellHandler>(services);
        RegisterNotificationHandler<AutoAddRemovalTracker>(services);
        RegisterNotificationHandler<PaymentPostPurchaseHandler>(services);
        RegisterNotificationHandler<PostPurchaseChargeFailedHandler>(services);
        RegisterNotificationHandler<GiftCardPurchaseFulfilmentHandler>(services);
        RegisterNotificationHandler<GiftCardRefundClawbackHandler>(services);
        RegisterNotificationHandler<BackorderPromotionHandler>(services);
        RegisterNotificationHandler<DraftOrderCheckoutCompletionHandler>(services);
        RegisterNotificationHandler<SmartCollectionSyncNotificationHandler>(services);
        RegisterNotificationHandler<ProductUrlHistoryNotificationHandler>(services);
        services.AddSingleton<SiteHandlers>();
        if (hasSiteHandlers)
        {
            services.AddTransient(typeof(INotificationAsyncHandler<>), typeof(SiteHandler<>));
        }

        // Mock IContentTypeService (Umbraco service used by ProductService for product type rendering)
        var mockContentTypeService = new Mock<IContentTypeService>();
        services.AddSingleton(mockContentTypeService.Object);

        // Mock IMediaService for digital product file lookups
        var mockMediaService = new Mock<IMediaService>();
        mockMediaService
            .Setup(m => m.GetById(It.IsAny<Guid>()))
            .Returns((Guid id) =>
            {
                var mediaMock = new Mock<Umbraco.Cms.Core.Models.IMedia>();
                mediaMock.SetupGet(m => m.Name).Returns($"Media-{id:N}");
                return mediaMock.Object;
            });
        services.AddSingleton(mockMediaService.Object);

        // Mock ApplicationPartManager (used by ProductService for view compilation checks)
        var applicationPartManager = new ApplicationPartManager();
        services.AddSingleton(applicationPartManager);

        // Mock IWebHostEnvironment (used by ProductService for environment info)
        var mockWebHostEnvironment = new Mock<IWebHostEnvironment>();
        mockWebHostEnvironment.Setup(e => e.EnvironmentName).Returns("Test");
        mockWebHostEnvironment.Setup(e => e.ApplicationName).Returns("Merchello.Tests");
        mockWebHostEnvironment.Setup(e => e.ContentRootPath).Returns(Directory.GetCurrentDirectory());
        mockWebHostEnvironment.Setup(e => e.WebRootPath).Returns(Directory.GetCurrentDirectory());
        mockWebHostEnvironment.Setup(e => e.ContentRootFileProvider).Returns(new NullFileProvider());
        mockWebHostEnvironment.Setup(e => e.WebRootFileProvider).Returns(new NullFileProvider());
        services.AddSingleton(mockWebHostEnvironment.Object);
        services.AddSingleton<IHostEnvironment>(sp => sp.GetRequiredService<IWebHostEnvironment>());

        services.AddSingleton<IShippingCostResolver, ShippingCostResolver>();
        services.AddScoped<IShippingOptionEligibilityService, ShippingOptionEligibilityService>();
        services.AddScoped<IShippingService, ShippingService>();
        services.AddScoped<IShipmentService, ShipmentService>();

        // Mock WarehouseProviderConfigService (returns empty configs for tests)
        var warehouseProviderConfigServiceMock = new Mock<IWarehouseProviderConfigService>();
        warehouseProviderConfigServiceMock
            .Setup(s => s.GetByWarehouseAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<WarehouseProviderConfig>());
        services.AddScoped<IWarehouseProviderConfigService>(_ => warehouseProviderConfigServiceMock.Object);
        services.AddScoped<ITaxService, TaxService>();

        // Tax calculation service (P1 tests)
        services.AddScoped<ITaxCalculationService, TaxCalculationService>();

        // Webhook settings
        var webhookSettings = new WebhookSettings
        {
            MaxRetries = 3,
            RetryDelaysSeconds = [60, 300, 900],
            DefaultTimeoutSeconds = 30
        };
        services.AddSingleton(Options.Create(webhookSettings));

        // Mock HTTP client factory for webhook delivery
        var httpClientFactoryMock = new Mock<IHttpClientFactory>();
        var mockHandler = new MockHttpMessageHandler();
        var httpClient = new HttpClient(mockHandler) { BaseAddress = new Uri("https://test.example.com") };
        httpClientFactoryMock.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(httpClient);
        services.AddSingleton(httpClientFactoryMock.Object);
        services.AddSingleton(mockHandler); // Expose for test configuration

        // Webhook services (P4 tests)
        services.AddScoped<IWebhookTopicRegistry, WebhookTopicRegistry>();
        services.AddScoped<IWebhookDispatcher, WebhookDispatcher>();
        services.AddScoped<Core.Webhooks.Services.Interfaces.IWebhookService, Core.Webhooks.Services.WebhookService>();

        // Email settings
        var emailSettings = new EmailSettings
        {
            DefaultFromAddress = "test@example.com",
            MaxRetries = 3,
            RetryDelaysSeconds = [60, 300, 900]
        };
        services.AddSingleton(Options.Create(emailSettings));

        // Mock IEmailSender for email delivery (using non-obsolete overload with expires parameter)
        var emailSenderMock = new Mock<Umbraco.Cms.Core.Mail.IEmailSender>();
        emailSenderMock.Setup(x => x.CanSendRequiredEmail()).Returns(true);
        emailSenderMock.Setup(x => x.SendAsync(
                It.IsAny<Umbraco.Cms.Core.Models.Email.EmailMessage>(),
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<TimeSpan?>()))
            .Returns(Task.CompletedTask);
        services.AddSingleton(emailSenderMock.Object);

        // Email services (P5 tests)
        services.AddSingleton<IEmailTopicRegistry, EmailTopicRegistry>();
        services.AddSingleton<ICompiledEmailTemplateProvider, Merchello.Email.Services.RazorCompiledEmailTemplateProvider>();
        services.AddSingleton<IEmailTemplateDiscoveryService, EmailTemplateDiscoveryService>();
        services.AddScoped<IEmailAttachmentResolver, EmailAttachmentResolver>();
        services.AddSingleton<IEmailAttachmentStorageService, EmailAttachmentStorageService>();
        services.AddScoped<IEmailTokenResolver, EmailTokenResolver>();
        services.AddSingleton<IMjmlCompiler, MjmlCompiler>();
        services.AddSingleton<IEmailContentSanitizer, EmailContentSanitizer>();
        services.AddScoped<ICustomEmailCopyRenderer, CustomEmailCopyRenderer>();
        services.AddScoped<IEmailConfigurationService, EmailConfigurationService>();
        services.AddScoped<IEmailStarterPresetsService, EmailStarterPresetsService>();
        services.AddSingleton<IEmailTemplateRenderer, StubEmailTemplateRenderer>();
        services.AddSingleton<ISampleNotificationFactory, SampleNotificationFactory>();
        services.AddScoped<IEmailService, EmailService>();

        // Invoice/Checkout service dependencies (P2/P3 tests)

        // Additional factories
        services.AddSingleton<InvoiceFactory>();
        services.AddSingleton<OrderFactory>();
        services.AddSingleton<CustomerFactory>();
        services.AddSingleton<CustomerAddressFactory>();
        services.AddSingleton<PaymentFactory>();
        services.AddSingleton<InventoryMovementFactory>();
        services.AddSingleton<DiscountFactory>();
        services.AddSingleton<ReturnFactory>();
        services.AddScoped<IReturnService, ReturnService>();
        services.AddSingleton<UrlRedirectFactory>();
        services.AddSingleton<ProductUrlHistoryFactory>();
        services.AddScoped<IUrlRedirectService, UrlRedirectService>();
        services.AddScoped<IProductSitemapService, ProductSitemapService>();
        services.AddSingleton<DownloadLinkFactory>();
        var auditTrailOptions = new AuditTrailOptions();
        services.AddSingleton(Options.Create(auditTrailOptions));
        services.AddSingleton<IOptionsMonitor<AuditTrailOptions>>(
            _ => Mock.Of<IOptionsMonitor<AuditTrailOptions>>(m => m.CurrentValue == auditTrailOptions));
        services.AddSingleton<AuditTrailEntryFactory>();
        services.AddSingleton<IAuditChangeDetector, AuditChangeDetector>();
        services.AddScoped<IAuditTrailService, AuditTrailService>();
        services.AddSingleton<CommerceApiKeyFactory>();
        services.AddScoped<ICommerceApiKeyService, CommerceApiKeyService>();
        services.AddSingleton<McpOAuthClientFactory>();
        services.AddSingleton<McpOAuthAuthorizeRequestFactory>();
        services.AddSingleton<McpOAuthAuthorizationCodeFactory>();
        services.AddSingleton<McpOAuthGrantFactory>();
        services.AddSingleton<McpApiKeyFactory>();
        services.AddSingleton<McpActionProposalFactory>();
        services.AddSingleton(Options.Create(new McpOptions()));
        services.AddSingleton<IOptionsMonitor<McpOptions>>(
            _ => Mock.Of<IOptionsMonitor<McpOptions>>(m => m.CurrentValue == new McpOptions()));
        services.AddScoped<IMcpAuditService, McpAuditService>();

        // Authorization & refund cap evaluation
        services.AddSingleton(Options.Create(new MerchelloAuthorizationOptions()));
        services.AddSingleton<IOptionsMonitor<MerchelloAuthorizationOptions>>(
            _ => Mock.Of<IOptionsMonitor<MerchelloAuthorizationOptions>>(
                m => m.CurrentValue == new MerchelloAuthorizationOptions()));
        services.AddSingleton<IMerchelloPermissionEvaluator, MerchelloPermissionEvaluator>();
        services.AddScoped<IRefundAuthorizationService, RefundAuthorizationService>();

        var abandonedCheckoutSettings = new AbandonedCheckoutSettings
        {
            RecoveryUrlBase = "https://example.com/checkout/recover"
        };
        services.AddSingleton(Options.Create(abandonedCheckoutSettings));

        // DataSync (Store Migration & Import Studio)
        var runtimeSettings = new MerchelloStoreRuntimeSettings
        {
            Merchello = merchelloSettings,
            AbandonedCheckout = abandonedCheckoutSettings,
            Email = emailSettings
        };
        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock
            .Setup(s => s.GetRuntimeSettings())
            .Returns(runtimeSettings);
        storeSettingsMock
            .Setup(s => s.TryGetCachedRuntimeSettings())
            .Returns(runtimeSettings);
        storeSettingsMock
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(runtimeSettings);
        services.AddSingleton(storeSettingsMock.Object);
        services.AddSingleton(Options.Create(new DataSyncSettings
        {
            ArtifactStoragePath = _dataSyncFolder
        }));
        services.AddSingleton<DataSyncSessionFactory>();
        services.AddSingleton<DataSyncRunFactory>();
        services.AddSingleton<DataSyncIssueFactory>();
        services.AddSingleton<DataSyncRunRecordFactory>();
        services.AddSingleton<DataSyncMappingPresetFactory>();
        services.AddSingleton<IDataSyncQueueSignal, DataSyncQueueSignal>();
        services.AddSingleton<IDataSyncCsvEngine, DataSyncCsvEngine>();
        services.AddSingleton<IDataSyncProgressNotifier, NoOpDataSyncProgressNotifier>();
        services.AddScoped<IDataSyncArtifactService, DataSyncArtifactService>();
        services.AddSingleton<IDataSyncMediaService, StubDataSyncMediaService>();
        services.AddScoped<IDataSyncValidator, DataSyncValidator>();
        services.AddScoped<IImportSourceAdapter, ShopifyCsvSourceAdapter>();
        services.AddScoped<IImportSourceAdapter, MerchelloExtendedCsvSourceAdapter>();
        services.AddScoped<IImportSourceAdapter, GenericCsvSourceAdapter>();
        services.AddScoped<IImportSourceAdapter, ShopifyAdminApiSourceAdapter>();
        services.AddScoped<IImportSourceAdapter, ReviewsCsvSourceAdapter>();
        services.AddScoped<IDataSyncEntityProcessor, ProductDataSyncProcessor>();
        services.AddScoped<IDataSyncEntityProcessor, InventoryDataSyncProcessor>();
        services.AddScoped<IDataSyncEntityProcessor, CustomerDataSyncProcessor>();
        services.AddScoped<IDataSyncEntityProcessor, OrderDataSyncProcessor>();
        services.AddScoped<IDataSyncEntityProcessor, ShippingDataSyncProcessor>();
        services.AddScoped<IDataSyncEntityProcessor, ReviewDataSyncProcessor>();
        services.AddScoped<IDataSyncService, DataSyncService>();

        // Reviews subsystem
        services.AddSingleton<IProviderSettingsProtector, PassthroughProviderSettingsProtector>();
        var mediaUrlResolverMock = new Mock<IMediaUrlResolver>();
        mediaUrlResolverMock
            .Setup(x => x.ResolveMediaUrl(It.IsAny<Guid?>()))
            .Returns((Guid? key) => key.HasValue ? $"/media/{key.Value:N}.jpg" : null);
        mediaUrlResolverMock
            .Setup(x => x.ResolveMediaUrl(It.IsAny<string?>()))
            .Returns((string? key) => string.IsNullOrWhiteSpace(key) ? null : key.StartsWith('/') ? key : $"/media/{key}.jpg");
        services.AddSingleton(mediaUrlResolverMock.Object);
        services.AddSingleton<ReviewFactory>();
        services.AddScoped<IReviewPhotoService, ReviewPhotoService>();
        services.AddScoped<IReviewProviderManager, ReviewProviderManager>();
        services.AddScoped<IReviewService, ReviewService>();
        services.AddScoped<IDsarExportContributor, ReviewsDsarExportContributor>();

        // Additional services
        services.AddScoped<ILineItemService, LineItemService>();
        services.AddScoped<IBasketCleanupService, BasketCleanupService>();
        services.AddScoped<ICustomerService, CustomerService>();
        services.AddScoped<ICustomerProfileService, CustomerProfileService>();
        services.AddScoped<ICustomerAddressService, CustomerAddressService>();
        services.AddScoped<ICustomerAccountService, CustomerAccountService>();
        services.AddScoped<ICustomerOrderVisibilityService, CustomerOrderVisibilityService>();
        services.AddScoped<ICustomerMergeService, CustomerMergeService>();
        services.AddScoped<ICustomerPrivacyService, CustomerPrivacyService>();
        services.AddScoped<IDsarExportContributor, GiftCardDsarExportContributor>();
        services.AddScoped<IDsarExportContributor, DraftOrderDsarExportContributor>();
        services.AddScoped<IReportingService, ReportingService>();
        services.AddScoped<IFinancialReportingService, FinancialReportingService>();
        services.AddScoped<IReportExportService, ReportExportService>();
        services.AddScoped<IDiscountService, DiscountService>();
        services.AddScoped<IDiscountRuleProviderRegistry, DiscountRuleProviderRegistry>();
        services.AddScoped<IDiscountEngine, DiscountEngine>();
        services.AddScoped<IBuyXGetYCalculator, BuyXGetYCalculator>();
        services.AddScoped<PriceAdjusterPipeline>();
        services.AddScoped<IPriceAdjusterPipeline>(sp =>
            new PipelineWithAmountAfterTax(sp.GetRequiredService<PriceAdjusterPipeline>(), () => AmountAfterTax));
        services.AddScoped<IGiftCardService, GiftCardService>();
        services.AddScoped<IPurchasedGiftCardService, PurchasedGiftCardService>();
        services.AddSingleton<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(
            new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());
        services.AddSingleton<BackInStockSubscriptionFactory>();
        services.AddSingleton<IBackInStockNotificationTrigger, BackInStockNotificationTrigger>();
        services.AddScoped<IBackInStockService, BackInStockService>();
        RegisterNotificationHandler<BackInStockTriggerHandler>(services);
        services.AddScoped<IDraftOrderService, DraftOrderService>();
        services.AddScoped<IMarketService, MarketService>();
        services.AddScoped<IPriceListService, PriceListService>();
        services.AddScoped<IPriceResolutionService, PriceResolutionService>();
        services.AddScoped<ICatalogLocalizationService, CatalogLocalizationService>();
        services.AddScoped<ICheckoutLocalizationService, CheckoutLocalizationService>();

        // Milestone P5: Subscriptions, Bundles, Product Adapters, Custom Uploads, Search & Headless Catalog
        services.AddSingleton<Core.Subscriptions.Factories.SubscriptionFactory>();
        services.AddSingleton<Core.Subscriptions.Factories.SellingPlanFactory>();
        services.AddScoped<Core.Subscriptions.Services.Interfaces.ISubscriptionService, Core.Subscriptions.Services.SubscriptionService>();
        services.AddScoped<Core.Subscriptions.Services.Interfaces.ISellingPlanService, Core.Subscriptions.Services.SellingPlanService>();
        services.AddScoped<IDsarExportContributor, Core.Subscriptions.Services.SubscriptionInvoiceDsarExportContributor>();
        services.AddSingleton<ProductBundleFactory>();
        services.AddScoped<IProductBundleService, ProductBundleService>();
        services.AddScoped<IProductAdapter, DefaultDatabaseProductAdapter>();
        services.AddScoped<IProductPricingResolver, DefaultProductPricingResolver>();
        services.AddScoped<ICustomLineItemFileService, CustomLineItemFileService>();
        services.AddSingleton<Core.Search.Providers.Interfaces.ISearchProviderManager, Core.Search.Providers.SearchProviderManager>();
        services.AddScoped<Core.Search.Services.Interfaces.IProductSearchService, Core.Search.Services.ProductSearchService>();
        services.AddScoped<Core.Search.Services.Interfaces.IBackofficeGlobalSearchService, Core.Search.Services.BackofficeGlobalSearchService>();
        services.AddScoped<Core.Storefront.Services.Interfaces.IStorefrontCatalogService, Core.Storefront.Services.StorefrontCatalogService>();

        services.AddScoped<IDigitalProductService, DigitalProductService>();
        services.AddScoped<IInvoiceEditService, InvoiceEditService>();
        services.AddScoped<IOrderOpsService, OrderOpsService>();
        services.AddScoped<IOrderHoldService, OrderHoldService>();

        // Upsells
        services.AddSingleton<UpsellFactory>();
        services.AddScoped<IUpsellService, UpsellService>();
        services.AddScoped<IUpsellRuleNameResolver, UpsellRuleNameResolver>();
        services.AddScoped<IUpsellEngine, UpsellEngine>();
        services.AddScoped<IUpsellContextBuilder, UpsellContextBuilder>();
        services.AddScoped<IPostPurchaseUpsellService, PostPurchaseUpsellService>();
        services.AddSingleton<IUpsellAnalyticsService, UpsellAnalyticsService>();

        // Mock rate limiter (always allows requests for tests)
        var rateLimiterMock = new Mock<IRateLimiter>();
        rateLimiterMock.Setup(x => x.TryAcquire(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<TimeSpan>()))
            .Returns(RateLimitResult.Allowed(1, 10));
        services.AddSingleton(rateLimiterMock.Object);

        // Mock tax provider manager (returns null to use default percentage-based tax)
        _taxProviderManagerMock = new Mock<ITaxProviderManager>();
        _taxProviderManagerMock
            .Setup(x => x.GetActiveProviderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((RegisteredTaxProvider?)null);
        _taxProviderManagerMock
            .Setup(x => x.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.Proportional());
        services.AddSingleton(_taxProviderManagerMock.Object);
        services.AddScoped<ITaxOrchestrationService, TaxOrchestrationService>();

        // Mock shipping provider manager (returns null by default - providers not configured)
        var shippingProviderManagerMock = new Mock<IShippingProviderManager>();
        shippingProviderManagerMock
            .Setup(x => x.GetProviderAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RegisteredShippingProvider?)null);
        shippingProviderManagerMock
            .Setup(x => x.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RegisteredShippingProvider>());
        services.AddSingleton(shippingProviderManagerMock.Object);
        services.AddScoped<IShippingOptionService, ShippingOptionService>();
        services.AddSingleton<IPdfService, PdfService>();

        // Mock payment provider manager with a manual provider that supports refunds
        _paymentProviderManagerMock = new Mock<IPaymentProviderManager>();
        SetupDefaultPaymentProviderManager();
        services.AddSingleton(_paymentProviderManagerMock.Object);

        // Mock payment idempotency service (returns null - no cached results)
        var paymentIdempotencyMock = new Mock<IPaymentIdempotencyService>();
        paymentIdempotencyMock
            .Setup(x => x.GetCachedPaymentResultAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PaymentResult?)null);
        paymentIdempotencyMock
            .Setup(x => x.TryMarkAsProcessingAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        paymentIdempotencyMock
            .Setup(x => x.GetCachedRefundResultAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RefundResult?)null);
        paymentIdempotencyMock
            .Setup(x => x.CachePaymentResult(It.IsAny<string>(), It.IsAny<PaymentResult>()));
        paymentIdempotencyMock
            .Setup(x => x.CacheRefundResult(It.IsAny<string>(), It.IsAny<RefundResult>()));
        paymentIdempotencyMock
            .Setup(x => x.ClearProcessingMarker(It.IsAny<string>()));
        services.AddSingleton(paymentIdempotencyMock.Object);

        // Payment services
        services.AddScoped<IPaymentService, PaymentService>();
        services.AddScoped<IUnconfirmedRefundService, UnconfirmedRefundService>();
        services.AddScoped<IPaymentLinkService, PaymentLinkService>();
        services.AddSingleton<SavedPaymentMethodFactory>();
        services.AddScoped<ISavedPaymentMethodService, SavedPaymentMethodService>();

        // Invoice service (uses Lazy<ICheckoutService> to break circular dependency)
        services.AddScoped<IInvoiceService, InvoiceService>();
        services.AddScoped<IUnpaidInvoiceExpirationService, UnpaidInvoiceExpirationService>();

        // ============================================
        // CheckoutService Dependencies (Part B of Plan)
        // ============================================

        // Mock HTTP Context with session support for checkout tests
        _mockHttpContextAccessor = new MockHttpContextAccessor();
        services.AddSingleton<IHttpContextAccessor>(_mockHttpContextAccessor);

        // Checkout-specific factories
        services.AddSingleton<BasketFactory>();

        // CheckoutSessionService (uses IHttpContextAccessor)
        services.AddScoped<ICheckoutSessionService, CheckoutSessionService>();

        // AbandonedCheckoutService
        services.AddScoped<IAbandonedCheckoutService, AbandonedCheckoutService>();

        // Mock locality catalog (returns list of shippable countries)
        var localityCatalogMock = new Mock<ILocalityCatalog>();
        localityCatalogMock.Setup(x => x.GetCountriesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new CountryInfo("GB", "United Kingdom"),
                new CountryInfo("US", "United States"),
                new CountryInfo("DE", "Germany")
            ]);
        localityCatalogMock.Setup(x => x.GetRegionsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        services.AddSingleton(localityCatalogMock.Object);

        // Mock shipping quote service
        _shippingQuoteServiceMock = new Mock<IShippingQuoteService>();
        SetupDefaultShippingQuoteService();
        services.AddSingleton(_shippingQuoteServiceMock.Object);

        // Use the real shipping cost resolver for integration realism.

        // Mock locations service
        var locationsServiceMock = new Mock<ILocationsService>();
        locationsServiceMock.Setup(x => x.GetAvailableCountriesAsync(
                It.IsAny<GetAvailableCountriesParameters>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<CountryAvailability>());
        locationsServiceMock.Setup(x => x.GetAvailableRegionsAsync(
                It.IsAny<GetAvailableRegionsParameters>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RegionAvailability>());
        services.AddSingleton(locationsServiceMock.Object);

        // Mock checkout member service
        var checkoutMemberServiceMock = new Mock<ICheckoutMemberService>();
        services.AddSingleton(checkoutMemberServiceMock.Object);

        // Mock storefront context service (provides location/currency context for checkout)
        var storefrontContextServiceMock = new Mock<IStorefrontContextService>();
        storefrontContextServiceMock.Setup(x => x.GetBasketAvailabilityAsync(
            It.IsAny<IReadOnlyList<LineItem>>(),
            It.IsAny<string?>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BasketLocationAvailability(true, []));
        services.AddSingleton(storefrontContextServiceMock.Object);

        // Mock currency conversion service
        var currencyConversionServiceMock = new Mock<ICurrencyConversionService>();
        currencyConversionServiceMock.Setup(x => x.Convert(It.IsAny<decimal>(), It.IsAny<decimal>(), It.IsAny<string>()))
            .Returns((decimal amount, decimal rate, string _) => amount * rate);
        currencyConversionServiceMock.Setup(x => x.Format(It.IsAny<decimal>(), It.IsAny<string>()))
            .Returns((decimal amount, string symbol) => $"{symbol}{amount:N2}");
        currencyConversionServiceMock.Setup(x => x.Format(It.IsAny<decimal>(), It.IsAny<string>(), It.IsAny<int>()))
            .Returns((decimal amount, string symbol, int decimals) => $"{symbol}{amount.ToString($"N{decimals}", System.Globalization.CultureInfo.InvariantCulture)}");
        services.AddSingleton(currencyConversionServiceMock.Object);

        // Register CheckoutService and decomposed collaborators
        // Important: This creates a proper Lazy<ICheckoutService> that resolves to the real service
        services.AddScoped<IBasketCalculationService, BasketCalculationService>();
        services.AddScoped<IOrderConfirmationService, OrderConfirmationService>();
        services.AddScoped<IOrderStatusLookupService, OrderStatusLookupService>();
        services.AddScoped<IPresentmentTotalsService, PresentmentTotalsService>();
        services.AddScoped<ICheckoutProtocolStateService, CheckoutProtocolStateService>();
        services.AddScoped<ICheckoutService, CheckoutService>();
        services.AddScoped(sp => new Lazy<ICheckoutService>(() => sp.GetRequiredService<ICheckoutService>()));
        services.AddScoped<ICheckoutDiscountService, CheckoutDiscountService>();
        services.AddScoped(sp => new Lazy<ICheckoutDiscountService>(() => sp.GetRequiredService<ICheckoutDiscountService>()));

        // ============================================
        // UCP Protocol Services (Protocol Integration Tests)
        // ============================================

        // Protocol settings
        var protocolSettings = new ProtocolSettings
        {
            ManifestCacheDurationMinutes = 60,
            RequireHttps = false, // Allow HTTP in tests
            PublicBaseUrl = "https://test.example.com",
            Ucp = new UcpSettings
            {
                Version = ProtocolVersions.CurrentUcpVersion,
                AllowedAgents = ["*"],
                SigningKeyRotationDays = 90,
                Capabilities = new UcpCapabilitySettings
                {
                    Checkout = true,
                    Order = true,
                    IdentityLinking = false,
                    Cart = true,
                    CatalogSearch = true,
                    CatalogLookup = true
                },
                Extensions = new UcpExtensionSettings
                {
                    Discount = true,
                    Fulfillment = true,
                    BuyerConsent = false,
                    Ap2Mandates = false
                }
            }
        };
        services.AddSingleton(Options.Create(protocolSettings));

        // Mock ICacheService (simple pass-through for tests)
        _cacheServiceMock = new Mock<ICacheService>();
        SetupDefaultCacheService();
        services.AddSingleton(_cacheServiceMock.Object);

        // Protocol infrastructure
        services.AddSingleton<ISigningKeyStore, SigningKeyStore>();
        services.AddScoped<IWebhookSigner, WebhookSigner>();
        services.AddScoped<IUcpHttpMessageSigner, UcpHttpMessageSigner>();
        services.AddScoped<IProtocolSessionStore, ProtocolSessionStore>();
        services.AddScoped<IUcpIdempotencyStore, UcpIdempotencyStore>();
        services.AddScoped<IUcpOrderMapper, UcpOrderMapper>();
        services.AddScoped<IUcpWebhookDeliveryService, UcpWebhookDeliveryService>();
        services.AddScoped<IUcpCatalogService, UcpCatalogService>();
        services.AddScoped<IPaymentHandlerExporter, PaymentHandlerExporter>();
        services.AddScoped<Merchello.Core.Protocols.Authentication.Interfaces.IAgentAuthenticator, Merchello.Core.Protocols.Authentication.UcpAgentAuthenticator>();

        // ExtensionManager for protocol adapter and plugin discovery (ensure Merchello.Core is registered). In one step:
        // when two fixtures start together, a check beforehand can add it twice, and every plugin is then found twice.
        AssemblyManager.AddAssembly(typeof(MerchelloDbContext).Assembly);
        services.AddSingleton<ExtensionManager>();

        // UCP Agent Profile Service (required by UCPProtocolAdapter)
        services.AddScoped<IUcpAgentProfileService, UcpAgentProfileService>();

        // Register UCPProtocolAdapter directly (ExtensionManager will discover it)
        services.AddScoped<ICommerceProtocolAdapter, UCPProtocolAdapter>();
        services.AddScoped<ICommerceProtocolManager, CommerceProtocolManager>();

        // ============================================
        // Fulfilment Services (Fulfilment Integration Tests)
        // ============================================

        // Fulfilment settings
        var fulfilmentSettings = new FulfilmentSettings
        {
            PollingIntervalMinutes = 15,
            MaxRetryAttempts = 5,
            RetryDelaysMinutes = [5, 15, 30, 60, 120],
            SyncLogRetentionDays = 30,
            WebhookLogRetentionDays = 7
        };
        services.AddSingleton(Options.Create(fulfilmentSettings));

        // Mock fulfilment provider manager
        var fulfilmentProviderManagerMock = new Mock<IFulfilmentProviderManager>();
        fulfilmentProviderManagerMock
            .Setup(x => x.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RegisteredFulfilmentProvider>());
        fulfilmentProviderManagerMock
            .Setup(x => x.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RegisteredFulfilmentProvider>());
        _fulfilmentProviderManagerMock = fulfilmentProviderManagerMock;
        services.AddSingleton(fulfilmentProviderManagerMock.Object);

        // Fulfilment services (using DbContext directly for tests)
        services.AddScoped<IFulfilmentService, Merchello.Core.Fulfilment.Services.FulfilmentService>();
        services.AddScoped<IFulfilmentSubmissionService, Merchello.Core.Fulfilment.Services.FulfilmentSubmissionService>();
        services.AddScoped<IFulfilmentSyncService, Merchello.Core.Fulfilment.Services.FulfilmentSyncService>();

        _serviceProvider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true
        });
        _rootTestScope = _serviceProvider.CreateScope();
    }

    private static void RegisterNotificationHandler<THandler>(IServiceCollection services)
        where THandler : class
    {
        services.AddScoped<THandler>();

        var handlerInterfaces = typeof(THandler).GetInterfaces()
            .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(INotificationAsyncHandler<>));

        foreach (var handlerInterface in handlerInterfaces)
        {
            // A handler that only runs in tests would hide that real sites never run it.
            StartupNotificationRegistrations.EnsureRegistered(typeof(THandler), handlerInterface.GetGenericArguments()[0]);
            services.AddScoped(handlerInterface, sp => sp.GetRequiredService<THandler>());
        }
    }

    /// <summary>
    /// Sets up the payment provider manager mock with a default manual provider that supports refunds.
    /// Called during construction and from ResetMocks().
    /// </summary>
    private void SetupDefaultPaymentProviderManager()
    {
        var mockPaymentProvider = new Mock<IPaymentProvider>();
        mockPaymentProvider.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "manual",
            DisplayName = "Manual Payment",
            SupportsRefunds = true,
            SupportsPartialRefunds = true
        });
        mockPaymentProvider
            .Setup(p => p.RefundPaymentAsync(It.IsAny<RefundRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RefundRequest req, CancellationToken _) => RefundResult.Successful(
                $"manual_refund_{Guid.NewGuid():N}", req.Amount ?? 0m));
        var registeredManualProvider = new RegisteredPaymentProvider(mockPaymentProvider.Object, null);

        var stripeProviderMock = new Mock<IPaymentProvider>();
        stripeProviderMock.Setup(p => p.Metadata).Returns(new PaymentProviderMetadata
        {
            Alias = "stripe",
            DisplayName = "Stripe",
            SupportsVaultedPayments = true
        });
        var stripeSetting = new PaymentProviderSetting
        {
            ProviderAlias = "stripe",
            DisplayName = "Stripe",
            IsEnabled = true,
            IsVaultingEnabled = true
        };
        var registeredStripeProvider = new RegisteredPaymentProvider(stripeProviderMock.Object, stripeSetting);

        _paymentProviderManagerMock
            .Setup(x => x.GetProviderAsync("manual", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(registeredManualProvider);
        _paymentProviderManagerMock
            .Setup(x => x.GetProviderAsync("stripe", It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(registeredStripeProvider);
        _paymentProviderManagerMock
            .Setup(x => x.GetAvailableProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([registeredManualProvider, registeredStripeProvider]);
        _paymentProviderManagerMock
            .Setup(x => x.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([registeredManualProvider, registeredStripeProvider]);
        _paymentProviderManagerMock
            .Setup(x => x.GetCheckoutPaymentMethodsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PaymentMethodDto>());
        _paymentProviderManagerMock
            .Setup(x => x.GetExpressCheckoutMethodsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PaymentMethodDto>());
        _paymentProviderManagerMock
            .Setup(x => x.GetStandardPaymentMethodsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PaymentMethodDto>());
    }

    /// <summary>
    /// Gives the shop a payment method in its checkout that an AI agent can use too. Without one, each agent session
    /// needs the buyer on the checkout page.
    /// </summary>
    public void OfferPurchaseOrderInCheckout() =>
        _paymentProviderManagerMock
            .Setup(x => x.GetCheckoutPaymentMethodsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new PaymentMethodDto
            {
                ProviderAlias = "manual",
                MethodAlias = "purchaseorder",
                DisplayName = "Purchase Order",
                IntegrationType = PaymentIntegrationType.DirectForm,
                ShowInCheckout = true
            }]);

    /// <summary>
    /// Resets the database to a clean state for test isolation.
    /// Clears the ChangeTracker to prevent stale entity references after database reset.
    /// </summary>
    public void ResetDatabase()
    {
        DbContext.Dispose();

        _database.DeleteAllRows();

        DbContext = CreateDbContext();
        (_rootTestScope?.ServiceProvider.GetService<ISigningKeyStore>() as SigningKeyStore)?.ClearCache();
        UcpAgentProfileService.ClearCachesForTesting();
        ResetStoreContext();
    }

    /// <summary>
    /// Creates a new TestDataBuilder for the current DbContext
    /// </summary>
    public TestDataBuilder CreateDataBuilder() => new(DbContext, GetService<ICurrencyService>());

    /// <summary>
    /// Gets a service from the DI container
    /// </summary>
    public T GetService<T>() where T : notnull => _rootTestScope.ServiceProvider.GetRequiredService<T>();

    /// <summary>
    /// Creates a new scope for test operations
    /// </summary>
    public IServiceScope CreateScope() => _serviceProvider.CreateScope();

    /// <summary>
    /// Configure the exchange rate for a specific currency pair.
    /// Rate direction is presentment → store (e.g., GBP→USD means 1 GBP = rate USD).
    /// Call this before creating invoices in multi-currency tests.
    /// </summary>
    /// <param name="fromCurrency">Presentment currency code (customer's currency)</param>
    /// <param name="toCurrency">Store currency code</param>
    /// <param name="rate">Exchange rate (1 fromCurrency = rate toCurrency)</param>
    public void SetExchangeRate(string fromCurrency, string toCurrency, decimal rate)
    {
        _exchangeRateCacheMock
            .Setup(x => x.GetRateQuoteAsync(fromCurrency, toCurrency, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExchangeRateQuote(rate, DateTime.UtcNow, "test-mock"));

        _exchangeRateCacheMock
            .Setup(x => x.GetRateAsync(fromCurrency, toCurrency, It.IsAny<CancellationToken>()))
            .ReturnsAsync(rate);
    }

    /// <summary>
    /// Configures an exchange rate pair to return null (unavailable) for missing-rate fallback tests.
    /// </summary>
    public void SetExchangeRateUnavailable(string fromCurrency, string toCurrency)
    {
        _exchangeRateCacheMock
            .Setup(x => x.GetRateQuoteAsync(fromCurrency, toCurrency, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ExchangeRateQuote?)null);

        _exchangeRateCacheMock
            .Setup(x => x.GetRateAsync(fromCurrency, toCurrency, It.IsAny<CancellationToken>()))
            .ReturnsAsync((decimal?)null);
    }

    /// <summary>
    /// Creates a new DbContext instance that points at the shared test database.
    /// Useful for concurrent test threads where a unique context is required.
    /// </summary>
    public MerchelloDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<MerchelloDbContext>();
        ConfigureDbContext(options);
        return new MerchelloDbContext(options.Options);
    }

    /// <summary>
    /// Creates a scope provider on the shared test database whose DbContexts carry extra EF Core interceptors.
    /// </summary>
    internal IEFCoreScopeProvider<MerchelloDbContext> CreateScopeProvider(params IInterceptor[] interceptors)
        => CreateScopeProvider(options => options.AddInterceptors(interceptors));

    /// <summary>
    /// Creates a scope provider on the shared test database whose DbContexts have other options.
    /// </summary>
    internal IEFCoreScopeProvider<MerchelloDbContext> CreateScopeProvider(Action<DbContextOptionsBuilder> configure)
        => _database.CreateScopeProvider(() =>
        {
            var options = new DbContextOptionsBuilder<MerchelloDbContext>();
            ConfigureDbContext(options);
            configure(options);
            return new MerchelloDbContext(options.Options);
        });

    private void ConfigureDbContext(DbContextOptionsBuilder options)
    {
        _database.Configure(options);
        options.AddInterceptors(_maxLengthInterceptor);
    }

    /// <summary>What an amount adjuster of the shop adds to every total after tax, in store currency. 0 means none.</summary>
    public decimal AmountAfterTax { get; set; }

    /// <summary>
    /// Resets all configurable mocks to their default state.
    /// Call this in test constructors or IAsyncLifetime.InitializeAsync for isolation.
    /// </summary>
    public void ResetMocks()
    {
        AmountAfterTax = 0m;
        SiteHandlers.Clear();

        // Reset exchange rate cache to default 1:1 rates
        _exchangeRateCacheMock.Reset();
        _exchangeRateCacheMock
            .Setup(x => x.GetRateQuoteAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExchangeRateQuote(1m, DateTime.UtcNow, "mock"));
        _exchangeRateCacheMock
            .Setup(x => x.GetRateAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(1m);

        // Reset fulfilment provider manager to empty providers
        _fulfilmentProviderManagerMock.Reset();
        _fulfilmentProviderManagerMock
            .Setup(x => x.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RegisteredFulfilmentProvider>());
        _fulfilmentProviderManagerMock
            .Setup(x => x.GetEnabledProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RegisteredFulfilmentProvider>());

        // Reset payment provider manager to default manual provider
        _paymentProviderManagerMock.Reset();
        SetupDefaultPaymentProviderManager();

        // Reset tax provider manager to default centralized/manual behavior.
        _taxProviderManagerMock.Reset();
        _taxProviderManagerMock
            .Setup(x => x.GetActiveProviderAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((RegisteredTaxProvider?)null);
        _taxProviderManagerMock
            .Setup(x => x.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.Proportional());

        _cacheServiceMock.Reset();
        SetupDefaultCacheService();

        _shippingQuoteServiceMock.Reset();
        SetupDefaultShippingQuoteService();

        // Reset HTTP message handler (clear accumulated requests)
        var mockHandler = _serviceProvider.GetService<MockHttpMessageHandler>();
        mockHandler?.Reset();

        // Clear session state
        _mockHttpContextAccessor.ClearSession();
        ResetStoreContext();

        // Refresh review provider manager cache so provider configurations never leak between tests
        var reviewProviderManager = _rootTestScope?.ServiceProvider.GetService<IReviewProviderManager>();
        reviewProviderManager?.RefreshCache();
    }

    private void ResetStoreContext()
    {
        _mockHttpContextAccessor?.HttpContext?.Items.Remove(StoreContext.HttpContextItemKey);
        _mockHttpContextAccessor?.HttpContext?.Items.Remove(InlineDeliveryBudget.RequestItemKey);
        if (_rootTestScope?.ServiceProvider.GetService<IStoreContext>() is StoreContext sc)
        {
            sc.SetStore(Guid.Empty, Core.Constants.MultiStore.DefaultStoreKey, isDefaultStore: true, isMultiStoreActive: false, isAllStoresScope: false);
        }
    }

    private void SetupDefaultCacheService()
    {
        _cacheServiceMock
            .Setup(x => x.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<object?>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((string _, Func<CancellationToken, Task<object?>> factory, TimeSpan? _, IEnumerable<string>? _, CancellationToken ct) => factory(ct));
        _cacheServiceMock
            .Setup(x => x.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<decimal>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((string _, Func<CancellationToken, Task<decimal>> factory, TimeSpan? _, IEnumerable<string>? _, CancellationToken ct) => factory(ct));
        _cacheServiceMock
            .Setup(x => x.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<List<UpsellRule>>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((string _, Func<CancellationToken, Task<List<UpsellRule>>> factory, TimeSpan? _, IEnumerable<string>? _, CancellationToken ct) => factory(ct));
        _cacheServiceMock
            .Setup(x => x.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<List<Discount>>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((string _, Func<CancellationToken, Task<List<Discount>>> factory, TimeSpan? _, IEnumerable<string>? _, CancellationToken ct) => factory(ct));
        _cacheServiceMock
            .Setup(x => x.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<IReadOnlyList<string>>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((string _, Func<CancellationToken, Task<IReadOnlyList<string>>> factory, TimeSpan? _, IEnumerable<string>? _, CancellationToken ct) => factory(ct));
        _cacheServiceMock
            .Setup(x => x.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<List<MerchelloStore>>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((string _, Func<CancellationToken, Task<List<MerchelloStore>>> factory, TimeSpan? _, IEnumerable<string>? _, CancellationToken ct) => factory(ct));
        _cacheServiceMock
            .Setup(x => x.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<List<Guid>>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((string _, Func<CancellationToken, Task<List<Guid>>> factory, TimeSpan? _, IEnumerable<string>? _, CancellationToken ct) => factory(ct));
        _cacheServiceMock
            .Setup(x => x.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<ReviewSummaryDto>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((string _, Func<CancellationToken, Task<ReviewSummaryDto>> factory, TimeSpan? _, IEnumerable<string>? _, CancellationToken ct) => factory(ct));
        _cacheServiceMock
            .Setup(x => x.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<ProductReviewPageDto>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((string _, Func<CancellationToken, Task<ProductReviewPageDto>> factory, TimeSpan? _, IEnumerable<string>? _, CancellationToken ct) => factory(ct));
        _cacheServiceMock
            .Setup(x => x.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<StoreReviewCarouselDto>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((string _, Func<CancellationToken, Task<StoreReviewCarouselDto>> factory, TimeSpan? _, IEnumerable<string>? _, CancellationToken ct) => factory(ct));
        _cacheServiceMock
            .Setup(x => x.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<List<Market>>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((string _, Func<CancellationToken, Task<List<Market>>> factory, TimeSpan? _, IEnumerable<string>? _, CancellationToken ct) => factory(ct));
        _cacheServiceMock
            .Setup(x => x.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<List<PriceList>>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((string _, Func<CancellationToken, Task<List<PriceList>>> factory, TimeSpan? _, IEnumerable<string>? _, CancellationToken ct) => factory(ct));
        _cacheServiceMock
            .Setup(x => x.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<List<CatalogCollectionDto>>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((string _, Func<CancellationToken, Task<List<CatalogCollectionDto>>> factory, TimeSpan? _, IEnumerable<string>? _, CancellationToken ct) => factory(ct));
        _cacheServiceMock
            .Setup(x => x.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<List<CatalogProductTypeDto>>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((string _, Func<CancellationToken, Task<List<CatalogProductTypeDto>>> factory, TimeSpan? _, IEnumerable<string>? _, CancellationToken ct) => factory(ct));
        _cacheServiceMock
            .Setup(x => x.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<List<CatalogFilterGroupDto>>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((string _, Func<CancellationToken, Task<List<CatalogFilterGroupDto>>> factory, TimeSpan? _, IEnumerable<string>? _, CancellationToken ct) => factory(ct));
        _cacheServiceMock
            .Setup(x => x.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<UrlRedirectService.StoreRedirectLookupTable>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((string _, Func<CancellationToken, Task<UrlRedirectService.StoreRedirectLookupTable>> factory, TimeSpan? _, IEnumerable<string>? _, CancellationToken ct) => factory(ct));
        _cacheServiceMock
            .Setup(x => x.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<ProductSitemapService.SitemapDataset>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((string _, Func<CancellationToken, Task<ProductSitemapService.SitemapDataset>> factory, TimeSpan? _, IEnumerable<string>? _, CancellationToken ct) => factory(ct));
        _cacheServiceMock
            .Setup(x => x.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<ProductSitemapResult>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((string _, Func<CancellationToken, Task<ProductSitemapResult>> factory, TimeSpan? _, IEnumerable<string>? _, CancellationToken ct) => factory(ct));
        _cacheServiceMock
            .Setup(x => x.RemoveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _cacheServiceMock
            .Setup(x => x.RemoveByTagAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
    }

    private void SetupDefaultShippingQuoteService()
    {
        _shippingQuoteServiceMock
            .Setup(x => x.GetQuotesAsync(
                It.IsAny<Basket>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<ShippingRateQuote>());
    }

    public void Dispose()
    {
        DbContext?.Dispose();
        _rootTestScope?.Dispose();
        _serviceProvider?.Dispose();

        _database.Dispose();
        if (Directory.Exists(_dataSyncFolder))
        {
            Directory.Delete(_dataSyncFolder, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>Whether <see cref="DatabaseVariable"/> asks for SQL Server.</summary>
    internal static bool UsesSqlServer => Environment.GetEnvironmentVariable(DatabaseVariable)?.ToLowerInvariant() switch
    {
        null or "" or "sqlite" => false,
        "sqlserver" => true,
        var other => throw new InvalidOperationException($"{DatabaseVariable} must be 'sqlite' or 'sqlserver', not '{other}'.")
    };

    private protected static TestDatabase CreateDefaultDatabase() => UsesSqlServer ? new SqlServerTestDatabase() : new SqliteTestDatabase();

    private sealed class FixtureOrderGroupingStrategyResolver(IServiceScopeFactory scopeFactory)
        : IOrderGroupingStrategyResolver, IDisposable
    {
        private readonly object _lock = new();
        private IServiceScope? _scope;
        private IOrderGroupingStrategy? _strategy;

        public IOrderGroupingStrategy GetStrategy()
        {
            if (_strategy != null)
            {
                return _strategy;
            }

            lock (_lock)
            {
                if (_strategy == null)
                {
                    _scope = scopeFactory.CreateScope();
                    _strategy = _scope.ServiceProvider.GetRequiredService<IOrderGroupingStrategy>();
                }

                return _strategy;
            }
        }

        public IReadOnlyCollection<IOrderGroupingStrategy> GetAvailableStrategies()
            => [GetStrategy()];

        public void Dispose()
        {
            _scope?.Dispose();
            _scope = null;
            _strategy = null;
        }
    }
}
