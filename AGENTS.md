# Merchello Agent Guide

Enterprise ecommerce NuGet package for Umbraco v17+ (`net10.0`).
Ethos: make enterprise ecommerce simple; avoid over-engineered code.

## Documentation Map (Read Only What You Need)

- **Internal contributor & architecture reference (`docs/internal/`):**
  - `docs/internal/architecture.md`: layering, domain model, entity relationships, multi-currency math & field matrix, invoice sources, checkout flow.
  - `docs/internal/services-and-apis.md`: verified catalog of services, factories, `ExtensionManager` plugins, and API endpoints.
  - `docs/internal/events-jobs-caching.md`: notification catalog, handler priorities, hosted background jobs, cache keys/tags, webhooks, email, rate limiting.
  - `docs/internal/backoffice-ui.md`: Umbraco v17 backoffice UI/UX rules (UUI/Umbraco primitives, `umb-property`, modals, tables, trees, routing, tokens).
  - `docs/internal/ef-core-and-migrations.md`: multi-provider EF Core (SQLite + SQL Server), `EFCoreScope`, `HostedServiceRuntimeGate`.
  - `docs/internal/subsystems/`: deep dives (`checkout-and-payments.md`, `shipping-tax-fulfilment.md`, `discounts-upsells-abandoned.md`, `digital-email-actions-feeds.md`).
- **Public developer site (`docs/documentation/`, `mkdocs.yml`):** site-builder & integrator docs published via `mkdocs build --strict`.
- **Umbraco Marketplace metadata:** Never use a generic root `umbraco-marketplace.json` in this multi-package repo (it overrides all packages sharing the repo URL). Use package-specific files only: `umbraco-marketplace-umbraco.community.merchello.json` + `umbraco-marketplace-readme-umbraco.community.merchello.md` (synced with `src/Merchello/README.md`) for `Umbraco.Community.Merchello`, and `umbraco-marketplace-umbraco.community.merchello.ai.json` + `umbraco-marketplace-readme-umbraco.community.merchello.ai.md` (synced with `src/Merchello.AI/README.md`) for `Umbraco.Community.Merchello.AI`.
- **Planned/unbuilt specs (`docs/future/`):** see `docs/future/README.md` before building roadmap features.

## Build, Test, and Migrations

- **Central Package Management (`src/Directory.Packages.props`):** Umbraco CMS packages are pinned to `[18.0.0, 19.0.0)` and `Umbraco.AI.Core` to `[18.9.0, 19.0.0)`. `Merchello.Site` and `Merchello.StarterSite.Template` opt out so the starter template remains standalone. Shared NuGet metadata/symbol config lives in `src/Directory.Build.props`.
- **Release Branches & NuGet Trusted Publishing:** `v17/main` (tracked by `main`) ships Merchello **`2.x`** for Umbraco 17 LTS (`[17.4.0, 18.0.0)`), `v18/main` ships **`3.x`** for Umbraco 18 (`[18.0.0, 19.0.0)`), and future Umbraco 19 will ship **`4.x`** from `v19/main`. `.github/workflows/ci.yml` runs `Client Tests` + `.NET Tests` on all three branches (no auto-publish); `.github/workflows/release.yml` is the manual release workflow using **NuGet Trusted Publishing (OIDC)** (`NuGet/login` with `id-token: write`, owner `leen3o`, no static `NUGET_API_KEY` secret) and publishes all 6 packages in dependency order plus a GitHub Release. `.github/workflows/docs.yml` builds (`mkdocs build --strict`) and deploys GitHub Pages from `main`.

```powershell
# Frontend (must build before packing Merchello NuGet so wwwroot/App_Plugins/Merchello is populated)
Push-Location src/Merchello/Client; npm ci; npm run build; Pop-Location
Push-Location src/Merchello.ActionExamples/Client; npm ci; npm run build; Pop-Location

# Backend
dotnet restore src/Merchello.sln
dotnet build src/Merchello.sln --no-restore
dotnet test src/Merchello.Tests/Merchello.Tests.csproj --no-build

# EF Core migrations (SQLite + SQL Server; never add migrations manually)
.\scripts\add-migration.ps1
```

## Critical Invariants (Read First)

1. **Trace real code before editing.** Never assume docs are right. Trace Controller → Service → Factory/Provider first. For architecture questions, read `docs/internal/architecture.md` then verify in code.
2. **Architecture boundaries.**
   - **Controllers:** HTTP orchestration only; no business logic; no `DbContext`.
   - **Services:** business logic and data access; RORO parameter models; return `CrudResult<T>` for mutations that can fail, entities directly for queries; `async/await` + `CancellationToken`.
   - **Factories:** all domain object creation; never `new Entity {}` directly.
3. **Single source of truth calculations (never duplicate in controllers, handlers, views, or JS):**

| Concern | Source of truth |
| --- | --- |
| Basket totals | `ICheckoutService.CalculateBasketAsync()` |
| Tax rate lookup | `ITaxService.GetApplicableRateAsync()` |
| Tax calculation coordination | `ITaxOrchestrationService.CalculateAsync()` |
| Shipping tax config | `ITaxProviderManager.GetShippingTaxConfigurationAsync(countryCode, stateCode)` |
| Shipping tax proportional math | `ITaxCalculationService.CalculateProportionalShippingTax()` |
| Payment status | `IPaymentService.CalculatePaymentStatus()` (**sync**, not async) |
| Inventory lifecycle | `IInventoryService` (reserve / allocate / release / reverse) |
| Shipping base cost fallback | `IShippingCostResolver.ResolveBaseCost()` |
| Shipping quote retrieval | `IShippingQuoteService.GetQuotes*()` |

4. **Multi-currency invariants (strict):**
   - Basket amounts stay in **store currency** and never change when display currency changes; display is calculated on-the-fly.
   - Exchange rate is stored as presentment-to-store (e.g., `1.25` means `1 GBP = 1.25 USD`).
   - Display uses **multiply** (`amount * rate`); checkout/invoice creation uses **divide** (`amount / rate`).
   - Lock rate at invoice creation (`PricingExchangeRate`, `PricingExchangeRateSource`, `PricingExchangeRateTimestampUtc`) and populate `*InStoreCurrency` fields for reporting.
   - Never charge from display amounts; always use the invoice conversion path.
5. **Shipping & product tax invariants (strict):**
   - Never hardcode shipping tax rates or call tax providers directly from controllers (use `ITaxOrchestrationService` / checkout services).
   - Query `ITaxProviderManager.GetShippingTaxConfigurationAsync(countryCode, stateCode)` → `ShippingTaxConfigurationResult` (`Mode`: `NotTaxed`, `FixedRate` + `Rate`, `Proportional`, `ProviderCalculated`).
   - Required entry points: `CheckoutService.CalculateBasketAsync()`, `StorefrontContextService.GetDisplayContextAsync()`, and invoice shipping tax recalculation.
   - Preserve `TaxGroupId` from `ProductRoot` through `LineItem` into orders/invoice tax payloads.
6. **Persistence & serialization pitfalls:**
   - **SQLite EF aggregates:** never use `Min()`/`Max()` in EF projection `Select` (`no such function: ef_min`). Select placeholders, load minimal columns, aggregate in memory (`GroupBy`), and patch DTOs (see `ProductService.QueryProductsSummary()`).
   - **`JsonElement` unwrapping:** values in `Dictionary<string, object>` (e.g., `ExtendedData`) deserialize as `JsonElement`. Always call `.UnwrapJsonElement()` (`Merchello.Core/Shared/Extensions/JsonElementExtensions.cs`) before `Convert.*` or `.ToString()`. Not needed for controlled `JsonDocument.Parse()` + `TryGetProperty()`.
   - **`EFCoreScope` transactions:** never call `db.Database.BeginTransactionAsync()` inside `scope.ExecuteWithContextAsync()` (throws already-in-transaction). Rely on scope transaction, `SaveChangesAsync(ct)`, `scope.Complete()`, and unique constraints + `DbUpdateException` for concurrency.
   - **Background jobs:** must inherit `BackgroundService`, use `HostedServiceRuntimeGate` (`RunIsolatedAsync`, `WaitForRunLevelAsync`, `ExecuteWithSqliteLockRetryAsync`) with `IServiceScopeFactory`, delay past initial startup migrations before querying DB tables, and skip DB work while `ISeedDataInstallationState.IsInstalling` is `true` to prevent SQLite lock contention during sample-data installation.
7. **Idempotency & deduplication:** preserve `Payment.IdempotencyKey`, `Payment.WebhookEventId`, saved-payment ownership checks, and fulfilment `TryLogWebhookAsync()` duplicate checks.
8. **Notifications:** `[NotificationHandlerPriority(N)]` (lower runs first, default `1000`: 100-500 validation, 1000 business logic, 1500-1900 post-processing, 2000 audit/timeline, 2050 email enrichment, 2100 email, 2200 webhook/conversion, 2250-2300 auto-add upsells, 3000 protocol). Side-effect handlers must catch/log and never rethrow.

## Domain Quick Rules

- **Products & Variants:** `ProductOption.IsVariant` defaults to `true`. `IsVariant = false` creates add-ons (`PriceAdjustment`, `CostAdjustment`, `SkuSuffix`). `ProductRoot` owns `TaxGroupId`, options, default packages, `AllowExternalCarrierShipping`; `Product` owns SKU, price, stock, package overrides, `HsCode`.
- **Inventory & Warehouses:** Tracked stock lifecycle: Reserve (`Reserved += qty`), Allocate/ship (`Stock -= qty`, `Reserved -= qty`), Cancel/release (`Reserved -= qty`). Warehouse selection priority: `ProductRootWarehouse` priority → service region eligibility → stock (`Stock - Reserved >= qty`). When `ProductWarehouse.ReorderPoint` is `null` on tracked items, `InventoryService`, `WarehouseService`, and `ProductService` fall back to DB-backed `LowStockThreshold` (default `5`).
- **Shipping & Grouping:** `IShippingService.GetShippingOptionsForBasket()` is the entry point and calls `IOrderGroupingStrategy` internally. Flat-rate priority: `State -> Country -> Universal(*) -> FixedCost`. Dynamic providers (`UsesLiveRates = true`) fetch live rates and must not rely on fixed costs; visibility requires enablement + `WarehouseProviderConfig`; `ProductRoot.AllowExternalCarrierShipping = false` blocks dynamic options. Stable selection keys: `so:{guid}` (flat-rate), `dyn:{provider}:{serviceCode}` (dynamic); parse into `ShippingProviderKey`, `ShippingServiceCode`, `ShippingServiceName` and honor quoted rates from checkout session.
  - Pluggable grouping (`"Merchello:OrderGroupingStrategy"`, e.g. `"vendor-grouping"`): publishes `OrderGroupingModifyingNotification` / `OrderGroupingNotification`. Vendor grouping must fail when `ShippingAddress.CountryCode` is empty (`OrderGroupingResult.Fail("Country required")`), group by `ProductRoot.ExtendedData["VendorId"]` (default `"default"`), identify vendor grouping in `Metadata`, build `ShippingLineItem` (`LineItemId`, `Name`, `Sku`, `Quantity`, `Amount`), and return basket `SubTotal`/`Tax`/`Total`.
- **Digital Products:** Store settings in `ProductRoot.ExtendedData` constant keys only (`DigitalDeliveryMethod`, `DigitalFileIds`, `DownloadLinkExpiryDays`, `MaxDownloadsPerLink`). Require customer account (no guest checkout), no variant options (`IsVariant = false` add-ons only), digital-only invoices auto-complete on payment, HMAC-SHA256 tokens with constant-time validation and `"downloads"` rate limiter (30/min).
- **Fulfilment vs Shipping:** Shipping quotes customer rates; fulfilment handles 3PL submission/status/inventory sync. Never mix the two. Service mapping priority: category mapping → default provider method → raw `ShippingServiceCode`. Supplier Direct trigger modes: `OnPaid` (payment-created flow) vs `ExplicitRelease` (paid-gated, Supplier Direct-only via `POST /umbraco/api/v1/orders/{orderId}/fulfillment/release`).
- **Invoice Source Tracking:** Preserve `Invoice.Source` using `Constants.InvoiceSources` (`web`, `ucp`, `api`, `pos`, `draft`, `mobile`, `import`, `other`).
- **Backoffice Auth, Granular RBAC, OpenAPI & Modular DI:** All Merchello backoffice controllers (`MerchelloApiControllerBase`) and `MerchelloPresenceHub` MUST enforce `MerchelloAuthorizationPolicies.SectionAccessMerchello` (checking `Constants.Sections.Merchello`), never `SectionAccessContent`. Every backoffice action MUST also declare an explicit granular policy (`MerchelloAuthorizationPolicies.*` backed by 18 Umbraco User Group `Merchello.*` permission verbs via `MerchelloPermissionAuthorizationHandler` + `IMerchelloPermissionEvaluator`, covered by `BackofficeControllerAuthorizationCoverageTests`), except shared shell lookups and dynamic dispatchers (`ActionsApiController`, `DataSyncApiController`, `MerchelloDataSyncHub`). Refund caps are native Umbraco granular permissions (`MerchelloRefundCap`, store-currency evaluated via `IRefundAuthorizationService` with optional per-invoice cumulative anti-split enforcement). `EnsureMerchelloPermissionsHandler` performs a one-time idempotent upgrade backfill (`Merchello.GranularPermissionsSeeded.v1`), and `MerchelloUserGroupPrivilegeGuardHandler` blocks non-admin privilege escalation on `UserGroupSavingNotification`. OpenAPI documents (`merchello` and `merchello-storefront`) are registered via Umbraco 18's native `AddBackOfficeOpenApiDocument` (`Microsoft.AspNetCore.OpenApi`); never return closed generic `PaginatedList<T>` directly from controller actions (use concrete `*PageDto : PaginatedList<T>` types to avoid OpenAPI schema collisions). Host DI registrations are split across `src/Merchello/DependencyInjection/MerchelloBuilderExtensions.*.cs` and called from `Startup.AddMerchello()` with an idempotency marker.
- **Customer Lifecycle & GDPR Compliance:** Hard-delete (`ICustomerService.DeleteAsync`) is only allowed for customers with zero financial/legal history (no invoices, subscriptions, returns, or active-balance gift cards), revoking vaulted `SavedPaymentMethods` before DB delete (note: `CustomerService` resolves `ISavedPaymentMethodService` lazily via `IServiceProvider` to avoid circular DI with `SavedPaymentMethodService -> ICustomerService`). Customers with financial history MUST use GDPR Erasure (`ICustomerPrivacyService.EraseCustomerAsync`), which scrubs PII across all 24 customer-touching tables, deletes disk email attachments, revokes vaulted methods, optionally deletes linked Umbraco Members, and marks `Customer.IsAnonymized = true` (`anonymized-{id:N}@deleted.invalid`) while preserving financial totals, locked FX rates, and tax jurisdiction codes. Anonymized customers are excluded by default from customer lists/search/counts, `SegmentCriteriaEvaluator`, and `CustomerDataSyncProcessor.ExportAsync`. `ICustomerMergeService` handles atomic customer merging with unique-index deduplication (`SavedPaymentMethod`, `CustomerSegmentMember`) and `DownloadLinkFactory.ReSignToken()` HMAC re-signing.
- **Umbraco.AI Integration (`Umbraco.Community.Merchello.AI`):** Frontend `uaiEntityAdapter` manifests live in `src/Merchello/Client/src/ai/` with zero runtime dependency on `@umbraco-ai/*`; backend `IAIEntityAdapter`s, `AIToolScopeBase` scopes, permission-gated read-only `AIToolBase` tools (`IMerchelloAIToolAuthorizer` checks `Constants.Sections.Merchello` plus granular per-tool `Merchello.*` verbs via `HasPermission`), and `MerchelloKnowledgeSet` live in the optional companion package `src/Merchello.AI/` (auto-registered via `MerchelloAIComposer`). Because `Umbraco.AI` registers adapters and tools as **singletons**, they MUST inject `IServiceScopeFactory` and resolve `IMerchelloAIToolAuthorizer` and scoped Merchello services inside a scope (never direct scoped constructor injection). Host sites must install `Umbraco.AI` alongside `Umbraco.Community.Merchello.AI`.
- **Provider Discovery:** `ExtensionManager` discovers all 12 plugin types in `Startup.DiscoverProviderAssemblies()` (payment, shipping, fulfilment, order grouping, exchange rate, tax, address lookup, email attachment, commerce protocol adapter, product feed resolver, health check, Merchello action). External assemblies not yet loaded must be passed to `AddMerchello(pluginAssemblies)`.
- **Store Settings Single-Owner Model (CRITICAL):** Merchant-facing store settings (identity, currency, default shipping country, `DisplayPricesIncTax`, `ShowStockLevels`, `LowStockThreshold`, invoice prefix, policies & Terms/Privacy URLs, checkout branding/terms, email sender/theme, abandoned checkout & invoice reminder schedules, UCP toggles) live in **Backoffice (`Merchello > Settings`, persisted in `MerchelloStore`)** and MUST be read via `IMerchelloStoreSettingsService.GetRuntimeSettingsAsync()` (never raw `IOptions<MerchelloSettings>`). Infrastructure/deployment settings (`EnableCheckout`, `EnableProductRendering`, `InstallSeedData`, `DownloadTokenSecret`, view locations, timeouts/expiration, worker/cache/retry tuning, TLS/UCP version) live in `appsettings.json`. All C#/DB/DTO/UI defaults MUST stay identical (`DisplayPricesIncTax = false`, `ShowStockLevels = false`, `LowStockThreshold = 5`, `OrderTerms.ShowCheckbox = false` / `CheckboxRequired = false`, empty `StoreName`/`StoreAddress`). Before a DB row exists, `MerchelloStoreSettingsService` bootstraps cleanly from `IOptionsMonitor` without baking `HttpContext.Request` into editable DTOs; once persisted, `StoreConfigurationDiagnostics` + `StoreConfigurationHealthCheck` + `LogStoreConfigurationDiagnosticsHandler` flag lingering merchant keys in `appsettings.json`. Array/list options bound in `MerchelloBuilderExtensions.Configuration.cs` use `PostConfigure` replacement to avoid `.NET ConfigurationBinder` appending onto C# defaults.
- **Caching, Email & Webhooks:** Use `ICacheService` (`GetOrCreateAsync`, `RemoveAsync`, `RemoveByTagAsync`) with `Constants.CacheKeys` / `Constants.CacheTags` (keep `MerchelloCacheRefresher.ResolvePrefixForTag` aligned when a tag differs from its key prefix). Email and webhooks share `OutboundDelivery` + `OutboundDeliveryJob`; preserve topic registries, Data Protection secret encryption, signing/auth, and retry semantics.

## .NET Standards

- **Style & Naming:** C# 13+ (`record`, pattern matching, primary constructors, `[]`), idiomatic LINQ, concise, no placeholders/TODOs. `PascalCase` public/types, `camelCase` locals, `_camelCase` private fields, `UPPERCASE` constants, `I*` interfaces. Never rename existing functions without permission.
- **Feature layout** (create folders only when needed): `Feature/{Dtos,Extensions,Factories,Mapping,Models,Services/{Interfaces,Parameters}}`.
- **One public type per file:** filename matches type name (`DiscountOrderBy.cs` for `enum DiscountOrderBy`). Applies to every `class`, `record`, `enum`, `interface`.
- **DI:** constructor injection only (never setter injection, post-construction factory wiring, or startup wiring). If `Merchello.Core` needs a web dependency, define the interface in Core, implement in `Merchello`, register in `Startup.cs`, and inject the interface.
- **Data & Mapping:** custom mapping (no AutoMapper), `IHostedService`/`BackgroundService` for jobs, parameterized query methods (`QueryAsync(InvoiceQueryParameters p)` over narrow names), add DB tables only when necessary, Data Annotations / FluentValidation, exceptions only for exceptional cases, accurate HTTP status codes, Blazor components avoid EF (or use `IServiceProvider.CreateScope()`).
- **Cross-Boundary Type Consistency (CRITICAL):** C# DTO names are canonical; JSON/TS/JS must match identically except casing (`PascalCase` ↔ `camelCase`). One concept = one name (no synonyms); map external naming differences at integration boundaries immediately; search before adding shared types. Canonical examples: `AddressDto` (`AddressOne`, `TownCity`, `CountyState`, `RegionCode`, not `address1`/`city`/`state`/`stateCode`), `RegionDto` (`RegionCode`).
- **DTO Naming:** `Dtos/` = API types (`*Dto`), `Models/` = internal types (no `Dto`). Patterns: `{Entity}Dto`, `{Entity}ListItemDto`, `{Entity}DetailDto`, `Create{Entity}Dto`, `Update{Entity}Dto`, `Edit{Entity}Dto`, `{Action}ResultDto`, `{Entity}PageDto`, `{Entity}QueryDto`, `Toggle{Entity}Dto`, `Add{Item}Dto`, `Remove{Item}Dto`, `Delete{Entity}Dto`, `Export{Entity}Dto`; internal contracts: `{Entity}Request`, `{Entity}Result`. Use `Add`/`Remove` for collection operations and `Create`/`Delete` for entity lifecycle.
- **Testing:** `xUnit`, `Moq`, `Shouldly` (`result.ShouldBe(expected)`). Include integration tests and run tests after changes.

## TypeScript and Frontend (Umbraco v17 / Lit / Vite)

- **Principles:** strict TS, no `any`, RORO, `interface` over `type`, explicit return types, small components + pure functions (no classes except Lit components), booleans `isLoading`/`hasError`/`shouldFetch`, guard clauses first, typed errors (`code`, `message`), explicit error/empty/loading states, no client secrets, sanitize input, accessible (keyboard/ARIA/contrast).
- **Backend-Frontend Contract:** backend is source of truth. Use DTO-provided `statusLabel` / `statusCssClass`, never hardcode enum maps, use preview APIs for calculations, mirror C# field names, never use `.toFixed()` (use `formatCurrency` / `formatNumber` from `@shared/utils/formatting.js`). Frontend validation is UX-only.
- **Lit & Umbraco Backoffice:** one element per file, `PascalCase` classes, prefixed `kebab-case` tags, typed `@property`/`@state`, handle error/loading first in `render()`, typed custom event `detail`, never use `innerHTML`. Naming: `{Feature}ModalData`, `{Feature}ModalValue`, `{Event}Detail`. Layout: `src/{api,shared/utils,{feature}/{components,modals,contexts,types,manifest.ts}}`. Follow `docs/internal/backoffice-ui.md` for Umbraco/UUI primitives, `umb-property`, manifest `pathname` vs `pathName`, and warning badge contrast.
- **Checkout Asset Pipeline (CRITICAL):** runtime script URLs must stay stable at `/App_Plugins/Merchello/js/checkout/*` (never hashed). The single-page checkout app (`checkout-app.js`, self-hosted Light-DOM Lit + TypeScript + DOMPurify, zero CDN) and all 10 IIFE payment adapters (`adapters/*.js`) are compiled from `src/Merchello/Client/src/checkout/*` by `npm run build:checkout` (`vite.checkout.config.ts` + `scripts/build-checkout-adapters.mjs` + Tailwind CSS). Static helper scripts (`analytics.js`, `confirmation.js`, `post-purchase.js`) and `img/*` live in `src/Merchello/Client/public/` and are copied by `npm run build:backoffice`. On 404s, verify `Client/src/checkout` or `Client/public`, then run `npm run build`.
- **Testing:** unit-test pure functions; add component tests for critical UI (`npm run test:run`).

## Verification, Git, and Research Hygiene

- **Double-check before finishing any code change:**
  1. Re-read modified files and trace logic end-to-end against every requirement.
  2. Audit for thread safety/races, undisposed resources/event leaks, missing `await`/deadlocks/unhandled fire-and-forget, N+1 queries/blocking async calls, null risks, off-by-one errors, and error-handling gaps.
  3. Resolve compiler/linter warnings and run builds + tests.
- **Git hygiene:** stage explicit files only; never force-push; never bypass hooks (`--no-verify`); never commit secrets (`.env`, `credentials.*`, `*.key`, `*.pem`).
- **External dependencies:** verify latest official docs/versions for external APIs, SDKs, and NuGet/npm packages before finalizing changes.
- **Living guide:** when a bug, gotcha, or correction reveals a recurring pitfall, record it concisely here or in `docs/internal/`.
