---
title: Solution & Repository Layout
description: Contributor and architect map of the Merchello solution projects across v17/main (2.x, .NET 10), v18/main (3.x, .NET 10), and v19/main (4.x, .NET 11), 46 Merchello.Core feature folders, 23 parity EF Core migrations, and Merchello web/client build outputs.
---

# Solution &amp; Repository Layout

<p class="merch-lead">
  Reference map of the Merchello source repository for contributors, plugin authors, and enterprise architects inspecting the codebase. For a high-level conceptual introduction, see <a href="../../getting-started/project-structure/">How Merchello Works</a>.
</p>

## Solution Projects (`src/`)

| Project | Role |
| --- | --- |
| [Merchello.Core](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Core) | Domain models, `MerchelloDbContext` (**86** `DbSet<T>`s), services, **50** singleton domain factories, providers, notifications, and hosted jobs. Zero web/UI coupling. |
| [Merchello.Core.Sqlite](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Core.Sqlite) &amp; [Merchello.Core.SqlServer](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Core.SqlServer) | Dual-provider EF Core migrations (**23 parity migrations** each) and auto-composers. |
| [Merchello](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello) | Web RCL: `Startup.AddMerchello()`, modular DI extensions, controllers, virtual routing, Razor checkout/email/widget views, SignalR hubs, Backoffice + Checkout + Storefront Widgets UI. |
| [Merchello.AI](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.AI) | Optional `Umbraco.Community.Merchello.AI`: 6 entity adapters, 25 RBAC Copilot tools, 7 scopes, `MerchelloKnowledgeSet`, 28-language localization. |
| [Merchello.Automate](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Automate) | Optional `Umbraco.Community.Merchello.Automate`: 36 store-aware triggers, 30 actions, notification bridge, RBAC authorizer. |
| [Merchello.uSync](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.uSync) / [Merchello.Deploy](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Deploy) / [Merchello.Testing](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Testing) | Optional agency DevOps &amp; testing packages: zero-PII uSync config sync, Umbraco Deploy UDI connector, fluent test builders + SQLite `InMemoryMerchelloTestHost`. |
| [Merchello.Site](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Site) &amp; `StarterSite.Template` | Reference storefront and `dotnet new` Starter Site package (`prepare-starter-template.ps1`). |
| `Merchello.ActionExamples`, `Merchello.ArchitectureAnalyzers`, `Merchello.Tests` | 15 reference actions, 29 Roslyn architecture analyzers, xUnit/Moq/Shouldly test suite. |

## `Merchello.Core/` Feature Folders

```text
Merchello.Core/
  Accounting/       Invoices, orders, line items, custom order statuses, document templates, reminders, statements
  Actions/          IMerchelloAction abstractions & ActionResolver
  AddressLookup/    Address autocomplete providers (getAddress.io)
  Auditing/         AuditTrailEntry (active for MCP/Privacy/Merge; full domain UI in 4.x+)
  Authorization/    18 Merchello.* permissions, refund caps, RBAC policies
  Caching/          ICacheService, MerchelloCacheRefresher, StoreCacheKeyHelper
  Checkout/         Basket, checkout session, price freezer, order grouping, abandoned cart, custom uploads
  ConfigSync/       Zero-PII/zero-secret store config export/diff/import
  Customers/        Customers, saved addresses, segments, merge, GDPR DSAR & erasure
  Data/             MerchelloDbContext (86 DbSets), migration abstractions, DbSeeder
  DataSync/         Universal multi-entity DataSync sessions, runs, adapters, presets
  Developer/        Notification discovery diagnostics
  DigitalProducts/  HMAC download tokens, delivery links
  Discounts/        Composable discount engine (ALL/ANY/FUNNEL), coupon pools, BXGY, payment fee waivers
  DraftOrders/      B2B draft orders, quotes, Quote PDFs, timed holds, payment links
  Email/            Email config, token resolver, MJML compiler, attachments
  ExchangeRates/    Currency conversion providers (Frankfurter)
  Fulfilment/       3PL submission, status sync, ShipBob, Supplier Direct
  GiftCards/        Gift card issuance, PIN hashing, split-tender, reload, expiry
  HealthChecks/     6 built-in store diagnostics
  Locality/         Countries, subdivisions, owned Address model, ILocalityCatalog
  Localization/     7-table catalog/checkout/email localization + 28 embedded checkout bundles (RTL)
  Markets/          Regional markets & fixed per-currency price lists
  Mcp/              Built-in OAuth 2.1 + PKCE MCP server (2025-11-25, 91 tools), scoped API keys, guarded proposals
  Notifications/    Cancelable & post-event notification pipeline
  Payments/         Payment lifecycle, 17 built-in providers, method fees, vaulting, links, idempotency
  ProductFeeds/     Google Shopping XML & OpenAI feeds, Google Auto Discount PV2
  ProductSync/      Legacy Shopify CSV import/export (superseded by DataSync)
  Products/         ProductRoots, variants, bundles, options, collections, filters, publishing schedule, inventory ledger
  Protocols/        Universal Commerce Protocol (UCP v2026-08-25)
  Reporting/        Sales analytics, KPIs, best sellers
  Returns/          Scaffolded RMA schema (post-parity 4.x+ workflow)
  Search/           Pluggable search providers (Database, Lucene BM25)
  Settings/         Backoffice-persisted store configuration (MerchelloStore)
  Shared/           CrudResult<T>, MerchelloSettings, ExtensionManager, AtomicRateLimiter
  Shipping/         Flat-rate (weight/price/quantity tiers) & live-rate providers (6 total), quotes, shipments
  Storefront/       StorefrontContextService, Headless Catalog API service
  Stores/           Multi-store context, domain routing, store allow-lists
  Subscriptions/    Multi-gateway recurring subscriptions (Stripe, PayPal, Braintree)
  Suppliers/        Supplier entities & services
  Tax/              Tax groups/rates, gross pricing, ITaxOrchestrationService, 4 providers
  Upgrade/          v1.x -> v2.x Upgrade Assistant auditor & remediation
  Upsells/          Upsell rules, auto-add, analytics, post-purchase
  Warehouses/       Warehouses, service regions, stock, provider configs
  Webhooks/         OutboundDelivery, HMAC signing, 56-topic registry
```

Feature folders include only needed subdirectories: `Dtos/`, `Extensions/`, `Factories/`, `Mapping/` (custom, no AutoMapper), `Models/`, `Services/{Interfaces,Parameters}/`. Merchello ships across three active release branches (`v17/main` `2.x` on `.NET 10`, `v18/main` `3.x` on `.NET 10`, and `v19/main` `4.x` on `.NET 11`) with identical EF Core migrations; only `Returns/` and domain-wide `Auditing/` UI remain unbuilt post-parity `4.x+` roadmap items ([Planned Features](../planned/planned-features.md)).

## `Merchello/` (Web RCL) Layout

- **`App_Plugins/Merchello/Views/`:** Built-in Checkout (`SinglePage`, `Confirmation`, `PostPurchase`, `Return`, `Cancel`, `ResetPassword`, `RecoveryStatus`, `RecoveryUnsubscribe`, `Terms`, `Privacy`), Email, and RCL Widget Razor views.
- **`Widgets/`:** 12 RCL ViewComponents (`MerchelloStorefrontHead`, `MerchelloPrice`, `MerchelloProductCard`, `MerchelloProductGrid`, plus 8 pre-wired Web Component wrappers) and 4 Razor TagHelpers (`<merchello-storefront-head />`, `<merchello-price />`, `<merchello-product-card />`, `<merchello-products />`).
- **`Client/src/`:**
  - Backoffice UI (`bundle.manifests.ts`, `ai/`, `automate/`, 28-language localization bundles)
  - Light-DOM Lit `checkout/` + **11** IIFE payment adapters
  - `storefront-widgets/` (**10** unhashed ES module bundles: `widgets.js` + 9 individual widgets + `/App_Plugins/Merchello/css/widgets.css`)
  - `public/` static scripts (`analytics.js`, `confirmation.js`, `post-purchase.js`, `img/*`)
  - Compiled into `wwwroot/App_Plugins/Merchello/` (see [Asset Pipeline](./checkout-asset-pipeline.md)).
- **Server Infrastructure:** `Authorization/`, `Composers/`, `Controllers/` (backoffice `/umbraco/api/v1`, 13 storefront OpenAPI controllers, webhooks, UCP, MCP), `DependencyInjection/MerchelloBuilderExtensions.{Configuration,Host,HttpClients,Services,BackgroundJobs,Notifications,Mcp}.cs`, `Email/`, `Extensions/`, `Factories/`, `Filters/`, `Middleware/`, `Models/`, `Presence/`, `Routing/`, `Services/`, `Startup.cs`.

## Related Guides

- [How Merchello Works](../getting-started/project-structure.md) &middot; [Entity Relationships](./entity-relationships.md) &middot; [Factories](./factories.md) &middot; [Asset Pipeline](./checkout-asset-pipeline.md)
