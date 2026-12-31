---
description: Understand how Merchello fits into an Umbraco 17 LTS, 18, or 19 site, what lives in Umbraco vs Merchello, architecture boundaries, and all 18 pluggable extension points.
---

# How Merchello Works

<p class="merch-lead">
  Merchello runs natively inside Umbraco—sharing the same ASP.NET Core host and SQLite or SQL Server database—while cleanly separating editorial CMS content from relational commerce tables.
</p>

## Umbraco CMS vs. Merchello Commerce

Umbraco owns your **editorial experience** (pages, navigation, Media Library, and Member accounts). Merchello owns your **commerce domain** (stores, catalog, markets, inventory, baskets, checkout, orders, payments, shipping, tax, and fulfilment).

```mermaid
flowchart TB
    Host["Your Umbraco Website Host (.NET 10 / .NET 11)"]
    Host --> CMS
    Host --> Merch

    CMS["What Lives in Umbraco\n• Editorial & landing pages (/)\n• Category pages (Collection Picker)\n• Media Library (product images)\n• Members (customer accounts)\n• Backoffice shell & user groups"]

    Merch["What Lives in Merchello\n• Stores, Markets, Price Lists & Translations\n• Products, variants, bundles, subscriptions & stock\n• Virtual product pages (/{slug})\n• 30 Drop-In Widgets & Headless REST APIs\n• Built-in /checkout/* (Light-DOM Lit)\n• Orders, Returns/RMA, Draft Orders, Reviews, Payments, Shipping & Tax"]

    CMS <-->|"Collection Picker · Media GUIDs · Members"| Merch

    CMS --> DB[("Shared Umbraco Database\nSQLite or SQL Server\nUmbraco tables + 101 merchello* EF Core tables")]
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

<figcaption><strong>Umbraco Storefront Layer:</strong> Editorial Category pages, Razor templates, or headless SPAs consume Merchello collections, widgets, filters, and prices.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/products</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Backoffice Products Workspace](../assets/screenshots/backoffice-products-list.png){ loading=lazy }

<figcaption><strong>Merchello Backoffice Layer:</strong> Normalized EF Core products, variants, bundles, stock, orders, stores, and providers live natively inside Umbraco.</figcaption>
</figure>
</div>

- **No content-node bloat:** Products live in normalized EF Core tables (`merchelloProductRoots`, `merchelloProducts`, etc.) rendered via `ProductContentFinder` without creating thousands of Umbraco nodes—while still supporting Umbraco **Element Type** properties and **Media Library** images.
- **Full frontend flexibility:** Use the Starter Site template, drop in **13 Web Components + 17 overridable Razor Widgets (30 widgets)**, write bespoke Razor templates, or run fully headless with Next.js/Nuxt/Astro via `/api/merchello/*` ([Choose Your Storefront Approach](./ways-to-build.md)).

## Architecture Principles

### Clean Layering & Single Source of Truth

Dependencies flow strictly inward: `Your Site → Merchello (Web RCL) → Merchello.Core` (enforced by 48 Roslyn analyzers `MERCH001`–`MERCH048` in `Merchello.ArchitectureAnalyzers`).

<div class="grid cards" markdown="1">

-   :material-api:{ .lg .middle .merch-icon } **Controllers**

    ---

    HTTP orchestration only: no business logic, no `MerchelloDbContext`, canonical DTO contracts.

-   :material-cog-outline:{ .lg .middle .merch-icon } **Services**

    ---

    Business logic and `EFCoreScope` data access with RORO parameter objects (`ProductQueryParameters`). Queries return entities/DTOs; fallible mutations return [`CrudResult<T>`](../advanced/crud-result-pattern.md).

-   :material-factory:{ .lg .middle .merch-icon } **Factories**

    ---

    All domain entity construction flows through **60 singleton factories** (58 domain factories + 2 helper factories), never `new Entity {}` directly ([Factories](../advanced/factories.md)).

</div>

```csharp
var products = await productService.QueryProducts(new ProductQueryParameters
{
    CollectionIds = [collectionId],
    MinPrice = 10m,
    OrderBy = ProductOrderBy.PriceAsc,
    CurrentPage = 1,
    AmountPerPage = 12
});

var result = await productService.CreateProductRoot(createDto, cancellationToken);
if (!result.Success)
{
    // Inspect result.Messages for validation or business-rule errors
}
```

### 18 Pluggable Extension Points

`ExtensionManager` auto-discovers **18 plugin interfaces** across loaded assemblies via `Startup.DiscoverProviderAssemblies()` (pass unloaded external assemblies via `AddMerchello(pluginAssemblies)`):

| Interface | Built-in Implementations |
| --- | --- |
| `IPaymentProvider` | **18:** 15 gateways (Stripe, PayPal, Braintree, WorldPay, Amazon Pay, Mollie, Quickpay, Revolut, Shop Pay, Buckaroo, Nets Easy, Opayo, Kustom, Klarna, TrueLayer) + 3 built-in (Manual, Gift Card, Zero) |
| `IShippingProvider` | **6:** Flat Rate, FedEx, UPS, DHL Express, EasyPost, Shipmondo |
| `ITaxProvider` | **4:** Manual, Avalara AvaTax, Stripe Tax, TaxJar |
| `IFulfilmentProvider` | **2:** ShipBob, Supplier Direct |
| `ISearchProvider` | **2 built-in:** Database, Lucene (BM25) + optional `UmbracoSearchProvider` via `Umbraco.Community.Merchello.Search` |
| `IReviewProvider` | **4:** Merchello Native, Reviews.io, Trustpilot, Feefo ([Product Reviews](../products/product-reviews.md)) |
| `IExchangeRateProvider` | **1:** Frankfurter (ECB) |
| `IAddressLookupProvider` | **2:** getAddress.io, Google Places |
| `IOrderGroupingStrategy` | `DefaultOrderGroupingStrategy` (warehouse-based; custom strategies pluggable) |
| `ICommerceProtocolAdapter` | `UCPProtocolAdapter` (Universal Commerce Protocol `v2026-08-25`) |
| `IProductFeedValueResolver` | **18** built-in Google Shopping, OpenAI, Meta, TikTok & Pinterest feed resolvers |
| `IDiscountRuleProvider` | **5** built-in composable discount rule providers (`ALL`/`ANY`/`FUNNEL`) |
| `IPriceAdjuster` / `IAmountAdjuster` | Pluggable pre-tax & post-tax adjusters (`IPriceAdjusterPipeline`) |
| `IImportSourceAdapter` | **5** built-in DataSync source adapters (Generic CSV, Shopify CSV, Merchello Extended CSV, Shopify Admin API, Reviews CSV) |
| `IEmailAttachment` | **3** built-in (`invoice-saved-pdf`, `order-invoice-pdf`, `order-line-items-csv`) |
| `IHealthCheck` | **6** built-in store configuration & catalog diagnostics |
| `IMerchelloAction` | Custom backoffice contextual admin actions (`Merchello.ActionExamples`: 15 examples) |

Optional companion packages add **`Umbraco.Community.Merchello.AI`** (8 `IAIEntityAdapter`s, 28 RBAC Copilot tools across 7 scopes, 3 Context Resource Types, `MerchelloKnowledgeSet`; see [Umbraco.AI Integration](../ai/umbraco-ai.md)), **`Umbraco.Community.Merchello.Automate`** (45 store-aware triggers, 32 actions, 22 Backoffice pickers; see [Automation](../automation/index.md)), and **`Umbraco.Community.Merchello.Search`** (native `Umbraco.Cms.Search.Core` provider).

## Where Your Code Goes

Never fork `Merchello.Core` or `Merchello`; keep all customizations in your web project or plugin library:

- **Storefront pages & widgets:** Drop in `<merchello-*>` widgets, override RCL widget templates under `~/Views/Shared/Merchello/Widgets/`, or write Umbraco `RenderController`s injecting `IProductService`, `IStorefrontContextService`, and `ICheckoutService`.
- **Product templates:** `.cshtml` files under `~/Views/Products/` (default `Default.cshtml` or per-product `ViewAlias`).
- **Checkout customization:** Backoffice branding & Live Checkout Preview, `data-checkout-slot` snippets, or view overrides ([Customizing Checkout Views](../checkout/checkout-razor.md)).
- **Business extensions:** Implement any of the 18 plugin interfaces or register [Notification Handlers](../notifications/notification-system.md).

!!! info "Contributing to Merchello or inspecting the full repository tree?"
    See **[Solution & Repository Layout](../advanced/solution-layout.md)** for the full 15-project solution table, 49 `Merchello.Core/` feature folders, and `Merchello/` web layer map, or **[Entity Relationships](../advanced/entity-relationships.md)** for all 101 database tables (`99` `DbSet`s).

## Next Steps

<div class="grid cards" markdown="1">

-   :material-compass-outline:{ .lg .middle .merch-icon--emerald } **[Choose Your Storefront Approach](./ways-to-build.md)**

    ---

    Decide between Starter Site, Drop-In Widgets, Custom Razor, or Headless SPA.

-   :material-hammer-wrench:{ .lg .middle .merch-icon } **[Add a Store to an Existing Site](./build-your-store.md)**

    ---

    Step-by-step Widget-First and Custom Razor guides.

-   :material-view-dashboard-outline:{ .lg .middle .merch-icon } **[Backoffice UI Overview](../backoffice/backoffice-overview.md)**

    ---

    Tour of backoffice workspaces, pickers, SignalR presence, and UI extensions.

-   :material-puzzle-outline:{ .lg .middle .merch-icon } **[Extension Manager](../extending/extension-manager.md)**

    ---

    Write and auto-register custom payment, shipping, tax, search, and DataSync plugins.

</div>
