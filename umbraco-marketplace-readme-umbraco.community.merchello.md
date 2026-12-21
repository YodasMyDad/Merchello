# Merchello

**Enterprise open-source ecommerce for Umbraco v17 LTS (`net10.0`), v18 (`net10.0`) & v19 (`net11.0`).** Umbraco's most complete MIT-licensed ecommerce platform — featuring Multi-Store & Multi-Language commerce (28 languages + RTL), Markets & Fixed Per-Currency Price Lists, Tax-Inclusive (Gross) & Net VAT math, 17 payment gateways, Subscriptions & Selling Plans, Bundles, Gift Cards, Returns & RMA, Native Product Reviews (+ 4 review providers), Draft Orders, 30 Drop-In Storefront Widgets, a built-in OAuth 2.1 MCP server, UCP agentic checkout, native Umbraco.AI, Umbraco Automate & Umbraco Search companions, and agency DevOps (`uSync`, `Deploy`, `Testing`).

## Full Documentation & Upgrade Guide

- **Documentation:** [YodasMyDad.github.io/Merchello](https://YodasMyDad.github.io/Merchello/) for installation, starter-site walkthrough, configuration reference, checkout flow, custom providers, and storefront/admin/webhook API references.
- **Upgrading?** Read the [Upgrading Guide (v1.x / v2.x / v3.x → v2 / v3 / v4)](https://YodasMyDad.github.io/Merchello/getting-started/upgrading/) before updating packages.

## Umbraco Version Compatibility

Each Merchello major version targets one Umbraco CMS major release line:

| Merchello Version | Target Framework | Umbraco CMS | `Umbraco.AI.Core` (optional) | `Umbraco.Automate.Core` (optional) |
| --- | --- | --- | --- | --- |
| **`2.x`** | `net10.0` | `[17.4.0, 18.0.0)` (Umbraco 17 LTS) | `[17.9.0, 18.0.0)` | `[17.6.0, 18.0.0)` |
| **`3.x`** | `net10.0` | `[18.0.0, 19.0.0)` (Umbraco 18) | `[18.9.0, 19.0.0)` | `[18.6.0, 19.0.0)` |
| **`4.x`** | `net11.0` | `[19.0.0, 20.0.0)` (Umbraco 19) | `[19.0.0, 20.0.0)` | `[19.0.0, 20.0.0)` |

## Getting Started

### Option 1: Starter Site Template (Recommended)

Scaffolds a brand-new Umbraco project (`MyStore.Web`) with Merchello pre-installed and a complete example storefront (product pages, categories, add-to-cart, checkout, order confirmations) ready to run and customize:

```bash
# Umbraco 17 LTS (.NET 10, Merchello 2.x)
dotnet new install Umbraco.Community.Merchello.StarterSite@2.*
dotnet new merchello-starter -n MyStore

# Umbraco 18 (.NET 10, Merchello 3.x)
dotnet new install Umbraco.Community.Merchello.StarterSite@3.*
dotnet new merchello-starter -n MyStore

# Umbraco 19 (.NET 11, Merchello 4.x)
dotnet new install Umbraco.Community.Merchello.StarterSite@4.*
dotnet new merchello-starter -n MyStore
```

Run the site, complete the Umbraco installer, and follow the starter-site walkthrough at [YodasMyDad.github.io/Merchello](https://YodasMyDad.github.io/Merchello/).

### Option 2: NuGet Package Only (Existing Site or Custom Storefront)

Installs the backoffice, admin/storefront/checkout APIs, providers, database, drop-in widgets, and optional built-in checkout without storefront views:

```bash
# Umbraco 17 LTS (Merchello 2.x) — use 3.* for Umbraco 18, or 4.* for Umbraco 19 (.NET 11)
dotnet add package Umbraco.Community.Merchello --version 2.*

# Optional companion packages (match 2.*, 3.*, or 4.*)
dotnet add package Umbraco.Community.Merchello.AI --version 2.*
dotnet add package Umbraco.Community.Merchello.Automate --version 2.*
dotnet add package Umbraco.Community.Merchello.Search --version 2.*
dotnet add package Umbraco.Community.Merchello.uSync --version 2.*
dotnet add package Umbraco.Community.Merchello.Deploy --version 2.*
dotnet add package Umbraco.Community.Merchello.Testing --version 2.*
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

Add a minimal `"Merchello"` section to `appsettings.json` (infrastructure flags only; set `InstallSeedData` to `false` in production):

```json
{
  "Merchello": {
    "InstallSeedData": true
  }
}
```

On first login, open **Merchello** to run the **Setup Wizard** (store identity, base currency, default shipping country, tax display, branding, and Store Mode). Merchant settings are managed in **Merchello → Store Settings** as the single source of truth.

**Permissions:** **Administrators** receive Merchello section access automatically on first boot. For other roles (Editors, Store Managers, API users), enable the **Merchello** section, granular **Merchello permissions**, and optional store-currency Refund Caps under **Users → User Groups**.

**Seed Data:** Leave `"InstallSeedData": true` for local demos/testing, then check **Install sample store data** on Step 5 of the **Setup Wizard** or click **Install Sample Data** under **Merchello → Store Settings** (takes seconds in Simple Mode, ~1 minute in Advanced Mode). Leave `false` for existing or empty production stores.

## What's Included

### Checkout, Drop-In Widgets & Headless Storefront

- **Integrated zero-CDN checkout:** self-hosted Light-DOM Lit + TypeScript single-page checkout covering `$0` free orders, split-tender Gift Cards, mixed Subscriptions + one-off carts, payment fees, addresses, shipping, discounts, express wallets, localization, and Razor slot customization
- **30 Drop-in Storefront Widgets (13 Web Components + 17 Razor ViewComponents / 8 TagHelpers):** zero-CDN Light/Shadow-DOM Web Components (`widgets.js` + 13 standalone bundles under `/App_Plugins/Merchello/js/storefront/`, including `<merchello-mini-cart>`, `<merchello-account-portal>` [8 tabs incl. Returns & Subscriptions], `<merchello-add-to-cart>`, `<merchello-product-grid>`, `<merchello-product-search>`, `<merchello-country-switcher>`, `<merchello-product-availability>`, `<merchello-back-in-stock>`, `<merchello-gift-card-balance>`, `<merchello-upsells>`, `<merchello-star-rating>`, `<merchello-product-reviews>`, `<merchello-reviews-carousel>`) plus 17 customizable Razor ViewComponents & 8 TagHelpers (including `<merchello-review-schema />` JSON-LD)
- **Headless Catalog API & Pluggable Search:** cached `/api/merchello/storefront/catalog/*` endpoints powered by `ISearchProvider` (built-in **Lucene BM25** & **Database** providers, plus optional **`Umbraco.Community.Merchello.Search`**), `merchello-storefront` OpenAPI spec across **15** public controllers, Content Delivery API pickers, and configurable cross-origin cookies (`Merchello:Cookies`)
- **Post-purchase upsells & abandoned cart recovery:** rules engine with one-click add-to-order via saved payment method, automatic abandonment detection, and recovery sequences
- **Virtual & localized product routing:** root-level and localized URLs (`/{slug}`, `/de/produkte/{slug}`) with automatic `hreflang` and zero CMS content-node bloat

### Global & Multi-Store Commerce

- **Multi-Store:** unlimited regional brands/B2B portals from one Umbraco install with a pinned sidebar Active Store switcher (including `All Stores` triage), `Store Picker`, domain/path-prefix/Umbraco-root bindings, built-in catalog & warehouse pickers, per-store checkout branding & `~/Views/Checkout/{storeKey}/` Razor overrides, Global vs. Store Override providers, store-scoped webhooks, and per-store User Group RBAC
- **Markets, Fixed Price Lists & Multi-Currency:** exact manual market prices (`£19.99` / `$24.99` / `€22.99`) with zero reverse-FX rounding drift, Member Group / Segment B2B pricing tiers, psychological rounding (`Dot99`/`Dot95`), live exchange rates (Frankfurter built-in, pluggable providers), and country-to-currency mapping with rate locking at checkout
- **Multi-Language (i18n) & RTL:** catalog, URL, shipping, checkout, widget, and email translations synced with Umbraco Languages, plus full **28-language Umbraco parity** across both Backoffice and Storefront (`ar`, `bs`, `cs`, `cy`, `da`, `de`, `en`, `en-US`, `es`, `fr`, `he`, `hr`, `it`, `ja`, `ko`, `nb`, `nl`, `pl`, `pt`, `pt-BR`, `ro`, `ru`, `sv`, `tr`, `uk`, `vi`, `zh`, `zh-TW`) with automatic RTL (`dir="rtl"`) layout support

### Payments (17 Built-in Providers)

- **Global & Wallets:** **Stripe**, **PayPal**, **Braintree**, **WorldPay**, **Amazon Pay**, **Revolut**, **Shop Pay**
- **European Regional Gateways:** **Mollie**, **Quickpay**, **Buckaroo** (NL/BE — iDEAL, Bancontact, SEPA, AfterPay), **Nets Easy / Nexi** (Nordics — Dankort, Vipps, MobilePay, Swish), **Opayo / Elavon** (UK/IE), **Kustom** (formerly Klarna Checkout), **Standalone Klarna Payments** (EU/NA/OC)
- **Built-In Tender & B2B:** **Gift Card** (split-tender), **Zero-Value (`$0`) Checkout**, and **Manual / Purchase Order**
- Multi-gateway **Subscriptions** (Stripe, PayPal, Braintree), payment method fees, vaulted payment methods, payment links, manual capture & void, webhook reconciliation, and role-capped refunds

### Shipping & Fulfilment

- **6 Shipping Providers:** **Flat Rate** (configurable cost, weight/price/quantity tiers, postcode rules per warehouse) plus live carrier quotes from **UPS**, **FedEx**, **DHL Express**, **EasyPost** (multi-carrier), and **Shipmondo** (Nordic/EU multi-carrier)
- **2 Fulfilment Providers:** **ShipBob** (3PL order submission, webhooks, product & inventory sync) and **Supplier Direct** (CSV fulfilment via SFTP/FTP/email)
- Multi-warehouse inventory with priority selection, immutable inventory movement audit ledger (manual sets, adjustments, transfers, reservations, allocations, 3PL syncs), region restrictions, and pluggable order grouping strategies

### Tax (4 Built-in Providers) & Gross/Net Pricing

- **4 Built-in Providers:** **Manual** (tax groups with country/state rate overrides), **Avalara AvaTax** (real-time calculation & transaction recording), **Stripe Tax**, and **TaxJar** (API v2)
- **Gross & Net VAT Compliance:** tax-inclusive (gross) penny-accurate VAT back-out, B2B `TaxExempt` VAT stripping (`TaxExemptionNumber` forwarded to external providers), cross-border dynamic VAT, Origin vs. Destination tax, and proportional shipping tax for EU/UK compliance

### Products, Operations & Agency DevOps

- **Catalog, Bundles & Reviews:** Variants, add-ons, first-class Vendors & Tags, Product Cloning & Bulk Edit, **Rich & Automated Smart Collections**, **Backorders & Pre-Orders**, **Back-in-Stock Waitlist**, **Scheduled Price Sales**, **Product Bundles** (`PrePacked` & `ExplodeComponents`), **Pluggable Product Reviews & Ratings** (built-in native reviews with photo uploads, verified buyer invitations, moderation & JSON-LD `AggregateRating`, plus **Trustpilot**, **REVIEWS.io** & **Feefo** providers), Publishing Lifecycle (`Draft`/`Active`/`Archived` + scheduling), Personalization Inputs & server-only `ProtectedExtendedData`, **Virtual Product XML Sitemap & Explicit 301/302 URL Redirects**, external `IProductAdapter` & `IProductPricingResolver`, and **Digital Products** (HMAC-signed downloads)
- **Orders, Returns & Documents:** **Order Ops Cockpit** (tags, archiving, bulk actions, partial-shipment editing, duplicate to draft, email resend, checkout notes/gift mode, UTM order attribution), **Returns, Exchanges & Item-Level Refunds (RMA)**, **Click & Collect (Local Pickup)** (Simple Mode & Multi-Warehouse), **Draft Orders & B2B Quotes**, **Custom Order Sub-Statuses**, and **Branded PDF/CSV/XML Document Templates & No-Code Email Copy Customizer**
- **Agency DevOps & Extensibility:** Zero-PII/zero-secret **Config Sync** (**Merchello → Configuration & Developer → Store Settings → Integrations & Sync → Config Sync**, `Umbraco.Community.Merchello.uSync`, `Umbraco.Community.Merchello.Deploy`), **Scoped M2M Admin API Keys (`mk_live_*`)**, **`Umbraco.Community.Merchello.Testing`** fluent builders, and 4 formal Backoffice UI Extension Manifests (`merchelloAnalyticsWidget`, `merchelloOrderLineAction`, `merchelloOrderProperty`, `merchelloBulkAction`)
- **Product Feeds & DataSync:** Google Shopping (XML, Merchant Promotions, Auto Discounts), OpenAI ChatGPT Shopping (JSONL, JSON, CSV, TSV, Gzip), and **Meta / TikTok / Pinterest** social catalog feeds with 18 built-in value resolvers, plus unified 6-entity CSV/Shopify/Reviews import & export (`IImportSourceAdapter`, 5 built-in adapters) with migrated Customer Account Activation

### Customers, Discounts & Suppliers

- **Customer Lifecycle & GDPR:** manual creation, zero-history deletion, atomic customer merging (with `DownloadLink` HMAC re-signing), GDPR Art. 15/20 DSAR JSON exports (`IDsarExportContributor`), and Art. 17 Right-to-Erasure PII anonymization across customer-touching tables (addresses, gift cards, draft orders, subscriptions) while preserving immutable financial/tax ledgers
- **Customer Segments:** manual and automated rules (spend, order count, location, tags)
- **Composable Discount Engine:** percentage, fixed amount, buy X get Y, free shipping, segment targeting, usage limits, nested `ALL`/`ANY`/`FUNNEL` rule trees, 5 built-in `IDiscountRuleProvider`s, bulk coupon pools, tiered volume discounts, and `IPriceAdjusterPipeline`
- **Suppliers / Vendors:** supplier records with vendor-based order grouping

### UCP (Universal Commerce Protocol)

Expose your store to AI agents via [UCP](https://ucp.dev/) `v2026-08-25` (co-developed by Google, Shopify, Stripe, Visa, Mastercard, and 25+ partners): discovery manifest, catalog search/lookup, carts, idempotent checkout sessions, buyer consent, AP2 mandates, discount/shipping extensions, RFC 9421 request signing, signed order webhooks (ES256), and agent authentication.

### Built-In MCP Server & Guarded AI Setup

Connect **Claude.ai**, **ChatGPT**, **Claude Desktop**, **Cursor**, or **Claude Code** directly to `/merchello/mcp` via Streamable HTTP with **OAuth 2.1 + PKCE (`S256`) + Dynamic Client Registration (RFC 7591)** and **Scoped API Keys** (configured under **Merchello → Configuration & Developer → Store Settings → Integrations & Sync → AI & MCP**, off by default with an `appsettings.json` kill-switch):

- **91 tools, 9 `merchello://store/*` resources, 5 resource templates, and 11 guided prompts** (`setup_new_store`, `import_catalog`, `setup_payment_provider`, `setup_shipping_and_tax`, `go_live_checklist`, `daily_store_briefing`, `catalog_health_audit`, `promotion_planner`, and more)
- **10-layer write guardrails:** MCP exposes only read + `stage_*` tools (zero direct deletes, refunds, GDPR erasures, RBAC edits, or auto-commits); staged proposals open Backoffice diff modals requiring typed confirmation, `SnapshotHash` optimistic concurrency, atomic CAS execution, and live Umbraco RBAC intersection
- **Zero-secret provider handoff:** secrets are hard-rejected on MCP input; merchants enter gateway keys directly in Backoffice password inputs encrypted via `IProviderSettingsProtector`
- **Developer onboarding:** [`llms.txt`](https://YodasMyDad.github.io/Merchello/llms.txt) / [`llms-full.txt`](https://YodasMyDad.github.io/Merchello/llms-full.txt) and the installable [`skills/merchello-umbraco-setup/`](https://github.com/YodasMyDad/Merchello/tree/main/skills/merchello-umbraco-setup) Agent Skill (pairs with `@umbraco-cms/mcp-dev`)

### Umbraco.AI Integration

Install [`Umbraco.Community.Merchello.AI`](https://www.nuget.org/packages/Umbraco.Community.Merchello.AI) for native [Umbraco.AI](https://github.com/umbraco/Umbraco.AI) support: 8 entity adapters, **28 permission-gated Copilot tools across 7 scopes** (25 read-only tools + 3 guarded Backoffice staging tools for store setup, DataSync import, and zero-secret provider handoff), and `MerchelloKnowledgeSet`. Core Merchello carries zero runtime dependency on `Umbraco.AI`.

### Umbraco Automate Integration

Install [`Umbraco.Community.Merchello.Automate`](https://www.nuget.org/packages/Umbraco.Community.Merchello.Automate) for native [Umbraco Automate](https://docs.umbraco.com/umbraco-automate) workflows: **45 store-aware event triggers**, **32 store-scoped actions**, 22 zero-dependency Backoffice pickers, strict Umbraco RBAC + store-currency refund-cap guardrails (`AllowFinancialMutations = false` by default), and loop protection. Core Merchello carries zero runtime dependency on `Umbraco.Automate` ([Automation docs](https://YodasMyDad.github.io/Merchello/automation/)).

### Backoffice & Operations

- **Store Modes & Setup Wizard:** streamlined **Simple Mode** (single warehouse + Click & Collect) and **Advanced Mode** (multi-warehouse, suppliers, 3PL), plus Umbraco Backoffice Global Search across Products, Orders, Customers, Discounts, and Draft Orders
- **Reporting & Emails:** 7-tab financial, tax liability, SKU margin, **12-dimension** sales (including UTM & referrer attribution), FX reconciliation, inventory valuation, and cohort LTV analytics with streaming CSV/XLSX exports, no-code MJML email copy & branding customizer, and automated overdue invoice reminders
- **Granular RBAC, Refund Caps & Compliance Audit Trail:** **20** native Umbraco User Group permission verbs (`Merchello.*`), store-currency Refund Caps (`MerchelloRefundCap`), zero-breaking-change upgrade backfill, privilege-escalation guard, and domain-wide multi-store **Compliance Audit Trail** with CSV/JSON/PDF export
- **Webhooks & Health Checks:** **73** HMAC-signed outbound webhook topics with auto-disable circuit breaker, retry queue, and SSRF protection (including multi-store, returns/RMA, reviews, payments, gift cards, draft orders, subscriptions, custom order statuses, `customer.merged`, and zero-PII `customer.erased`), plus **6** built-in health checks
- **Security, Clustering & Sources:** endpoint rate limiting, scheduling-node guards for clustered background jobs, automatic stale anonymous basket cleanup, Data Protection encryption at rest, and order source tracking (web, backoffice, API, POS, draft, UCP)

### Pluggable Architecture

Auto-discovered via `ExtensionManager` across **18** plugin interfaces: `IPaymentProvider`, `IShippingProvider`, `ITaxProvider`, `IFulfilmentProvider`, `IExchangeRateProvider`, `IAddressLookupProvider` (including built-in Google Places & getAddress.io), `IOrderGroupingStrategy`, `IEmailAttachment`, `IProductFeedValueResolver`, `IHealthCheck`, `IMerchelloAction`, `ICommerceProtocolAdapter`, `IImportSourceAdapter` (5 built-in adapters incl. Reviews CSV), `IDiscountRuleProvider`, `IPriceAdjuster`, `IAmountAdjuster`, `ISearchProvider` (built-in Lucene BM25, Database, plus optional `Umbraco.Community.Merchello.Search`), and **`IReviewProvider`** (built-in Native Merchello Reviews, Trustpilot, REVIEWS.io & Feefo).

## License

MIT. See [LICENSE](https://github.com/YodasMyDad/Merchello/blob/main/LICENSE).
