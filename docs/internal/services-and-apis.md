# Services, Factories, Plugins, and API Catalog

Verified ground-truth catalog extracted from `Startup.cs`, `src/Merchello/DependencyInjection/MerchelloBuilderExtensions.*.cs`, `Merchello.Core`, and `src/Merchello/Controllers`.

## 1. ExtensionManager Plugin Types (12 Discovered Interfaces)

`ExtensionManager` (`src/Merchello.Core/Shared/Reflection/ExtensionManager.cs`, primary ctor `ExtensionManager(IServiceScopeFactory)`) scans assemblies registered in `AssemblyManager` by `Startup.AddMerchello(pluginAssemblies)` (`Startup.DiscoverProviderAssemblies()`). Pass external assemblies explicitly to `AddMerchello(pluginAssemblies)` if not yet loaded at startup.

| Plugin Interface | Built-in Implementations | Base Class |
| --- | --- | --- |
| `IPaymentProvider` | `ManualPaymentProvider`, `StripePaymentProvider`, `PayPalPaymentProvider`, `BraintreePaymentProvider`, `WorldPayPaymentProvider`, `AmazonPayPaymentProvider`, `MolliePaymentProvider`, `QuickpayPaymentProvider`, `RevolutPaymentProvider`, `ShopPayPaymentProvider` | `PaymentProviderBase` |
| `IShippingProvider` | `FlatRateShippingProvider`, `UpsShippingProvider`, `FedExShippingProvider`, `DhlShippingProvider`, `EasyPostShippingProvider`, `ShipmondoShippingProvider` | `ShippingProviderBase` |
| `ITaxProvider` | `ManualTaxProvider`, `AvalaraTaxProvider`, `StripeTaxProvider`, `TaxJarTaxProvider` | `TaxProviderBase` |
| `IFulfilmentProvider` | `ShipBobFulfilmentProvider`, `SupplierDirectFulfilmentProvider` | `FulfilmentProviderBase` |
| `IExchangeRateProvider` | `FrankfurterExchangeRateProvider` (ECB via `api.frankfurter.dev/v1`) | `ExchangeRateProviderBase` |
| `IAddressLookupProvider` | `GetAddressLookupProvider` | `AddressLookupProviderBase` |
| `IOrderGroupingStrategy` | `DefaultOrderGroupingStrategy` (warehouse-based) | - |
| `ICommerceProtocolAdapter` | `UCPProtocolAdapter` | - |
| `IProductFeedValueResolver` | `ProductFeedCollectionsResolver`, `ProductFeedNativeCommerceResolver`, `ProductFeedOnSaleResolver`, `ProductFeedProductTypeResolver`, `ProductFeedStockStatusResolver`, `ProductFeedSupplierResolver` (optional `IProductFeedResolverMetadata`) | - |
| `IEmailAttachment` | Custom email attachment generators resolved via `IEmailAttachmentResolver` | - |
| `IHealthCheck` | `OptionValuesMissingMediaHealthCheck`, `ProductsMissingImagesHealthCheck`, `ProductsMissingWarehousesHealthCheck`, `StoreConfigurationHealthCheck`, `UnpublishedProductsHealthCheck` | - |
| `IMerchelloAction` | Custom admin actions resolved via `IActionResolver` (see `src/Merchello.ActionExamples`) | - |

All provider config UIs render fields from `GetConfigurationFieldsAsync()` using field types: `Text`, `Password`, `Number`, `Checkbox`, `Select`, `Textarea`. Sensitive settings are encrypted via `IProviderSettingsProtector` (`DataProtectionProviderSettingsProtector`).

## 2. Core Services by Domain (`Merchello.Core` & `Merchello`)

| Domain | Services / Interfaces | Key Responsibilities |
| --- | --- | --- |
| **Accounting & Orders** | `IInvoiceService`, `IInvoiceEditService`, `IInvoiceReminderService`, `IUnpaidInvoiceExpirationService`, `ILineItemService`, `IStatementService`, `IOrderStatusHandler` | Invoice/order lifecycle (`CreateOrderFromBasketAsync`, `CreateManualOrderAsync`, `CancelInvoiceAsync`, `PublishDeferredInvoiceNotificationsAsync`, `GetUnpaidInvoiceForBasketAsync`), unpaid ghost-invoice expiration, preview/apply invoice edits, reminders, line-item math, customer PDF statements |
| **Checkout** | `ICheckoutService`, `IBasketCalculationService`, `ICheckoutDiscountService`, `ICheckoutSessionService`, `ICheckoutValidator`, `IAbandonedCheckoutService`, `IOrderConfirmationService`, `ICheckoutProtocolStateService`, `IOrderGroupingStrategyResolver`, `ICheckoutMemberService` *(Web)*, `ICheckoutPaymentsOrchestrationService` *(Web)*, `ICheckoutStateService` *(Web)*, `ICheckoutPaymentGuardService` *(Web)*, `ICheckoutExpressPaymentService` *(Web)*, `ICheckoutSavedPaymentService` *(Web)* | Basket totals (`CalculateBasketAsync`), session state, address/shipping validation, discount application/refresh, abandoned checkout detection/recovery, order confirmation, member auth/reset, checkout payment/express/saved-method orchestration |
| **Products & Catalog** | `IProductService`, `IProductCollectionService`, `IProductTypeService`, `IProductFilterService`, `IInventoryService`, `IGoogleShoppingCategoryService` | ProductRoot/Variant CRUD, `ProductTypeAlias` & DB `LowStockThreshold` filtering, option-driven variant generation, add-on price preview, stock reserve/allocate/release/reverse & validation (with DB `LowStockThreshold` fallback), Google taxonomy (DB `DefaultShippingCountry`), collections/types/filters |
| **Product Feeds & Sync** | `IProductFeedService`, `IGoogleProductFeedGenerator`, `IGooglePromotionFeedGenerator`, `IProductFeedResolverRegistry`, `IGoogleAutoDiscountService`, `IProductSyncService`, `IShopifyCsvMapper`, `IShopifyCsvImportValidator`, `IProductSyncArtifactService` | Google Merchant product/promotion XML feeds, custom value resolvers, PV2 auto-discount token verification, Shopify-format CSV import/export runs |
| **Digital Products** | `IDigitalProductService` | Idempotent download link creation, HMAC-SHA256 validation, download recording, link regeneration, digital-only invoice detection |
| **Payments** | `IPaymentService`, `IPaymentProviderManager`, `IPaymentLinkService`, `ISavedPaymentMethodService`, `IPaymentIdempotencyService`, `IWebhookSecurityService` | Sync `CalculatePaymentStatus()`, sessions, capture/process, refunds/preview, manual payments, payment links, vaulted methods, idempotency & webhook dedup/rate-limiting |
| **Shipping** | `IShippingService`, `IShippingOptionService`, `IShippingOptionEligibilityService`, `IShippingQuoteService`, `IShippingProviderManager`, `IShipmentService`, `IWarehouseProviderConfigService`, `IShippingCostResolver`, `IPostcodeMatcher` | Basket shipping options via grouping, flat-rate cost/weight/postcode rules (`State → Country → * → FixedCost`), dynamic carrier quotes, warehouse provider config, shipment CRUD |
| **Fulfilment** | `IFulfilmentService`, `IFulfilmentSubmissionService`, `IFulfilmentSyncService`, `IFulfilmentProviderManager` | 3PL order submission/retry/cancellation, trigger policy enforcement (`OnPaid` vs `ExplicitRelease`), webhook idempotency (`TryLogWebhookAsync`), product/inventory sync, polling |
| **Tax** | `ITaxService`, `ITaxProviderManager`, `ITaxOrchestrationService`, `ITaxCalculationService` | Tax groups/rates, regional shipping tax overrides, active provider shipping tax config, proportional shipping tax math |
| **Customers** | `ICustomerService`, `ICustomerSegmentService`, `ISegmentCriteriaEvaluator` | Customer CRUD (`GetOrCreateByEmailAsync` marketing ratchet `false→true`), tags, manual & automated criteria segments |
| **Discounts & Upsells** | `IDiscountService`, `IDiscountEngine`, `IBuyXGetYCalculator`, `IUpsellService`, `IUpsellEngine`, `IUpsellContextBuilder`, `IUpsellAnalyticsService`, `IPostPurchaseUpsellService` | Promotional/automatic/BOGO/free-shipping discount calculation & race-safe usage recording; rule-based upsells, auto-add, analytics, one-click post-purchase window |
| **Storefront & Locality** | `IStorefrontContextService`, `ICurrencyConversionService`, `ICountryCurrencyMappingService`, `ICurrencyService`, `ILocationsService`, `ILocalityCatalog`, `IWarehouseService`, `ISupplierService`, `IAddressLookupService`, `IAddressLookupProviderManager` | Cookies, display context, stock/location availability, currency rounding & minor units, country/region catalog, warehouse/supplier CRUD, address autocomplete |
| **Exchange Rates** | `IExchangeRateProviderManager`, `IExchangeRateCache` | Active provider lookup, cached rate quotes with audit source/timestamp, cross-rate calculation |
| **Email & Webhooks** | `IEmailService`, `IEmailConfigurationService`, `IEmailTopicRegistry`, `IEmailTokenResolver`, `IEmailTemplateDiscoveryService`, `IMjmlCompiler`, `IEmailTemplateRenderer` *(Web)*, `IEmailAttachmentResolver`, `IEmailAttachmentStorageService`, `IWebhookService`, `IWebhookDispatcher`, `IWebhookTopicRegistry` | Notification-driven outbound email (Razor + MJML + attachments) and webhook delivery/signing/retry via `OutboundDelivery` |
| **Protocols (UCP)** | `ICommerceProtocolManager`, `IPaymentHandlerExporter`, `ISigningKeyStore`, `IWebhookSigner`, `IUcpHttpMessageSigner`, `IUcpAgentProfileService`, `IUcpFlowTestService`, `IAgentAuthenticator`, `IProtocolSessionStore`, `IUcpIdempotencyStore`, `IUcpOrderMapper`, `IUcpCatalogService` | Protocol adapter routing, capability negotiation, ES256 RFC 9421 / RFC 7797 signing & verification, key rotation, durable protocol sessions/idempotency, catalog search/lookup, strict flow tester |
| **Platform / Ops / Web** | `IMerchelloStoreSettingsService`, `IStoreSetupService`, `IReportingService`, `IHealthCheckService`, `INotificationDiscoveryService`, `IPdfService`, `ICacheService`, `IRateLimiter`, `IActionResolver`, `IPresenceTrackingService` *(Web)*, `IRichTextRenderer` *(Web)*, `IMediaUrlResolver` *(Web)*, `IMerchelloViewModelFactory` *(Web)*, `ICheckoutDtoMapper` / `IStorefrontDtoMapper` / `IOrdersDtoMapper` / `IOrdersRequestMapper` *(Web)* | DB-backed store settings & first-run Setup Wizard (preserving existing stock/tax config on re-run), sales/profit reporting, health checks (5 built-in), PDF generation, distributed cache, rate limiter, SignalR presence, TipTap rendering, DTO mapping |

## 3. Singleton Domain Factories (`MerchelloBuilderExtensions.Services.cs`, 27 Registered)

Never instantiate domain entities with `new Entity {}`. Use the singleton factory:
- **Checkout & Orders:** `AddressFactory`, `BasketFactory`, `InvoiceFactory`, `LineItemFactory`, `OrderFactory`, `PaymentFactory`, `ShipmentFactory`, `SavedPaymentMethodFactory`
- **Products & Feeds/Sync:** `ProductRootFactory`, `ProductFactory`, `ProductTypeFactory`, `ProductCollectionFactory`, `ProductFilterGroupFactory`, `ProductFilterFactory`, `ProductOptionFactory`, `ProductFeedFactory`, `ProductSyncRunFactory`, `ProductSyncIssueFactory`, `DownloadLinkFactory`
- **Customers, Marketing & Config:** `CustomerFactory`, `CustomerSegmentFactory`, `DiscountFactory`, `UpsellFactory`, `ShippingOptionFactory`, `SupplierFactory`, `TaxGroupFactory`, `WarehouseFactory`

## 4. API & MVC Surface (`src/Merchello/Controllers`)

### OpenAPI / Swagger
- `/umbraco/swagger/merchello/swagger.json`: Backoffice management API (`Constants.ApiName = "merchello"`).
- `/umbraco/swagger/merchello-storefront/swagger.json`: Public storefront, checkout, payment, upsell, saved-method, download, and feed API (`Constants.StorefrontApiName = "merchello-storefront"`, mapped across all 9 public SPA controllers; `WorldPayThreeDsReturn` excluded via `[ApiExplorerSettings(IgnoreApi = true)]`).

### Public Storefront, Checkout, Feeds, Downloads, Webhooks & UCP Routes

| Base Route | Controller(s) | Auth | Endpoints |
| --- | --- | --- | --- |
| `/api/merchello/storefront` | `StorefrontApiController` | Public | `GET/POST /basket` (`/add`, `/count`, `/update`, `/{lineItemId}`, `/clear`, `/availability`, `/estimated-shipping`), `GET /context`, `GET/POST /shipping/country`, `GET /shipping/countries`, `GET /shipping/countries/{code}/regions`, `GET/POST /currency`, `GET /products/{id}/availability` |
| `/api/merchello/storefront/payment-methods` | `StorefrontSavedPaymentMethodsController` | Member | `GET`, `POST /setup`, `POST /confirm`, `POST /{id}/set-default`, `DELETE /{id}`, `GET /providers` |
| `/api/merchello/storefront/upsells` | `StorefrontUpsellController` | Public | `GET`, `GET /product/{productId}`, `POST /events` |
| `/api/merchello/checkout` | `CheckoutApiController`, `CheckoutPaymentsApiController`, `CheckoutLogApiController` | Public / Session / Confirmation token | `GET /state`, `GET /basket`, `GET /confirmation/{invoiceId}`, `POST /initialize`, `POST /addresses`, `GET /shipping/countries`, `GET /shipping/regions/{code}`, `GET /billing/countries`, `GET /billing/regions/{code}`, `GET /shipping-groups`, `POST /shipping`, `GET /address-lookup/config`, `POST /address-lookup/suggestions`, `POST /address-lookup/resolve`, `POST /discount/apply`, `DELETE /discount/{id}`, `GET /terms/{key}`, `POST /check-email`, `POST /credit-check`, `POST /validate-password`, `POST /sign-in`, `POST /sign-out`, `POST /forgot-password`, `POST /validate-reset-token`, `POST /reset-password`, `POST /capture-email`, `POST /capture-address`, `GET /recover/{token}`, `GET /recover/{token}/validate`, `GET /payment-methods`, `GET /payment-options`, `POST /pay`, `POST /{invoiceId}/pay`, `POST /process-payment`, `POST /process-direct-payment`, `POST /process-saved-payment`, `GET /express-methods`, `GET /express-config`, `POST /express/quote`, `POST /express`, `POST /express-payment-intent`, `POST /{providerAlias}/create-order`, `POST /{providerAlias}/capture-order`, `POST /worldpay/apple-pay-validate`, `POST/GET /worldpay/3ds-return`, `GET /return`, `GET /cancel`, `POST /log` |
| `/api/merchello/checkout/post-purchase` | `PostPurchaseUpsellController` | Confirmation cookie | `GET /{invoiceId}`, `POST /{invoiceId}/preview`, `POST /{invoiceId}/add`, `POST /{invoiceId}/skip` |
| `/api/merchello/downloads` | `DownloadsController` | Explicit member auth (`401` JSON, no `[Authorize]` redirect) + token (`/{token}`, `"downloads"` rate limit) | `GET /{token}`, `GET /customer`, `GET /invoice/{invoiceId}` |
| `/api/merchello/feeds` | `ProductFeedsPublicController` | Public / Feed token | `GET /{slug}.xml`, `GET /{slug}/promotions.xml`, `GET /auto-discount/active` |
| `/umbraco/merchello/webhooks/payments` | `PaymentWebhookController` | Provider signature | `POST /{providerAlias}` |
| `/umbraco/merchello/webhooks/fulfilment` | `FulfilmentWebhookController` | Provider signature | `POST /{providerKey}` |
| `/.well-known` | `WellKnownController` | Public (negotiable) | `GET /{protocol}`, `GET /ucp-test-agent/{agentId}`, `GET /oauth-authorization-server`, `GET /oauth-protected-resource` |
| `/api/v1/carts`, `/api/v1/checkout-sessions`, `/api/v1/orders`, `/api/v1/catalog` | `UcpCartController`, `UcpCheckoutSessionsController`, `UcpOrdersController`, `UcpCatalogController` | Strict UCP RFC 9421 (`AgentAuthenticationMiddleware`) | Carts (`POST`, `GET/PUT /{cartId}`, `POST /{cartId}/cancel`), Sessions (`POST`, `GET/PUT /{sessionId}`, `POST /{sessionId}/complete`, `POST /{sessionId}/cancel`), Orders (`GET /{orderId}`), Catalog (`POST /search`, `POST /lookup`, `POST /product`) |
| MVC / Route Hijacking | `MerchelloProductController`, `MerchelloCheckoutController`, `CheckoutPasswordResetController` | Public | Product pages (`/{root-url}[/{variant-url}]`, gated by `EnableProductRendering`), Checkout pages (`/checkout/*`) and `/checkout/reset-password` (both gated by `EnableCheckout`) |

### Umbraco Content Delivery API Value Converters
All five picker converters in `src/Merchello.Core/Products/ValueConverters/` (`ProductPickerValueConverter`, `CollectionPickerValueConverter`, `ProductTypePickerValueConverter`, `FilterGroupPickerValueConverter`, `FilterValuePickerValueConverter`) implement `IDeliveryApiPropertyValueConverter` (`PropertyCacheLevel.None`) and emit cycle-free, public-safe DTOs (`DeliveryApiProductDto`, `DeliveryApiCollectionDto`, `DeliveryApiProductTypeDto`, `DeliveryApiFilterGroupDto`, `DeliveryApiFilterDto`) excluding `CostOfGoods` and `SupplierSku`.

### Backoffice Admin API (`/umbraco/api/v1`)
All backoffice controllers inherit `MerchelloApiControllerBase` (`[BackOfficeRoute("api/v{version:apiVersion}")]`, `[ApiVersion("1.0")]`, `[Authorize(Policy = MerchelloAuthorizationPolicies.SectionAccessMerchello)]`, `[MapToApi("merchello")]`). Client base URL in `src/Merchello/Client/src/api/merchello-api.ts` is `/umbraco/api/v1`.

| Area | Controllers (Route Prefixes under `/umbraco/api/v1`) |
| --- | --- |
| **Orders, Payments & Links** | `OrdersApiController` (`/orders/*`, `/shipments/*`, incl. `POST /orders/{orderId}/fulfillment/release`), `PaymentsApiController` (`/invoices/{id}/payments*`, `/payments/*`), `PaymentLinksApiController` (`/payment-links*`, `/invoices/{id}/payment-link*`), `SavedPaymentMethodsApiController` (`/customers/{id}/saved-payment-methods`, `/saved-payment-methods/*`) |
| **Products, Feeds & Sync** | `ProductsApiController` (`/products*`, `/products/types*`, `/products/collections*`), `FiltersApiController` (`/filter-groups*`, `/filters*`, `/products/{id}/filters`), `ProductFeedsApiController` (`/product-feeds*`), `ProductSyncApiController` (`/product-sync/*`) |
| **Customers & Marketing** | `CustomersApiController` (`/customers*`), `CustomerSegmentsApiController` (`/customer-segments*`), `DiscountsApiController` (`/discounts*`), `UpsellsApiController` (`/upsells*`), `AbandonedCheckoutApiController` (`/abandoned-checkouts*`) |
| **Shipping, Warehouses & Tax** | `WarehousesApiController` (`/warehouses*`, `/suppliers*`), `ShippingOptionsApiController` (`/shipping-options*`, `/shipping-costs*`, `/shipping-weight-tiers*`, `/shipping-postcode-rules*`), `TaxApiController` (`/tax-groups*`), `ShippingTaxApiController` (`/shipping-tax-overrides*`) |
| **Providers** | `PaymentProvidersApiController`, `ShippingProvidersApiController`, `TaxProvidersApiController`, `FulfilmentProvidersApiController`, `ExchangeRateProvidersApiController`, `AddressLookupProvidersApiController` |
| **Email, Webhooks & UCP Test** | `EmailConfigurationApiController` (`/emails*`), `EmailMetadataApiController` (`/emails/topics*`, `/emails/templates*`, `/emails/attachments*`), `WebhooksApiController` (`/webhooks*`), `UcpTestApiController` (`/ucp-test/*`), `NotificationsApiController` (`/notifications`) |
| **Settings, Reporting & Ops** | `SettingsApiController` (`/settings*`, `/countries*`, `/currencies`), `SetupApiController` (`/setup/status`, `/setup/complete`, `/setup/skip`, `/setup/getting-started`), `ReportingApiController` (`/reporting/*`), `ActionsApiController` (`/actions*`), `HealthChecksApiController` (`/health-checks*`), `SeedDataApiController` (`/seed-data/*`), `MerchelloApiController` (`/ping`) |
