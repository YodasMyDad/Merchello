# Merchello Agent Guide

Enterprise ecommerce NuGet package for Umbraco v17 LTS (`2.x`, `net10.0`), v18 (`3.x`, `net10.0`), and v19 (`4.x`, `net11.0`). Ethos: make enterprise ecommerce simple; avoid over-engineered code.

## Documentation Map (Read Only What Your Task Needs)

- **Core internal references (`docs/internal/`):**
  - `docs/internal/architecture.md`: solution layout, CPM/release pipeline, domain model (`MerchelloDbContext.cs`), multi-currency & tax math, checkout flow, store settings single-owner model, Roslyn analyzers.
  - `docs/internal/services-and-apis.md`: canonical catalog of `ExtensionManager` plugins, Core services, singleton factories, public/backoffice APIs, and companion packages.
  - `docs/internal/events-jobs-caching.md`: notification families & handler priorities, email/webhook bridges, hosted background jobs, cache keys/tags, rate limiting.
  - `docs/internal/ef-core-and-migrations.md`: dual-provider SQLite + SQL Server EF Core, tri-branch migration parity, `EFCoreScope`, filtered unique indexes, `HostedServiceRuntimeGate`.
  - `docs/internal/backoffice-ui.md`: Umbraco v17/v18/v19 backoffice UI/UX rules (UUI/Umbraco primitives, `umb-property`, cookie auth, modals, tables, grouped RBAC sidebar, manifests, tokens, security).
- **Subsystem deep dives (`docs/internal/subsystems/`):**
  - `checkout-and-payments.md`: checkout routing/Lit frontend/adapters, payment orchestration, all 18 providers, webhooks, refunds, payment links, vaulting.
  - `shipping-tax-fulfilment.md`: flat/dynamic shipping, tiers, grouping, tax orchestration/providers, exchange rates, ShipBob & Supplier Direct fulfilment.
  - `discounts-upsells-abandoned.md`: composable discounts/BXGY/adjusters, upsells/auto-add/post-purchase, abandoned checkout recovery.
  - `digital-email-and-actions.md`: digital products/HMAC downloads, Razor+MJML email pipeline & attachments, Merchello Actions.
  - `feeds-sync-and-protocols.md`: Google/OpenAI product feeds, Google Auto Discount PV2, ProductSync & universal DataSync, UCP protocol.
  - `multi-store-pricing-and-commerce.md`: Multi-Store (`IStoreContext`), Gross Pricing & B2B VAT stripping, Markets/Price Lists/Price Freeze, Multi-Language, Subscriptions, Bundles, Gift Cards, Draft Orders, Account Portal & Drop-In Widgets, Custom Statuses/Documents, Pluggable Search, Config Sync (`uSync`/`Deploy`/`Testing`).
  - `security-mcp-and-integrations.md`: Granular RBAC & Refund Caps, Customer Lifecycle/Merge/GDPR Erasure, Built-In MCP Server (OAuth 2.1 + 10 guardrails), `Umbraco.AI`, `Umbraco.Automate`.
- **Public docs (`docs/documentation/`, `mkdocs.yml`):** site-builder/integrator site (`mkdocs build --strict`, `llms.txt` via `scripts/generate-llms-txt.ps1`).
- **Umbraco Marketplace:** Never add a root `umbraco-marketplace.json` (overrides all packages sharing repo URL). Keep package-specific JSON + README pairs byte-for-byte synced: `umbraco-marketplace-readme-umbraco.community.merchello[.ai|.automate|.search].md` ↔ `src/Merchello[.AI|.Automate|.Search]/README.md`.
- **Unbuilt `4.x` roadmap (`docs/future/`):** read `docs/future/README.md` before building post-parity features.

## Build, Test, and Migrations

- **Release branches:** `v17/main` (tracked by `main`) ships **`2.x`** for Umbraco 17 LTS (`[17.4.0, 18.0.0)`, `net10.0`); `v18/main` ships **`3.x`** for Umbraco 18 (`[18.0.0, 19.0.0)`, `net10.0`); `v19/main` ships **`4.x`** for Umbraco 19 (`[19.0.0, 20.0.0)`, `net11.0`, compiled with `.NET 11` **runtime async** via `<Features>$(Features);runtime-async=on</Features>` matching Umbraco 19 — note clean rebuild is required whenever `<Features>` changes, `RunIsolatedAsync` isolation is guarded by `HostedServiceRuntimeGateTests`, and any new `ExecutionContext.SuppressFlow()` code must wrap `Task.Run`/`Timer` rather than calling an async method directly). Post-parity `4.x+` features (Umbraco Search, Core Segments, Library blocks, roadmap items) live in `docs/future/README.md`. CPM lives in `src/Directory.Packages.props` (`Merchello.Site` and `Merchello.StarterSite.Template` opt out); shared NuGet metadata lives in `src/Directory.Build.props`. `.github/workflows/ci.yml` runs client + .NET tests; `.github/workflows/release.yml` publishes all 11 packages via NuGet Trusted Publishing (OIDC, owner `leen3o`).

```powershell
# Frontend (must build before packing Merchello NuGet so wwwroot/App_Plugins/Merchello is populated)
Push-Location src/Merchello/Client; npm ci; npm run build; Pop-Location # runs test:run, build:backoffice, build:checkout, build:widgets
Push-Location src/Merchello.ActionExamples/Client; npm ci; npm run build; Pop-Location

# Backend
dotnet restore src/Merchello.sln
dotnet build src/Merchello.sln --no-restore
dotnet test src/Merchello.Tests/Merchello.Tests.csproj --no-build

# EF Core migrations (SQLite + SQL Server; never add migrations manually)
.\scripts\add-migration.ps1
```

## Critical Invariants (Read First)

1. **Trace real code before editing.** Never assume docs are right; trace Controller → Service → Factory/Provider first.
2. **Architecture boundaries (enforced by 48 Roslyn analyzers `MERCH001`–`MERCH048` in `src/Merchello.ArchitectureAnalyzers/`):**
   - **Controllers:** HTTP orchestration only; no business logic; no `DbContext`.
   - **Services:** business logic and data access; RORO parameter models; return `CrudResult<T>` for mutations that can fail, entities directly for queries; `async/await` + `CancellationToken`.
   - **Factories:** all domain object creation; never `new Entity {}` directly.
3. **Single source of truth calculations (never duplicate in controllers, handlers, views, or JS):**

| Concern | Source of truth |
| --- | --- |
| Basket totals | `ICheckoutService.CalculateBasketAsync()` |
| Tax rate lookup / coordination | `ITaxService.GetApplicableRateAsync()` / `ITaxOrchestrationService.CalculateAsync()` |
| Shipping tax config / math | `ITaxProviderManager.GetShippingTaxConfigurationAsync(country, state)` / `ITaxCalculationService.CalculateProportionalShippingTax()` |
| Payment status | `IPaymentService.CalculatePaymentStatus()` (**sync**, not async) |
| Inventory lifecycle | `IInventoryService` (reserve / allocate / release / reverse) |
| Shipping base cost / quotes | `IShippingCostResolver.ResolveBaseCost()` / `IShippingQuoteService.GetQuotes*()` |

4. **Multi-currency & fixed price lists (strict):**
   - Basket amounts stay in **store currency**; display is calculated on the fly. Exchange rate is stored presentment-to-store (`1.25` ⇒ `1 GBP = 1.25 USD`): display **multiplies** (`amount * displayRate`), invoice creation **divides** (`amount / pricingRate`).
   - Lock `PricingExchangeRate`/`Source`/`TimestampUtc` at invoice creation and populate `*InStoreCurrency` for reporting. Never charge from display amounts.
   - When a fixed `PriceListEntry` matches, persist `PresentmentUnitPriceOverride` + `PriceListId` + `MarketId` on basket/session so checkout charges the exact fixed presentment price (zero FX rounding drift) while still locking `PricingExchangeRate` for `*InStoreCurrency` reporting.
5. **Tax & Gross Pricing (strict):**
   - Never hardcode shipping tax rates or call tax providers from controllers; query `ITaxProviderManager.GetShippingTaxConfigurationAsync(country, state)` at `CheckoutService.CalculateBasketAsync()`, `StorefrontContextService.GetDisplayContextAsync()`, and invoice shipping tax recalculation. Preserve `TaxGroupId` from `ProductRoot` → `LineItem` → tax payloads.
   - Every line keeps its own tax basis (`LineItem.GetPricesIncludeTax(containerFlag)`, set where the price is resolved); `Basket`/`Invoice.PricesIncludeTax` is only the fallback for lines without one and the terms of `SubTotal`/`Discount` (`true` when both kinds are present). Never decide a line's basis from the store setting or the basket flag, and never sum line amounts without `ToContainerAmount`.
   - Under `PricesIncludeTax` (gross pricing), back out VAT via `net = Round(gross / (1 + rate))`, `tax = gross - net`; apply discounts before VAT back-out; for `Customer.TaxExempt == true`, strip embedded home VAT on both products and gross shipping (`gross / (1 + homeRate)`, `tax = 0`) so exempt buyers never pay gross VAT. Storefront checkout grants `Customer.TaxExempt` ONLY to authenticated member-linked customers (`MemberKey != null && basket.CustomerId == customer.Id`; backoffice/draft orders unaffected): ask `CustomerTaxExemption.ResolveAsync`, never the basket. Persist raw pre-VAT-adjusted shipping in `Basket.ProtectedExtendedDataJson` so recalculation never compounds.
6. **Multi-Store & Provider Isolation (strict):**
   - `*ProviderManager`s MUST partition caches by `storeId` (`Guid.Empty` for Global) and instantiate isolated instances (`extensionManager.GetInstances<T>(useCaching: false, ...)`) for any Store Override so credentials never leak across stores. A store uses either the complete global settings or a complete set of its own (`ProviderCredentialResolver`; never a mix, never a global secret on an override row), and `ProviderConfiguration.CredentialsStoreId` (not `StoreId`) decides who may use the credentials.
   - Unique indexes scoped by nullable `StoreId` MUST use paired filtered unique indexes (`WHERE [StoreId] IS NULL` and `WHERE [StoreId] IS NOT NULL`) across SQLite + SQL Server.
7. **Persistence, Migrations & Background Jobs (strict):**
   - **SQLite aggregates & decimal comparisons:** never use `Min()`/`Max()` in EF `Select` (`no such function: ef_min`), and on SQLite avoid SQL decimal comparisons (`ef_compare` fails under MiniProfiler's `ProfiledDbConnection`); load minimal columns, aggregate/filter in memory, patch DTOs.
   - **Dates are UTC:** write `DateTime.UtcNow`; `MerchelloDbContext` marks every date it reads as UTC. In the client, show moments in local time and days (due, expiry, billing) with `formatCalendarDay`.
   - **`JsonElement` unwrapping:** always call `.UnwrapJsonElement()` on `Dictionary<string, object>` (`ExtendedData`) before `Convert.*`/`.ToString()`.
   - **`EFCoreScope` & SQLite write promotion:** keep Umbraco's `SqliteAddPreferDeferredInterceptor` (`BEGIN DEFERRED`) intact for concurrent WAL readers, do **not** add a `PRAGMA busy_timeout` interceptor or depend on `Umbraco.Cms.Persistence.Sqlite` in `Merchello.Core.Sqlite` (matches Umbraco's `CommandTimeout`-driven SQLite model and avoids pulling `SqliteComposer` into SQL Server hosts), and use `scope.ExecuteWriteWithContextAsync(...)` (from `Merchello.Core.Data.Extensions`, enforced by `MERCH041`) for every mutating `EFCoreScope` so SQLite promotes the transaction via `umbracoLock` row `-9001` (`MerchelloSqliteLocks.WriteLockId`, seeded in `SqliteMigrationProvider`) *before* the first `SELECT` (zero extra SQL on SQL Server). Never call `BeginTransactionAsync()` inside `Execute[Write]WithContextAsync()`, never `await` after `scope.Complete()`, never run `Task.WhenAll` over DB-touching service calls (`AsyncLocal` scope corruption), and **never** hold one `EFCoreScope` open across disk/HTTP I/O or nested service scopes and call `Execute[Write]WithContextAsync` a second time (causes 30s SQLite lock — use separate short read/write scopes). Rely on scope transaction + unique constraints + `DbUpdateException`.
   - **Tri-branch migration parity:** generate each migration *once* on `v17/main` via `.\scripts\add-migration.ps1` and merge/cherry-pick the exact same migration IDs to `v18/main` and `v19/main` (never scaffold EF Core migrations on `v18/main` or `v19/main` — EF Core 11 snapshots are incompatible with EF Core 10).
   - **Background jobs:** inherit `BackgroundService`, use `HostedServiceRuntimeGate` (`RunIsolatedAsync`, `WaitForSchedulingNodeAsync` / `WaitForRunLevelAsync`, `ExecuteWithSqliteLockRetryAsync`) with `IServiceScopeFactory`, delay past startup migrations, skip DB work while `ISeedDataInstallationState.IsInstalling` is `true`, and iterate stores via `MultiStoreBackgroundJobHelper` / `IStoreContext.BeginScope(...)` (with per-store SQLite lock retry): `ForEachStoreAsync` includes archived stores for jobs that finish existing business, `ForEachActiveStoreAsync` is for new business and reminders.
8. **Store Settings Single-Owner Model (strict):**
   - Merchant-facing settings live in **Backoffice (`Merchello > Store Settings`, persisted in `MerchelloStore`)** and MUST be read via `IMerchelloStoreSettingsService.GetRuntimeSettingsAsync()` (never sync in async paths, never raw `IOptions<MerchelloSettings>`, and never catch a failed read to use `appsettings` values, which would charge in the wrong currency: `MERCH048`; sync code uses `GetCachedOrReadRuntimeSettings()`; call `EnsureReadableAsync()` before money moves). Settings and store-assignment saves send only edited values with the value they replace (`PATCH`), never a list the page loaded earlier. Infrastructure/deployment settings stay in `appsettings.json`. Keep C#/DB/DTO/UI defaults identical (`DisplayPricesIncTax = false`, `ShowStockLevels = false`, `LowStockThreshold = 5`, `OrderTerms.ShowCheckbox/CheckboxRequired = false`, empty `StoreName`/`StoreAddress`).
9. **Non-Breaking API Evolution & Upgrade Discipline:**
   - Never add abstract methods to existing public interfaces or required params to abstract provider bases — use C# Default Interface Methods, companion interfaces (`ISubscriptionPaymentProvider`, `IMerchelloMultiStoreService`), or optional `init` properties on RORO models. New `Merchello.*` verbs post-`v1` require a versioned idempotent backfill key in `EnsureMerchelloPermissionsHandler`. Preserve `UpgradeDetectionHelper.IsV1ToV2Upgrade`.
10. **Security, RBAC, GDPR, MCP, AI & Automate (details in `docs/internal/subsystems/security-mcp-and-integrations.md`):**
    - Backoffice controllers (`MerchelloApiControllerBase`) and `MerchelloPresenceHub` MUST enforce `MerchelloAuthorizationPolicies.SectionAccessMerchello` (never `SectionAccessContent`), explicit per-action granular policies (`BackofficeControllerAuthorizationCoverageTests`, including `ProvidersManage` on all `*/test/*` & `*-test/*` endpoints via `MERCH047`, `CustomersErase` on all saved-payment-method revoke routes, and `GlobalResourceAuthorizationHelper` on global provider/catalog/setup mutations via `MERCH042`), fail-closed security dependency checks (`MERCH032`/`MERCH045`), and by-ID store scoping (`MatchesStoreScope(storeContext)`) on order/invoice/shipment/payment/action endpoints. Storefront account/vault/post-purchase mutations and simple-POST storefront endpoints MUST enforce `StorefrontCsrfValidator` (`MERCH046`, verified by `StorefrontCsrfCoverageTests`). Outbound `SocketsHttpHandler` factories MUST set `UseProxy = false`, `AllowAutoRedirect = false`, and `PooledConnectionLifetime` (`MERCH039`/`MERCH043`; always ask `IHttpClientFactory` for a registered name, never `CreateClient()` without one), and every `.IsConcurrencyToken()` entity MUST auto-rotate in `MerchelloDbContext.UpdateConcurrencyTokens()` (`MERCH044`). On `v19/main` (Umbraco 19 cookie auth), `MerchelloAuthorizationPolicies` MUST register both `OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme` and `Constants.Security.BackOfficeAuthenticationType`; cookie auth has no antiforgery token, so backoffice `GET` actions MUST never mutate state. Refunds enforce `IRefundAuthorizationService` store-currency caps inside a per-invoice lock (counting pending refunds), and `MerchelloUserGroupPrivilegeGuardHandler` fails closed and blocks removing cumulative caps.
    - Checkout account creation/sign-in MUST NOT auto-link an unlinked guest `Customer` with prior history (`ICustomerService.HasCustomerHistoryAsync`; checkout member creation uses `HasCustomerHistoryOutsideCheckoutAsync`, which ignores only the current basket's own unpaid, payment-free invoice). `FulfilmentProviderBase.ValidateWebhookAsync` fails closed (`false`) by default (`requireEnabled: true`).
    - Hard-delete customers only with zero financial/legal history; otherwise use `ICustomerPrivacyService.EraseCustomerAsync` (24 tables, zero-PII `IsAnonymized = true`). An order can carry the e-mail address of another customer, so find records with `CustomerEmailAddresses`, never with the addresses on orders.
    - Routes that open without `Customers.Read` but return customer data hide it with `CustomerDataMask` and pass `CanSearchCustomerEmail = false`.
    - MCP (`/merchello/mcp`) is off by default (`McpOptions.AllowCopilotWriteProposals` also defaults `false`), exposes only read + `stage_*` tools (execution/provider handoff are Backoffice-only with 10 guardrails, multi-rotation refresh-token family revocation, and hard secret rejection); never call `window.history.replaceState(...)` before `modalManager.open(...)` on `?mcp*` deep-links (defer to `finally`).
    - `Merchello.AI` and `Merchello.Automate` register adapters/tools/triggers/actions/middleware as **singletons** — ALWAYS inject `IServiceScopeFactory` and resolve scoped services + authorizers inside a scope.
11. **Idempotency, Notifications & Caching:**
    - Preserve `Payment.IdempotencyKey`, `Payment.WebhookEventId`, saved-payment ownership checks, post-charge `CancellationToken.None` persistence/publish isolation, and `IFulfilmentService.TryLogWebhookAsync()`.
    - Follow-up work after a commit that a restart may cut off (e-mails, downloads, gift cards, submission) is marked with `UnfinishedWork` in the same transaction, so `UnfinishedOrderJob` repeats it.
    - A payment provider call that may have charged the shopper but gave no clear answer (timeout, 5xx, dropped connection, duplicate reference) MUST return `PaymentResult`/`ExpressCheckoutResult.TransientFailure`, never `Failed`: checkout then keeps gift card holds, adds a staff note and does not invite a second payment. Payment webhooks return `400` only for an invalid signature and `500` when our side fails, so the gateway retries. An action that reads `Request.Body` itself needs `[ReadsOwnBody]`, or MVC reads a posted form first and leaves nothing.
    - `[NotificationHandlerPriority(N)]` (lower first, default `1000`: 100–500 validation, 1000 core, 1500–1900 post-processing, 2000 timeline/audit, 2050 email enrichment, 2100 email, 2150 search, 2200 webhook/conversion, 2250–2300 Automate/auto-add upsells, 3000 UCP). Side-effect handlers catch/log and never rethrow; post-commit `PublishAsync` runs all handlers to completion with `CancellationToken.None`.
    - Lock order: customer credit → basket → draft → shipment/return → invoice → short leaf locks; database rows: invoice, then order (`OrderRowLock`). Post-commit notifications published under a draft, shipment or invoice lock run after its release, so never rely on a handler's result inside it. Publish cancelable notifications before the change, outside any write scope. See `docs/internal/events-jobs-caching.md` (Locks and Notifications).
    - Use `ICacheService` with `Constants.CacheKeys`/`CacheTags` and `StoreCacheKeyHelper` (`MerchelloCacheRefresher.ResolvePrefixForTag` aligned). `MerchelloProviderCacheInvalidationHandler` refreshes `SearchProviderManager` ONLY on `ClearAll`, `"providers"`, or `"search-providers"` (never on `CacheTags.Search`). Preserve `Invoice.Source` (`Constants.InvoiceSources`).
12. **Domain Quick Rules:**
    - `ProductOption.IsVariant` defaults `true` (`false` = add-ons); `ProductRoot` owns `TaxGroupId`, options, default packages, `AllowExternalCarrierShipping`, digital `ExtendedData` constants; `Product` owns SKU, price, stock, package overrides, `HsCode`. Tracked `ReorderPoint == null` falls back to DB `LowStockThreshold` (`5`).
    - Existing orders and draft holds take the parts of a bundle from their own record (`OrderBundles`), never from `ProductBundleComponents`. Only `ProductPageUrl` decides `ProductRoot.RootUrl`.
    - Shipping entry point: `IShippingService.GetShippingOptionsForBasket()`. Flat-rate priority: `State -> Country -> * -> FixedCost` + weight/price/quantity tiers. Keys: `so:{guid}` / `dyn:{provider}:{serviceCode}`. `AllowExternalCarrierShipping = false` blocks dynamic carriers. Fulfilment (3PL) never mixes with shipping quoting.
    - External `ExtensionManager` plugin assemblies not loaded at startup must be passed to `AddMerchello([assembly])` (or registered by a companion `IComposer` via `AssemblyManager.AddAssembly(assembly)`).

## .NET Standards

- **Style & Naming:** C# 13+ (`record`, pattern matching, primary constructors, `[]`), idiomatic LINQ, concise, no placeholders/TODOs. `PascalCase` public/types, `camelCase` locals, `_camelCase` fields, `UPPERCASE` constants, `I*` interfaces. Never rename existing functions without permission.
- **Layout & Files:** `Feature/{Dtos,Extensions,Factories,Mapping,Models,Services/{Interfaces,Parameters}}` (only needed folders). **One public type per file** matching type name (`class`, `record`, `enum`, `interface`).
- **DI & Data:** Constructor injection only. Core web needs → interface in Core, impl in `Merchello`, registered in `DependencyInjection/`. Custom mapping (no AutoMapper); parameterized queries (`QueryAsync(InvoiceQueryParameters p)`); accurate HTTP status codes; never return closed generic `PaginatedList<T>` directly from controllers (use concrete `*PageDto : PaginatedList<T>` to avoid OpenAPI collisions).
- **Cross-Boundary Type Consistency (CRITICAL):** C# DTO names are canonical; JSON/TS/JS mirror identically (`PascalCase` ↔ `camelCase`). Map external synonyms at boundaries immediately (`AddressDto`: `AddressOne`, `TownCity`, `CountyState`, `RegionCode`, never `address1`/`city`/`state`).
- **DTO Naming:** `Dtos/` = `*Dto`; `Models/` = internal contracts (`*Request`, `*Result`, no `Dto`). Patterns: `{Entity}Dto`, `{Entity}ListItemDto`, `{Entity}DetailDto`, `Create|Update|Edit{Entity}Dto`, `{Action}ResultDto`, `{Entity}PageDto`, `{Entity}QueryDto`, `Toggle{Entity}Dto`, `Add|Remove{Item}Dto`, `Delete|Export{Entity}Dto`.
- **Testing:** `xUnit`, `Moq`, `Shouldly` (`result.ShouldBe(expected)`). Include integration tests and run tests after changes.

## TypeScript & Frontend (Umbraco v17 / v18 / v19 / Lit / Vite)

- **Principles:** strict TS, no `any`, RORO, `interface` over `type`, explicit return types, small components + pure functions, booleans `isLoading`/`hasError`/`shouldFetch`, guard clauses first, typed errors (`code`, `message`), explicit error/empty/loading states, no client secrets, sanitize input, accessible (keyboard/ARIA/contrast).
- **Backend-Frontend Contract:** backend is source of truth — use DTO `statusLabel`/`statusCssClass`, preview APIs for math, mirror C# field names, never `.toFixed()` (use `formatCurrency`/`formatNumber` from `@shared/utils/formatting.js`). Frontend validation is UX-only.
- **Lit & Backoffice:** one element per file, `PascalCase` classes, prefixed `kebab-case` tags, typed `@property`/`@state`, error/loading first in `render()`, typed custom event `detail`, never `innerHTML`. Naming: `{Feature}ModalData`, `{Feature}ModalValue`, `{Event}Detail`. Follow `docs/internal/backoffice-ui.md`.
- **Checkout & Widget Asset Pipeline (CRITICAL):** runtime URLs must stay stable and unhashed:
  - `npm run build:checkout` (`Client/src/checkout/*`, Light-DOM Lit + TS + DOMPurify, zero CDN) → `/App_Plugins/Merchello/js/checkout/checkout-app.js`, 11 IIFE `adapters/*.js`, `css/checkout.css`.
  - `npm run build:widgets` (`Client/src/storefront-widgets/*`) → `/App_Plugins/Merchello/js/storefront/{account-portal,mini-cart}.js`.
  - `npm run build:backoffice` → hashed backoffice bundle + copies `Client/public/` (`analytics.js`, `confirmation.js`, `post-purchase.js`, `img/*`).
- **Testing:** unit-test pure functions + component tests for critical UI (`npm run test:run`).

## Verification & Git Hygiene

- Before finishing code changes: re-read modified files end-to-end; audit thread safety/races, disposal/leaks, missing `await`/deadlocks, N+1 queries, null/off-by-one/error-handling gaps; clear warnings and run builds + tests.
- **Mandatory headless Playwright browser verification:** Run **all** browser, UI, and end-to-end testing via **headless Playwright** (e.g., Python/Node Playwright scripts against a running `Merchello.Site` instance) — do **not** open the interactive built-in agent/Antigravity browser UI for testing unless the user explicitly asks to preview something interactively. Use Chromium by default for speed and test across **Chromium, Firefox, and WebKit** for cross-browser UI/checkout/widget verification. Any feature or change MUST be verified end-to-end before releasing (backoffice screens, storefront/checkout/widgets with populated data, form validation, console/page/network errors, missing localization keys, plus saved screenshots inspected visually). Fix any defects on `v17/main` → `v18/main` → `v19/main` before tagging/publishing, and keep temporary Playwright scripts/screenshots outside the repo (or delete them along with temporary verification DBs/harnesses and runtime `Merchello.Site` artifacts such as `appsettings.json` or generated `uSync` files afterwards).
- Stage explicit files only; never force-push, bypass hooks (`--no-verify`), or commit secrets (`.env`, `credentials.*`, `*.key`, `*.pem`). Verify official docs/versions for external SDKs/packages. Record recurring pitfalls concisely here or in `docs/internal/`.
