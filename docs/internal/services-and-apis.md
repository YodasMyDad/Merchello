# Services, Factories, Plugins, and API Catalog

Single canonical catalog verified against `Startup.cs`, `src/Merchello/DependencyInjection/MerchelloBuilderExtensions.*.cs`, `Merchello.Core`, and `src/Merchello/Controllers`. Subsystem docs link here rather than repeating route tables.

## 1. ExtensionManager Plugin Types (17 Discovered Interfaces)

`ExtensionManager` (`src/Merchello.Core/Shared/Reflection/ExtensionManager.cs`) discovers all 17 interfaces in `Startup.DiscoverProviderAssemblies()`. Pass external assemblies not yet loaded at startup via `.AddMerchello([typeof(MyProvider).Assembly])`.

| Plugin Interface | Built-in Implementations | Base Class |
| --- | --- | --- |
| `IPaymentProvider` | 17 built-in: `Manual`, `Stripe`, `PayPal`, `Braintree`, `WorldPay`, `AmazonPay`, `Mollie`, `Quickpay`, `Revolut`, `ShopPay`, `Buckaroo`, `NetsEasy`, `Opayo`, `Kustom`, `Klarna`, `GiftCard`, `Zero` | `PaymentProviderBase` |
| `IShippingProvider` | `FlatRate`, `Ups`, `FedEx`, `Dhl`, `EasyPost`, `Shipmondo` | `ShippingProviderBase` |
| `ITaxProvider` | `Manual`, `Avalara`, `StripeTax`, `TaxJar` | `TaxProviderBase` |
| `IFulfilmentProvider` | `ShipBob`, `SupplierDirect` | `FulfilmentProviderBase` |
| `IExchangeRateProvider` | `FrankfurterExchangeRateProvider` | `ExchangeRateProviderBase` |
| `IAddressLookupProvider` | `GetAddressLookupProvider` | `AddressLookupProviderBase` |
| `ISearchProvider` | `DatabaseSearchProvider`, `LuceneSearchProvider` | `SearchProviderBase` |
| `IOrderGroupingStrategy` | `DefaultOrderGroupingStrategy` | - |
| `ICommerceProtocolAdapter` | `UCPProtocolAdapter` | - |
| `IImportSourceAdapter` | `GenericCsvSourceAdapter`, `ShopifyCsvSourceAdapter`, `MerchelloExtendedCsvSourceAdapter`, `ShopifyAdminApiSourceAdapter` | - |
| `IDiscountRuleProvider` | 5 built-in composable rule providers (`src/Merchello.Core/Discounts/Rules/`) | - |
| `IPriceAdjuster` / `IAmountAdjuster` | Composable price/amount adjuster pipeline hooks (`IPriceAdjusterPipeline`) | - |
| `IProductFeedValueResolver` | 18 built-in resolvers (+ `IProductFeedResolverMetadata`, `IProductFeedPreloadableResolver`) | - |
| `IEmailAttachment` | `invoice-saved-pdf`, `order-invoice-pdf`, `order-line-items-csv` | - |
| `IHealthCheck` | 6 built-in: `OptionValuesMissingMedia`, `ProductsMissingImages`, `ProductsMissingWarehouses`, `StoreConfiguration`, `UnpublishedProducts`, `V1UpgradeReadiness` | - |
| `IMerchelloAction` | Custom admin actions via `IActionResolver` (`src/Merchello.ActionExamples`: 15 examples) | - |

Provider UIs render `GetConfigurationFieldsAsync()` using `ConfigurationFieldType`: `Text`, `Password`, `Textarea`, `Checkbox`, `Select`, `Url`, `Number`, `Currency`, `Percentage`, `TaxGroupMapping`. Secrets encrypt via `IProviderSettingsProtector`.

## 2. Core Services by Domain (`MerchelloBuilderExtensions.Services.cs`)

| Domain | Services / Interfaces | Key Responsibilities |
| --- | --- | --- |
| **Accounting, Orders & Returns** | `IInvoiceService`, `IInvoiceEditService`, `IInvoiceReminderService`, `IUnpaidInvoiceExpirationService`, `ILineItemService`, `IStatementService`, `IOrderStatusHandler`, `ICustomOrderStatusService`, `IDocumentTemplateService`, `IOrderDocumentRenderer`, `IOrderExportRenderer`, `IInvoiceNumberGenerator`, `IReturnService` | Invoice/order lifecycle, ghost-invoice expiry, preview/apply edits, reminders, line-item math, statements, custom order sub-statuses, print/PDF/CSV/XML templates, invoice numbering, RMA returns/exchanges/item-level refunds/store credit/restocking & return reasons |
| **Draft Orders, Gift Cards & Subscriptions** | `IDraftOrderService`, `IGiftCardService`, `ISubscriptionService` | B2B draft orders/quotes & `/checkout/draft/{token}` links; gift card issuance/PIN/split-tender/reload/expiry; multi-gateway subscriptions (`ISubscriptionPaymentProvider`) |
| **Checkout** | `ICheckoutService`, `IBasketCalculationService`, `IBasketCleanupService`, `ICheckoutDiscountService`, `ICheckoutSessionService`, `ICheckoutValidator`, `IAbandonedCheckoutService`, `IOrderConfirmationService`, `ICheckoutProtocolStateService`, `IOrderGroupingStrategyResolver`, `ICustomUploadService`, *(Web)* `ICheckoutMemberService`, `ICheckoutPaymentsOrchestrationService`, `ICheckoutStateService`, `ICheckoutPaymentGuardService`, `ICheckoutExpressPaymentService`, `ICheckoutSavedPaymentService` | Basket totals, stale basket cleanup, session state, validation, discounts, abandoned checkout, confirmation, custom line-item uploads, member auth, payment/express/saved-method orchestration |
| **Products, Bundles, Search & Adapters** | `IProductService`, `IProductCollectionService`, `IProductTypeService`, `IProductFilterService`, `IProductBundleService`, `IProductAdapter`, `IProductPricingResolver`, `IInventoryService`, `IGoogleShoppingCategoryService`, `IProductSearchService`, `ISearchProviderManager` | ProductRoot/Variant CRUD, scheduling, bundles (`ExplodeComponents` floor-stock), external product adapters, stock lifecycle & movements, pluggable search (`Database`/`Lucene`) & headless catalog |
| **Multi-Store, Markets, Pricing & i18n** | `IStoreContext`, `IMerchelloMultiStoreService`, `IMerchelloStoreSettingsService`, `IMarketService`, `IPriceListService`, `IPriceResolutionService`, `IPriceAdjusterPipeline`, `IPriceFreezerService`, `ICatalogLocalizationService`, `ICheckoutLocalizationService`, `IStoreConfigSyncService` | Multi-store resolution/scoping/allow-lists, DB store settings, markets & fixed price lists, price freeze, 7-table catalog/checkout translations, zero-PII/zero-secret JSON config sync |
| **Feeds, ProductSync & DataSync** | `IProductFeedService`, `IGoogleProductFeedGenerator`, `IGooglePromotionFeedGenerator`, `IOpenAiProductFeedGenerator`, `IProductFeedResolverRegistry`, `IGoogleAutoDiscountService`, `IProductSyncService`, `IShopifyCsvMapper`, `IShopifyCsvImportValidator`, `IProductSyncArtifactService`, `IDataSyncService`, `IDataSyncArtifactService`, `IDataSyncMediaService` | Google/OpenAI feeds, PV2 auto-discount, legacy Shopify CSV sync, universal `DataSync` (sessions, dry-run previews, presets, multi-entity adapters, SignalR progress) |
| **Digital Products** | `IDigitalProductService` | Idempotent download links, HMAC-SHA256 validation, download recording, regeneration |
| **Payments** | `IPaymentService`, `IPaymentProviderManager`, `IPaymentLinkService`, `ISavedPaymentMethodService`, `IPaymentIdempotencyService`, `IWebhookSecurityService` | Sync `CalculatePaymentStatus()`, sessions, capture/void/refund, async webhook failure/refund/dispute/subscription reconciliation, payment links, vaulting, idempotency |
| **Shipping, Fulfilment, Tax & FX** | `IShippingService`, `IShippingOptionService`, `IShippingOptionEligibilityService`, `IShippingQuoteService`, `IShippingProviderManager`, `IShipmentService`, `IWarehouseProviderConfigService`, `IShippingCostResolver`, `IPostcodeMatcher`, `IFulfilmentService`, `IFulfilmentSubmissionService`, `IFulfilmentSyncService`, `IFulfilmentProviderManager`, `ITaxService`, `ITaxProviderManager`, `ITaxOrchestrationService`, `ITaxCalculationService`, `IExchangeRateProviderManager`, `IExchangeRateCache` | Grouping, flat-rate/tier/postcode/live shipping quotes, shipments, 3PL submission/sync/webhooks, tax orchestration/proportional VAT/gross pricing, FX cache & cross-rates |
| **Authorization & RBAC** | `IMerchelloPermissionEvaluator`, `IRefundAuthorizationService`, *(Web)* `IMerchelloCurrentUserPermissionService`, `MerchelloRefundCapPermissionMapper` | 18 Umbraco User Group `Merchello.*` verbs, `MerchelloRefundCap` store-currency caps + anti-split, `Enforce`/`AuditOnly`/`LegacySectionOnly` modes |
| **Customers & Privacy** | `ICustomerService`, `ICustomerAddressService`, `ICustomerAccountService`, `ICustomerSegmentService`, `ISegmentCriteriaEvaluator`, `ICustomerMergeService`, `ICustomerPrivacyService`, *(Web)* `ICustomerMemberPrivacyService` | Customer/address CRUD, self-service account portal (incl. reorder), segments, atomic merge, GDPR DSAR export (`IDsarExportContributor`), 24-table Right-to-Erasure |
| **Discounts & Upsells** | `IDiscountService`, `IDiscountEngine`, `IDiscountRuleProviderRegistry`, `IBuyXGetYCalculator`, `IUpsellService`, `IUpsellEngine`, `IUpsellContextBuilder`, `IUpsellAnalyticsService`, `IPostPurchaseUpsellService` | Composable discounts/coupons/rules/BXGY/free shipping; rule-based upsells, auto-add, analytics, one-click post-purchase |
| **Storefront, Locality & Ops** | `IStorefrontContextService`, `ICurrencyConversionService`, `ICountryCurrencyMappingService`, `ICurrencyService`, `ILocationsService`, `ILocalityCatalog`, `IWarehouseService`, `ISupplierService`, `IAddressLookupService`, `IAddressLookupProviderManager`, `IEmail*`, `IWebhook*`, `ICommerceProtocolManager`, `IUcp*`, `IMcp*`, `IStoreSetupService`, `IUpgradeAssistantService`, `IReportingService`, `IHealthCheckService`, `IPdfService`, `ICacheService`, `IRateLimiter`, `IActionResolver`, *(Web)* `IPresenceTrackingService`, `IRichTextRenderer`, `IMediaUrlResolver`, `IMediaContentResolver`, `IMerchelloViewModelFactory`, DTO mappers | Storefront cookies/display context/availability, warehouses/suppliers/inventory movements, email/webhooks, UCP, MCP (91 tools / 9 resources / 5 templates / 11 prompts), Setup Wizard, v1→v2 Upgrade Assistant, reporting, branded PDFs, cache, rate limiting, SignalR presence |

## 3. Singleton Domain Factories (`MerchelloBuilderExtensions.{Services,Mcp}.cs`)

Never instantiate domain entities with `new Entity {}`. Authoritative registrations live in `MerchelloBuilderExtensions.Services.cs` & `Mcp.cs`:
- **Checkout & Orders:** `AddressFactory`, `BasketFactory`, `InvoiceFactory`, `LineItemFactory`, `OrderFactory`, `PaymentFactory`, `ShipmentFactory`, `SavedPaymentMethodFactory`, `DraftOrderFactory`, `GiftCardFactory`, `SubscriptionFactory`, `CustomOrderStatusFactory`, `DocumentTemplateFactory`, `ReturnFactory`
- **Catalog, Feeds & Sync:** `ProductRootFactory`, `ProductFactory`, `ProductTypeFactory`, `ProductCollectionFactory`, `ProductFilterGroupFactory`, `ProductFilterFactory`, `ProductOptionFactory`, `ProductBundleFactory`, `ProductFeedFactory`, `ProductSyncRunFactory`, `ProductSyncIssueFactory`, `DataSyncSessionFactory`, `DataSyncRunFactory`, `DataSyncRunRecordFactory`, `DataSyncIssueFactory`, `DataSyncMappingPresetFactory`, `InventoryMovementFactory`, `DownloadLinkFactory`
- **Multi-Store, Markets, Customers, Marketing & Config:** `MerchelloStoreFactory`, `MarketFactory`, `PriceListFactory`, `LocalizationTranslationFactory`, `CustomerFactory`, `CustomerAddressFactory`, `CustomerSegmentFactory`, `AuditTrailEntryFactory`, `DiscountFactory`, `UpsellFactory`, `ShippingOptionFactory`, `SupplierFactory`, `TaxGroupFactory`, `WarehouseFactory`
- **MCP & Helpers:** `McpOAuthClientFactory`, `McpOAuthAuthorizeRequestFactory`, `McpOAuthAuthorizationCodeFactory`, `McpOAuthGrantFactory`, `McpApiKeyFactory`, `McpActionProposalFactory`, `IFtpClientFactory`, `ISampleNotificationFactory`

## 4. API & MVC Surface (`src/Merchello/Controllers`)

### OpenAPI / Swagger
- `/umbraco/swagger/merchello/swagger.json`: Backoffice management API (`Constants.ApiName = "merchello"`).
- `/umbraco/swagger/merchello-storefront/swagger.json`: Public storefront/checkout/account/catalog API (`Constants.StorefrontApiName = "merchello-storefront"`, **13** public SPA controllers; `WorldPayThreeDsReturn` excluded via `[ApiExplorerSettings(IgnoreApi = true)]`).

### Public Storefront, Account, Checkout, Webhooks, MCP & UCP Routes

| Base Route | Controller(s) | Auth | Key Endpoints |
| --- | --- | --- | --- |
| `/api/merchello/storefront` | `StorefrontApiController` | Public | Basket CRUD (`/basket/{add,count,update,{id},clear,availability,estimated-shipping}`), `/context`, `/shipping/{country,countries,countries/{code}/regions}`, `/currency`, `/products/{id}/availability`, custom uploads |
| `/api/merchello/storefront/catalog` | `StorefrontCatalogApiController` | Public | Headless catalog & search: `/products`, `/products/{*slugOrId}`, `/collections`, `/collections/{slug}/products`, `/product-types`, `/filters`, `/search`, `/search/suggest` |
| `/api/merchello/account` | `CustomerAccountApiController` | Explicit member (`401` JSON, no `[Authorize]`) | `/profile` (`GET/PUT`), `/orders`, `/orders/{id}`, `/orders/{id}/invoice-pdf`, `/orders/{id}/reorder`, `/orders/{invoiceId}/return-eligibility` (`CustomerReturnEligibilityDto`), `/orders/{invoiceId}/returns`, `/returns` (SQL-paged), `/returns/{id}`, `/returns/{id}/{tracking,cancel}`, `/return-reasons`, `/addresses*` (`CRUD` + `set-default`), `/downloads`, `/gift-cards`, `/subscriptions`, `/subscriptions/{id}/{pause,resume,cancel,portal}`, `/sign-out`, `/change-password`. **Boundary invariants:** `CustomerAddress.CountyStateCode` maps to canonical `CustomerAddressDto.RegionCode`; enforces `IsAnonymized == false` + `CustomerId` IDOR isolation + `ResolveSafeSameOriginReturnUrl` + CSRF header/origin validation on all mutating routes; `CustomerReturnDto` omits internal `StaffNotes` |
| `/api/merchello/storefront/payment-methods` | `StorefrontSavedPaymentMethodsController` | Member | `GET`, `POST /setup`, `POST /confirm`, `POST /{id}/set-default`, `DELETE /{id}`, `GET /providers` |
| `/api/merchello/storefront/upsells` | `StorefrontUpsellController` | Public | `GET`, `GET /product/{productId}`, `POST /events` |
| `/api/merchello/checkout` | `CheckoutApiController`, `CheckoutPaymentsApiController`, `CheckoutGiftCardsApiController`, `CheckoutLogApiController` | Public / Session / Confirmation token | State/basket/confirmation/init, addresses/countries/regions/lookup, shipping groups/selection, discounts, gift cards (`/gift-cards/{,apply,{id},check-balance}`), `/complete-free-order`, `/saved-addresses`, terms, member auth/reset, capture-email/address, cart recover/validate, payment methods/options/pay/process/express/widget/return/cancel, `/log` |
| `/api/merchello/checkout/post-purchase` | `PostPurchaseUpsellController` | `ConfirmationToken` cookie (+ member on `/add`) | `GET /{invoiceId}`, `POST /{invoiceId}/{preview,add,skip}` |
| `/api/merchello/downloads` | `DownloadsController` | Explicit member (`401` JSON) + `"downloads"` limit | `GET /{token}`, `GET /customer`, `GET /invoice/{invoiceId}` |
| `/api/merchello/feeds` | `ProductFeedsPublicController` | Public / Feed token | `GET /{slug}.{xml,jsonl,json,csv,tsv}` (+ `.gz`), `/{slug}/promotions.xml`, `/auto-discount/active` |
| `/umbraco/merchello/webhooks/*` | `PaymentWebhookController`, `FulfilmentWebhookController` | Provider signature | Payments: `POST /payments/{providerAlias}[/{storeKey}]`; Fulfilment: `POST /fulfilment/{providerKey}` |
| `/.well-known/*`, `/merchello/oauth/*`, `/merchello/mcp` | `McpWellKnownController`, `McpOAuthController`, `McpEndpointController` | Discovery / OAuth 2.1 + PKCE / API Key | Path-scoped `/.well-known/oauth-{protected-resource/merchello/mcp,authorization-server/merchello/oauth}`, `/merchello/oauth/{register,authorize,token,revoke}`, `POST/GET/DELETE /merchello/mcp` |
| `/.well-known/*`, `/api/v1/{carts,checkout-sessions,orders,catalog}` | `WellKnownController`, `Ucp{Cart,CheckoutSessions,Orders,Catalog}Controller` | Public / Strict UCP RFC 9421 (`"ucp"` limit) | Protocol discovery + UCP v2026-08-25 carts, checkout sessions, orders, catalog |
| MVC / Route Hijacking | `MerchelloProductController`, `MerchelloCheckoutController`, `CheckoutPasswordResetController`, `DraftOrderCheckoutController`, `CheckoutRecoveryUnsubscribeController` | Public / Token | `/{root-url}[/{variant-url}]`, `/checkout/*`, `/checkout/reset-password`, `/checkout/draft/{token}`, `/checkout/recovery/unsubscribe` |

### Delivery API Value Converters (`src/Merchello.Core/Products/ValueConverters/`)
`ProductPicker`, `CollectionPicker`, `ProductTypePicker`, `FilterGroupPicker`, and `FilterValuePicker` implement `IDeliveryApiPropertyValueConverter` (`PropertyCacheLevel.None`) emitting public-safe `DeliveryApi*Dto`s (excluding `CostOfGoods` and `SupplierSku`).

### Backoffice Admin API (`/umbraco/api/v1`)
All backoffice controllers inherit `MerchelloApiControllerBase` (`MerchelloAuthorizationPolicies.SectionAccessMerchello`, `[MapToApi("merchello")]`) with explicit per-action granular policies (`BackofficeControllerAuthorizationCoverageTests`). Client base URL: `src/Merchello/Client/src/api/merchello-api.ts` (`/umbraco/api/v1`).

| Area | Controllers (Route Prefixes under `/umbraco/api/v1`) |
| --- | --- |
| **Orders, Returns, Payments, Drafts, Gift Cards, Subscriptions** | `OrdersApiController` (`/orders/*`, `/shipments/*`, `POST /orders/{orderId}/fulfillment/release`, `PUT /orders/{invoiceId}/extended-data`), `ReturnsApiController` (`/returns*`, `/returns/stats`, `PUT /returns/{id}/notes`, `/invoices/{invoiceId}/returns`, `/invoices/{invoiceId}/return-eligibility`, `/return-reasons*`, `PUT /return-reasons/reorder`, enforcing RBAC + `IRefundAuthorizationService.AuthorizeInvoiceSettlementAsync` cumulative refund caps across cash, store credit, and exchange refunds), `CustomOrderStatusesApiController` (incl. `PUT /custom-order-statuses/reorder`), `DocumentTemplatesApiController`, `DraftOrdersApiController`, `GiftCardsApiController`, `SubscriptionsApiController` (incl. `POST /subscriptions/{id}/sync`), `PaymentsApiController` (refund caps on `/refund` & `/preview-refund`), `PaymentLinksApiController`, `SavedPaymentMethodsApiController` |
| **Catalog, Localization, Feeds & Sync** | `ProductsApiController` (`/products*` incl. `status` filter & `datecreated`/`dateupdated`/`popularity` sorts, `/types*`, `/collections*`, `/{id}/bundle`), `LocalizationApiController` (`/localization/*`), `FiltersApiController` (incl. `GET/PUT /products/{productRootId}/variant-filters` batch filter delta apply), `ProductFeedsApiController`, `ProductSyncApiController`, `DataSyncApiController` (`/data-sync/*`) |
| **Customers, Marketing & Recovery** | `CustomersApiController` (CRUD incl. `PreferredCulture`, `/search`, `/merge[/preview]`, `/privacy-summary`, `/dsar-export`, `/erase`, `/addresses` with `GET` gated by `OrdersWriteOrCustomersRead`, `/statement`), `CustomerSegmentsApiController`, `DiscountsApiController` (incl. coupon codes & rule providers), `UpsellsApiController`, `AbandonedCheckoutApiController` |
| **Shipping, Warehouses, Tax & Providers** | `WarehousesApiController` (`/warehouses*`, `/suppliers*`), `ShippingOptionsApiController` (costs/weight/price/qty tiers, postcodes), `TaxApiController`, `ShippingTaxApiController`, `{Payment,Shipping,Tax,Fulfilment,ExchangeRate,AddressLookup,Search}ProvidersApiController` |
| **Email, Webhooks & UCP** | `EmailConfigurationApiController`, `EmailMetadataApiController`, `WebhooksApiController`, `UcpTestApiController`, `NotificationsApiController` |
| **Multi-Store, Markets, Config Sync, MCP & Ops** | `StoresApiController`, `MarketsApiController` (`/markets*`, price lists), `ConfigSyncApiController`, `PermissionsApiController`, `SettingsApiController`, `SetupApiController`, `UpgradeApiController`, `ReportingApiController`, `ActionsApiController`, `HealthChecksApiController`, `SeedDataApiController`, `MerchelloApiController` (`/ping`), `McpAdminApiController`, `McpProposalsApiController` |

## 5. Companion Packages

| Package | Project / Auto-Composer | Surface |
| --- | --- | --- |
| `Umbraco.Community.Merchello.AI` | `src/Merchello.AI/` (`MerchelloAIComposer`) | 7 `IAIEntityAdapter`s, 7 scopes, 27 RBAC tools (24 read + 3 stage), `MerchelloKnowledgeSet`, `IMerchelloAIToolAuthorizer` + passive `Client/src/ai/` manifests |
| `Umbraco.Community.Merchello.Automate` | `src/Merchello.Automate/` (`MerchelloAutomateComposer`) | 40 triggers, 30 actions, notification bridge (`2250`), RBAC middleware & dispatch authorizer + passive `Client/src/automate/` pickers |
| `Umbraco.Community.Merchello.uSync` | `src/Merchello.uSync/` (`MerchelloUSyncComposer`) | Zero-PII/zero-secret store config sync under `uSync/v{17,18,19}/Merchello/*` |
| `Umbraco.Community.Merchello.Deploy` | `src/Merchello.Deploy/` (`MerchelloDeployComposer`) | `umb://merchello-store-config/{guid}` UDI artifact connector |
| `Umbraco.Community.Merchello.Testing` | `src/Merchello.Testing/` (test lib) | Fluent builders (`Store`, `Customer`, `Product`, `Basket`, `Invoice`) + SQLite `InMemoryMerchelloTestHost` |
