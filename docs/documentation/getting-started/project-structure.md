---
description: Understand how Merchello fits into an Umbraco 17 LTS / 18 site, what lives in Umbraco vs Merchello, all 17 pluggable extension points, 50 factories, and the solution architecture.
---

# How Merchello Works & Project Structure

<p class="merch-lead">
  Merchello runs natively inside Umbraco—sharing the same ASP.NET Core host and SQLite or SQL Server database—while cleanly separating editorial CMS content from commerce domain tables.
</p>

## How Merchello Fits Into Your Umbraco Site

Umbraco owns your **editorial experience** (pages, navigation, Media Library, and Member accounts). Merchello owns your **commerce domain** (catalog, multi-store, markets, inventory, baskets, checkout, orders, payments, shipping, tax, and fulfilment).

```mermaid
flowchart TB
    Host["Your Umbraco Website Host (.NET 10)"]
    Host --> CMS
    Host --> Merch

    CMS["<b>What Lives in Umbraco</b><br/>• Editorial &amp; landing pages (/)<br/>• Category pages (Collection Picker)<br/>• Media Library (product images)<br/>• Members (customer accounts)<br/>• Backoffice shell &amp; user groups"]

    Merch["<b>What Lives in Merchello</b><br/>• Products, variants, bundles &amp; stock<br/>• Collections, filters, markets &amp; translations<br/>• Virtual product pages (/{slug})<br/>• Cookie-backed baskets &amp; headless REST APIs<br/>• Built-in /checkout/* (Light-DOM Lit)<br/>• Invoices, orders, payments, shipping &amp; tax"]

    CMS <-->|"Collection Picker · Media GUIDs · Members"| Merch

    CMS --> DB[("<b>Shared Umbraco Database</b><br/>SQLite or SQL Server<br/>Umbraco tables + 86 merchello* EF Core tables")]
    Merch --> DB
```

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">https://your-store.com/clothing</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Umbraco Storefront Category Page](../assets/screenshots/storefront-category.png){ loading=lazy }

<figcaption><strong>Umbraco Storefront Layer:</strong> Your Razor templates, CSS, and editorial Category nodes query Merchello collections, filters, and prices.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/products</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Backoffice Products Workspace](../assets/screenshots/backoffice-products-list.png){ loading=lazy }

<figcaption><strong>Merchello Backoffice Layer:</strong> Normalized EF Core product roots, variants, stock, orders, and providers live natively inside Umbraco.</figcaption>
</figure>
</div>

- **No content-node bloat:** Products live in normalized EF Core tables (`merchelloProductRoots`, `merchelloProducts`, etc.) rendered via `ProductContentFinder` without creating thousands of Umbraco nodes, while still supporting Umbraco Element Type properties and Media Library images.
- **Full frontend flexibility:** Render Razor templates with Umbraco, drop in standalone web components (`account-portal.js`, `mini-cart.js`), or run fully headless with Next.js/Nuxt/React/Vue via `/api/merchello/*` (`EnableCheckout: false`, `EnableProductRendering: false`; see [Headless & SPA Guide](./headless-spa-guide.md)).

See [Entity Relationships](../advanced/entity-relationships.md) for all 86 tables and [Backoffice UI Overview](../backoffice/backoffice-overview.md) for workspaces and property editors.

## Architecture Principles

### Layering & Dependency Direction

Dependencies flow strictly inward: `Your Site → Merchello (Web RCL) → Merchello.Core` (enforced by 29 Roslyn analyzers in `Merchello.ArchitectureAnalyzers`). Core defines interfaces for any web-layer need and `Merchello` supplies implementations via DI.

<div class="grid cards" markdown="1">

-   :material-api:{ .lg .middle .merch-icon } **Controllers**

    ---

    HTTP orchestration only: no business logic, no `MerchelloDbContext`, canonical DTO contracts.

-   :material-cog-outline:{ .lg .middle .merch-icon } **Services**

    ---

    Business logic and `EFCoreScope` data access with RORO parameter objects (`ProductQueryParameters`). Queries return entities/DTOs; fallible mutations return [`CrudResult<T>`](../advanced/crud-result-pattern.md).

-   :material-factory:{ .lg .middle .merch-icon } **Factories**

    ---

    All domain entity construction flows through **50 singleton domain factories**, never `new Entity {}` directly ([Factories](../advanced/factories.md)).

</div>

```csharp
var products = await productService.QueryProducts(new ProductQueryParameters
{
    CollectionIds = [collectionId], MinPrice = 10m, OrderBy = ProductOrderBy.PriceAsc,
    CurrentPage = 1, AmountPerPage = 12
});

var result = await productService.CreateProductRoot(createDto, cancellationToken);
if (!result.Success) { /* inspect result.Messages */ }
```

### 17 Pluggable Extension Points

`ExtensionManager` auto-discovers **17 plugin interfaces** across loaded assemblies via `Startup.DiscoverProviderAssemblies()` (pass unloaded external assemblies via `AddMerchello(pluginAssemblies)`):

| Interface | Built-in Implementations |
| --- | --- |
| `IPaymentProvider` | **17:** 14 gateways (Stripe, PayPal, Braintree, WorldPay, Amazon Pay, Mollie, Quickpay, Revolut, Shop Pay, Buckaroo, Nets Easy, Opayo, Kustom, Klarna) + 3 built-in (Manual, Gift Card, Zero) |
| `IShippingProvider` | **6:** Flat Rate, FedEx, UPS, DHL Express, EasyPost, Shipmondo |
| `ITaxProvider` | **4:** Manual, Avalara AvaTax, Stripe Tax, TaxJar |
| `IFulfilmentProvider` | **2:** ShipBob, Supplier Direct |
| `ISearchProvider` | **2:** Database, Lucene (BM25) |
| `IExchangeRateProvider` | **1:** Frankfurter (ECB) |
| `IAddressLookupProvider` | **1:** getAddress.io |
| `IOrderGroupingStrategy` | `DefaultOrderGroupingStrategy` (warehouse-based; custom strategies pluggable) |
| `ICommerceProtocolAdapter` | `UCPProtocolAdapter` (Universal Commerce Protocol `v2026-08-25`) |
| `IProductFeedValueResolver` | **18** built-in Google Shopping & OpenAI feed resolvers |
| `IDiscountRuleProvider` | **5** built-in composable discount rule providers (`ALL`/`ANY`/`FUNNEL`) |
| `IPriceAdjuster` / `IAmountAdjuster` | Pluggable line-item & order-level adjusters (`IPriceAdjusterPipeline`) |
| `IImportSourceAdapter` | **4** built-in DataSync source adapters (Generic CSV, Shopify CSV, Merchello Extended CSV, Shopify Admin API) |
| `IEmailAttachment` | **3** built-in (`invoice-saved-pdf`, `order-invoice-pdf`, `order-line-items-csv`) |
| `IHealthCheck` | **6** built-in store configuration & catalog diagnostics |
| `IMerchelloAction` | Custom backoffice contextual admin actions (`Merchello.ActionExamples`: 15 examples) |

Optional companion packages add **`Umbraco.Community.Merchello.AI`** (6 `IAIEntityAdapter`s, 25 RBAC Copilot tools across 7 scopes, `MerchelloKnowledgeSet`; see [Umbraco.AI Integration](../ai/umbraco-ai.md)) and **`Umbraco.Community.Merchello.Automate`** (36 store-aware triggers, 30 actions; see [Automation](../automation/index.md)).

## Where Your Code Goes

Never fork `Merchello.Core` or `Merchello`; keep all customizations in your web project or plugin library:

- **Storefront pages & controllers:** Umbraco Document Types + `RenderController` / `SurfaceController` injecting `IProductService`, `IStorefrontContextService`, `ICheckoutService`, or `IStorefrontCatalogService`.
- **Product templates:** `.cshtml` files under `~/Views/Products/` (default `Default.cshtml` or per-product `ViewAlias`).
- **Checkout customization:** Backoffice branding, `data-checkout-slot` snippets, or view overrides ([Customizing Checkout Views](../checkout/checkout-razor.md)).
- **Business extensions:** Implement any of the 17 plugin interfaces or register [Notification Handlers](../notifications/notification-system.md).

??? info "Source repository layout (for contributors)"

    #### Solution Projects (`src/`)

    | Project | Role |
    | --- | --- |
    | [Merchello.Core](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Core) | Domain models, `MerchelloDbContext` (86 tables), services, **50** singleton domain factories, providers, notifications, and hosted jobs. Zero web/UI coupling. |
    | [Merchello.Core.Sqlite](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Core.Sqlite) & [Merchello.Core.SqlServer](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Core.SqlServer) | Dual-provider EF Core migrations (20 parity migrations each) and auto-composers. |
    | [Merchello](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello) | Web RCL: `Startup.AddMerchello()`, modular DI extensions, controllers, virtual routing, Razor checkout/email views, SignalR hubs, backoffice + checkout + storefront widgets UI. |
    | [Merchello.AI](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.AI) | Optional `Umbraco.Community.Merchello.AI`: 6 entity adapters, 25 RBAC Copilot tools, `MerchelloKnowledgeSet`. |
    | [Merchello.Automate](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Automate) | Optional `Umbraco.Community.Merchello.Automate`: 36 triggers, 30 actions, notification bridge, RBAC authorizer. |
    | [Merchello.uSync](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.uSync) / [Merchello.Deploy](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Deploy) / [Merchello.Testing](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Testing) | Optional agency DevOps & testing packages: zero-PII uSync config sync, Umbraco Deploy UDI connector, fluent test builders + SQLite `InMemoryMerchelloTestHost`. |
    | [Merchello.Site](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Site) & `StarterSite.Template` | Reference storefront and `dotnet new` Starter Site package. |
    | `Merchello.ActionExamples`, `Merchello.ArchitectureAnalyzers`, `Merchello.Tests` | 15 reference actions, 29 Roslyn analyzers, xUnit/Moq/Shouldly test suite. |

    #### `Merchello.Core/` Feature Folders

    ```text
    Merchello.Core/
      Accounting/       Invoices, orders, line items, custom order statuses, document templates, reminders, statements
      Actions/          IMerchelloAction abstractions & ActionResolver
      AddressLookup/    Address autocomplete providers (getAddress.io)
      Auditing/         AuditTrailEntry (active for MCP/Privacy/Merge; full domain UI in 4.x)
      Authorization/    18 Merchello.* permissions, refund caps, RBAC policies
      Caching/          ICacheService, MerchelloCacheRefresher, StoreCacheKeyHelper
      Checkout/         Basket, checkout session, order grouping, abandoned cart, custom uploads
      ConfigSync/       Zero-PII/zero-secret store config export/diff/import
      Customers/        Customers, saved addresses, segments, merge, GDPR DSAR & erasure
      Data/             MerchelloDbContext (86 DbSets), migration abstractions, DbSeeder
      DataSync/         Universal multi-entity DataSync sessions, runs, adapters, presets
      Developer/        Notification discovery diagnostics
      DigitalProducts/  HMAC download tokens, delivery links
      Discounts/        Composable discount engine (ALL/ANY/FUNNEL), coupon pools, BXGY
      DraftOrders/      B2B draft orders, quotes, timed holds, payment links
      Email/            Email config, token resolver, MJML compiler, attachments
      ExchangeRates/    Currency conversion providers (Frankfurter)
      Fulfilment/       3PL submission, status sync, ShipBob, Supplier Direct
      GiftCards/        Gift card issuance, PIN hashing, split-tender, reload, expiry
      HealthChecks/     6 built-in store diagnostics
      Locality/         Countries, subdivisions, owned Address model, ILocalityCatalog
      Localization/     7-table catalog/checkout/email localization
      Markets/          Regional markets & fixed per-currency price lists
      Mcp/              Built-in OAuth 2.1 + PKCE MCP server, scoped API keys, guarded proposals
      Notifications/    Cancelable & post-event notification pipeline
      Payments/         Payment lifecycle, 17 built-in providers, vaulting, links, idempotency
      ProductFeeds/     Google Shopping XML & OpenAI feeds, Google Auto Discount PV2
      ProductSync/      Legacy Shopify CSV import/export
      Products/         ProductRoots, variants, bundles, options, collections, filters, inventory ledger
      Protocols/        Universal Commerce Protocol (UCP v2026-08-25)
      Reporting/        Sales analytics, KPIs, best sellers
      Returns/          Scaffolded 4.x RMA schema (unbuilt workflow)
      Search/           Pluggable search providers (Database, Lucene BM25)
      Settings/         Backoffice-persisted store configuration (MerchelloStore)
      Shared/           CrudResult<T>, MerchelloSettings, ExtensionManager, AtomicRateLimiter
      Shipping/         Flat-rate & live-rate providers (6 total), quotes, tiers, shipments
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

    Feature folders use only needed subdirectories: `Dtos/`, `Extensions/`, `Factories/`, `Mapping/` (custom, no AutoMapper), `Models/`, `Services/{Interfaces,Parameters}/`. Only `Returns/` (and domain-wide `Auditing/` UI) remain unbuilt `4.x` roadmap items ([Planned Features](../planned/planned-features.md)).

    #### `Merchello/` (Web Layer) Layout

    - `App_Plugins/Merchello/Views/`: built-in Checkout & Email Razor views.
    - `Client/src/`: backoffice UI (`bundle.manifests.ts`, `ai/`, `automate/`), Light-DOM Lit `checkout/` + 10 IIFE adapters, `storefront-widgets/` (`account-portal`, `mini-cart`), and `public/` static scripts → compiled to `wwwroot/App_Plugins/Merchello/`.
    - `Authorization/`, `Composers/`, `Controllers/` (backoffice `/umbraco/api/v1`, 13 storefront OpenAPI controllers, webhooks, UCP, MCP), `DependencyInjection/MerchelloBuilderExtensions.{Configuration,Host,HttpClients,Services,BackgroundJobs,Notifications,Mcp}.cs`, `Email/`, `Extensions/`, `Factories/`, `Filters/`, `Middleware/`, `Models/`, `Presence/`, `Routing/`, `Services/`, `Startup.cs`.

## Next Steps

<div class="grid cards" markdown="1">

-   :material-hammer-wrench:{ .lg .middle .merch-icon } **[Build Your Store](./build-your-store.md)**

    ---

    Step-by-step guide to building category, product, and basket pages.

-   :material-storefront-outline:{ .lg .middle .merch-icon } **[Starter Site Walkthrough](./starter-site-walkthrough.md)**

    ---

    Guided tour of controllers, Razor views, and routing in `Merchello.Site`.

-   :material-view-dashboard-outline:{ .lg .middle .merch-icon } **[Backoffice UI Overview](../backoffice/backoffice-overview.md)**

    ---

    Tour of backoffice workspaces, pickers, SignalR presence, and extensions.

-   :material-puzzle-outline:{ .lg .middle .merch-icon } **[Extension Manager](../extending/extension-manager.md)**

    ---

    Write and auto-register custom payment, shipping, tax, search, and fulfilment providers.

</div>
