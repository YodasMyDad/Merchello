---
name: merchello-umbraco-setup
description: Step-by-step developer playbook for installing Umbraco.Community.Merchello on Umbraco 17 LTS (v2.x), Umbraco 18 (v3.x), or Umbraco 19 (v4.x / .NET 11), pairing Umbraco's Developer MCP (@umbraco-cms/mcp-dev) with Merchello's built-in MCP server (/merchello/mcp), scaffolding Razor or headless storefronts, and building custom providers.
---

# Merchello + Umbraco Developer Setup Skill

Use this skill when setting up, integrating, or extending **Merchello** (`Umbraco.Community.Merchello`) on **Umbraco 17 LTS (`2.x`, `net10.0`)**, **Umbraco 18 (`3.x`, `net10.0`)**, or **Umbraco 19 (`4.x`, `net11.0`)**.

## References (Load Only What You Need)

- `references/program-cs.md` — Version matrix (`2.x`/`3.x`/`4.x`), CLI commands, verified `Program.cs`, SQLite/SQL Server DB notes, and minimal `appsettings.json`.
- `references/umbraco-mcp-pairing.md` — `.cursor/mcp.json` config, tunnel/OAuth 2.1 note, and CMS vs. commerce tool workflow for `@umbraco-cms/mcp-dev` + `/merchello/mcp`.
- `references/storefront-views.md` — Gross/net-safe Razor product view, `IPriceResolutionService` & `CatalogPricesIncludeTax`, drop-in widgets, storefront/catalog/account/checkout APIs, and multi-currency math.
- `references/custom-providers.md` — Custom provider templates, `AddMerchello([assembly])`, `IsSensitive = true` security rule, and extension interfaces.

## Playbook

### 1. Install Packages & Wire `Program.cs`

1. Match Merchello major version to Umbraco CMS (`2.x` for Umbraco `[17.4.0, 18.0.0)` / `net10.0`, `3.x` for `[18.0.0, 19.0.0)` / `net10.0`, `4.x` for `[19.0.0, 20.0.0)` / `net11.0`) and optional companions (`.AI`, `.Automate`, `.Search`, `.uSync`, `.Deploy`, `.Testing`). See `references/program-cs.md`.
2. Call `.AddMerchello()` on `builder.CreateUmbracoBuilder()` in `Program.cs`. Merchello automatically shares Umbraco's SQLite/SQL Server database and runs EF Core migrations on boot.
3. Put **only** infrastructure/deployment flags in `appsettings.json` (`InstallSeedData`, `EnableCheckout`, `EnableProductRendering`, `DownloadTokenSecret`, `Merchello:Mcp:AllowEnable`). Never hardcode store identity, currency, tax display, or branding in `appsettings.json` — manage them in **Merchello → Store Settings** and read via `IMerchelloStoreSettingsService.GetRuntimeSettingsAsync()`.

### 2. Pair Umbraco Developer MCP + Merchello MCP

When both servers are connected (see `references/umbraco-mcp-pairing.md`):

- **`@umbraco-cms/mcp-dev`** owns CMS schema/content: Document Types, Element Types (custom product properties), Data Types, Media, and CMS pages.
- **`/merchello/mcp`** owns commerce setup (MCP `2025-11-25`, 91 tools, 9 resources, 5 resource templates, 11 prompts; filter per request via `?modes=onboarding,catalog`, `?collections=...`, `?slices=...`, `?readonly=true`, and target multi-store via `X-Merchello-Store`; all writes are human-approved Backoffice staging):
  1. Audit with `get_setup_status`, `get_store_settings`, `list_stores`, `list_health_checks`, `export_store_config`.
  2. Stage store/tax/shipping/markets config with `stage_store_setup`, `stage_tax_setup`, `stage_warehouse_and_shipping_setup`, `stage_manage_market`, `stage_manage_price_list` → hand the developer the Backoffice diff link to confirm (track status with `list_proposals` / `get_proposal`).
  3. Stage catalog CSV/JSON imports with `stage_product_import` (+ `get_datasync_session_grid`, `apply_datasync_autofix`, `patch_datasync_session`), product bundles via `stage_product_bundle`, and multi-language translations via `stage_product_translation` → developer reviews and approves in Backoffice.
  4. Configure gateways via `stage_provider_handoff` with non-sensitive fields only → developer enters secrets directly in Backoffice password inputs.

### 3. Build Storefront Views or Headless SPA

Follow Merchello's single-source-of-truth invariants (see `references/storefront-views.md`):

- **Never duplicate basket, tax, shipping, or payment math in Razor or JS:**
  - Basket totals: `ICheckoutService.CalculateBasketAsync()` or `/api/merchello/storefront/basket`.
  - Product display prices: **check `displayContext.CatalogPricesIncludeTax`!** When `true` (Gross Pricing), `Model.Price` already includes tax — **never** multiply by `(1 + taxRate / 100m)`. Prefer `Model.SelectedVariant.GetDisplayPriceAsync(displayContext, TaxService, CurrencyService)` for tax-safe display math and `IPriceResolutionService.ResolveProductPriceAsync(...)` when Markets / Fixed Price Lists / B2B Member Group tiers apply.
  - Stock availability: `IStorefrontContextService.GetProductAvailabilityAsync()` (never raw `Model.TotalStock`).
  - Exchange rate convention: display **multiplies** (`storeAmount * exchangeRate`); invoice creation **divides** (`storeAmount / exchangeRate`).
- **Built-in checkout & drop-in widgets:** Single-page checkout mounts at `/checkout/*` (`EnableCheckout = true`). Drop-in zero-CDN web components live at `/App_Plugins/Merchello/js/storefront/widgets.js` (or individual `*.js` scripts for `<merchello-mini-cart>`, `<merchello-add-to-cart>`, `<merchello-country-switcher>`, `<merchello-product-search>`, `<merchello-product-grid>`, `<merchello-upsells>`, `<merchello-product-availability>`, `<merchello-gift-card-balance>`, `<merchello-account-portal>`) alongside 12 customizable RCL Razor widgets (`<merchello-storefront-head />`, `<merchello-price />`, `<merchello-product-card />`, `<merchello-products />`).
- **Headless / Multi-Store / i18n:** Use Umbraco Content Delivery API (Merchello picker converters emit public DTOs automatically) plus `/api/merchello/storefront/catalog/*` (backed by `ISearchProvider`), `/api/merchello/storefront/*`, `/api/merchello/account/*`, and `/api/merchello/checkout/*` with optional `X-Merchello-Store` and `Accept-Language` headers.

### 4. Build & Register Custom Providers

- Extend `PaymentProviderBase`, `ShippingProviderBase`, `TaxProviderBase`, or `FulfilmentProviderBase` (plus `IDiscountRuleProvider`, `IPriceAdjuster`, `ISearchProvider`, `IImportSourceAdapter` as needed — see `references/custom-providers.md`).
- Mark all secrets with `IsSensitive = true` so `IProviderSettingsProtector` encrypts them at rest and MCP masks/rejects them.
- For plugins in external assemblies not yet loaded at startup, pass an `IEnumerable<Assembly>`: `.AddMerchello([typeof(MyProvider).Assembly])`.

## Critical Guardrails

- **Zero secrets in code, prompts, or MCP calls:** never pass `secretKey`, `apiKey`, `webhookSecret`, or `password` to MCP tools or commit them to `appsettings.json`.
- **Never mutate DB rows directly:** always use Merchello services (`CrudResult<T>`), singleton `*Factory` types, and `IEFCoreScopeProvider<MerchelloDbContext>`.
- **Respect `StoreMode`:** **Simple Mode** uses a single managed warehouse; **Advanced Mode** unlocks multi-warehouse, suppliers, and 3PL fulfilment.
