# Merchello

[![NuGet](https://img.shields.io/nuget/vpre/Umbraco.Community.Merchello?color=0273B3)](https://www.nuget.org/packages/Umbraco.Community.Merchello)
[![Downloads](https://img.shields.io/nuget/dt/Umbraco.Community.Merchello?color=cc9900)](https://www.nuget.org/packages/Umbraco.Community.Merchello/)

**Enterprise open-source ecommerce for Umbraco v17 LTS (`net10.0`), v18 (`net10.0`) & v19 (`net11.0`).** MIT-licensed commerce with Multi-Store & Multi-Language support, Markets & Fixed Per-Currency Price Lists, Tax-Inclusive (Gross) & Net VAT math, 17 payment providers, Multi-Gateway Subscriptions, Product Bundles, Gift Cards, Draft Orders, Drop-In Web Components, built-in OAuth 2.1 MCP server, UCP agentic checkout, native Umbraco.AI & Umbraco Automate companions, and agency DevOps (`uSync`, `Deploy`, `Testing`).

## Documentation & Upgrade Guide

- **Documentation:** [YodasMyDad.github.io/Merchello](https://YodasMyDad.github.io/Merchello/) — installation, starter-site walkthrough, configuration, checkout, custom providers, AI/MCP, Automate, DevOps, and API references.
- **Upgrading?** Read the [Upgrading Guide (v1.x / v2.x / v3.x → v2 / v3 / v4)](https://YodasMyDad.github.io/Merchello/getting-started/upgrading/) before updating packages.
- **AI Developer Onboarding:** Machine-readable [`llms.txt`](https://YodasMyDad.github.io/Merchello/llms.txt) / [`llms-full.txt`](https://YodasMyDad.github.io/Merchello/llms-full.txt) and the [`skills/merchello-umbraco-setup/`](../skills/merchello-umbraco-setup) Agent Skill (pairs with `@umbraco-cms/mcp-dev`).

## Umbraco Version Compatibility

Each Merchello major version targets one Umbraco CMS major release line; all 10 packages ship in lockstep per release line:

| Merchello | Branch | Target Framework | Umbraco CMS | `Umbraco.AI.Core` *(optional)* | `Umbraco.Automate.Core` *(optional)* |
| --- | --- | --- | --- | --- | --- |
| **`2.x`** | `v17/main` *(tracked by `main`)* | `net10.0` | `[17.4.0, 18.0.0)` (Umbraco 17 LTS) | `[17.9.0, 18.0.0)` | `[17.6.0, 18.0.0)` |
| **`3.x`** | `v18/main` | `net10.0` | `[18.0.0, 19.0.0)` (Umbraco 18) | `[18.9.0, 19.0.0)` | `[18.6.0, 19.0.0)` |
| **`4.x`** | `v19/main` | `net11.0` | `[19.0.0, 20.0.0)` (Umbraco 19) | `[19.0.0, 20.0.0)` | `[19.0.0, 20.0.0)` |

## NuGet Packages

| Package | Purpose |
| --- | --- |
| [`Umbraco.Community.Merchello`](https://www.nuget.org/packages/Umbraco.Community.Merchello) | Umbrella package: Backoffice UI, Storefront & Admin APIs, Checkout, Drop-In Widgets, MCP Server, UCP, and EF migrations |
| [`Umbraco.Community.Merchello.Core`](https://www.nuget.org/packages/Umbraco.Community.Merchello.Core) | Domain models, services, provider abstractions, and built-in providers (reference directly in extension class libraries) |
| [`Umbraco.Community.Merchello.Core.Sqlite`](https://www.nuget.org/packages/Umbraco.Community.Merchello.Core.Sqlite) | SQLite EF Core provider & migrations *(included transitively by `Umbraco.Community.Merchello`)* |
| [`Umbraco.Community.Merchello.Core.SqlServer`](https://www.nuget.org/packages/Umbraco.Community.Merchello.Core.SqlServer) | SQL Server EF Core provider & migrations *(included transitively by `Umbraco.Community.Merchello`)* |
| [`Umbraco.Community.Merchello.StarterSite`](https://www.nuget.org/packages/Umbraco.Community.Merchello.StarterSite) | `dotnet new merchello-starter` template with responsive Razor storefront, studio product media, and uSync starter content |
| [`Umbraco.Community.Merchello.AI`](https://www.nuget.org/packages/Umbraco.Community.Merchello.AI) | Native Umbraco.AI companion: 6 entity adapters, 25 permission-gated Copilot tools across 7 scopes, and `MerchelloKnowledgeSet` |
| [`Umbraco.Community.Merchello.Automate`](https://www.nuget.org/packages/Umbraco.Community.Merchello.Automate) | Native Umbraco Automate companion: 36 store-aware triggers, 30 actions, RBAC/refund-cap guardrails, and loop protection |
| [`Umbraco.Community.Merchello.uSync`](https://www.nuget.org/packages/Umbraco.Community.Merchello.uSync) | Zero-PII, zero-secret Git config sync into `uSync/v{17,18,19}/Merchello` during uSync Export/Import |
| [`Umbraco.Community.Merchello.Deploy`](https://www.nuget.org/packages/Umbraco.Community.Merchello.Deploy) | Umbraco Deploy / Cloud `umb://merchello-store-config/{guid}` UDI artifact connector |
| [`Umbraco.Community.Merchello.Testing`](https://www.nuget.org/packages/Umbraco.Community.Merchello.Testing) | Fluent builders (`Store`, `Customer`, `Product`, `Basket`, `Invoice`) & SQLite `InMemoryMerchelloTestHost` |

## Example Starter Site

`src/Merchello.Site` is a full working store (the source of the `.NET` template below) demonstrating product pages, faceted collections, variant swatches, basket, and checkout. Fork this repo (clearing existing DB connection strings if needed) or use the template, run the Umbraco installer, and import the starter content via the **Setup Wizard** or the **uSync** dashboard — see the walkthrough video below:

[![Starter Site YouTube Video](https://img.youtube.com/vi/jRSXaJpZekE/0.jpg)](https://www.youtube.com/watch?v=jRSXaJpZekE)

## Quick Start

### Option 1: .NET Starter Site Template (Recommended)

Scaffolds a complete Umbraco + Merchello site (`MyStore.Web`, customizable with `--projectName`) with Razor storefront views, 8 ViewComponents, studio imagery, and uSync content:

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

### Option 2: Add NuGet Package to an Existing Site

Installs the backoffice, APIs, providers, database, drop-in widgets, and optional checkout (no storefront views):

```bash
# Umbraco 17 LTS (Merchello 2.x) — use 3.* for Umbraco 18, or 4.* for Umbraco 19 (.NET 11)
dotnet add package Umbraco.Community.Merchello --version 2.*

# Optional companions (match 2.*, 3.*, or 4.*)
dotnet add package Umbraco.Community.Merchello.AI --version 2.*
dotnet add package Umbraco.Community.Merchello.Automate --version 2.*
dotnet add package Umbraco.Community.Merchello.uSync --version 2.*
dotnet add package Umbraco.Community.Merchello.Deploy --version 2.*
dotnet add package Umbraco.Community.Merchello.Testing --version 2.*
```

Wire Merchello in `Program.cs`:

```csharp
using Merchello;

builder.CreateUmbracoBuilder()
    .AddBackOffice()
    .AddWebsite()
    .AddComposers()
    .AddMerchello()
    .Build();
```

Add only infrastructure flags to `appsettings.json` (`InstallSeedData: true` for local sample data; `false` in production):

```json
{
  "Merchello": {
    "InstallSeedData": true
  }
}
```

On first run, **Administrators** receive Merchello section access automatically; configure other roles and granular permissions under **Users → User Groups**. Open **Merchello** to complete the **Setup Wizard** (optionally installing sample seed data) and manage merchant settings under **Merchello → Store Settings**.

## What's Included

### Checkout, Drop-In Widgets & Headless Storefront

- **Integrated zero-CDN checkout:** Light-DOM Lit + TypeScript SPA supporting `$0` free orders, split-tender Gift Cards, mixed Subscriptions + one-off carts, payment fees, express wallets, discounts, localization, and Razor slot customization.
- **Drop-in Web Components:** `<merchello-mini-cart>` (`/App_Plugins/Merchello/js/storefront/mini-cart.js`) and `<merchello-account-portal>` (`/App_Plugins/Merchello/js/storefront/account-portal.js` + `/api/merchello/account/*`) for self-service orders, reorder, subscriptions, addresses, downloads, and gift cards.
- **Headless & Search:** `merchello-storefront` OpenAPI spec across **13** public controllers, `/api/merchello/storefront/catalog/*` backed by **2** built-in `ISearchProvider`s (**Lucene BM25** & **Database**), Umbraco Content Delivery API pickers, cross-origin cookies (`Merchello:Cookies`), and `X-Merchello-Store` / `Accept-Language` headers.
- **Growth & Routing:** Post-purchase one-click upsells, abandoned checkout recovery sequences, address lookup (GetAddress.io), and localized root-level product URLs (`hreflang`, zero CMS node bloat).

### Global & Multi-Store Commerce

- **Multi-Store:** Unlimited regional brands/B2B portals in one Umbraco install with Store Switcher, domain/root bindings, Global vs. Store Override providers, store-scoped webhooks, and per-store RBAC.
- **Markets & Fixed Price Lists:** Exact per-currency manual pricing (`£19.99` / `$24.99` / `€22.99`) with zero reverse-FX rounding drift, Member Group / Segment B2B tiers, psychological rounding (`Dot99`/`Dot95`), and live FX rates (Frankfurter built-in) with checkout rate locking.
- **Multi-Language (i18n):** Catalog, URL, shipping, checkout, and email translations synced with Umbraco Languages plus community backoffice locales (`da`, `de`, `nl`, `fr`, `es`).

### Payments, Shipping, Tax & Fulfilment

- **17 Payment Providers:** Global/Wallets (**Stripe**, **PayPal**, **Braintree**, **WorldPay**, **Amazon Pay**, **Revolut**, **Shop Pay**), European Regional (**Mollie**, **Quickpay**, **Buckaroo**, **Nets Easy / Nexi**, **Opayo / Elavon**, **Kustom**, **Standalone Klarna**), and Built-In Tender/B2B (**Gift Card**, **Zero-Value `$0`**, **Manual / Purchase Order**) — plus multi-gateway **Subscriptions** (Stripe, PayPal, Braintree), vaulting, payment links, manual capture/void, payment fees, and role-capped refunds.
- **6 Shipping Providers:** **Flat Rate** (cost, weight/price/quantity tiers, postcode rules) plus live carrier quotes from **UPS**, **FedEx**, **DHL Express**, **EasyPost**, and **Shipmondo**, with multi-warehouse inventory, immutable movement audit ledger, and pluggable order grouping.
- **4 Tax Providers:** **Manual** (tax groups + country/state overrides), **Avalara AvaTax**, **Stripe Tax**, and **TaxJar** — with Gross (tax-inclusive) VAT back-out, B2B `TaxExempt` VAT stripping, Origin vs. Destination tax, and proportional shipping tax.
- **2 Fulfilment Providers:** **ShipBob** (3PL submission, webhooks, inventory/product sync) and **Supplier Direct** (SFTP/FTP/email CSV).

### Catalog, Orders, Customers & Operations

- **Catalog & Orders:** Variants, add-ons, **Product Bundles** (`PrePacked` & `ExplodeComponents`), Publishing Lifecycle (`Draft`/`Active`/`Archived` + scheduling), Digital Products (HMAC downloads), **Draft Orders & B2B Quotes**, Custom Order Sub-Statuses, Print/Export PDFs & CSV/XML, Product Feeds (Google Shopping & OpenAI ChatGPT Shopping with 18 resolvers), and Unified DataSync (CSV/Shopify import & export).
- **Discounts & Customers:** Composable `ALL`/`ANY`/`FUNNEL` discount engine (percentage, fixed, BXGY, free shipping, bulk coupon pools, volume tiers, `IPriceAdjusterPipeline`), manual/automated segments, atomic customer merge, GDPR Art. 15/20 DSAR export, and Art. 17 zero-PII erasure across customer tables.
- **Security, Governance & Observability:** Simple & Advanced Store Modes, **18** granular Umbraco User Group RBAC verbs (`Merchello.*`) + store-currency Refund Caps, **56** HMAC-signed webhook topics with SSRF protection, MJML emails, **6** health checks, Data Protection secret encryption, clustering scheduling-node guards, rate limiting, and reporting/CSV export.

### AI, Automation & Agentic Commerce

- **Built-In MCP Server (`/merchello/mcp`):** Off by default; OAuth 2.1 + PKCE (`S256`) + DCR (RFC 7591) & Scoped API Keys, exposing **63** tools, **7** `merchello://store/*` resources, and **8** guided prompts with 10-layer human-approved staging guardrails and zero-secret provider handoff.
- **UCP (`v2026-08-25`):** [Universal Commerce Protocol](https://ucp.dev/) adapter with discovery manifest, catalog, carts, idempotent checkout, AP2 mandates, RFC 9421 signing, and ES256 signed order webhooks.
- **Umbraco.AI (`Umbraco.Community.Merchello.AI`):** 6 entity adapters, **25** permission-gated Copilot tools across **7** scopes (22 read + 3 guarded staging), and `MerchelloKnowledgeSet`.
- **Umbraco Automate (`Umbraco.Community.Merchello.Automate`):** **36** store-aware triggers, **30** actions, 5 backoffice pickers, RBAC/refund-cap enforcement, opt-in financial mutations, and loop protection.

### Pluggable Architecture & DevOps

Auto-discovered via `ExtensionManager` across **17** plugin interfaces: `IPaymentProvider`, `IShippingProvider`, `ITaxProvider`, `IFulfilmentProvider`, `IExchangeRateProvider`, `IAddressLookupProvider`, `IOrderGroupingStrategy`, `IEmailAttachment`, `IProductFeedValueResolver`, `IHealthCheck`, `IMerchelloAction`, `ICommerceProtocolAdapter`, `IImportSourceAdapter`, `IDiscountRuleProvider`, `IPriceAdjuster`, `IAmountAdjuster`, and `ISearchProvider` — plus 4 formal Backoffice UI Extension Manifests and zero-PII Config Sync (`uSync` & `Deploy`).

### Roadmap

Database schema is reserved for these remaining upcoming features:

- **Returns / RMA:** return requests and returns management
- **Domain-wide Audit Trail UI:** cross-entity administrative activity logging and timeline tracking

## Contributing & License

See [CONTRIBUTING.md](CONTRIBUTING.md) for local build/test instructions and [LICENSE](../LICENSE) (MIT).
