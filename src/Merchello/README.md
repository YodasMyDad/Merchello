# Merchello

**Enterprise open-source ecommerce for Umbraco v17 LTS & v18 (`net10.0`).** Umbraco's most complete MIT-licensed ecommerce platform—featuring Multi-Store & Multi-Language commerce, Markets & Fixed Per-Currency Price Lists, Tax-Inclusive (Gross) & Net VAT math, Multi-Gateway Subscriptions (Stripe, PayPal, Braintree), Component-Inventory Product Bundles, Gift Cards, Draft Orders, Drop-In Storefront Web Components, a built-in OAuth 2.1 MCP server, native Umbraco.AI & Umbraco Automate companions, and agency DevOps (`uSync`, `Deploy`, `Testing`).

## Full Documentation & Upgrade Guide

- **Documentation:** [YodasMyDad.github.io/Merchello](https://YodasMyDad.github.io/Merchello/) for installation, starter-site walkthrough, configuration reference, checkout flow, extending Merchello with custom providers, and storefront/admin/webhook API references.
- **Upgrading from v1.x?** Read the [Upgrading Guide (v1.x → v2 / v3)](https://YodasMyDad.github.io/Merchello/getting-started/upgrading/) before updating packages.

## Umbraco Version Compatibility

Each Merchello major version targets one Umbraco CMS major release line:

| Merchello Version | Umbraco CMS | `Umbraco.AI.Core` (optional) | `Umbraco.Automate.Core` (optional) |
| --- | --- | --- | --- |
| **`2.x`** | `[17.4.0, 18.0.0)` (Umbraco 17 LTS) | `[17.9.0, 18.0.0)` | `[17.6.0, 18.0.0)` |
| **`3.x`** | `[18.0.0, 19.0.0)` (Umbraco 18) | `[18.9.0, 19.0.0)` | `[18.6.0, 19.0.0)` |

## Getting Started

There are two ways to install Merchello. Most people should start with Option 1. Pick whichever matches where you're coming from.

### Option 1: Starter Site (recommended)

The fastest way to a complete, working store. Our .NET template scaffolds a brand-new Umbraco project with Merchello pre-installed **and** a full example storefront (product pages, categories, add-to-cart, checkout, order confirmations, the lot). It's a real end-to-end site you can run straight away, then restyle and rebuild around your brand.

If you're starting a new store from scratch, this is the path you want. It gets you from zero to "I can place an order" in a few minutes, and gives you a working reference for every part of the storefront as you customise.

```bash
# Umbraco 17 LTS (Merchello v2)
dotnet new install Umbraco.Community.Merchello.StarterSite@2.4.0
dotnet new merchello-starter -n MyStore

# Umbraco 18 (Merchello v3)
dotnet new install Umbraco.Community.Merchello.StarterSite@3.4.0
dotnet new merchello-starter -n MyStore
```

This creates a new project called `MyStore.Web`. Run it, complete the Umbraco install, and you've got a working store. Full walkthrough (including the uSync setup video for the example content) at [YodasMyDad.github.io/Merchello](https://YodasMyDad.github.io/Merchello/).

For local development, keep `"InstallSeedData": true` in `appsettings.json` if you want to load sample catalog/order data from the backoffice (store identity, base currency, shipping country, display toggles, and branding are configured in the first-run **Setup Wizard** and **Merchello → Settings**):

```json
{
  "Merchello": {
    "InstallSeedData": true
  }
}
```

### Option 2: Just the NuGet package

Use this if you're adding Merchello to an **existing** Umbraco site, or you're an experienced Umbraco dev who'd rather design the storefront yourself from the ground up.

This installs everything Merchello needs behind the scenes, the backoffice section, admin APIs, checkout APIs, providers, database, but **does not give you a storefront**. There are no product pages, no cart UI out of the box (Checkout is still included, but can be disabled). You'll build those yourself in Razor (or whatever frontend you prefer) against Merchello's APIs.

```bash
# Umbraco 17 LTS (Merchello v2)
dotnet add package Umbraco.Community.Merchello --version 2.4.0

# Umbraco 18 (Merchello v3)
dotnet add package Umbraco.Community.Merchello --version 3.4.0

# Optional companion packages (match Umbraco 17.* / 18.* and Merchello 2.x / 3.x)
dotnet add package Umbraco.Community.Merchello.AI --version 2.4.0
dotnet add package Umbraco.Community.Merchello.Automate --version 2.4.0
dotnet add package Umbraco.Community.Merchello.uSync --version 2.4.0
dotnet add package Umbraco.Community.Merchello.Deploy --version 2.4.0
dotnet add package Umbraco.Community.Merchello.Testing --version 2.4.0
```

Wire Merchello into the Umbraco builder in `Program.cs`:

```csharp
using Merchello;

builder.CreateUmbracoBuilder()
    .AddBackOffice()
    .AddWebsite()
    .AddComposers()
    .AddMerchello()
    .Build();
```

Add a minimal `"Merchello"` section to `appsettings.json` (only infrastructure flags belong in `appsettings.json`; set `InstallSeedData` to `false` in production):

```json
{
  "Merchello": {
    "InstallSeedData": true
  }
}
```

On first login, open the **Merchello** section to run the guided **Setup Wizard** (where you choose your store's base currency, default shipping country, tax display, and Store Mode). Everything is managed in **Merchello → Settings** as the single source of truth.

Once the site starts up, the built-in **Administrators** group is granted access to the **Merchello** section automatically. For any other user groups (Editors, Store Managers, or API users), enable the **Merchello** section and choose granular **Merchello permissions** (plus optional store-currency Refund Caps) under **Users → User Groups**.

### Seed Data

`InstallSeedData` is optional. When it's on, Merchello populates the store with example products, categories, orders, and settings so you have something to click around and build against.

Turn it on if you're **starting a fresh store**, exploring the features for the first time, or testing things like checkout, shipping, or discounts without having to build a catalogue first. Leave it off (`"InstallSeedData": false`) if you're adding Merchello to an existing site with real data, or you want to start with an empty store.

When it's enabled, you can check **Install sample store data** on Step 5 of the first-run **Setup Wizard**, or open the Merchello root node (`Merchello → Settings`) and click **Install Sample Data**. It completes in a few seconds in Simple Mode (or ~1 minute in Advanced Mode), and the panel disappears once done.

## What's Included

### Checkout, Drop-In Widgets &amp; Headless Storefront

- **Integrated zero-CDN checkout:** self-hosted Light-DOM Lit + TypeScript single-page checkout covering `$0` free orders, split-tender Gift Cards, mixed Subscriptions + one-off carts, payment fees, addresses, shipping, discounts, express wallets, localization, and Razor slot customization
- **Drop-in Storefront Web Components:** `<merchello-mini-cart>` (`/App_Plugins/Merchello/js/storefront/mini-cart.js`) and `<merchello-account-portal>` (`/App_Plugins/Merchello/js/storefront/account-portal.js` + `/api/merchello/account/*`) for self-service orders, reorder, subscriptions, addresses, downloads, and gift cards
- **Headless Catalog API &amp; Pluggable Search:** cached `/api/merchello/storefront/catalog/*` endpoints powered by `ISearchProvider` (built-in **Lucene BM25** &amp; **Database** providers), Content Delivery API pickers, and configurable cross-origin cookies (`Merchello:Cookies`)
- **Post-purchase upsells &amp; abandoned cart recovery:** rules engine with one-click add-to-order via saved payment method, automatic abandonment detection, and recovery sequences
- **Virtual &amp; localized product routing:** root-level and localized URLs (`/{slug}`, `/de/produkte/{slug}`) with automatic `hreflang` and zero CMS content-node bloat

### Global &amp; Multi-Store Commerce

- **Multi-Store:** unlimited regional brands/B2B portals from one Umbraco install with a pinned sidebar Store Switcher, `Store Picker`, domain/root bindings, Global vs. Store Override providers, store-scoped webhooks, and per-store User Group RBAC
- **Markets &amp; Fixed Per-Currency Price Lists:** exact manual market prices (`£19.99` / `$24.99` / `€22.99`) with zero reverse-FX rounding drift, Member Group / Segment B2B pricing tiers, and psychological rounding (`Dot99`/`Dot95`)
- **Multi-Language (i18n):** catalog, URL, shipping, checkout, and email translations synced with Umbraco Languages plus community Backoffice languages (`da`, `de`, `nl`, `fr`, `es`)

### Payments (17 Built-in Providers)

- **Global &amp; Wallets:** **Stripe**, **PayPal**, **Braintree**, **WorldPay**, **Amazon Pay**, **Revolut**, **Shop Pay**
- **European Regional Gateways:** **Mollie**, **Quickpay**, **Buckaroo** (NL/BE — iDEAL, Bancontact, SEPA, AfterPay), **Nets Easy / Nexi** (Nordics — Dankort, Vipps, MobilePay, Swish), **Opayo / Elavon** (UK/IE), **Kustom** (formerly Klarna Checkout), **Standalone Klarna Payments** (EU/NA/OC)
- **Built-In Tender &amp; B2B:** **Gift Card** (split-tender), **Zero-Value (`$0`) Checkout**, and **Manual / Purchase Order**
- Multi-gateway **Subscriptions** (Stripe, PayPal, Braintree), payment method fees, vaulted payment methods, payment links, manual capture &amp; void, webhook reconciliation, and role-capped refunds

### Shipping & Fulfilment

- **Flat rate:** configurable cost, weight tiers, and postcode rules per warehouse
- **Live carrier rates:** **UPS**, **FedEx**, **DHL Express**, **EasyPost** (multi-carrier), and **Shipmondo** (Nordic/EU multi-carrier)
- **ShipBob:** 3PL fulfilment for order submission, webhook status updates, product and inventory sync
- **Supplier Direct:** CSV-based fulfilment via SFTP/FTP/email to supplier warehouses
- Multi-warehouse inventory with priority-based warehouse selection, immutable inventory movement audit ledger (manual sets, adjustments, warehouse transfers, reservations, allocations, 3PL syncs), region restrictions, and pluggable order grouping strategies

### Tax (4 Built-in Providers)

- **Manual:** tax groups with country/state rate overrides
- **Avalara AvaTax:** real-time tax calculation & transaction recording
- **Stripe Tax:** real-time tax calculation via Stripe Tax
- **TaxJar:** real-time sales tax calculation via TaxJar API v2
- Proportional shipping tax calculation for EU/UK VAT compliance and B2B customer tax exemptions (`TaxExemptionNumber`) forwarded to tax providers

### Products, Operations &amp; Agency DevOps

- **Product Bundles (`PrePacked` &amp; `ExplodeComponents`), Publishing Lifecycle (`Draft`/`Active`/`Archived` + scheduling), Personalization Inputs &amp; Server-Only `ProtectedExtendedData`**, external `IProductAdapter` &amp; `IProductPricingResolver`, and **Digital Products** (HMAC-signed downloads)
- **Draft Orders &amp; B2B Quotes**, **Custom Order Sub-Statuses**, and **Print/Export Templates** (PDF Invoices, Packing Slips with bundle explosion, Pick Lists, CSV/XML exports)
- **Composable Discount Engine:** nested `ALL`/`ANY`/`FUNNEL` rule trees, 5 built-in `IDiscountRuleProvider`s, bulk coupon pools, tiered volume discounts, and `IPriceAdjusterPipeline`
- **Tax-Inclusive (Gross) &amp; Net Pricing:** penny-accurate VAT back-out, B2B `TaxExempt` VAT stripping, cross-border dynamic VAT, Origin vs. Destination tax, plus Avalara AvaTax, Stripe Tax, and TaxJar
- **Agency DevOps &amp; Extensibility:** Zero-PII/zero-secret **Config Sync** (`Settings > Config Sync`, `Umbraco.Community.Merchello.uSync`, `Umbraco.Community.Merchello.Deploy`), **`Umbraco.Community.Merchello.Testing`** fluent builders, and 4 formal Backoffice UI Extension Manifests (`merchelloAnalyticsWidget`, `merchelloOrderLineAction`, `merchelloOrderProperty`, `merchelloBulkAction`)
- **Product feeds:** Google Shopping (XML, Merchant Promotions, Auto Discounts) and OpenAI ChatGPT Shopping (JSONL, JSON, CSV, TSV, Gzip) feeds with 18 built-in value resolvers
- **Unified DataSync:** CSV import/export and extensible store migration (`IImportSourceAdapter`)

### Customers & Orders

- **Customer lifecycle & GDPR compliance:** manual customer creation, zero-history deletion, atomic customer merging (with `DownloadLink` HMAC re-signing), GDPR Art. 15/20 DSAR JSON exports (`IDsarExportContributor`), and GDPR Art. 17 Right-to-Erasure PII anonymization across 24 tables while preserving immutable financial & tax ledger totals
- **Customer segments:** manual and automated (spend, order count, location, tags)
- **Discount engine:** percentage, fixed amount, buy X get Y, free shipping, segment targeting, usage limits
- **Supplier / vendor management:** supplier records with vendor-based order grouping

### Multi-Currency

- Live exchange rates (Frankfurter built-in, pluggable providers)
- Automatic country-to-currency mapping with rate locking at checkout

### UCP (Universal Commerce Protocol)

Expose your store to AI agents. [UCP](https://ucp.dev/) is an open standard co-developed by Google, Shopify, Stripe, Visa, Mastercard and 25+ partners that lets AI agents browse products, build carts, and complete checkout on behalf of users. Merchello implements UCP `v2026-08-25` as a protocol adapter, including discovery manifest, catalog search/lookup, carts, persistent checkout sessions with idempotency, buyer consent, AP2 mandates, discount and shipping extensions, RFC 9421 request signing, signed order webhooks (ES256), and agent authentication.

### Built-In MCP Server & Guarded AI Setup

Connect **Claude.ai**, **ChatGPT**, **Claude Desktop**, **Cursor**, or **Claude Code** directly to your running store via Merchello's built-in **Streamable HTTP MCP server** (`/merchello/mcp`) with full **OAuth 2.1 + PKCE (`S256`) + Dynamic Client Registration (RFC 7591)** and **Scoped API Keys** (managed under **Merchello → Store Settings → AI & MCP**, off by default with an `appsettings.json` kill-switch):

- **63 tools, 7 `merchello://store/*` resources, and 8 guided prompts** (`setup_new_store`, `import_catalog`, `setup_payment_provider`, `setup_shipping_and_tax`, `go_live_checklist`, `daily_store_briefing`, `catalog_health_audit`, `promotion_planner`)
- **10-layer write guardrails:** MCP exposes only `stage_*` tools (zero direct deletes, refunds, GDPR erasures, RBAC edits, or auto-commits); every staged proposal opens a Backoffice diff modal requiring typed human confirmation, optimistic concurrency (`SnapshotHash`), atomic CAS execution, and live Umbraco RBAC intersection
- **Zero-secret provider handoff:** Sensitive keys are hard-rejected on MCP input; merchants enter Stripe/PayPal/Braintree secrets directly in Backoffice password inputs encrypted via `IProviderSettingsProtector`
- **Developer onboarding:** Machine-readable [`llms.txt`](https://YodasMyDad.github.io/Merchello/llms.txt) / [`llms-full.txt`](https://YodasMyDad.github.io/Merchello/llms-full.txt) and the installable [`skills/merchello-umbraco-setup/`](https://github.com/YodasMyDad/Merchello/tree/main/skills/merchello-umbraco-setup) Agent Skill designed to pair cleanly with `@umbraco-cms/mcp-dev`

### Umbraco.AI Integration

Install the optional [`Umbraco.Community.Merchello.AI`](https://www.nuget.org/packages/Umbraco.Community.Merchello.AI) companion package for native [Umbraco.AI](https://github.com/umbraco/Umbraco.AI) support, including entity adapters, **18 permission-gated Copilot tools across 7 scopes** (15 read-only inspection/analytics/setup tools + 3 guarded Backoffice staging tools for store setup, DataSync catalog import, and zero-secret provider handoff), and the `MerchelloKnowledgeSet`. Core Merchello has zero runtime dependency on `Umbraco.AI`.

### Backoffice & Operations

- **Store Modes & Setup Wizard:** streamlined **Simple Mode** for single-warehouse stores and **Advanced Mode** for multi-warehouse, supplier, and 3PL operations
- **Reporting:** sales breakdown, best sellers, gross profit, dashboard KPIs, CSV export
- **Email system:** MJML templates, token replacement, configurable per notification topic
- **Granular RBAC & refund caps:** 18 native Umbraco User Group permission verbs (`Merchello.*`), store-currency Refund Caps (`MerchelloRefundCap`, per-refund or cumulative per-invoice), zero-breaking-change upgrade backfill, and non-admin privilege escalation guard
- **Webhooks:** outbound webhooks with HMAC signing, retry queue, 39 event topics (including `customer.merged` and zero-PII `customer.erased`)
- **Invoice reminders:** automated overdue invoice reminder sequences
- **Health checks:** 6 built-in health checks for go-live configuration readiness, v1-to-v2 upgrade audits, and catalog diagnostics
- **Rate limiting, clustering & security:** built-in endpoint rate limiting, Umbraco scheduling-node guards for clustered background jobs, automatic stale anonymous basket cleanup, Data Protection encryption at rest for provider and webhook secrets, and SSRF protection
- **Order source tracking:** orders tagged by source (web, backoffice, API, POS, draft, UCP) for analytics

### Pluggable Architecture

Build your own providers for payments, shipping, tax, fulfilment, exchange rates, address lookup, order grouping, email attachments, product feeds, health checks, and backoffice actions.

### Coming Soon

Database tables are in place for these features, and implementation is in progress.

- **Gift cards:** purchasable and redeemable gift card support
- **Subscriptions:** recurring billing and subscription management
- **Returns / RMA:** return requests and returns management
- **Audit trail:** activity logging and timeline tracking
- **Customer account portal:** self-service order history, saved addresses, profile management
- **Product search:** pluggable search with faceted filtering and autocomplete

## License

MIT. See [LICENSE](https://github.com/YodasMyDad/Merchello/blob/main/LICENSE).
