# Merchello Architecture

Internal architectural reference verified against `src/`. For rules and coding standards see [AGENTS.md](../../AGENTS.md). For service/API catalogs see [services-and-apis.md](services-and-apis.md); for events/jobs/caching see [events-jobs-caching.md](events-jobs-caching.md).

## 1. Solution Structure & Host Integration

| Project | Role |
| --- | --- |
| `src/Merchello.Core` | Domain models, `MerchelloDbContext`, services, factories, providers, notifications, jobs (no web/ASP.NET UI coupling) |
| `src/Merchello.Core.Sqlite` | SQLite EF Core migrations, `SqliteMigrationProvider` (enables WAL mode), `EFCoreSqliteComposer` |
| `src/Merchello.Core.SqlServer` | SQL Server EF Core migrations, `SqlServerMigrationProvider`, `EFCoreSqlServerComposer` |
| `src/Merchello` | Razor Class Library / NuGet host: `Startup.AddMerchello()` + modular `DependencyInjection/`, `MerchelloAuthorizationPolicies.SectionAccessMerchello`, controllers, Razor checkout/email views, SignalR presence hub, backoffice client (`Client/` → `wwwroot/App_Plugins/Merchello/`) including zero-coupling `uaiEntityAdapter` manifests |
| `src/Merchello.AI` | Optional companion NuGet package (`Umbraco.Community.Merchello.AI`): native Umbraco.AI backend `IAIEntityAdapter`s, 25 permission-gated `AIToolBase` tools (22 read-only + 3 guarded Backoffice staging tools, multi-store aware), 7 `AIToolScopeBase` scopes, and `MerchelloKnowledgeSet` (auto-wired via `MerchelloAIComposer`) |
| `src/Merchello.Automate` | Optional companion NuGet package (`Umbraco.Community.Merchello.Automate`): 36 store-aware triggers, 30 store-scoped actions, `MerchelloAutomateNotificationBridgeHandler` (`Priority 2250`), RBAC middleware & dispatch authorizer, refund-cap enforcement |
| `src/Merchello.uSync` | Optional companion NuGet package (`Umbraco.Community.Merchello.uSync`): zero-PII/zero-secret store config folder sync under `uSync/v17/Merchello/*` |
| `src/Merchello.Deploy` | Optional companion NuGet package (`Umbraco.Community.Merchello.Deploy`): `umb://merchello-store-config/{guid}` UDI artifact connector for Umbraco Cloud / Deploy |
| `src/Merchello.Testing` | Public testing utilities package (`Umbraco.Community.Merchello.Testing`): fluent entity builders (`StoreBuilder`, `CustomerBuilder`, `ProductBuilder`, `BasketBuilder`, `InvoiceBuilder`) and isolated SQLite `InMemoryMerchelloTestHost` |
| `src/Merchello.Site` | Example Umbraco v17 storefront & starter site template source (keeps inline package versions for `Merchello.StarterSite.Template`) |
| `src/Merchello.ActionExamples` | Example `IMerchelloAction` plugin package (`Client/` + C#) |
| `src/Merchello.ArchitectureAnalyzers` | Roslyn analyzers enforcing architecture rules across projects |
| `src/Merchello.StarterSite.Template` | `dotnet new` starter template package |
| `src/Merchello.Tests` | xUnit + Moq + Shouldly unit & SQLite integration test suite |

**Build & Packaging Hygiene:**
- Central Package Management (`src/Directory.Packages.props`) pins Umbraco CMS to `[17.4.0, 18.0.0)` and `Umbraco.AI.Core` to `[17.9.0, 18.0.0)` (disabled for `Merchello.Site` and `Merchello.StarterSite.Template`).
- Shared metadata, deterministic SourceLink/snupkg symbols, and local `NugetSource/` packaging live in `src/Directory.Build.props`.
- Release lines: `v17/main` (tracked by `main`, `2.x` for Umbraco 17 LTS) and `v18/main` (`3.x` for Umbraco 18). Releases publish all 6 packages in dependency order via `.github/workflows/release.yml` using NuGet Trusted Publishing (OIDC via `NuGet/login`, owner `leen3o`) + GitHub Releases; GitHub Pages docs deploy from `main` via `.github/workflows/docs.yml`.

**Explicit host opt-in (`Startup.AddMerchello`):**
```csharp
builder.CreateUmbracoBuilder()
    .AddBackOffice()
    .AddWebsite()
    .AddComposers()
    .AddMerchello(pluginAssemblies) // optional external plugin assemblies
    .Build();
```
- Modularized across `src/Merchello/DependencyInjection/MerchelloBuilderExtensions.*.cs` (`Configuration`, `Host`, `HttpClients`, `Services`, `BackgroundJobs`, `Notifications`, `Mcp`) with an idempotency guard (`MerchelloRegistrationMarker`).
- Registers `MerchelloDbContext` via `AddUmbracoDbContext` + `UseUmbracoDatabaseProvider`, dedicated `MerchelloAuthorizationPolicies.SectionAccessMerchello` authorization policy (requiring `Constants.Sections.Merchello`), collision-free OpenAPI operation IDs (`CustomOperationHandler` delegating to `UmbracoOperationId` on v17 / native `AddBackOfficeOpenApiDocument` on v18), 18 `IOptions<T>` sections (with array `PostConfigure` replacement), `PostConfigure<SessionOptions>` (auto-aligns `IdleTimeout >= Checkout:SessionSlidingTimeoutMinutes` and cookie flags), `MerchelloStartupFilter`, SignalR hubs (`MapMerchelloHubs()` for `MerchelloPresenceHub` and `MerchelloDataSyncHub`), `"downloads"` (30/min, queue 5) and `"ucp"` (120/min per IP, queue 10) rate limiters, OpenAPI docs (`merchello`, `merchello-storefront`), built-in OAuth 2.1 Streamable HTTP MCP server (`McpEndpointController`, `McpOAuthController`, `McpWellKnownController`, `McpAdminApiController`, `McpProposalsApiController`), singleton domain factories, scoped services, 20 `BackgroundService` jobs, notification handlers, startup handlers (`RunMerchMigration`, `EnsureBuiltInPaymentProvidersHandler`, `EnsureAdminSectionAccessHandler`, `EnsureMerchelloPermissionsHandler`, `MerchelloUserGroupPrivilegeGuardHandler`, `InitializeMerchelloDataTypesHandler`, `LogStoreConfigurationDiagnosticsHandler`), and optional content finders (`ProductContentFinder`, `CheckoutContentFinder` gated by `Merchello:EnableProductRendering` and `Merchello:EnableCheckout`).
- **Layering:** `Controllers` (HTTP only, no `DbContext`, no business math) → `Services` (business logic, `EFCoreScope`, RORO parameters, `CrudResult<T>`) → `Factories` (stateless singletons; all entity creation).

## 2. Domain Model & Entity Relationships

`MerchelloDbContext` (`src/Merchello.Core/Data/Context/MerchelloDbContext.cs`) registers 65 `DbSet<T>` tables:

- **Catalog:** `ProductRoot` (`RootProducts`) `1:N` `Product` (variants, `HsCode`, `PackageConfigurations`). `ProductRoot` owns `TaxGroupId`, options (`ProductOption`), `DefaultPackageConfigurations`, `AllowExternalCarrierShipping`, `ElementTypeAlias`/`ElementPropertyData` (optional Umbraco Element Type JSON), `ViewAlias` (default `~/Views/Products/{ViewAlias}.cshtml`), and digital `ExtendedData`. Collections (`ProductCollection`), types (`ProductType`), filters (`ProductFilterGroup` `1:N` `ProductFilter`), feeds (`ProductFeed`), CSV sync (`ProductSyncRun` `1:N` `ProductSyncIssue`).
- **Warehouses & Stock:** `Supplier` `1:N` `Warehouse` `1:N` `ServiceRegions`, `ShippingOptions` (`ShippingCosts`, weight tiers, postcode rules), `WarehouseProviderConfig` (per-provider markup/exclusions). `Warehouse` `M:N` `ProductRoot` via `ProductRootWarehouse` (`PriorityOrder`), `M:N` `Product` via `ProductWarehouse` (`Stock`, `ReservedStock`, `TrackStock`, `RowVersion`).
- **Commerce & Accounting:** `Customer` `1:N` `Invoice`, `M:N` `CustomerSegment` (`CustomerSegmentMember` for manual segments; criteria evaluator for automated). `Invoice` `1:N` `Order` `1:N` `Shipment` (`N:1 Warehouse`). `Order` `1:N` `LineItem`. `Invoice` `1:N` `Payment` (`IdempotencyKey`, `WebhookEventId`), `Invoice` `1:N` `DownloadLink` (`N:1 LineItem, Customer`).
- **Checkout & Marketing:** `Basket`, `AbandonedCheckout`, `Discount` `1:N` `DiscountUsage` (JSON `TargetRules`, `EligibilityRules`, `BuyXGetYConfig`, `FreeShippingConfig`), `UpsellRule` `1:N` `UpsellEvent`.
- **Tax, Providers & Integrations:** `TaxGroup` `1:N` `TaxGroupRate`, `ShippingTaxOverride`, `ProviderConfiguration` (payment/shipping/tax/fulfilment/exchange/address settings; secrets encrypted via `IProviderSettingsProtector`), `FulfilmentSyncLog`, `FulfilmentWebhookLog`, `SavedPaymentMethod`, `WebhookSubscription` (`Secret`, `AuthHeaderValue`, and `Headers` encrypted at rest via `IProviderSettingsProtector`), `EmailConfiguration`, `OutboundDelivery` (unified `DeliveryType`: Webhook=0, Email=1), `SigningKey` (UCP ES256 keys), `ProtocolSession`, `ProtocolIdempotencyRecord`, `MerchelloStore`, **DataSync** (`DataSyncSession`, `DataSyncRun`, `DataSyncRunRecord`, `DataSyncIssue`, `DataSyncMappingPreset`), and **Built-In MCP Server & Guarded Proposals** (`McpOAuthClient`, `McpOAuthAuthorizeRequest`, `McpOAuthCode`, `McpOAuthGrant`, `McpApiKey`, `McpActionProposal`, plus active `AuditTrailEntry` audit logging).
- **Pre-v19 Parity Subsystems (Shipped in `2.x`/`3.x`):** Multi-Store (`MerchelloStore`, `MerchelloStoreDomain`, `MerchelloStoreProduct`, `MerchelloStoreWarehouse`, `IStoreContext`), Markets & Fixed Price Lists (`Market`, `MarketCountry`, `PriceList`, `PriceListEntry`, `PriceListAssignment`, `IPriceResolutionService`), Tax-Inclusive Gross Pricing & B2B VAT Stripping, Multi-Language Translations (`ProductRootTranslation`, etc., `ICheckoutLocalizationService`), Multi-Gateway Subscriptions (`Subscription`, `SubscriptionInvoice`, `ISubscriptionPaymentProvider`), Product Bundles (`ProductBundleComponent`, `IProductBundleService`), Product Lifecycle / `IProductAdapter` / `IProductPricingResolver` / Custom Inputs / `ProtectedExtendedData`, Gift Cards (`GiftCard`, `GiftCardTransaction`, `IGiftCardService`), Draft Orders (`DraftOrder`, `IDraftOrderService`), Customer Account Portal & Saved Addresses (`CustomerAddress`, `ICustomerAccountService`), Composable Discounts (`DiscountCouponCode`, `IDiscountRuleProvider`, `IPriceAdjusterPipeline`), Custom Order Sub-Statuses & Document Templates (`CustomOrderStatus`, `DocumentTemplate`, `IOrderDocumentRenderer`), Headless Catalog API & Pluggable Search (`SearchProviderSetting`, `ISearchProvider`, `DatabaseSearchProvider`, `LuceneSearchProvider`), and Core JSON Config Sync (`IStoreConfigSyncService`).
- **Remaining Planned / Scaffolded Tables (`4.x`, see `docs/future/`):** `Return`, `ReturnLineItem`, `ReturnReason` (and full domain-wide `AuditTrailEntry` UI — `AuditTrailEntry` is already actively written by MCP & Customer Privacy/Merge).

### Product Routing & Stock Status
- Root-level virtual routing (no Umbraco content nodes needed): `/{root-url}` (default variant) and `/{root-url}/{variant-url}` → `ProductContentFinder` → `MerchelloPublishedProduct` (`ContentType.Alias = "MerchelloProduct"`) → `MerchelloProductController` → `MerchelloProductViewModel`.
- Rich text (TipTap): `@Model.ProductRoot.Description.ToTipTapHtml(RichTextRenderer)` resolves links, media, and blocks.
- Stock status computed by backend: `InStock | LowStock | OutOfStock | Untracked` (`TrackStock = false` for digital/services/drop-ship). When `ProductWarehouse.ReorderPoint` is `null` on tracked items, `InventoryService`, `WarehouseService`, and `ProductService` fall back to the DB-backed Store `LowStockThreshold` (default `5`). `ProductService.QueryProducts()` also supports filtering by `ProductTypeAlias`.
- Tracked stock lifecycle: Reserve (`Reserved += qty` when `Stock - Reserved >= qty`), Allocate on shipment (`Stock -= qty`, `Reserved -= qty`), Release on cancel (`Reserved -= qty`).

### Order Lifecycle & Invoice Source Tracking
- Order statuses (`OrderStatus`): `Pending → AwaitingStock → ReadyToFulfill → Processing → PartiallyShipped / Shipped → Completed`; any non-shipped/completed → `Cancelled` or `OnHold`.
- `Invoice.Source` (`InvoiceSource`, `Constants.InvoiceSources`): `web` (default), `ucp`, `api`, `pos`, `draft` (`Manual` is legacy alias for `Draft`), `mobile`, `import`, `other`. Captures `DisplayName`, `SourceId`, `SourceName`, `ProtocolVersion`, `ProfileUri`, `SessionId`, `Metadata`, `RecordedAtUtc`. Query via `InvoiceQueryParameters.SourceType`.

## 3. Tax Architecture

### Product Tax & `TaxGroupId` Flow
```text
ProductRoot.TaxGroupId
 → LineItemFactory.CreateFromProduct() (captures TaxGroupId + default TaxRate)
 → Basket.LineItems
 → CheckoutService.ResolveLineItemTaxRatesAsync() (ITaxService.GetApplicableRateAsync: State → Country → TaxGroup default)
 → LineItemService.CalculateFromLineItems() → ITaxCalculationService.CalculateOrderTax()
 → Order.LineItems → InvoiceService builds TaxableLineItem (TaxGroupId preserved)
 → Active ITaxProvider.CalculateOrderTaxAsync() (maps TaxGroupId → provider tax code, e.g. Avalara fallback P0000000)
```
Use `ITaxOrchestrationService.CalculateAsync()` to coordinate checkout and provider tax calculation; never call tax providers directly from controllers.

### Shipping Tax
Always query `ITaxProviderManager.GetShippingTaxConfigurationAsync(countryCode, stateCode)` → `ShippingTaxConfigurationResult`:

| `ShippingTaxMode` | `Rate` | Behavior |
| --- | --- | --- |
| `NotTaxed` | `0m` | Shipping explicitly not taxed |
| `FixedRate` | `decimal` (0–100) | Apply returned fixed rate |
| `Proportional` | `null` | `ITaxCalculationService.CalculateProportionalShippingTax()`: `shippingAmount * (lineItemTax / taxableSubtotal)` (EU/UK VAT compliant) |
| `ProviderCalculated` | `null` | Authoritative external provider calculates from full order context; centralized fallback uses proportional |

**`ManualTaxProvider` 5-tier priority:**
1. Regional `ShippingTaxOverride` with `ShippingTaxGroupId == null` → `NotTaxed`
2. Regional `ShippingTaxOverride` with `ShippingTaxGroupId` set → `FixedRate`
3. Global `isShippingTaxable == false` → `NotTaxed`
4. Global `isShippingTaxable == true` + `shippingTaxGroupId` → `FixedRate`
5. Global `isShippingTaxable == true` + no group → `Proportional`

Required entry points: `CheckoutService.CalculateBasketAsync()`, `StorefrontContextService.GetDisplayContextAsync()`, and invoice shipping tax recalculation (`InvoiceService` / `InvoiceEditService`).

## 4. Multi-Currency & Tax-Inclusive Display

### Core Rule: Basket Stays in Store Currency
Changing display currency updates the customer cookie (`Constants.Cookies.Currency`, 30-day expiry; auto-mapped from country via `ICountryCurrencyMappingService`, 80+ mappings) and `basket.Currency`/`CurrencySymbol`, **never** `basket.Total`/`SubTotal`/`Tax`/`Shipping`.

### Rate Direction (Non-Negotiable)
Rates are stored as **presentment-to-store** (e.g., `1.25` means `1 GBP = 1.25 USD`), while `StorefrontDisplayContext.ExchangeRate` is **store-to-presentment** (e.g., `0.80` for `USD → GBP`):

| Context | Formula | API |
| --- | --- | --- |
| UI Display (product/cart) | `NET * (1 + taxRate/100) [if DisplayPricesIncTax] * displayExchangeRate` → `ICurrencyService.Round()` | `GetDisplayPriceAsync()`, `GetDisplayLineItemTotal()`, `GetDisplayAmounts()` |
| Checkout / Invoice Creation | `Round(storeAmount / pricingQuote.Rate, presentmentCurrency)` | `InvoiceService.CreateOrderFromBasketAsync()` (`ConvertToPresentmentCurrency`) |
| Reporting (`*InStoreCurrency`) | `Round(presentmentAmount * pricingQuote.Rate, storeCurrency)` | Locked on `Invoice`, `Order`, `LineItem` |

- **Worked example (USD store, UK customer, 20% VAT, store→presentment = 0.80, presentment→store = 1.25):**
  - Product DB price: `$100` NET → display inc tax: `$100 * 1.20 * 0.80 = £96.00`.
  - Basket stored: `SubTotal=$100, Tax=$20, Total=$120` (USD).
  - Invoice creation locks `PricingExchangeRate=1.25`, `PricingExchangeRateSource="frankfurter"`, `PricingExchangeRateTimestampUtc`: `Invoice.Total = $120 / 1.25 = £96.00`, `Invoice.TotalInStoreCurrency = £96 * 1.25 = $120.00`.
  - Payment provider charges `£96.00` (using `ICurrencyService.ToMinorUnits`; respects currency decimals: JPY=0, BHD=3, default=2). **Never charge from display amounts.**

### `StorefrontDisplayContext` (`src/Merchello.Core/Storefront/Models/StorefrontDisplayContext.cs`)
`CurrencyCode`, `CurrencySymbol`, `DecimalPlaces`, `ExchangeRate`, `StoreCurrencyCode`, `DisplayPricesIncTax`, `TaxCountryCode`, `TaxRegionCode`, `IsShippingTaxable`, `ShippingTaxRate`, `ShippingTaxMode` (default `ProviderCalculated`). Built by `IStorefrontContextService.GetDisplayContextAsync()`.

### Multi-Currency Fields Matrix
- **Invoice:** `CurrencyCode`, `CurrencySymbol`, `StoreCurrencyCode`, `PricingExchangeRate`, `PricingExchangeRateSource`, `PricingExchangeRateTimestampUtc`, `Total`/`SubTotal`/`Tax`/`Discount` (presentment) + `*InStoreCurrency` (reporting).
- **Order:** `ShippingOptionId` (`Guid.Empty` for dynamic), `ShippingProviderKey`, `ShippingServiceCode`, `ShippingServiceName`, `ShippingServiceCategory`, `ShippingCost`/`ShippingCostInStoreCurrency`, `QuotedShippingCost`, `QuotedAt`, `DeliveryDateSurcharge`/`DeliveryDateSurchargeInStoreCurrency`.
- **LineItem:** `Amount`/`AmountInStoreCurrency`, `Cost`/`CostInStoreCurrency` (COGS; add-on cost from `ExtendedData["CostAdjustment"]`).
- **AbandonedCheckout:** `CurrencyCode`, `CurrencySymbol`, `BasketTotal` (customer display currency), `BasketTotalInStoreCurrency` (canonical store currency for analytics/totals).

### Enterprise Multi-Currency Guardrails
- **Runtime store currency:** Always resolve store currency from `IMerchelloStoreSettingsService.GetRuntimeSettings().Merchello.StoreCurrencyCode` (with `IOptions<MerchelloSettings>` fallback), never assume static startup `StoreCurrencyCode` when backoffice store settings can change at runtime.
- **Payment currency validation & settlement backfill:** `PaymentService.RecordPaymentAsync()` fails closed when `CurrencyCode != invoice.CurrencyCode`, and on duplicate `TransactionId` backfills missing settlement (`SettlementCurrencyCode`, `SettlementExchangeRate`, `SettlementAmount`, `SettlementExchangeRateSource`) and risk fields. `CalculatePaymentStatus()` never sums raw foreign `Payment.Amount` into store totals when `AmountInStoreCurrency` is null.
- **Provider currency quirks:** Stripe multiplies `UGX`/`ISK` whole units by `100` and rounds 3-decimal currencies (`BHD`/`JOD`/`KWD`/`OMR`/`TND`) to the nearest `10` minor units; PayPal treats `HUF`/`TWD` (plus `JPY`/`KRW`) as zero-decimal; Braintree routes multi-currency merchant accounts via `merchantAccountIdsByCurrency` and fails closed on unmapped currencies; WorldPay requires `currencyCode` for partial capture/refund and parses webhook `exponent`.
- **Unpaid invoice currency invalidation:** `BasketMatchesInvoice` rejects reusing an unpaid invoice when `basket.Currency != invoice.CurrencyCode`. Checkout entry points sync `basket.Currency` from `IStorefrontContextService.GetCurrencyContextAsync()` before invoice lookup/creation.

## 5. Checkout Flow & Asset Pipeline

```text
Basket (store currency)
 → IOrderGroupingStrategy.GroupItemsAsync() (warehouse priority → service region → stock; shipping exclusions split groups)
 → Flat-rate (ShippingCostResolver: State → Country → * → FixedCost) + Dynamic quotes (IShippingQuoteService)
 → Customer selects shipping (SelectionKey: "so:{guid}" | "dyn:{provider}:{serviceCode}")
 → Invoice (1, rate locked) → Orders (1/group, quoted rate honored) → Shipments (1+/order)
```

- **Service regions:** no regions = serves everywhere; `(US, null, Exclude=false)` = all US; `(US, HI, Exclude=true)` = excludes Hawaii; state-specific overrides country.
- **Packages:** `ProductRoot.DefaultPackageConfigurations` inherited by variants unless `Product.PackageConfigurations` overrides (`WeightKg`, `LengthCm?`, `WidthCm?`, `HeightCm?`); `Product.HsCode` per variant.
- **Checkout Frontend Asset Pipeline:** `npm run build` in `src/Merchello/Client` populates `src/Merchello/wwwroot/App_Plugins/Merchello/` with stable unhashed checkout runtime URLs:
  - `npm run build:checkout` (`vite.checkout.config.ts` + `scripts/build-checkout-adapters.mjs` + Tailwind CSS): compiles `Client/src/checkout/*` (Light-DOM Lit + TypeScript + DOMPurify, zero CDN) → `/App_Plugins/Merchello/js/checkout/checkout-app.js`, 10 IIFE adapters → `/App_Plugins/Merchello/js/checkout/adapters/*.js`, and `Styles/checkout.css` → `/App_Plugins/Merchello/css/checkout.css`.
  - `npm run build:backoffice`: compiles `Client/src/*` → hashed backoffice bundle (`merchello.js` + chunks) and copies static assets (`Client/public/js/checkout/{analytics,confirmation,post-purchase}.js`, `Client/public/img/*`) verbatim.

## 6. Configuration Sections & Store Settings Single-Owner Model (`MerchelloBuilderExtensions.Configuration.cs`)

- **Single-owner split:** Merchant-facing settings (store identity, currency, default shipping country, `DisplayPricesIncTax`, `ShowStockLevels`, `LowStockThreshold`, invoice prefix, Store Mode, policies & `TermsUrl`/`PrivacyUrl`, checkout branding/OrderTerms, email sender/theme, abandoned checkout & invoice reminder schedules, UCP toggles/webhook timeout/allowed agents) live in **Backoffice (`Merchello > Settings` → `MerchelloStore`)** and are read via `IMerchelloStoreSettingsService.GetRuntimeSettingsAsync()` (exposing `Merchello`, `Checkout`, `AbandonedCheckout`, `InvoiceReminders`, `Email`, `Protocols`, `Policies`, `Ucp`). Infrastructure/deployment settings (`EnableCheckout`, `EnableProductRendering`, `InstallSeedData`, `DownloadTokenSecret`, `Cookies`, view locations, timeouts, cache/worker/retry tuning, TLS/UCP version) live in `appsettings.json`.
- **Unified defaults across C#/DB/DTO/UI:** `DisplayPricesIncTax = false`, `ShowStockLevels = false`, `LowStockThreshold = 5`, `OrderTerms.ShowCheckbox = false` / `CheckboxRequired = false`, empty `StoreName` / `StoreAddress`.
- **`MerchelloStoreSettingsService` mechanics:** Bootstraps cleanly from `IOptionsMonitor` before a DB row exists with 30-min negative caching (`[NotMapped] IsPersistedInDatabase`), retries concurrent first-insert `DbUpdateException` races, syncs `Policies.TermsUrl`/`PrivacyUrl` ↔ `Ucp.TermsUrl`/`PrivacyUrl`, and never bakes `HttpContext.Request` host into editable `StoreConfigurationDto` (runtime fallback remains intact).
- **Diagnostics:** `StoreConfigurationDiagnostics`, `StoreConfigurationHealthCheck` (`store-configuration-readiness`), and `LogStoreConfigurationDiagnosticsHandler` warn on lingering merchant keys in `appsettings.json` once DB settings exist, non-Dev `InstallSeedData` / test-mode payment providers, and missing/short `DownloadTokenSecret` when digital products exist.
- **Array `PostConfigure` replacement:** `MerchelloBuilderExtensions.Configuration.cs` replaces default arrays/lists (`OptionTypeAliases`, `OptionUiAliases`, `ProductViewLocations`, `Webhooks:RetryDelaysSeconds`, `Email:TemplateViewLocations`, `Email:RetryDelaysSeconds`, `Protocols:Ucp:AllowedAgents`, `Fulfilment:RetryDelaysMinutes`) when configured so `.NET ConfigurationBinder` never appends onto C# defaults.

| `appsettings.json` Section | Options Type |
| --- | --- |
| `Merchello` | `MerchelloSettings` (infrastructure toggles `EnableCheckout`/`EnableProductRendering`/`InstallSeedData`, `DownloadTokenSecret`/defaults, `Cookies` (`StorefrontCookieSettings`), `OrderGroupingStrategy`, option/view aliases, member group; merchant defaults live in DB) |
| `Merchello:GoogleShoppingCategories` | `GoogleShoppingCategorySettings` |
| `Merchello:Checkout` | `CheckoutSettings` |
| `Merchello:AbandonedCheckout` (+ legacy `Merchello:Checkout:AbandonedCart`) | `AbandonedCheckoutSettings` |
| `Merchello:Cache` | `CacheOptions` |
| `Merchello:ExchangeRates` | `ExchangeRateOptions` |
| `Merchello:ProductFeeds` | `ProductFeedSettings` |
| `Merchello:ProductSync` | `ProductSyncSettings` |
| `Merchello:Webhooks` | `WebhookSettings` |
| `Merchello:Email` | `EmailSettings` |
| `Merchello:Invoices:Reminders` | `InvoiceReminderSettings` |
| `Merchello:Protocols` | `ProtocolSettings` (includes `Ucp`) |
| `Merchello:Fulfilment` | `FulfilmentSettings` |
| `Merchello:Upsells` | `UpsellSettings` |
