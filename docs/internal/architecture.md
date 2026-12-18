# Merchello Architecture

Code-verified architecture reference (`src/`). For coding rules see [AGENTS.md](../../AGENTS.md); for catalogs see [services-and-apis.md](services-and-apis.md), [events-jobs-caching.md](events-jobs-caching.md), and [subsystems/](subsystems/multi-store-pricing-and-commerce.md).

## 1. Solution Structure & Host Integration

| Project | Role |
| --- | --- |
| `src/Merchello.Core` | Domain models, `MerchelloDbContext`, services, factories, providers, notifications, jobs (zero ASP.NET UI coupling) |
| `src/Merchello.Core.Sqlite` / `SqlServer` | Provider-specific EF Core migrations (`SqliteMigrationProvider` enables WAL), design-time factories, auto-composers |
| `src/Merchello` | RCL / NuGet host: `Startup.AddMerchello()`, modular `DependencyInjection/`, RBAC policies, controllers, Razor checkout/email views, SignalR hubs, backoffice client (`Client/` → `wwwroot/App_Plugins/Merchello/`), passive `ai/` & `automate/` manifests |
| `src/Merchello.AI` | Optional `Umbraco.Community.Merchello.AI`: 6 `IAIEntityAdapter`s, 7 scopes, 25 RBAC `AIToolBase` tools (22 read + 3 stage), `MerchelloKnowledgeSet` (`MerchelloAIComposer`) |
| `src/Merchello.Automate` | Optional `Umbraco.Community.Merchello.Automate`: 36 store-aware triggers, 30 actions, notification bridge (`2250`), RBAC middleware & dispatch authorizer (`MerchelloAutomateComposer`) |
| `src/Merchello.Search` | Optional `Umbraco.Community.Merchello.Search`: `UmbracoSearchProvider` (`ISearchProvider`) against `Umbraco.Cms.Search.Core` (`IIndexer`/`ISearcher`), `MerchelloProductIndexDocumentBuilder`, `MerchelloProductContentChangeStrategy` for `Settings > Search` (`MerchelloSearchComposer`) |
| `src/Merchello.uSync` / `Deploy` / `Testing` | Optional agency DevOps & testing packages: uSync config sync (`uSync/v17/Merchello/*`), Deploy UDI connector (`umb://merchello-store-config/{guid}`), fluent builders + SQLite `InMemoryMerchelloTestHost` |
| `src/Merchello.Site` / `StarterSite.Template` | Example storefront & `dotnet new` starter template (opt out of CPM for standalone install) |
| `src/Merchello.ActionExamples` | Reference `IMerchelloAction` plugin package (15 actions + 7 sidebar panels) |
| `src/Merchello.ArchitectureAnalyzers` | 41 Roslyn analyzers (`MERCH001`–`MERCH041`) enforcing layering, EF/SQLite safety, multi-currency, tax, multi-store, security, factory, and notification invariants |
| `src/Merchello.Tests` | xUnit + Moq + Shouldly unit & SQLite integration test suite |

**Packaging & Releases:**
- Central Package Management (`src/Directory.Packages.props`) pins Umbraco CMS `[17.4.0, 18.0.0)`, `Umbraco.AI.Core` `[17.9.0, 18.0.0)`, `Umbraco.Automate.Core`/`.Testing` `[17.6.0, 18.0.0)`, and `Umbraco.Cms.Search.Core` `[17.2.0, 18.0.0)`. Shared metadata/SourceLink live in `src/Directory.Build.props`; the snupkg symbol-package settings live in `src/Directory.Build.targets` (they are conditioned on each csproj's `GeneratePackageOnBuild`, which `.props` is imported too early to see — CI asserts this via `scripts/ci/assert-symbol-packages.sh`).
- `v17/main` (`main`) ships **`2.x`** (Umbraco 17 LTS, `net10.0`); `v18/main` ships **`3.x`** (Umbraco 18, `net10.0`); `v19/main` ships **`4.x`** (Umbraco 19, `net11.0`, compiled with `.NET 11` runtime async). `.github/workflows/release.yml` publishes all **11** packable packages (`Core`, `Core.Sqlite`, `Core.SqlServer`, `Testing`, `Merchello`, `AI`, `Automate`, `uSync`, `Deploy`, `Search`, `StarterSite`) in dependency order via NuGet Trusted Publishing (OIDC, `leen3o`). `.github/workflows/docs.yml` runs `scripts/generate-llms-txt.ps1` + `mkdocs build --strict`.

**Host Registration (`Startup.AddMerchello(IEnumerable<Assembly>? pluginAssemblies = null)`):**
- Modularized across `src/Merchello/DependencyInjection/MerchelloBuilderExtensions.{Configuration,Host,HttpClients,Services,BackgroundJobs,Notifications,Mcp}.cs` with `MerchelloRegistrationMarker` idempotency guard.
- Registers `MerchelloDbContext` (`AddUmbracoDbContext` + `UseUmbracoDatabaseProvider`), `MerchelloAuthorizationPolicies.*`, collision-free OpenAPI (`CustomOperationHandler` → `UmbracoOperationId` on v17 / native `AddBackOfficeOpenApiDocument` on v18 & v19), 17 `IOptions<T>` types (18 `.Configure<T>` bindings with array `PostConfigure` replacement), `PostConfigure<SessionOptions>` (`IdleTimeout >= SessionSlidingTimeoutMinutes` + cookie flag alignment), `UmbracoPipelineFilter` (`PreRouting: UseMerchelloStoreContext`, `PostRouting: UseRateLimiter`, `UseMerchelloDiscountLinks`, `UseGoogleAutoDiscount`, `UseAgentAuthentication`, `Endpoints: MapMerchelloHubs` for `MerchelloPresenceHub` & `MerchelloDataSyncHub`), 3 ASP.NET rate-limit policies (`downloads`, `ucp`, `mcp-oauth`), OpenAPI docs (`merchello`, `merchello-storefront`), MCP server, factories, services, 27 `BackgroundService` workers, notification/startup handlers, and optional `ProductContentFinder`/`CheckoutContentFinder`/`UrlRedirectContentFinder`.
- **Roslyn Architecture Analyzers (`src/Merchello.ArchitectureAnalyzers/`, 41 rules `MERCH001`–`MERCH041`):** Enforce `NoDbContextInControllers`, `NoBusinessLogicInControllers`, `NoEfCoreCallsInControllers`, `EntityCreationViaFactory`, `RoroParameterModel`, `CrudResultForMutations`, `CancellationTokenOnAsyncServiceMethods`, `OnePublicTypePerFile`, `ConstructorInjectionOnly`, `NoAutoMapper`, `CentralizedCalculationSourceOfTruth`, `MultiCurrencyDirectionGuard`, `ShippingTaxSingleSourceOfTruth`, `TaxGroupIdPreservation`, `ShippingSelectionKeyContract`, `NoFixedCostOnDynamicShippingProvider`, `DigitalProductExtendedDataOnly`, `NoDirectInventoryMutation`, `NoNestedInventoryMutationInScope`, `NoBeginTransactionInsideEfCoreScope`, `NoMultipleExecuteWithContextOnSameScope`, `NoAwaitAfterEfCoreScopeComplete`, `NoQueryableMinMaxProjection`, `RequireSplitQueryForMultipleCollectionIncludes`, `NoInMemoryPagingAfterToListAsync`, `RequireUnwrapJsonElement`, `NoSyncStoreSettingsInAsyncContext`, `NotificationHandlerPriorityRange`, `NotificationHandlerFaultTolerance`, `NoExecutionContextSuppressFlowWithStoreContext`, `RequireStoreScopeOnProviderManagerCallForEntity`, `NoFailOpenNullServiceAuthorization`, `RequireStoreIdQueryFilterOrScope`, `NoAsyncMethodReturningStoreScope`, `NoRootRelativeUriAgainstBaseUri`, `NoUnboundedCompositeKeyAssignment`, `NoDirectAsyncCallUnderSuppressFlow`, `NoTaskWhenAllOverDbTouchingServices`, `NoDirectHttpClientWithoutSafeHandler`, `NoIsMultiStoreActiveSecurityGate`, and `RequireWriteContextForMutations`.

## 2. Domain Model (`MerchelloDbContext.cs`)

Authoritative table list: `src/Merchello.Core/Data/Context/MerchelloDbContext.cs` (currently **94** `DbSet<T>` tables):

- **Catalog, SEO & Localization:** `ProductRoot` (`RootProducts`, indexed `Vendor` `nvarchar(200)?`) `1:N` `Product` (variants, `HsCode`, `PackageConfigurations`, `IsPreOrder`, `ExpectedReleaseDateUtc`). `ProductRoot` owns `TaxGroupId`, options (`ProductOption`), `DefaultPackageConfigurations`, `AllowExternalCarrierShipping`, `ElementTypeAlias`/`ElementPropertyData`, `ViewAlias`, and digital `ExtendedData`. Also `ProductTag` (`NormalizedName` unique) + `ProductRootTag` (normalized product tags with idempotent startup backfill from legacy `ExtendedData`), `ProductCollection` (rich metadata `Slug` [filtered unique `WHERE [Slug] IS NOT NULL`], `Description`, `ImageMediaKey`, SEO `PageTitle`/`MetaDescription`/`NoIndex`, `DefaultSortOrder`, `CollectionType` `Manual|Automated`, `RuleMatchMode` `All|Any`, `RulesJson`, `LastEvaluatedAtUtc`, `DateCreatedUtc`/`DateUpdatedUtc` + idempotent startup slug backfill) + explicit `ProductRootCollection` join entity (`merchelloProductRootCollections` with `SortOrder` for `Featured` ordering and `IsAutomatic` flag for materialized Smart Collection memberships), `ProductType`, `ProductFilterGroup`/`ProductFilter`, `ProductBundleComponent`, `ProductFeed`, `ProductSyncRun`/`Issue`, `UrlRedirect` (`merchelloUrlRedirects`, store/culture-scoped explicit 301/302 redirects with paired filtered unique indexes on `StoreId` + `CultureKey` + `SourcePath`), `ProductUrlHistory` (`merchelloProductUrlHistory`, immutable product/localized/variant URL change history with `Pending`/`RedirectActive`/`Dismissed` resolution — never auto-creating 301s), 7 `*Translation` tables, and standalone `SearchProviderSetting`.
- **Multi-Store, Markets & Pricing:** `MerchelloStore` (incl. `OrderStatusSigningSecret` for persistent HMAC guest order status tokens), `MerchelloStoreDomain`, `MerchelloStoreProduct`, `MerchelloStoreWarehouse`, `Market`, `MarketCountry`, `PriceList`, `PriceListEntry`, `PriceListAssignment`.
- **Warehouses & Stock:** `Supplier` `1:N` `Warehouse` (incl. `AllowLocalPickup`, `PickupInstructions`, `ExpectedReadyTimeLabel`, `PickupOperatingHoursJson`) `1:N` `ServiceRegions`, `ShippingOptions`, `WarehouseProviderConfig`; `ProductRootWarehouse` (`PriorityOrder`), `ProductWarehouse` (`Stock`, `ReservedStock`, `TrackStock`, `AllowBackorder`, `BackorderLimit`, `RowVersion`), `InventoryMovement`.
- **Commerce & Accounting:** `Customer` `1:N` `Invoice` (incl. `TagsJson`, `IsArchived`, `ArchivedAtUtc`, `CustomerNote`, `DeliveryInstructions`, `IsGift`, `GiftMessage` — all scrubbed on GDPR erasure), `CustomerAddress`, `CustomerSegment`/`Member`; `Invoice` `1:N` `Order` (incl. `FulfillmentType`: `Parcel | LocalPickup`) `1:N` `Shipment` (`N:1 Warehouse`, incl. `ShipmentType`, `ReadyForPickupDate`, `PickedUpDate`, `PickedUpBy` [scrubbed on GDPR erasure], `PickupConfirmedByUser`), `Order` `1:N` `LineItem`; `Payment` (`IdempotencyKey`, `WebhookEventId`), `SavedPaymentMethod`, `DownloadLink`, `CustomOrderStatus`, `DocumentTemplate`, `DraftOrder`/`DraftOrderLineItem`, `GiftCard`/`GiftCardTransaction` (filtered unique idempotency indexes on `ReturnId` + `TransactionType`), `Subscription`/`SubscriptionInvoice`, `Return` (`DateInTransit`, `ConcurrencyStamp`) / `ReturnLineItem` / `ReturnReason` (store-scoped `StoreId` with paired filtered unique indexes on `RmaNumber` and `ReturnReason.Name`).
- **Checkout & Marketing:** `Basket` (incl. `CustomerNote`, `DeliveryInstructions`, `IsGift`, `GiftMessage`), `AbandonedCheckout`, `Discount` `1:N` `DiscountUsage` & `DiscountCouponCode`, `UpsellRule` `1:N` `UpsellEvent`.
- **Tax, Providers, Delivery & AI/Protocols:** `TaxGroup`/`TaxGroupRate`, `ShippingTaxOverride`, TPH `ProviderConfiguration` (paired filtered unique indexes on `StoreId`), `FulfilmentSyncLog`/`WebhookLog`, `WebhookSubscription`, `EmailConfiguration`, `OutboundDelivery` (`Webhook=0`, `Email=1`), `SigningKey`/`ProtocolSession`/`ProtocolIdempotencyRecord` (UCP), `DataSyncSession`/`Run`/`RunRecord`/`Issue`/`MappingPreset`, `McpOAuthClient`/`AuthorizeRequest`/`Code`/`Grant`/`ApiKey`/`ActionProposal`, `AuditTrailEntry` (active for MCP/Privacy/Merge).
- **Unbuilt `4.x` Scaffolded Tables (`docs/future/`):** Full domain-wide `AuditTrailEntry` UI (see `docs/future/audit-trail.md`).

### Product Routing, Stock & Lifecycle
- Virtual routing & SEO: `/{root-url}[/{variant-url}]` → `ProductContentFinder` → `MerchelloPublishedProduct` (`"MerchelloProduct"`) → `MerchelloProductController` → `MerchelloProductViewModel`. Rich text renders via `.ToTipTapHtml(RichTextRenderer)`. When no Umbraco page, URL alias, checkout route, or live published product/variant matches, `UrlRedirectContentFinder` (registered after `CheckoutContentFinder` and `ContentFinderByUrlAlias`) checks cached explicit/manual `IUrlRedirectService` rules (matching culture-prefixed paths first, flattening chains across culture fallbacks, and preserving store prefix, RFC 3986 escaping, and query strings). `ProductSitemapController` serves dynamic multi-store `/sitemap-products.xml` (50k-URL index pagination, `hreflang` alternates, `HEAD`, `ETag`/`If-Modified-Since`/`304`, decoupled from untrusted `Request.Host`, and partitioned by store scope).
- Stock status: `InStock | LowStock | OutOfStock | Untracked` (plus `Backordered` / `Backorder Open` in cross-location inventory when `AllowBackorder = true` or `ReservedStock > Stock`). Tracked `ReorderPoint == null` falls back to DB `LowStockThreshold` (`5`). Lifecycle: Reserve (`Reserved += qty`, allowing negative availability up to `BackorderLimit` when `AllowBackorder == true` and routing orders to `OrderStatus.AwaitingStock`), Allocate (`Stock -= qty`, `Reserved -= qty`), Release (`Reserved -= qty`), and strict FIFO promotion (`IBackorderPromotionService`) on stock replenishment or reservation release.
- Order statuses: `Pending → AwaitingStock → ReadyToFulfill → Processing → PartiallyShipped / Shipped → Completed`, plus `Cancelled` / `OnHold` and optional `CustomOrderStatus` sub-statuses.
- `Invoice.Source` (`Constants.InvoiceSources`): `web`, `ucp`, `api`, `pos`, `draft` (legacy alias `Manual`), `mobile`, `import`, `other`.

## 3. Tax & Gross Pricing Architecture

```text
ProductRoot.TaxGroupId → LineItemFactory.CreateFromProduct() → Basket.LineItems
 → CheckoutService.ResolveLineItemTaxRatesAsync() (ITaxService.GetApplicableRateAsync: State → Country → TaxGroup default)
 → LineItemService.CalculateFromLineItems() → ITaxCalculationService.CalculateOrderTax()
 → Order.LineItems → InvoiceService builds TaxableLineItem (TaxGroupId preserved)
 → ITaxOrchestrationService.CalculateAsync() → Active ITaxProvider.CalculateOrderTaxAsync()
```

- **Shipping tax & provider orchestration:** Canonical shipping tax modes (`NotTaxed`, `FixedRate`, `Proportional`, `ProviderCalculated`) and `ManualTaxProvider` precedence live in [shipping-tax-fulfilment.md](subsystems/shipping-tax-fulfilment.md).
- **Tax-Inclusive (Gross) Pricing & B2B VAT Stripping:** When `MerchelloStore.PricesIncludeTax == true`, catalog prices are gross. Fixed-gross back-out computes `net = Round(gross / (1 + rate))` and `tax = gross - net`; discounts reduce gross before VAT back-out; `CalculateProportionalShippingTax` backs out VAT when `ShippingPricesIncludeTax == true`. When `Customer.TaxExempt == true`, embedded home VAT is stripped first on both products and gross shipping (`gross / (1 + homeRate)`, `tax = 0`) so exempt B2B buyers never pay gross VAT. On storefront checkout, `Customer.TaxExempt` requires an authenticated member-linked customer (`MemberKey != null && priorBasketCustomerId == customer.Id`; backoffice/draft orders unaffected). `EnableCrossBorderDynamicVat` adjusts gross across destination VAT rates.

## 4. Multi-Currency, Price Lists & Store Isolation

### Rate Direction (Non-Negotiable)
Basket amounts stay in **store currency**; display currency cookie (`Constants.Cookies.Currency`, 30d; auto-mapped via `ICountryCurrencyMappingService`) updates `basket.Currency`/`CurrencySymbol`, never stored amounts. Rates persist as **presentment-to-store** (`1.25` ⇒ `1 GBP = 1.25 USD`); `StorefrontDisplayContext.ExchangeRate` is **store-to-presentment** (`0.80` for `USD → GBP`):

| Context | Formula | API |
| --- | --- | --- |
| UI Display | `NET * (1 + taxRate/100) [if DisplayPricesIncTax & !CatalogPricesIncludeTax] * displayRate` → `ICurrencyService.Round()` | `GetDisplayPriceAsync()`, `GetDisplayLineItemTotal()`, `GetDisplayAmounts()` |
| Checkout / Invoice | `Round(storeAmount / pricingQuote.Rate, presentmentCurrency)` (unless fixed price list override) | `InvoiceService.CreateOrderFromBasketAsync()` |
| Reporting (`*InStoreCurrency`) | `Round(presentmentAmount * pricingQuote.Rate, storeCurrency)` | Locked on `Invoice`, `Order`, `LineItem` |

- **Fixed Presentment Price Lists:** When a fixed `PriceListEntry` matches, persist `PresentmentUnitPriceOverride` + `PriceListId` + `MarketId` on basket/session so checkout charges the exact fixed presentment price (zero reverse-FX rounding drift), while locking `PricingExchangeRate` at invoice creation for `*InStoreCurrency` reporting.
- **Worked example (USD store, UK customer, 20% VAT, store→presentment `0.80`, presentment→store `1.25`):** `$100` NET → display `£96.00` inc tax; basket stores `$100/$20/$120` USD; invoice locks `1.25` (`frankfurter`) → `Invoice.Total = £96.00`, `TotalInStoreCurrency = $120.00`. Charge via `ICurrencyService.ToMinorUnits` (never display amounts).
- **Multi-currency fields:** `Invoice` (`CurrencyCode`, `StoreCurrencyCode`, `PricingExchangeRate`/`Source`/`TimestampUtc`, totals + `*InStoreCurrency`); `Order` (`ShippingOptionId`, `ShippingProviderKey/ServiceCode/ServiceName/ServiceCategory`, `ShippingCost` + `InStoreCurrency`, `QuotedShippingCost`/`QuotedAt`, `DeliveryDateSurcharge` + `InStoreCurrency`); `LineItem` (`Amount`/`Cost` + `*InStoreCurrency`); `AbandonedCheckout` (`BasketTotal` + `InStoreCurrency`).
- **Guardrails:** Resolve store currency via `IMerchelloStoreSettingsService.GetRuntimeSettings()`; `PaymentService.RecordPaymentAsync()` fails closed on currency mismatch and backfills settlement/risk on duplicate `TransactionId`; `CalculatePaymentStatus()` never sums foreign `Payment.Amount` when `AmountInStoreCurrency` is null; `BasketMatchesInvoice` invalidates unpaid invoice reuse when `basket.Currency != invoice.CurrencyCode`. Provider currency quirks: Stripe `UGX`/`ISK` `*100` & 3-decimal nearest `10`; PayPal `HUF`/`TWD`/`JPY`/`KRW` zero-decimal; Braintree `merchantAccountIdsByCurrency` fail-closed; WorldPay `currencyCode` + `exponent`.
- **Stateful `*ProviderManager` Credential Isolation:** Partition manager caches by `storeId` (`Guid.Empty` for Global) and instantiate isolated provider instances (`extensionManager.GetInstances<T>(useCaching: false, ...)`) for Store Overrides so credentials never leak across stores.

## 5. Checkout Flow & Asset Pipeline

```text
Basket (store currency) → IOrderGroupingStrategy.GroupItemsAsync() (warehouse priority → region → stock)
 → Flat-rate (ShippingCostResolver: State → Country → * → FixedCost + tiers) + Dynamic quotes (IShippingQuoteService)
 → SelectionKey ("so:{guid}" | "dyn:{provider}:{serviceCode}" | "pickup:{warehouseId}") → Invoice (rate locked) → Orders (1/group) → Shipments
```

- **Service regions:** empty = global; `(US, null, Exclude=false)` = all US; `(US, HI, Exclude=true)` = excludes HI; state overrides country.
- **Asset pipeline (`src/Merchello/Client`, `npm run build` → `wwwroot/App_Plugins/Merchello/`):**
  - `build:checkout` (`vite.checkout.config.ts` + `scripts/build-checkout-adapters.mjs` + Tailwind): `Client/src/checkout/*` (Light-DOM Lit + TS + DOMPurify, zero CDN) → `js/checkout/checkout-app.js`, 11 IIFE `js/checkout/adapters/*.js`, `css/checkout.css` (unhashed).
  - `build:widgets` (`scripts/build-storefront-widgets.mjs`): `Client/src/storefront-widgets/*` → `js/storefront/{account-portal,mini-cart}.js` (unhashed).
  - `build:backoffice`: hashed `merchello.js` + chunks + copies `Client/public/` (`js/checkout/{analytics,confirmation,post-purchase}.js`, `img/*`).

## 6. Store Settings Single-Owner Model & `appsettings.json` (`MerchelloBuilderExtensions.Configuration.cs`)

- **Single-owner split:** Merchant settings (store identity, currency, default shipping country, `DisplayPricesIncTax`, `PricesIncludeTax`, `ShowStockLevels`, `LowStockThreshold`, invoice prefix, `StoreMode`, calculation/rounding controls, policies & `TermsUrl`/`PrivacyUrl`/`RefundPolicyUrl`/`ShippingPolicyUrl` + rich-text content, `Returns` / RMA policy settings, checkout branding/OrderTerms/field & gift-mode toggles, email sender/theme, abandoned checkout & invoice reminder schedules, UCP/MCP toggles) live in **Backoffice (`Merchello > Store Settings` → `MerchelloStore`)**, read via `IMerchelloStoreSettingsService.GetRuntimeSettingsAsync()`. Infrastructure/deployment settings stay in `appsettings.json`.
- **Mechanics:** Bootstraps from `IOptionsMonitor` before a DB row exists (30m negative cache via `[NotMapped] IsPersistedInDatabase`), retries first-insert `DbUpdateException`, syncs `Policies` ↔ `Ucp` URLs, never bakes `HttpContext.Request` host into editable DTOs. `StoreConfigurationDiagnostics`, `StoreConfigurationHealthCheck`, and `LogStoreConfigurationDiagnosticsHandler` warn on lingering merchant keys in `appsettings.json`, non-Dev `InstallSeedData`/test providers, and short/missing `DownloadTokenSecret`.
- **Array `PostConfigure` replacement:** Configured arrays (`OptionTypeAliases`, `OptionUiAliases`, `ProductViewLocations`, `Webhooks:RetryDelaysSeconds`, `Email:TemplateViewLocations`, `Email:RetryDelaysSeconds`, `Protocols:Ucp:AllowedAgents`, `Fulfilment:RetryDelaysMinutes`) replace C# defaults rather than appending.

| `appsettings.json` Section | Options Type (17 distinct types / 18 bindings) |
| --- | --- |
| `Merchello` | `MerchelloSettings` (`EnableCheckout`, `EnableProductRendering`, `InstallSeedData`, `DownloadTokenSecret`, `OrderStatusTokenSecret`, `Cookies`, `OrderGroupingStrategy`, option/view aliases, member group) |
| `Merchello:GoogleShoppingCategories` | `GoogleShoppingCategorySettings` |
| `Merchello:Checkout` | `CheckoutSettings` |
| `Merchello:AbandonedCheckout` (+ legacy `Checkout:AbandonedCart`) | `AbandonedCheckoutSettings` |
| `Merchello:Cache` / `ExchangeRates` | `CacheOptions` / `ExchangeRateOptions` |
| `Merchello:ProductFeeds` / `ProductSync` / `DataSync` | `ProductFeedSettings` / `ProductSyncSettings` / `DataSyncSettings` |
| `Merchello:Webhooks` / `Email` / `Invoices:Reminders` | `WebhookSettings` / `EmailSettings` / `InvoiceReminderSettings` |
| `Merchello:Protocols` / `Fulfilment` / `Upsells` | `ProtocolSettings` (incl. `Ucp`) / `FulfilmentSettings` / `UpsellSettings` |
| `Merchello:Authorization` / `Mcp` | `MerchelloAuthorizationOptions` / `McpOptions` (`AllowEnable` host kill-switch) |
| *(Optional companion sections)* | `Merchello:Automate` (`MerchelloAutomateOptions`), `Merchello:uSync` (`MerchelloUSyncOptions`) |
