---
name: merchello-umbraco-setup
description: Step-by-step developer playbook for installing Umbraco.Community.Merchello on Umbraco 17 LTS (v2.x) or Umbraco 18 (v3.x), pairing Umbraco's Developer MCP (@umbraco-cms/mcp-dev) with Merchello's built-in MCP server (/merchello/mcp), scaffolding Razor or headless storefronts, and building custom providers.
---

# Merchello + Umbraco Developer Setup Skill

Use this skill whenever setting up, integrating, or extending **Merchello** (`Umbraco.Community.Merchello`) inside an **Umbraco v17 LTS** or **Umbraco v18** (.NET 10) project.

## Reference Templates in This Skill

Read only the reference file you need for the current step:

- `references/program-cs.md` — Verified `Program.cs`, NuGet version compatibility matrix (`2.x` vs `3.x`), shared SQLite/SQL Server DB guidance, and minimal `appsettings.json`.
- `references/umbraco-mcp-pairing.md` — How to pair `@umbraco-cms/mcp-dev` (CMS content/schema) with Merchello's built-in `/merchello/mcp` server (commerce configuration, DataSync product import, zero-secret provider handoff).
- `references/storefront-views.md` — Verified Razor product view (`Views/Products/Default.cshtml`), customer-aware pricing/tax/currency rules, basket & checkout JS integration, and Content Delivery API patterns.
- `references/custom-providers.md` — Minimal templates for custom `IPaymentProvider`, `IShippingProvider`, `ITaxProvider`, and `IFulfilmentProvider` plugins + `AddMerchello(pluginAssemblies)` registration.

## Step-by-Step Playbook

### Step 1: Install Matching NuGet Packages & Wire `Program.cs`

1. Match the Merchello major version to the host Umbraco CMS version:
   - **Umbraco 17 LTS (`[17.4.0, 18.0.0)`)** → `Umbraco.Community.Merchello` **`2.x`**
   - **Umbraco 18 (`[18.0.0, 19.0.0)`)** → `Umbraco.Community.Merchello` **`3.x`**
   - Optional companions of the same major version: `Umbraco.Community.Merchello.AI` (25 tools + 6 entity adapters), `Umbraco.Community.Merchello.Automate` (36 store-aware triggers + 30 actions + 5 pickers), `Umbraco.Community.Merchello.uSync`, `Umbraco.Community.Merchello.Deploy`, and `Umbraco.Community.Merchello.Testing`.
2. Call `.AddMerchello()` on `builder.CreateUmbracoBuilder()` in `Program.cs` (see `references/program-cs.md`).
3. Keep `appsettings.json` strictly for infrastructure/deployment settings (`InstallSeedData`, `EnableCheckout`, `EnableProductRendering`, `DownloadTokenSecret`, `Merchello:Mcp:AllowEnable`). Never hardcode store identity, currency, tax display, or checkout branding in `appsettings.json` — those live in Backoffice (`Merchello → Store Settings`) and are read via `IMerchelloStoreSettingsService.GetRuntimeSettingsAsync()`.
4. Merchello automatically shares Umbraco's configured SQLite or SQL Server database and runs EF Core migrations on first boot (`RunMerchMigration`).

### Step 2: Pair Umbraco Developer MCP + Merchello Built-In MCP

When both MCP servers are configured in the developer's IDE (see `references/umbraco-mcp-pairing.md`):

- Use **`@umbraco-cms/mcp-dev`** for CMS concerns: Document Types, Element Types (for custom product properties), Data Types, Media folders, and Home/Category/Basket CMS nodes.
- Use **Merchello's built-in `/merchello/mcp`** for commerce concerns:
  1. Call `get_setup_status` + `get_store_settings` + `list_health_checks`.
  2. Use `stage_store_setup`, `stage_tax_setup`, and `stage_warehouse_and_shipping_setup` to prepare initial configuration, then hand the developer the Backoffice review link so they inspect the diff and type the confirmation phrase (`APPLY SETUP`).
  3. Use `stage_product_import` (plus `get_datasync_session_grid`, `apply_datasync_autofix`, `patch_datasync_session`) to stage clean catalog CSV/JSON data into an uncommitted `DataSyncSession`, then give the developer the Backoffice Workbench URL to review and click **Commit**.
  4. Use `stage_provider_handoff` to configure Stripe, PayPal, Braintree, carrier shipping, or tax providers **without ever sending API keys or webhook secrets through chat**. The developer enters secrets directly in Umbraco Backoffice's password-only handoff modal.

### Step 3: Scaffold Storefront Razor Views or Headless SPA

Follow Merchello's single-source-of-truth invariants (see `references/storefront-views.md`):

- **Never duplicate basket, tax, shipping, or payment math in Razor views or client JS.**
  - Basket totals: `ICheckoutService.CalculateBasketAsync()` or `/api/merchello/storefront/basket`
  - Product display prices: `Model.Price` is net store currency — convert with `IStorefrontContextService.GetDisplayContextAsync()` + `ITaxService.GetApplicableRateAsync()` + `ICurrencyService.Round()`
  - Stock availability: `IStorefrontContextService.GetProductAvailabilityAsync()` (never raw `Model.TotalStock`)
  - Exchange rate convention: display uses **multiply** (`amount * rate`); checkout/invoice creation uses **divide** (`amount / rate`).
- Built-in single-page checkout lives at `/checkout/*` automatically when `EnableCheckout` is `true` (default), supporting `$0` free orders, split-tender Gift Cards, mixed Subscriptions, payment fees, and localization.
- Drop-in zero-CDN storefront web components ship at `/App_Plugins/Merchello/js/storefront/mini-cart.js` (`<merchello-mini-cart>`) and `/App_Plugins/Merchello/js/storefront/account-portal.js` (`<merchello-account-portal>` + `/api/merchello/account/*`).
- For headless SPAs, fetch CMS content via Umbraco Content Delivery API (Merchello's picker value converters return cycle-free public DTOs automatically) and call `/api/merchello/storefront/catalog/*` (backed by pluggable `ISearchProvider` Lucene/Database), `/api/merchello/storefront/*`, `/api/merchello/account/*`, and `/api/merchello/checkout/*` with optional `X-Merchello-Store` and `Accept-Language` headers.
- For Multi-Store, Markets/Fixed Price Lists, Gross VAT (`PricesIncludeTax`), and Multi-Language, read active store/market pricing through `IPriceResolutionService` and `IStorefrontContextService`—never reimplement gross back-out or FX math in Razor/JS.

### Step 4: Build & Register Custom Providers (If Needed)

- Extend `PaymentProviderBase`, `ShippingProviderBase`, `TaxProviderBase`, or `FulfilmentProviderBase` (see `references/custom-providers.md`).
- Mark all secret configuration fields with `IsSensitive = true` so `IProviderSettingsProtector` encrypts them at rest and Merchello's MCP server never exposes them.
- If providers live in an external class library not yet loaded at startup, pass their assemblies to `.AddMerchello(typeof(MyProvider).Assembly)`.

## Critical Guardrails

- **Zero secrets in code, prompts, or MCP tool calls:** never pass `secretKey`, `apiKey`, `webhookSecret`, or `password` to any MCP tool or commit them to `appsettings.json`.
- **Never mutate live DB rows directly** via raw SQL or bypassing factories/services (`CrudResult<T>`, singleton `*Factory`, `IEFCoreScopeProvider<MerchelloDbContext>`).
- **Respect `StoreMode`:** Simple Mode uses a single managed warehouse; Enterprise Mode unlocks multi-warehouse, suppliers, and 3PL fulfilment.
