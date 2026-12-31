using Merchello.Authorization.Services;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Handlers;
using Merchello.Core.Accounting.Handlers.Interfaces;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Actions;
using Merchello.Core.Actions.Interfaces;
using Merchello.Core.AddressLookup.Providers;
using Merchello.Core.AddressLookup.Providers.Interfaces;
using Merchello.Core.AddressLookup.Services;
using Merchello.Core.AddressLookup.Services.Interfaces;
using Merchello.Core.ApiKeys.Factories;
using Merchello.Core.ApiKeys.Services;
using Merchello.Core.ApiKeys.Services.Interfaces;
using Merchello.Core.Auditing.Factories;
using Merchello.Core.Auditing.Services;
using Merchello.Core.Auditing.Services.Interfaces;
using Merchello.Core.Authorization.Services;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Caching.Refreshers;
using Merchello.Core.Caching.Services;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Strategies;
using Merchello.Core.Checkout.Strategies.Interfaces;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.ConfigSync.Services.Interfaces;
using Merchello.Core.Customers.Factories;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Seeding;
using Merchello.Core.DataSync.Adapters;
using Merchello.Core.DataSync.Adapters.Interfaces;
using Merchello.Core.DataSync.Factories;
using Merchello.Core.DataSync.Services;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Processors;
using Merchello.DataSync;
using Merchello.Core.Developer.Services;
using Merchello.Core.Developer.Services.Interfaces;
using Merchello.Core.Discounts.Factories;
using Merchello.Core.Discounts.Services;
using Merchello.Core.Discounts.Services.Calculators;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.DraftOrders.Factories;
using Merchello.Core.DraftOrders.Services;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.Localization.Factories;
using Merchello.Core.Localization.Services;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Markets.Factories;
using Merchello.Core.Markets.Services;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Email;
using Merchello.Core.Email.Attachments;
using Merchello.Core.Email.Interfaces;
using Merchello.Core.Email.Services;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.ExchangeRates.Providers;
using Merchello.Core.ExchangeRates.Providers.Interfaces;
using Merchello.Core.ExchangeRates.Services;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.GiftCards.Factories;
using Merchello.Core.GiftCards.Services;
using Merchello.Core.GiftCards.Services.Interfaces;
using Merchello.Core.HealthChecks.Services;
using Merchello.Core.HealthChecks.Services.Interfaces;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Services;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.ProductFeeds.Factories;
using Merchello.Core.ProductFeeds.Services;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.ProductSync.Factories;
using Merchello.Core.ProductSync.Services;
using Merchello.Core.ProductSync.Services.Interfaces;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Authentication;
using Merchello.Core.Protocols.Authentication.Interfaces;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.Payments;
using Merchello.Core.Protocols.Payments.Interfaces;
using Merchello.Core.Protocols.Services;
using Merchello.Core.Protocols.Services.Interfaces;
using Merchello.Core.Protocols.UCP.Services;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
using Merchello.Core.Protocols.Webhooks;
using Merchello.Core.Protocols.Webhooks.Interfaces;
using Merchello.Core.Reporting.Services;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Returns.Factories;
using Merchello.Core.Returns.Services;
using Merchello.Core.Returns.Services.Interfaces;
using Merchello.Core.Seo.Factories;
using Merchello.Core.Seo.Services;
using Merchello.Core.Seo.Services.Interfaces;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.RateLimiting;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.Reflection;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Factories;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Storefront.Services;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Suppliers.Factories;
using Merchello.Core.Suppliers.Services;
using Merchello.Core.Suppliers.Services.Interfaces;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Services;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Upsells.Factories;
using Merchello.Core.Upsells.Services;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upgrade.Services;
using Merchello.Core.Upgrade.Services.Interfaces;
using Merchello.Core.Warehouses.Factories;
using Merchello.Upgrade;
using Merchello.Core.Warehouses.Services;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Webhooks.Services;
using Merchello.Core.Webhooks.Services.Interfaces;
using Merchello.Email.Services;
using Merchello.Factories;
using Merchello.Services;
using Merchello.Tax.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.DependencyInjection;
using Umbraco.Cms.Core.Mail;
using Umbraco.Extensions;

namespace Merchello.DependencyInjection;

internal static partial class MerchelloBuilderExtensions
{
    internal static IUmbracoBuilder AddMerchelloServices(this IUmbracoBuilder builder)
    {
        // =====================================================
        // Infrastructure (Singletons)
        // =====================================================

        builder.Services.AddMemoryCache();

        // Register Merchello cache refresher for distributed cache invalidation
        builder.CacheRefreshers().Add<MerchelloCacheRefresher>();

        builder.Services.TryAddSingleton<IHttpContextAccessor, HttpContextAccessor>();
        builder.Services.AddSingleton<ICacheService, CacheService>();
        builder.Services.AddSingleton<ICurrencyService, CurrencyService>();
        builder.Services.AddSingleton<ICountryCurrencyMappingService, CountryCurrencyMappingService>();
        builder.Services.AddSingleton<ILocalityCatalog, DefaultLocalityCatalog>();
        builder.Services.AddSingleton<ILocalityCacheInvalidator, LocalityCacheInvalidator>();
        builder.Services.AddSingleton<SlugHelper>();

        // Real-time editing presence (SignalR)
        builder.Services.AddSingleton<Presence.Services.Interfaces.IPresenceTrackingService, Presence.Services.PresenceTrackingService>();

        // Authorization & RBAC
        builder.Services.AddSingleton<IMerchelloPermissionEvaluator, MerchelloPermissionEvaluator>();
        builder.Services.AddScoped<IRefundAuthorizationService, RefundAuthorizationService>();
        builder.Services.AddScoped<IMerchelloCurrentUserPermissionService, MerchelloCurrentUserPermissionService>();
        builder.Services.AddSingleton<CommerceApiKeyFactory>();
        builder.Services.AddScoped<ICommerceApiKeyService, CommerceApiKeyService>();

        // =====================================================
        // Factories (Singletons - stateless object creators)
        // =====================================================

        // Checkout & Orders
        builder.Services.AddSingleton<AddressFactory>();
        builder.Services.AddSingleton<BasketFactory>();
        builder.Services.AddSingleton<InvoiceFactory>();
        builder.Services.AddSingleton<LineItemFactory>();
        builder.Services.AddSingleton<OrderFactory>();
        builder.Services.AddSingleton<CustomOrderStatusFactory>();
        builder.Services.AddSingleton<DocumentTemplateFactory>();
        builder.Services.AddSingleton<PaymentFactory>();
        builder.Services.AddSingleton<ShipmentFactory>();

        // Products
        builder.Services.AddSingleton<ProductRootFactory>();
        builder.Services.AddSingleton<ProductFactory>();
        builder.Services.AddSingleton<ProductTypeFactory>();
        builder.Services.AddSingleton<ProductCollectionFactory>();
        builder.Services.AddSingleton<ProductFilterGroupFactory>();
        builder.Services.AddSingleton<ProductFilterFactory>();
        builder.Services.AddSingleton<ProductOptionFactory>();
        builder.Services.AddSingleton<ProductTagFactory>();
        builder.Services.AddSingleton<InventoryMovementFactory>();
        builder.Services.AddSingleton<ProductFeedFactory>();
        builder.Services.AddSingleton<ProductSyncRunFactory>();
        builder.Services.AddSingleton<ProductSyncIssueFactory>();
        builder.Services.AddSingleton<UrlRedirectFactory>();
        builder.Services.AddSingleton<ProductUrlHistoryFactory>();

        // Customers & Compliance Auditing
        builder.Services.AddSingleton<CustomerFactory>();
        builder.Services.AddSingleton<CustomerAddressFactory>();
        builder.Services.AddSingleton<CustomerSegmentFactory>();
        builder.Services.AddSingleton<AuditTrailEntryFactory>();
        builder.Services.AddSingleton<IAuditChangeDetector, AuditChangeDetector>();

        // DataSync (Store Migration & Import Studio)
        builder.Services.AddSingleton<DataSyncSessionFactory>();
        builder.Services.AddSingleton<DataSyncRunFactory>();
        builder.Services.AddSingleton<DataSyncIssueFactory>();
        builder.Services.AddSingleton<DataSyncRunRecordFactory>();
        builder.Services.AddSingleton<DataSyncMappingPresetFactory>();
        builder.Services.AddSingleton<IDataSyncQueueSignal, DataSyncQueueSignal>();
        builder.Services.AddSingleton<IDataSyncCsvEngine, DataSyncCsvEngine>();
        builder.Services.AddSingleton<IDataSyncProgressNotifier, DataSyncSignalRProgressNotifier>();

        // Discounts, Gift Cards & Draft Orders
        builder.Services.AddSingleton<DiscountFactory>();
        builder.Services.AddSingleton<GiftCardFactory>();
        builder.Services.AddSingleton<DraftOrderFactory>();
        builder.Services.AddSingleton<ReturnFactory>();

        // Upsells
        builder.Services.AddSingleton<UpsellFactory>();

        // Other
        builder.Services.AddSingleton<ShippingOptionFactory>();
        builder.Services.AddSingleton<SupplierFactory>();
        builder.Services.AddSingleton<TaxGroupFactory>();
        builder.Services.AddSingleton<WarehouseFactory>();
        builder.Services.AddSingleton<MarketFactory>();
        builder.Services.AddSingleton<LocalizationTranslationFactory>();

        // MCP Server & Guarded Action Proposals
        builder.AddMerchelloMcp();

        // =====================================================
        // Services (Scoped - use DbContext)
        // =====================================================

        // Checkout & Orders
        builder.Services.AddScoped<IBasketCalculationService, BasketCalculationService>();
        builder.Services.AddScoped<IPriceFreezerService, PriceFreezerService>();
        builder.Services.AddScoped<IBasketCleanupService, BasketCleanupService>();
        builder.Services.AddScoped<IOrderConfirmationService, OrderConfirmationService>();
        builder.Services.AddScoped<IOrderStatusLookupService, OrderStatusLookupService>();
        builder.Services.AddScoped<IPresentmentTotalsService, PresentmentTotalsService>();
        builder.Services.AddScoped<ICheckoutProtocolStateService, CheckoutProtocolStateService>();
        builder.Services.AddScoped<ICheckoutService, CheckoutService>();
        builder.Services.AddScoped(sp => new Lazy<ICheckoutService>(() => sp.GetRequiredService<ICheckoutService>()));
        builder.Services.AddScoped<ICheckoutDiscountService, CheckoutDiscountService>();
        builder.Services.AddScoped(sp => new Lazy<ICheckoutDiscountService>(() => sp.GetRequiredService<ICheckoutDiscountService>()));
        builder.Services.AddScoped<IPendingDiscountCodeService, PendingDiscountCodeService>();
        builder.Services.AddScoped<IOrderAttributionService, OrderAttributionService>();
        builder.Services.AddScoped<ICheckoutSessionService, CheckoutSessionService>();
        builder.Services.AddScoped<ICheckoutValidator, CheckoutValidator>();
        builder.Services.AddScoped<IInvoiceService, InvoiceService>();
        builder.Services.TryAddSingleton<IInvoiceNumberGenerator, SequentialInvoiceNumberGenerator>();
        builder.Services.AddScoped<ICustomOrderStatusService, CustomOrderStatusService>();
        builder.Services.AddScoped<IDocumentTemplateService, DocumentTemplateService>();
        builder.Services.AddScoped<IDocumentHtmlToPdfRenderer, DocumentHtmlToPdfRenderer>();
        builder.Services.AddScoped<IOrderDocumentRenderer, PdfOrderDocumentRenderer>();
        builder.Services.AddScoped<IOrderExportRenderer, DefaultOrderExportRenderer>();
        builder.Services.AddScoped<IInvoiceEditService, InvoiceEditService>();
        builder.Services.AddScoped<IOrderOpsService, OrderOpsService>();
        builder.Services.AddScoped<IOrderHoldService, OrderHoldService>();
        builder.Services.AddScoped<IInvoiceReminderService, InvoiceReminderService>();
        builder.Services.AddScoped<IUnpaidInvoiceExpirationService, UnpaidInvoiceExpirationService>();
        builder.Services.AddScoped<ILineItemService, LineItemService>();
        builder.Services.AddScoped<IOrderStatusHandler, DefaultOrderStatusHandler>();
        builder.Services.AddScoped<IOrderGroupingStrategyResolver, OrderGroupingStrategyResolver>();
        builder.Services.AddScoped<DefaultOrderGroupingStrategy>();
        builder.Services.AddScoped<IActionResolver, ActionResolver>();
        builder.Services.AddScoped<IAbandonedCheckoutService, AbandonedCheckoutService>();

        // Customers
        builder.Services.AddScoped<ICustomerService, CustomerService>();
        builder.Services.AddScoped<ICustomerProfileService, CustomerProfileService>();
        builder.Services.AddScoped<ICustomerAddressService, CustomerAddressService>();
        builder.Services.AddScoped<ICustomerAccountService, CustomerAccountService>();
        builder.Services.AddScoped<ICustomerOrderVisibilityService, CustomerOrderVisibilityService>();
        builder.Services.AddScoped<ICustomerSegmentService, CustomerSegmentService>();
        builder.Services.AddScoped<ISegmentCriteriaEvaluator, SegmentCriteriaEvaluator>();
        builder.Services.AddScoped<ICustomerMergeService, CustomerMergeService>();
        builder.Services.AddScoped<ICustomerPrivacyService, CustomerPrivacyService>();
        builder.Services.AddScoped<ICustomerMemberPrivacyService, CustomerMemberPrivacyService>();
        builder.Services.AddScoped<IDsarExportContributor, GiftCardDsarExportContributor>();
        builder.Services.AddScoped<IDsarExportContributor, DraftOrderDsarExportContributor>();

        // Discounts, Gift Cards & Draft Orders
        builder.Services.AddScoped<IDiscountService, DiscountService>();
        builder.Services.AddScoped<IDiscountRuleNameResolver, DiscountRuleNameResolver>();
        builder.Services.AddScoped<IDiscountRuleProviderRegistry, DiscountRuleProviderRegistry>();
        builder.Services.AddScoped<IDiscountEngine, DiscountEngine>();
        builder.Services.AddScoped<IBuyXGetYCalculator, BuyXGetYCalculator>();
        builder.Services.AddScoped<IPriceAdjusterPipeline, PriceAdjusterPipeline>();
        builder.Services.AddScoped<IGiftCardService, GiftCardService>();
        builder.Services.AddScoped<IPurchasedGiftCardService, PurchasedGiftCardService>();
        builder.Services.AddScoped<IDraftOrderService, DraftOrderService>();

        // Upsells
        builder.Services.AddScoped<IUpsellService, UpsellService>();
        builder.Services.AddScoped<IUpsellRuleNameResolver, UpsellRuleNameResolver>();
        builder.Services.AddScoped<IUpsellEngine, UpsellEngine>();
        builder.Services.AddScoped<IUpsellContextBuilder, UpsellContextBuilder>();
        builder.Services.AddSingleton<IUpsellAnalyticsService, UpsellAnalyticsService>();
        builder.Services.AddScoped<IPostPurchaseUpsellService, PostPurchaseUpsellService>();

        // Products & Inventory
        builder.Services.AddScoped<IProductService, ProductService>();
        builder.Services.AddScoped<IProductCatalogOpsService, ProductCatalogOpsService>();
        builder.Services.AddScoped<IProductFilterService, ProductFilterService>();
        builder.Services.AddScoped<IProductTypeService, ProductTypeService>();
        builder.Services.AddScoped<IProductCollectionService, ProductCollectionService>();
        builder.Services.AddScoped<ISmartCollectionService, SmartCollectionService>();
        builder.Services.AddScoped<IUrlRedirectService, UrlRedirectService>();
        builder.Services.AddScoped<IProductSitemapService, ProductSitemapService>();
        builder.Services.AddScoped<IGoogleShoppingCategoryService, GoogleShoppingCategoryService>();
        builder.Services.AddScoped<IInventoryService, InventoryService>();
        builder.Services.AddScoped<IBackorderPromotionService, BackorderPromotionService>();
        builder.Services.AddScoped<IProductFeedService, ProductFeedService>();
        builder.Services.AddScoped<IGoogleProductFeedGenerator, GoogleProductFeedGenerator>();
        builder.Services.AddScoped<IOpenAiProductFeedGenerator, OpenAiProductFeedGenerator>();
        builder.Services.AddScoped<ISocialProductFeedGenerator, SocialProductFeedGenerator>();
        builder.Services.AddScoped<IGooglePromotionFeedGenerator, GooglePromotionFeedGenerator>();
        builder.Services.AddScoped<IProductFeedResolverRegistry, ProductFeedResolverRegistry>();
        builder.Services.AddScoped<IProductFeedMediaUrlResolver, ProductFeedMediaUrlResolver>();
        builder.Services.AddScoped<IProductFeedValueResolver, ProductFeedSupplierResolver>();
        builder.Services.AddScoped<IProductFeedValueResolver, ProductFeedStockStatusResolver>();
        builder.Services.AddScoped<IProductFeedValueResolver, ProductFeedOnSaleResolver>();
        builder.Services.AddScoped<IProductFeedValueResolver, ProductFeedProductTypeResolver>();
        builder.Services.AddScoped<IProductFeedValueResolver, ProductFeedCollectionsResolver>();
        builder.Services.AddScoped<IProductFeedValueResolver, ProductFeedNativeCommerceResolver>();
        builder.Services.AddScoped<IProductFeedValueResolver, ProductFeedBestSellersResolver>();
        builder.Services.AddScoped<IProductFeedValueResolver, ProductFeedSalesRankResolver>();
        builder.Services.AddScoped<IProductFeedValueResolver, ProductFeedMarginTierResolver>();
        builder.Services.AddScoped<IProductFeedValueResolver, ProductFeedPriceTierResolver>();
        builder.Services.AddScoped<IProductFeedValueResolver, ProductFeedDiscountPercentResolver>();
        builder.Services.AddScoped<IProductFeedValueResolver, ProductFeedStockLevelResolver>();
        builder.Services.AddScoped<IProductFeedValueResolver, ProductFeedNewArrivalResolver>();
        builder.Services.AddScoped<IProductFeedValueResolver, ProductFeedHighlightsResolver>();
        builder.Services.AddScoped<IProductFeedValueResolver, ProductFeedExtendedDataResolver>();
        builder.Services.AddScoped<IProductFeedValueResolver, ProductFeedFilterValueResolver>();
        builder.Services.AddScoped<IProductFeedValueResolver, ProductFeedVariantOptionResolver>();
        builder.Services.AddScoped<IProductFeedValueResolver, ProductFeedShippingWeightResolver>();
        builder.Services.AddScoped<IGoogleAutoDiscountService, GoogleAutoDiscountService>();
        builder.Services.AddScoped<IShopifyCsvMapper, ShopifyCsvMapper>();
        builder.Services.AddScoped<IShopifyCsvImportValidator, ShopifyCsvImportValidator>();
        builder.Services.AddScoped<IProductSyncArtifactService, ProductSyncArtifactService>();
        builder.Services.AddScoped<IProductSyncService, ProductSyncService>();

        // DataSync (Store Migration & Import Studio)
        builder.Services.AddScoped<IDataSyncArtifactService, DataSyncArtifactService>();
        builder.Services.AddScoped<IDataSyncMediaService, DataSyncMediaService>();
        builder.Services.AddScoped<IDataSyncValidator, DataSyncValidator>();
        builder.Services.AddScoped<IImportSourceAdapter, ShopifyCsvSourceAdapter>();
        builder.Services.AddScoped<IImportSourceAdapter, MerchelloExtendedCsvSourceAdapter>();
        builder.Services.AddScoped<IImportSourceAdapter, GenericCsvSourceAdapter>();
        builder.Services.AddScoped<IImportSourceAdapter, ShopifyAdminApiSourceAdapter>();
        builder.Services.AddScoped<IImportSourceAdapter, ReviewsCsvSourceAdapter>();
        builder.Services.AddScoped<IDataSyncEntityProcessor, ProductDataSyncProcessor>();
        builder.Services.AddScoped<IDataSyncEntityProcessor, InventoryDataSyncProcessor>();
        builder.Services.AddScoped<IDataSyncEntityProcessor, CustomerDataSyncProcessor>();
        builder.Services.AddScoped<IDataSyncEntityProcessor, OrderDataSyncProcessor>();
        builder.Services.AddScoped<IDataSyncEntityProcessor, ShippingDataSyncProcessor>();
        builder.Services.AddScoped<IDataSyncEntityProcessor, ReviewDataSyncProcessor>();
        builder.Services.AddScoped<IDataSyncService, DataSyncService>();

        // Digital Products
        builder.Services.AddSingleton<Core.DigitalProducts.Factories.DownloadLinkFactory>();
        builder.Services.AddScoped<Core.DigitalProducts.Services.Interfaces.IDigitalProductService, Core.DigitalProducts.Services.DigitalProductService>();

        // Payments
        builder.Services.AddScoped<IPaymentProviderManager, PaymentProviderManager>();
        builder.Services.AddScoped<IPaymentService, PaymentService>();
        builder.Services.AddScoped<IUnconfirmedRefundService, UnconfirmedRefundService>();
        builder.Services.AddScoped<IPaymentLinkService, PaymentLinkService>();
        builder.Services.AddScoped<ISavedPaymentMethodService, SavedPaymentMethodService>();
        builder.Services.AddSingleton<SavedPaymentMethodFactory>();
        builder.Services.AddScoped<IWebhookSecurityService, WebhookSecurityService>();
        builder.Services.AddScoped<IPaymentIdempotencyService, PaymentIdempotencyService>();

        // Shared Services
        builder.Services.AddSingleton<IRateLimiter, AtomicRateLimiter>();
        builder.Services.AddSingleton<ISeedDataInstallationState, SeedDataInstallationState>();
        builder.Services.TryAddSingleton<IMerchelloStartupState, MerchelloStartupState>();
        builder.Services.AddScoped<Filters.CheckoutExceptionFilter>();

        // Shipping
        builder.Services.AddScoped<IShippingProviderManager, ShippingProviderManager>();
        builder.Services.AddScoped<IShippingQuoteService, ShippingQuoteService>();
        builder.Services.AddScoped<IShippingService, ShippingService>();
        builder.Services.AddScoped<IShippingOptionService, ShippingOptionService>();
        builder.Services.AddScoped<IShippingOptionEligibilityService, ShippingOptionEligibilityService>();
        builder.Services.AddScoped<IShipmentService, ShipmentService>();
        builder.Services.AddScoped<IWarehouseProviderConfigService, WarehouseProviderConfigService>();
        builder.Services.AddSingleton<IShippingCostResolver, ShippingCostResolver>();
        builder.Services.AddSingleton<IPostcodeMatcher, PostcodeMatcher>();

        // Fulfilment
        builder.Services.AddSingleton<IFulfilmentRetryTrigger, FulfilmentRetryTrigger>();
        builder.Services.AddScoped<IFulfilmentProviderManager, FulfilmentProviderManager>();
        builder.Services.AddScoped<IFulfilmentService, FulfilmentService>();
        builder.Services.AddScoped<IFulfilmentSubmissionService, FulfilmentSubmissionService>();
        builder.Services.AddScoped<IFulfilmentSyncService, FulfilmentSyncService>();
        builder.Services.AddSingleton<Core.Fulfilment.Providers.SupplierDirect.Csv.SupplierDirectCsvGenerator>();
        builder.Services.AddSingleton<Core.Fulfilment.Providers.SupplierDirect.Transport.IFtpClientFactory, Core.Fulfilment.Providers.SupplierDirect.Transport.FtpClientFactory>();

        // Tax
        builder.Services.AddScoped<ITaxService, TaxService>();
        builder.Services.AddScoped<ITaxProviderManager, TaxProviderManager>();
        builder.Services.AddScoped<ITaxOrchestrationService, TaxOrchestrationService>();
        builder.Services.AddSingleton<ITaxCalculationService, TaxCalculationService>();
        builder.Services.AddSingleton<IProviderSettingsProtector, DataProtectionProviderSettingsProtector>();

        // Address Lookup
        builder.Services.AddScoped<IAddressLookupProviderManager, AddressLookupProviderManager>();
        builder.Services.AddScoped<IAddressLookupService, AddressLookupService>();

        // Reviews & Pluggable Review Providers
        builder.Services.AddSingleton<Core.Reviews.Factories.ReviewFactory>();
        builder.Services.AddScoped<Core.Reviews.Services.Interfaces.IReviewPhotoService, Core.Reviews.Services.ReviewPhotoService>();
        builder.Services.AddScoped<Core.Reviews.Services.Interfaces.IImportedReviewPhotoService, Core.Reviews.Services.ImportedReviewPhotoService>();
        builder.Services.AddScoped<Core.Reviews.Providers.Interfaces.IReviewProviderManager, Core.Reviews.Providers.ReviewProviderManager>();
        builder.Services.AddScoped<Core.Reviews.Services.Interfaces.IReviewService, Core.Reviews.Services.ReviewService>();
        builder.Services.AddScoped<Core.Customers.Services.Interfaces.IDsarExportContributor, Core.Reviews.Services.ReviewsDsarExportContributor>();

        // Back-in-Stock Waitlist
        builder.Services.AddSingleton<Core.BackInStock.Factories.BackInStockSubscriptionFactory>();
        builder.Services.AddSingleton<Core.BackInStock.Services.Interfaces.IBackInStockNotificationTrigger, Core.BackInStock.Services.BackInStockNotificationTrigger>();
        builder.Services.AddScoped<Core.BackInStock.Services.Interfaces.IBackInStockService, Core.BackInStock.Services.BackInStockService>();

        // Warehouses & Suppliers
        builder.Services.AddScoped<IWarehouseService, WarehouseService>();
        builder.Services.AddScoped<ISupplierService, SupplierService>();

        // Locality & Locations
        builder.Services.AddScoped<ILocationsService, LocationsService>();

        // Storefront
        builder.Services.AddScoped<IStorefrontContextService, StorefrontContextService>();
        builder.Services.AddScoped<ICurrencyConversionService, CurrencyConversionService>();

        // Markets, Fixed Price Lists & Localization (P4)
        builder.Services.AddScoped<IMarketService, MarketService>();
        builder.Services.AddScoped<IPriceListService, PriceListService>();
        builder.Services.AddScoped<IPriceResolutionService, PriceResolutionService>();
        builder.Services.AddScoped<ICatalogLocalizationService, CatalogLocalizationService>();
        builder.Services.AddScoped<ICheckoutLocalizationService, CheckoutLocalizationService>();

        // Subscriptions, Bundles, Product Adapters, Custom Uploads, Search & Headless Catalog (P5)
        builder.Services.AddSingleton<Core.Subscriptions.Factories.SubscriptionFactory>();
        builder.Services.AddSingleton<Core.Subscriptions.Factories.SellingPlanFactory>();
        builder.Services.AddScoped<Core.Subscriptions.Services.Interfaces.ISubscriptionService, Core.Subscriptions.Services.SubscriptionService>();
        builder.Services.AddScoped<Core.Subscriptions.Services.Interfaces.ISellingPlanService, Core.Subscriptions.Services.SellingPlanService>();
        builder.Services.AddScoped<Core.Subscriptions.Services.Interfaces.ISubscriptionRenewalQuoteService, Core.Subscriptions.Services.SubscriptionRenewalQuoteService>();
        builder.Services.AddScoped<Core.Subscriptions.Services.Interfaces.ISubscriptionSetUpService, Core.Subscriptions.Services.SubscriptionSetUpService>();
        builder.Services.AddScoped<Core.Customers.Services.Interfaces.IDsarExportContributor, Core.Subscriptions.Services.SubscriptionInvoiceDsarExportContributor>();
        builder.Services.AddSingleton<Core.Products.Factories.ProductBundleFactory>();
        builder.Services.AddScoped<Core.Products.Services.Interfaces.IProductBundleService, Core.Products.Services.ProductBundleService>();
        builder.Services.AddScoped<Core.Products.Services.Interfaces.IProductAdapter, Core.Products.Services.DefaultDatabaseProductAdapter>();
        builder.Services.AddScoped<Core.Products.Services.Interfaces.IProductPricingResolver, Core.Products.Services.DefaultProductPricingResolver>();
        builder.Services.AddScoped<Core.Checkout.Services.Interfaces.ICustomLineItemFileService, Core.Checkout.Services.CustomLineItemFileService>();
        builder.Services.AddSingleton<Core.Search.Providers.Interfaces.ISearchProviderManager, Core.Search.Providers.SearchProviderManager>();
        builder.Services.AddScoped<Core.Search.Services.Interfaces.IProductSearchService, Core.Search.Services.ProductSearchService>();
        builder.Services.AddScoped<Core.Search.Services.Interfaces.IBackofficeGlobalSearchService, Core.Search.Services.BackofficeGlobalSearchService>();
        builder.Services.AddScoped<Core.Storefront.Services.Interfaces.IStorefrontCatalogService, Core.Storefront.Services.StorefrontCatalogService>();

        // Exchange Rates
        builder.Services.AddScoped<IExchangeRateProviderManager, ExchangeRateProviderManager>();
        builder.Services.AddScoped<IExchangeRateCache, ExchangeRateCache>();

        // Reporting
        builder.Services.AddScoped<IReportingService, ReportingService>();
        builder.Services.AddScoped<IFinancialReportingService, FinancialReportingService>();
        builder.Services.AddScoped<IReportExportService, ReportExportService>();

        // Returns (RMA)
        builder.Services.AddScoped<IReturnService, ReturnService>();

        // Health Checks & Compliance Audit Trail
        builder.Services.AddScoped<IHealthCheckService, HealthCheckService>();
        builder.Services.AddScoped<IAuditUserContext, AuditUserContext>();
        builder.Services.AddScoped<IAuditTrailService, AuditTrailService>();

        // Webhooks
        builder.Services.AddSingleton<IWebhookTopicRegistry, WebhookTopicRegistry>();
        builder.Services.AddScoped<IWebhookDispatcher, WebhookDispatcher>();
        builder.Services.AddScoped<IWebhookService, WebhookService>();

        // Email
        builder.Services.AddSingleton<IEmailTopicRegistry, EmailTopicRegistry>();
        builder.Services.AddSingleton<IEmailTokenResolver, EmailTokenResolver>();
        builder.Services.AddSingleton<ICompiledEmailTemplateProvider, RazorCompiledEmailTemplateProvider>();
        builder.Services.AddSingleton<IEmailTemplateDiscoveryService, EmailTemplateDiscoveryService>();
        builder.Services.AddSingleton<IMjmlCompiler, MjmlCompiler>();
        builder.Services.AddSingleton<IEmailContentSanitizer, EmailContentSanitizer>();
        builder.Services.AddScoped<ICustomEmailCopyRenderer, CustomEmailCopyRenderer>();
        builder.Services.AddScoped<IEmailAttachmentResolver, EmailAttachmentResolver>();
        builder.Services.AddSingleton<IEmailAttachmentStorageService, EmailAttachmentStorageService>();
        builder.Services.AddScoped<IEmailConfigurationService, EmailConfigurationService>();
        builder.Services.AddScoped<IEmailStarterPresetsService, EmailStarterPresetsService>();
        builder.Services.AddScoped<IEmailTemplateRenderer, EmailRazorViewRenderer>();
        builder.Services.AddSingleton<ISampleNotificationFactory, SampleNotificationFactory>();
        builder.Services.AddScoped<IEmailService, EmailService>();

        // Decorate Umbraco's IEmailSender so Merchello can emit RFC 8058 List-Unsubscribe headers
        // for both network SMTP and pickup-directory deliveries.
        var existingEmailSenderDescriptor = builder.Services.LastOrDefault(d => d.ServiceType == typeof(IEmailSender));
        if (existingEmailSenderDescriptor != null &&
            existingEmailSenderDescriptor.ImplementationType != typeof(MerchelloHeaderAwareEmailSender))
        {
            builder.Services.Remove(existingEmailSenderDescriptor);
            builder.Services.Add(new ServiceDescriptor(
                typeof(IEmailSender),
                sp =>
                {
                    var inner = existingEmailSenderDescriptor.ImplementationInstance as IEmailSender
                        ?? (existingEmailSenderDescriptor.ImplementationFactory != null
                            ? (IEmailSender)existingEmailSenderDescriptor.ImplementationFactory(sp)
                            : (IEmailSender)ActivatorUtilities.CreateInstance(sp, existingEmailSenderDescriptor.ImplementationType!));

                    return new MerchelloHeaderAwareEmailSender(
                        inner,
                        sp.GetRequiredService<IOptionsMonitor<GlobalSettings>>(),
                        sp.GetRequiredService<ILogger<MerchelloHeaderAwareEmailSender>>());
                },
                existingEmailSenderDescriptor.Lifetime));
        }

        // PDF & Statements
        builder.Services.AddSingleton<IPdfService, PdfService>();
        builder.Services.AddScoped<IStatementService, StatementService>();

        // Other Scoped
        builder.Services.AddScoped<DbSeeder>();
        builder.Services.AddSingleton<MerchelloStoreFactory>();
        builder.Services.AddScoped<IStoreContext, StoreContext>();
        builder.Services.AddScoped<IMerchelloMultiStoreService, MerchelloMultiStoreService>();
        builder.Services.AddScoped<IMerchelloStoreSettingsService, MerchelloStoreSettingsService>();
        builder.Services.AddScoped<IStoreSetupService, StoreSetupService>();
        builder.Services.AddSingleton<IUpgradeStateStore, UpgradeStateStore>();
        builder.Services.AddScoped<IUpgradeEnvironmentInspector, WebUpgradeEnvironmentInspector>();
        builder.Services.AddScoped<IUpgradeAssistantService, UpgradeAssistantService>();
        builder.Services.AddSingleton<ExtensionManager>();
        builder.Services.AddSingleton(new NotificationServiceDescriptors(builder.Services));
        builder.Services.AddSingleton<IMerchelloNotificationPublisher, MerchelloNotificationPublisher>();

        // Developer Tools
        builder.Services.AddSingleton<INotificationDiscoveryService, NotificationDiscoveryService>();

        // Protocols
        builder.Services.AddScoped<ICommerceProtocolManager, CommerceProtocolManager>();
        builder.Services.AddScoped<IPaymentHandlerExporter, PaymentHandlerExporter>();
        builder.Services.AddSingleton<ISigningKeyStore, SigningKeyStore>();
        builder.Services.AddScoped<IWebhookSigner, WebhookSigner>();
        builder.Services.AddScoped<IUcpHttpMessageSigner, UcpHttpMessageSigner>();
        builder.Services.AddScoped<IProtocolSessionStore, ProtocolSessionStore>();
        builder.Services.AddScoped<IUcpIdempotencyStore, UcpIdempotencyStore>();
        builder.Services.AddScoped<IUcpOrderMapper, UcpOrderMapper>();
        builder.Services.AddScoped<IUcpWebhookDeliveryService, UcpWebhookDeliveryService>();
        builder.Services.AddScoped<IUcpCatalogService, UcpCatalogService>();
        builder.Services.AddScoped<IUcpAgentProfileService, UcpAgentProfileService>();
        builder.Services.AddScoped<IUcpFlowTestService, UcpFlowTestService>();
        builder.Services.AddScoped<IAgentAuthenticator, UcpAgentAuthenticator>();
        // UCPProtocolAdapter is auto-discovered by ExtensionManager (implements ICommerceProtocolAdapter)

        // =====================================================
        // Web Services (require ASP.NET Core / Umbraco Web)
        // =====================================================

        builder.Services.AddSingleton<IMemberSaveScope, MemberSaveScope>();
        builder.Services.AddScoped<ICheckoutMemberService, CheckoutMemberService>();
        builder.Services.AddScoped<ICustomerAccountActivationService, CustomerAccountActivationService>();
        builder.Services.AddScoped<ICheckoutDtoMapper, CheckoutDtoMapper>();
        builder.Services.AddScoped<IStorefrontDtoMapper, StorefrontDtoMapper>();
        builder.Services.AddScoped<ICheckoutPaymentGuardService, CheckoutPaymentGuardService>();
        builder.Services.AddScoped<ICheckoutExpressPaymentService, CheckoutExpressPaymentService>();
        builder.Services.AddScoped<ICheckoutSavedPaymentService, CheckoutSavedPaymentService>();
        builder.Services.AddScoped<IAgentCheckoutPaymentStarter, AgentCheckoutPaymentStarter>();
        builder.Services.AddScoped<ICheckoutPaymentsOrchestrationService, CheckoutPaymentsOrchestrationService>();
        builder.Services.AddScoped<ICheckoutStateService, CheckoutStateService>();
        builder.Services.AddScoped<IOrdersDtoMapper, OrdersDtoMapper>();
        builder.Services.AddScoped<IOrdersRequestMapper, OrdersRequestMapper>();
        builder.Services.AddScoped<IDocumentRazorViewRenderer, DocumentRazorViewRenderer>();
        builder.Services.AddScoped<IMediaUrlResolver, MediaUrlResolver>();
        builder.Services.AddScoped<IMediaContentResolver, UmbracoMediaContentResolver>();
        builder.Services.AddScoped<IStoreConfigSyncService, StoreConfigSyncService>();

        // Front-End Rendering
        builder.Services.AddScoped<MerchelloPublishedElementFactory>();
        builder.Services.AddScoped<IMerchelloViewModelFactory, MerchelloViewModelFactory>();
        builder.Services.AddScoped<IRichTextRenderer, RichTextRenderer>();

        return builder;
    }
}
