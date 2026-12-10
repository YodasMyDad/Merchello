---
description: Visual tour of the Merchello Starter Site (Merchello.Site) for Umbraco 17 LTS and Umbraco 18, with storefront screenshots, URL request map, controllers, views, ViewComponents, and extending patterns.
---

# Starter Site Walkthrough

<p class="merch-lead">
  <a href="https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Site">src/Merchello.Site</a> is a complete reference storefront for <strong>Umbraco 17 LTS (<code>2.x</code>) and Umbraco 18 (<code>3.x</code>)</strong> demonstrating homepage best sellers, faceted category filtering, virtual product pages, cookie-backed baskets, upsells, and Merchello's integrated single-page checkout.
</p>

## Visual Storefront Tour

Browse the shopper journey shipped out of the box with the Starter Site template and local seed data (click any screenshot to zoom):

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Starter Site Homepage](../assets/screenshots/storefront-home.png){ loading=lazy }

<figcaption><strong>1. Homepage (<code>Home.cshtml</code>):</strong> Editorial photographic hero, single-line category navigation, top utility country/currency switcher, Shop by Category cards with live counts, and deduplicated Best Sellers from <code>IReportingService</code>.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/clothing</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Starter Site Category Page](../assets/screenshots/storefront-category.png){ loading=lazy }

<figcaption><strong>2. Category Page (<code>Category.cshtml</code>):</strong> Interactive tax-aware price range slider, cross-group AND / within-group OR size &amp; color facets, search, active filter chips, sort dropdown, and bookmarkable pagination.</figcaption>
</figure>
</div>

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/classic-cotton-tee</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Starter Site Product Detail Page](../assets/screenshots/storefront-product-detail.png){ loading=lazy }

<figcaption><strong>3. Virtual Product Page (<code>Products/Default.cshtml</code>):</strong> Category breadcrumb, color-switching variant photography, color swatches &amp; size pills, SKU, tax-inclusive pricing, stock badge, and upsells.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/basket</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Starter Site Basket Page](../assets/screenshots/storefront-basket.png){ loading=lazy }

<figcaption><strong>4. Basket Page (<code>Basket.cshtml</code>):</strong> Quantity controls, automatic discounts, shipping destination picker, and inline upsell recommendations.</figcaption>
</figure>
</div>

??? video "Watch the Starter Site Setup Video on YouTube"
    [![Starter Site YouTube Video](https://img.youtube.com/vi/jRSXaJpZekE/0.jpg)](https://www.youtube.com/watch?v=jRSXaJpZekE)

## URL-to-File Request Map

```mermaid
flowchart LR
    Req["Incoming HTTP Request"] --> Home["/ (Home node)<br/>HomeController → Home.cshtml"]
    Req --> Cat["/clothing (Category node)<br/>CategoryController → Category.cshtml"]
    Req --> Prod["/classic-cotton-tee (Virtual)<br/>ProductContentFinder → Products/Default.cshtml"]
    Req --> Bsk["/basket (Basket node)<br/>BasketController → Basket.cshtml"]
    Req --> Chk["/checkout/* (Virtual)<br/>CheckoutContentFinder → Built-in RCL SinglePage.cshtml"]
```

| URL | Resolved By | Controller | Razor View | Data Source |
| --- | --- | --- | --- | --- |
| `/` | Umbraco node (`Home`) | `HomeController` | `Views/Home.cshtml` | `IReportingService.GetBestSellersAsync()` |
| `/clothing` | Umbraco node (`Category`) | `CategoryController` | `Views/Category.cshtml` | `IProductService.QueryProducts()` + `IProductFilterService` |
| `/classic-cotton-tee` | `ProductContentFinder` (virtual) | `MerchelloProductController` | `Views/Products/Default.cshtml` | `MerchelloPublishedProduct` / `MerchelloProductViewModel` |
| `/basket` | Umbraco node (`Basket`) | `BasketController` | `Views/Basket.cshtml` | `ICheckoutService.GetBasket()` + `IStorefrontDtoMapper` |
| `/checkout` | `CheckoutContentFinder` (virtual) | `MerchelloCheckoutController` | Built-in RCL `Checkout/SinglePage.cshtml` | Self-hosted Light-DOM Lit checkout app + Checkout API |

## Starter-Specific First-Run Notes

Follow [Installing Merchello](./installation.md#first-run-quickstart) to boot, complete the Setup Wizard, and run **Settings > uSync** import (loads `Home`, `Clothing`, `Headwear`, `Bags & Totes`, `Drinkware`, `Accessories`, `Digital Products`, `Basket`). When you install [Seed Data](./seed-data.md):

- Seeded collections use deterministic IDs matching all six uSync category nodes so `/clothing`, `/headwear`, `/bags-totes`, `/drinkware`, `/accessories`, and `/digital-products` populate automatically.
- On first boot after seeding, `StarterProductMediaSyncService` imports bundled photography from `wwwroot/images/starter/products/` into **Media > Starter Products** and links Umbraco Media keys to product roots and color variants once, leaving merchants in full control afterward.

!!! info "Why does the starter site use Alpine.js?"
    The starter site uses **Alpine.js** for lightweight HTML-first interactivity with **zero frontend build step** in your web project. It is strictly a starter convenience — Merchello's APIs are standard JSON REST endpoints usable from vanilla JS, HTMX, React, Vue, or Razor posts, and `/checkout` runs its own independent Light-DOM Lit bundle.

## Project Layout

```text
Merchello.Site/
  Home/         Controllers/HomeController.cs, Models/{Home,HomeCategoryCard}.cs
  Basket/       Controllers/BasketController.cs, Models/Basket.cs (ViewBag.BasketData & BasketItemMeta)
  Category/     Controllers/CategoryController.cs, Models/{Category,CategoryPageViewModel,ActiveFilterItem}.cs
  Shared/
    Composers/StarterSiteComposer.cs, Controllers/BaseController.cs
    Services/{StarterProductImageCatalog,StarterProductMediaSyncService}.cs
    Components/ # 8 ViewComponents: ProductBox, ProductFilters, PriceRangeSlider, SortDropdown,
                # Pagination, ProductOptionSelector, ProductAddonSelector, StorefrontCurrency
  wwwroot/images/starter/   # Hero, category, and color-variant studio photography
  Views/
    Website.cshtml, Home.cshtml, Basket.cshtml, Category.cshtml, Emails/
    Products/{Default.cshtml, Partials/{_ProductGallery,_ProductPurchasePanel,_ProductUpsells}.cshtml}
    Shared/Merchello/Widgets/ProductCard.cshtml  # Starter Site override of Merchello's built-in ProductCard widget
```

## Controllers & Views

### `BaseController` & `HomeController`

Storefront controllers inherit [BaseController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Shared/Controllers/BaseController.cs) (`SurfaceController`, `IRenderController`) which exposes `CurrentTemplate<T>(model, viewName)`.

[HomeController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Home/Controllers/HomeController.cs) populates `FeaturedCategories` (Umbraco category nodes with live counts), deduplicates `BestSellers` by `ProductRootId` (falling back to catalog products before orders exist), and batch-loads images + `StorefrontDisplayContext` onto [Home.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Home/Models/Home.cs) to prevent N+1 queries.

### `BasketController`

[BasketController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Basket/Controllers/BasketController.cs) loads the basket, display context (`GetDisplayContextAsync()`), and stock/shipping availability, mapping to `StorefrontBasketDto` via `IStorefrontDtoMapper`:

```csharp
public async Task<IActionResult> Basket(Basket model, CancellationToken ct = default)
{
    var basket = await checkoutService.GetBasket(new GetBasketParameters(), ct);
    var displayContext = await storefrontContext.GetDisplayContextAsync(ct);
    var currencySymbol = (await storeSettingsService.GetRuntimeSettingsAsync(ct)).Merchello.CurrencySymbol;

    if (basket is not { LineItems.Count: > 0 })
    {
        ViewBag.BasketData = storefrontDtoMapper.MapBasket(null, displayContext, currencySymbol);
    }
    else
    {
        var availability = await storefrontContext.GetBasketAvailabilityAsync(basket.LineItems, ct: ct);
        ViewBag.BasketData = storefrontDtoMapper.MapBasket(basket, displayContext, currencySymbol, availability);
    }

    return CurrentTemplate(model);
}
```

Basket totals stay in **store currency** (display multiplies by `displayContext.ExchangeRate`, invoice creation divides by locked `PricingExchangeRate`; see [Multi-Currency Overview](../multi-currency/multi-currency-overview.md)). `Views/Basket.cshtml` hydrates `ViewBag.BasketData` and `ViewBag.BasketItemMeta` from JSON `<script>` blocks and links directly to `/checkout` (resolved identically to `/checkout/information` by `CheckoutContentFinder`).

### `CategoryController`

[CategoryController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Category/Controllers/CategoryController.cs) reads the Umbraco `"collection"` picker (`ProductCollection`) and queries filtered, sorted, paginated products into `CategoryPageViewModel`:

```csharp
var collection = model.Value<IEnumerable<ProductCollection>>("collection")?.FirstOrDefault();
if (collection == null) { model.ViewModel = new CategoryPageViewModel(); return CurrentTemplate(model); }

var filterGroups = await productFilterService.GetFilterGroupsForCollection(collection.Id, ct);
var filterKeyGroups = BuildFilterKeyGroups(filterKeys, filterGroups);
var priceRange = await productService.GetPriceRangeForCollection(collection.Id, ct);
var products = await productService.QueryProducts(new ProductQueryParameters
{
    CollectionIds = [collection.Id], FilterKeyGroups = filterKeyGroups,
    Search = normalizedSearch, MinPrice = minPrice, MaxPrice = maxPrice,
    OrderBy = orderBy, CurrentPage = page, AmountPerPage = 12,
    NoTracking = true, AvailabilityFilter = ProductAvailabilityFilter.Available
}, ct);
```

- `FilterKeyGroups` applies **OR within each filter group** (`Black` OR `Navy`) and **AND across groups** (`Size: XS` AND `Color: Black`).
- `ProductOrderBy`: `PriceAsc`, `PriceDesc`, `ProductRoot`, `ProductRootDesc`, `Popularity`, `DateCreated`, `DateUpdated`, `WarehousePriority`.
- `Views/Category.cshtml` renders sticky desktop / offcanvas mobile `PriceRangeSlider` and `ProductFilters`, in-collection search, active filter chips, `SortDropdown`, and bookmarkable `<a href>` `Pagination`.

### Product Pages & Integrated Checkout

`ProductContentFinder` resolves `/{root-url}` (and `/{root-url}/{variant-url}`) to virtual `MerchelloPublishedProduct`, and `MerchelloProductController` renders `ProductRoot.ViewAlias` (default `Default.cshtml`) from `ProductViewLocations` ([Configuration Reference](./configuration-reference.md#top-level-infrastructure-merchello)).

[Views/Products/Default.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Products/Default.cshtml) demonstrates variant galleries (`_ProductGallery.cshtml`), multi-currency/tax-inclusive display pricing (`GetDisplayContextAsync()`, `ITaxService`, `ICurrencyService`), variant/add-on selectors, availability, Google Auto Discount banners (`_ProductPurchasePanel.cshtml`), upsells (`_ProductUpsells.cshtml`), TipTap HTML (`Description.ToTipTapHtml(RichTextRenderer)`), and Schema.org JSON-LD.

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/checkout</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Integrated Single-Page Checkout](../assets/screenshots/checkout-single-page.png){ loading=lazy }

<figcaption><strong>Built-In Checkout:</strong> Self-hosted Light-DOM Lit app with zero CDN dependencies, live shipping options, auto discounts, and order bumps.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/checkout/confirmation/inv-0113</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Order Confirmation Receipt](../assets/screenshots/checkout-confirmation.png){ loading=lazy }

<figcaption><strong>Order Confirmation:</strong> Signed receipt page displaying invoice number, shipping details, and itemized totals.</figcaption>
</figure>
</div>

## Extending the Starter Site

- **Custom pages / product templates:** Inherit `BaseController` for new document types; drop custom `.cshtml` files into `~/Views/Products/` and assign `ViewAlias`.
- **Customer accounts &amp; widgets:** The Starter Site uses Merchello's built-in widgets (`<merchello-storefront-head />`, `MerchelloProductSearch`, `MerchelloCountrySwitcher`, `MerchelloMiniCart`, and `<merchello-product-card />` customized via `Views/Shared/Merchello/Widgets/ProductCard.cshtml`). See the full [Widgets Guide](../widgets/index.md) to drop in `<merchello-account-portal>`, `<merchello-gift-card-balance>`, `<merchello-add-to-cart>`, and more.
- **Checkout & grouping:** Customize branding/terms in **Store Settings > Checkout**, inject snippets via `data-checkout-slot` ([Customizing Checkout Views](../checkout/checkout-razor.md)), or implement `IOrderGroupingStrategy` ([Custom Order Grouping](../extending/custom-order-grouping.md)).

!!! tip "Keep storefront controllers thin"
    Never query `MerchelloDbContext` directly or re-implement basket totals, tax, shipping, or payment status math in controllers or JS — always delegate to `ICheckoutService`, `ITaxService`, `IStorefrontContextService`, `IShippingQuoteService`, and `IPaymentService`.

## Next Steps

- [Build Your Store](./build-your-store.md) | [Product Routing](../products/product-routing.md) | [Building Product Views](../products/product-views.md) | [Checkout Flow](../checkout/checkout-flow.md)
