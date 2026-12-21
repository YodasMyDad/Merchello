---
title: Solution & Repository Layout
description: Contributor and architect map of the 15 Merchello solution projects (11 NuGet packages) across v17/main (2.x, .NET 10), v18/main (3.x, .NET 10), and v19/main (4.x, .NET 11), 49 Merchello.Core feature folders, 42 parity EF Core migrations, and Merchello web/client build outputs.
---

# Solution & Repository Layout

<p class="merch-lead">
  Reference map of the Merchello source repository for contributors, plugin authors, and enterprise architects inspecting the codebase. For a high-level conceptual introduction, see <a href="../../getting-started/project-structure/">How Merchello Works</a>.
</p>

## Solution Projects (`src/`, 15 Projects · 11 NuGet Packages)

| Project | Role |
| --- | --- |
| [Merchello.Core](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Core) | Domain models, `MerchelloDbContext` (**99** `DbSet<T>`s / **101** database tables), services, **58** singleton domain entity factories (**60** singleton factories incl. 2 helpers), providers, notifications, and hosted jobs. Zero web/UI coupling. |
| [Merchello.Core.Sqlite](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Core.Sqlite) & [Merchello.Core.SqlServer](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Core.SqlServer) | Dual-provider EF Core migrations (**42 parity migrations** each) and auto-composers. |
| [Merchello](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello) | Web RCL: `Startup.AddMerchello()`, modular DI extensions, controllers, virtual routing, Razor checkout/email/widget views, SignalR hubs, Backoffice + Checkout + Storefront Widgets UI. |
| [Merchello.AI](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.AI) | Optional `Umbraco.Community.Merchello.AI`: **8** entity adapters, **28** RBAC Copilot tools, **7** scopes, `MerchelloKnowledgeSet`, 28-language localization. |
| [Merchello.Automate](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Automate) | Optional `Umbraco.Community.Merchello.Automate`: **45** store-aware triggers, **32** actions, notification bridge, RBAC authorizer. |
| [Merchello.Search](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Search) | Optional `Umbraco.Community.Merchello.Search` (11th NuGet package): Umbraco Examine/Search index provider (`UmbracoSearchProvider`), product index document builder, and incremental change strategy. |
| [Merchello.uSync](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.uSync) / [Merchello.Deploy](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Deploy) / [Merchello.Testing](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Testing) | Optional agency DevOps & testing packages: zero-PII uSync config sync, Umbraco Deploy UDI connector, fluent test builders + SQLite `InMemoryMerchelloTestHost`. |
| [Merchello.Site](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Site) & `StarterSite.Template` | Reference storefront and `dotnet new` Starter Site package (`prepare-starter-template.ps1`). |
| `Merchello.ActionExamples`, `Merchello.ArchitectureAnalyzers`, `Merchello.Tests` | **15** reference actions, **47** Roslyn architecture analyzers (`MERCH001`–`MERCH047`), xUnit/Moq/Shouldly test suite. |

## `Merchello.Core/` Feature Folders (49)

```text
Merchello.Core/
  Accounting/       Invoices, orders, line items, custom order statuses, document templates, reminders, statements
  Actions/          IMerchelloAction abstractions & ActionResolver
  AddressLookup/    Address autocomplete providers (getAddress.io, Google Places)
  ApiKeys/          Scoped M2M Admin API keys (mk_live_*), salted HMAC hashing, IP CIDR allowlists
  Auditing/         Compliance Audit Trail (AuditTrailEntry, 55 domain notifications, CSV/JSON/PDF export, retention cleanup)
  Authorization/    20 Merchello.* permissions, refund caps, RBAC policies
  BackInStock/      Back-in-Stock Waitlist subscriptions, FIFO restock alerts, RFC 8058 unsubscribe
  Caching/          ICacheService, MerchelloCacheRefresher, StoreCacheKeyHelper
  Checkout/         Basket, checkout session, price freezer, order grouping, Click & Collect, abandoned cart, custom uploads
  ConfigSync/       Zero-PII/zero-secret store config export/diff/import
  Customers/        Customers, saved addresses, segments, merge, activation, marketing consent, GDPR DSAR & erasure
  Data/             MerchelloDbContext (99 DbSets / 101 tables), ResilientMerchelloDbContextFactory, migration abstractions, DbSeeder
  DataSync/         Universal multi-entity DataSync sessions, runs, adapters, presets
  Developer/        Notification discovery diagnostics
  DigitalProducts/  HMAC download tokens, delivery links
  Discounts/        Composable discount engine (ALL/ANY/FUNNEL), coupon pools, BXGY, payment fee waivers, discount links
  DraftOrders/      B2B draft orders, quotes, Quote PDFs, timed holds, payment links
  Email/            Email config, token resolver, MJML compiler, attachments
  ExchangeRates/    Currency conversion providers (Frankfurter)
  Fulfilment/       3PL submission, status sync, ShipBob, Supplier Direct
  GiftCards/        Gift card issuance, PIN hashing, split-tender, 1-click store credit, reload, expiry
  HealthChecks/     6 built-in store diagnostics
  Locality/         Countries, subdivisions, owned Address model, ILocalityCatalog
  Localization/     7-table catalog/checkout/email localization + 28 embedded checkout bundles (RTL)
  Markets/          Regional markets & fixed per-currency price lists
  Mcp/              Built-in OAuth 2.1 + PKCE MCP server (2025-11-25, 91 tools), scoped API keys, guarded proposals
  Notifications/    Cancelable & post-event notification pipeline
  Payments/         Payment lifecycle, 17 built-in providers, method fees, vaulting, links, idempotency
  ProductFeeds/     Google Shopping XML + Promotions, OpenAI, Social feeds (Meta, TikTok, Pinterest), Google Auto Discount PV2
  ProductSync/      Legacy Shopify CSV import/export (superseded by DataSync)
  Products/         ProductRoots, variants, bundles, options, collections (manual & Smart), tags, filters, publishing/sale schedules, inventory ledger
  Protocols/        Universal Commerce Protocol (UCP v2026-08-25)
  Reporting/        Sales analytics, KPIs, tax liability, COGS/profit, cohorts, inventory valuation, CSV/XLSX exports
  Returns/          Returns, exchanges, item-level refunds (RMA), configurable return reasons & customer self-service
  Reviews/          Product reviews, moderation, photo uploads, invitations, 4 providers (Merchello, Trustpilot, Feefo, Reviews.io)
  Search/           Pluggable search providers (Database, Lucene BM25; plus optional Merchello.Search)
  Seo/              Virtual XML product sitemaps, product URL change history, explicit 301/302 redirect management
  Settings/         Backoffice-persisted store configuration (MerchelloStore)
  Shared/           CrudResult<T>, OperationResult<T>, MerchelloSettings, ExtensionManager, AtomicRateLimiter
  Shipping/         Flat-rate (weight/price/quantity tiers) & live-rate providers (6 total), quotes, shipments
  Storefront/       StorefrontContextService, Headless Catalog API service
  Stores/           Multi-store context, domain routing, store allow-lists
  Subscriptions/    Multi-gateway recurring subscriptions (Stripe, PayPal, Braintree), Subscribe & Save selling plans, $0 trials
  Suppliers/        Supplier entities & services
  Tax/              Tax groups/rates, gross pricing, ITaxOrchestrationService, 4 providers
  Upgrade/          v1.x -> v2.x Upgrade Assistant auditor & remediation
  Upsells/          Upsell rules, auto-add, analytics, post-purchase
  Warehouses/       Warehouses, Click & Collect pickup locations, service regions, stock, provider configs
  Webhooks/         OutboundDelivery, HMAC signing, circuit breaker, 73-topic registry
```

Feature folders include only needed subdirectories: `Dtos/`, `Extensions/`, `Factories/`, `Mapping/` (custom, no AutoMapper), `Models/`, `Services/{Interfaces,Parameters}/`. Merchello ships across three active release branches (`v17/main` `2.x` on `.NET 10`, `v18/main` `3.x` on `.NET 10`, and `v19/main` `4.x` on `.NET 11`) with 100% feature and EF Core migration parity (see [Planned Features](../planned/planned-features.md) for optional post-parity roadmap items).

## `Merchello/` (Web RCL) Layout

- **`App_Plugins/Merchello/Views/`:** Built-in Checkout (`SinglePage`, `Confirmation`, `PostPurchase`, `Return`, `Cancel`, `ResetPassword`, `RecoveryStatus`, `RecoveryUnsubscribe`, `OrderLookup`, `OrderStatus`, `Terms`, `Privacy`), Email, and RCL Widget Razor views.
- **`Widgets/`:** **17** RCL ViewComponents (`MerchelloStorefrontHead`, `MerchelloPrice`, `MerchelloProductCard`, `MerchelloProductGrid`, `MerchelloReviewSchema`, plus 12 pre-wired Web Component wrappers) and **8** Razor TagHelpers (`<merchello-storefront-head />`, `<merchello-price />`, `<merchello-product-card />`, `<merchello-products />`, `<merchello-star-rating />`, `<merchello-product-reviews />`, `<merchello-reviews-carousel />`, `<merchello-review-schema />`).
- **`Client/src/`:**
  - Backoffice UI (`bundle.manifests.ts`, `ai/`, `automate/`, 28-language localization bundles)
  - Light-DOM Lit `checkout/` (4 elements) + **11** IIFE payment adapters
  - `storefront-widgets/` (**14** unhashed ES module JS bundles: `widgets.js` + **13** individual widgets; `widgets.css` copied from `Client/public/css/widgets.css`)
  - `public/` static scripts & stylesheets (`css/widgets.css`, `js/checkout/{analytics,confirmation,post-purchase}.js`, `img/*`)
  - Compiled into `wwwroot/App_Plugins/Merchello/` (see [Asset Pipeline](./checkout-asset-pipeline.md)).
- **Server Infrastructure:** `Authentication/`, `Authorization/`, `Composers/`, `Controllers/` (backoffice `/umbraco/api/v1`, **15** storefront OpenAPI controllers, public HTML/feed/sitemap controllers, webhooks, UCP, MCP), `DataSync/`, `DependencyInjection/MerchelloBuilderExtensions.{Configuration,Host,HttpClients,Services,BackgroundJobs,Notifications,Mcp}.cs`, `Email/`, `Extensions/`, `Factories/`, `Filters/`, `Middleware/`, `Models/`, `Presence/`, `Routing/`, `Services/`, `Styles/`, `Tax/`, `Upgrade/`, `Startup.cs`.

## Related Guides

- [How Merchello Works](../getting-started/project-structure.md) · [Entity Relationships](./entity-relationships.md) · [Factories](./factories.md) · [Asset Pipeline](./checkout-asset-pipeline.md)
