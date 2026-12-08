---
description: Understand how Merchello fits into an Umbraco 17 LTS / 18 site, what lives in Umbraco vs Merchello, the 12 pluggable extension points, and the solution architecture.
---

# How Merchello Works & Project Structure

<p class="merch-lead">
  Merchello is designed to feel like a native part of Umbraco rather than a separate bolted-on platform. Before you build your storefront or write custom providers, it helps to see which responsibilities stay in Umbraco and which ones Merchello handles for you.
</p>

## How Merchello Fits Into Your Umbraco Site

Umbraco owns your **editorial experience** (pages, navigation, marketing landing pages, media library, and customer login accounts). Merchello owns your **commerce domain** (catalog, inventory, pricing, baskets, checkout, orders, payments, shipping, and tax) inside the same ASP.NET Core app and the same SQLite or SQL Server database.

```mermaid
flowchart TB
    Host["Your Umbraco Website Host (.NET 10)"]
    Host --> CMS
    Host --> Merch

    CMS["<b>What Lives in Umbraco</b><br/>• Editorial &amp; landing pages (/)<br/>• Category pages (Collection Picker)<br/>• Media Library (product images)<br/>• Members (customer accounts)<br/>• Backoffice shell &amp; user groups"]

    Merch["<b>What Lives in Merchello</b><br/>• Products, variants, options &amp; stock<br/>• Collections, filters &amp; product types<br/>• Virtual product pages (/{slug})<br/>• Cookie-backed baskets &amp; REST APIs<br/>• Built-in /checkout/* (Light-DOM Lit)<br/>• Invoices, orders, payments, shipping &amp; tax"]

    CMS <-->|"Collection Picker · Media GUIDs · Members"| Merch

    CMS --> DB[("<b>Shared Umbraco Database</b><br/>SQLite or SQL Server<br/>Umbraco tables + merchello* EF Core tables")]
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

In practice, that split gives you two big advantages:

- **No content-node bloat for large catalogs:** Products live in Merchello's normalized EF Core tables (`merchelloProductRoots`, `merchelloProducts`, etc.) and render automatically through `ProductContentFinder` without creating thousands of Umbraco document nodes. You can still enrich products with Umbraco Element Type properties and Media Library images.
- **Full control over your storefront markup:** You render Home, Category, Product, and Basket pages with normal Umbraco Razor views, or run completely headless with a React/Vue/Next.js SPA calling `/api/merchello/*` (`EnableCheckout: false`, `EnableProductRendering: false`; see the [Headless & SPA Guide](./headless-spa-guide.md)), while Merchello handles the complex `/checkout/*` flow, payment SDKs, tax math, and order management out of the box.

For the full database schema and entity graph, see [Entity Relationships](../advanced/entity-relationships.md). For a tour of backoffice workspaces and Umbraco property editors, see [Backoffice UI Overview](../backoffice/backoffice-overview.md).

## Architecture Principles

### Layering & Dependency Direction

Dependencies flow strictly inward: `Your Site → Merchello (Web RCL) → Merchello.Core`. When `Merchello.Core` needs a web capability (such as Razor email rendering or Umbraco media URL resolution), Core defines an interface and the `Merchello` web assembly supplies the implementation via constructor injection.

<div class="grid cards" markdown="1">

-   :material-api:{ .lg .middle .merch-icon } **Controllers**

    ---

    HTTP orchestration only. No business logic, no direct `MerchelloDbContext` queries, and canonical DTO contracts.

-   :material-cog-outline:{ .lg .middle .merch-icon } **Services**

    ---

    Business logic and `EFCoreScope` data access using RORO parameter objects (`ProductQueryParameters`). Queries return entities/DTOs; fallible mutations return [`CrudResult<T>`](../advanced/crud-result-pattern.md).

-   :material-factory:{ .lg .middle .merch-icon } **Factories**

    ---

    All domain entity construction flows through **27 singleton domain factories** registered by `AddMerchello()`, never `new Entity {}` directly ([Factories](../advanced/factories.md)).

</div>

```csharp
// Query returns entities directly
var products = await productService.QueryProducts(new ProductQueryParameters
{
    CollectionIds = [collectionId],
    MinPrice = 10m,
    OrderBy = ProductOrderBy.PriceAsc,
    CurrentPage = 1,
    AmountPerPage = 12
});

// Mutation returns CrudResult<T>
var result = await productService.CreateProductRoot(createDto, cancellationToken);
if (!result.Success) { /* inspect result.Messages */ }
```

### 17 Pluggable Extension Points

`ExtensionManager` discovers **17 plugin interfaces** automatically across loaded assemblies via `Startup.DiscoverProviderAssemblies()` (pass external assemblies to `builder.AddMerchello(pluginAssemblies)` if they are not loaded at startup):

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
| `IProductFeedValueResolver` | Built-in Google Shopping & OpenAI Shopping feed resolvers |
| `IDiscountRuleProvider` | **5** built-in composable discount rule providers (`ALL`/`ANY`/`FUNNEL`) |
| `IPriceAdjuster` / `IAmountAdjuster` | Pluggable line-item & order-level adjusters (`IPriceAdjusterPipeline`) |
| `IImportSourceAdapter` | Pluggable DataSync & store migration adapters |
| `IEmailAttachment` | Custom dynamic email attachments |
| `IHealthCheck` | Built-in go-live configuration & catalog diagnostics |
| `IMerchelloAction` | Custom backoffice contextual admin actions |

In addition, installing the optional **`Umbraco.Community.Merchello.AI`** companion package auto-registers 6 backend `IAIEntityAdapter`s, 25 permission-gated Copilot tools (`AIToolBase`, 22 read + 3 guarded staging) across 7 scopes, and `MerchelloKnowledgeSet` via `MerchelloAIComposer` (see [Umbraco.AI Integration](../ai/umbraco-ai.md)), and **`Umbraco.Community.Merchello.Automate`** auto-registers 36 store-aware triggers and 30 actions (see [Automation](../automation/index.md)).

## Where Your Code Goes

You never need to fork or edit `Merchello.Core` or `Merchello` to customize a store. Keep all site code in your own web project or class library:

- **Storefront pages & controllers:** Create Umbraco Document Types and controllers inheriting `RenderController` / `SurfaceController`, injecting Merchello services (`IProductService`, `IStorefrontContextService`, `ICheckoutService`).
- **Product templates:** Drop `.cshtml` files under `~/Views/Products/` (default `Default.cshtml`, or assign a custom `ViewAlias` per product).
- **Checkout customization:** Configure branding in **Merchello > Settings**, inject Razor snippets via `data-checkout-slot` in `~/Views/Checkout/SinglePage.cshtml`, or override individual checkout views (see [Customizing Checkout Views](../checkout/checkout-razor.md)).
- **Business extensions:** Implement any of the 17 plugin interfaces or register [Notification Handlers](../extending/notification-handlers.md) in your site or plugin assembly.

??? info "Source repository layout (for contributors)"

    #### Solution Projects

    | Project | Role |
    | --- | --- |
    | [Merchello.Core](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Core) | Domain models, `MerchelloDbContext`, services, **27** domain factories, providers, notifications, and hosted jobs. Zero dependency on Umbraco's web/UI layer. |
    | [Merchello.Core.Sqlite](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Core.Sqlite) & [Merchello.Core.SqlServer](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Core.SqlServer) | Provider-specific EF Core migrations and composers (shipped transitively with `Umbraco.Community.Merchello`). |
    | [Merchello](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello) | Umbraco web host / RCL: `Startup.AddMerchello()`, modular DI extensions, controllers, virtual routing, checkout/email Razor views, SignalR presence hub, and Lit/Vite backoffice + checkout UI. |
    | [Merchello.AI](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.AI) | Optional companion package (`Umbraco.Community.Merchello.AI`) providing Umbraco.AI backend entity adapters, read-only Copilot tools, and `MerchelloKnowledgeSet`. |
    | [Merchello.Site](https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Site) | Reference storefront for Umbraco 17 LTS / 18 and source for `Umbraco.Community.Merchello.StarterSite`. |

    Supporting projects: `Merchello.ActionExamples` (sample `IMerchelloAction` plugin), `Merchello.ArchitectureAnalyzers` (Roslyn rules), and `Merchello.Tests` (xUnit/Moq/Shouldly test suite).

    #### `Merchello.Core/` Layout

    ```text
    Merchello.Core/
      Accounting/       Invoices, credit notes, reminders, statements
      Actions/          IMerchelloAction abstractions
      AddressLookup/    Address autocomplete providers
      Caching/          ICacheService, MerchelloCacheRefresher
      Checkout/         Basket, checkout session, order grouping, abandoned cart
      Customers/        Customers, segments, criteria evaluator
      Data/             MerchelloDbContext, migrations, DbSeeder
      Developer/        Notification discovery diagnostics
      DigitalProducts/  HMAC download tokens, delivery links
      Discounts/        Discount engine, BuyXGetY calculator
      Email/            Email config, token resolver, MJML compiler
      ExchangeRates/    Currency conversion providers (Frankfurter)
      Fulfilment/       3PL submission, status sync, ShipBob, Supplier Direct
      HealthChecks/     Built-in store diagnostics
      Locality/         Countries, subdivisions, Address model, ILocalityCatalog
      Notifications/    Cancelable & post-event notification pipeline
      Payments/         Payment lifecycle, 10 built-in providers, vaulting, idempotency
      ProductFeeds/     Google Shopping XML feeds, auto-discounts
      ProductSync/      Shopify-format CSV import/export
      Products/         ProductRoots, variants, options, collections, filters, inventory
      Protocols/        Universal Commerce Protocol (UCP) for AI agents
      Reporting/        Sales analytics, KPIs, best sellers
      Settings/         Backoffice-persisted store configuration (MerchelloStore)
      Shared/           CrudResult<T>, MerchelloSettings, ExtensionManager, rate limiter
      Shipping/         Flat-rate & live-rate providers (6 total), quotes, shipments
      Storefront/       StorefrontContextService, StorefrontDisplayContext
      Suppliers/        Supplier entities & services
      Tax/              Tax groups/rates, ITaxOrchestrationService, 4 built-in providers
      Upsells/          Upsell rules, engine, analytics, post-purchase
      Warehouses/       Warehouses, service regions, stock, provider configs
      Webhooks/         OutboundDelivery, HMAC signing, topic registry
    ```

    Feature folders are created only when needed and follow a consistent layout: `Dtos/` (`*Dto`), `Extensions/`, `Factories/`, `Mapping/` (custom, no AutoMapper), `Models/` (internal domain types), and `Services/{Interfaces,Parameters}/`. *(Scaffolded roadmap folders `Auditing/`, `GiftCards/`, `Returns/`, `Search/`, `Stores/`, and `Subscriptions/` also exist; see [Planned Features](../planned/planned-features.md).)*

    #### `Merchello/` (Web Layer) Layout

    ```text
    Merchello/
      App_Plugins/Merchello/Views/  Built-in Checkout & Email Razor views
      Authorization/                MerchelloAuthorizationPolicies & SectionAccessMerchello handler
      Client/
        src/                        TypeScript/Lit backoffice UI + ai/ entity adapter manifests
        src/checkout/               Self-hosted Light-DOM Lit checkout app + 10 IIFE payment adapters
        public/                     Static checkout helpers (analytics.js, confirmation.js, post-purchase.js)
      Composers/                    Umbraco composers
      Controllers/                  Backoffice (/umbraco/api/v1) & storefront/checkout/UCP APIs
      DependencyInjection/          MerchelloBuilderExtensions.*.cs (Configuration, Host, HttpClients,
                                    Services, BackgroundJobs, Notifications)
      Email/                        Razor email renderer & MJML helpers
      Extensions/                   View, media, and TipTap helpers
      Factories/                    MerchelloPublishedElementFactory, MerchelloViewModelFactory
      Filters/                      CheckoutExceptionFilter, Swagger security filters
      Middleware/                   MerchelloStartupFilter, UCP auth, Google auto-discount
      Models/                       MerchelloProductViewModel, MerchelloPublishedProduct, checkout models
      Presence/                     Real-time backoffice editing presence (SignalR)
      Routing/                      ProductContentFinder, CheckoutContentFinder
      Services/                     Web-layer services & DTO mappers
      Startup.cs                    Single idempotent AddMerchello(pluginAssemblies) entry point
      wwwroot/App_Plugins/Merchello Compiled backoffice bundle, checkout JS/CSS & adapters
    ```

    #### `Merchello.Site/` (Starter Store) Layout

    ```text
    Merchello.Site/
      Basket/           BasketController, Basket partial model
      Category/         CategoryController, Category & CategoryPageViewModel
      Home/             HomeController, Home partial model (BestSellers)
      Shared/           BaseController, 8 ViewComponents (ProductBox, ProductFilters, etc.)
      Views/            Website.cshtml, Home, Basket, Category, Products/{Default,Partials}, Emails/
      uSync/            Pre-exported content, document types, and data types
      Program.cs        Standard Umbraco host calling .AddMerchello()
      appsettings.json  Full configuration example
    ```

## Next Steps

<div class="grid cards" markdown="1">

-   :material-hammer-wrench:{ .lg .middle .merch-icon } **[Build Your Store](./build-your-store.md)**

    ---

    Step-by-step guide to building your first category, product, and basket pages.

-   :material-storefront-outline:{ .lg .middle .merch-icon } **[Starter Site Walkthrough](./starter-site-walkthrough.md)**

    ---

    Guided visual tour of the controllers, Razor views, and routing in `Merchello.Site`.

-   :material-view-dashboard-outline:{ .lg .middle .merch-icon } **[Backoffice UI Overview](../backoffice/backoffice-overview.md)**

    ---

    Tour of backoffice workspaces, Umbraco property pickers, SignalR presence, and extensions.

-   :material-puzzle-outline:{ .lg .middle .merch-icon } **[Extension Manager](../extending/extension-manager.md)**

    ---

    Write and auto-register custom payment, shipping, tax, and fulfilment providers.

</div>
