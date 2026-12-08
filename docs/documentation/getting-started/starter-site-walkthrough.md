---
description: Visual tour of the Merchello Starter Site (Merchello.Site) for Umbraco 17 LTS and Umbraco 18, with storefront screenshots, URL request map, controllers, views, ViewComponents, and extending patterns.
---

# Starter Site Walkthrough

<p class="merch-lead">
  <a href="https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Site">src/Merchello.Site</a> is a complete reference storefront for <strong>Umbraco 17 LTS (<code>v2.x</code>) and Umbraco 18 (<code>v3.x</code>)</strong> demonstrating homepage best sellers, faceted category filtering, virtual product pages, cookie-backed baskets, upsells, and Merchello's integrated single-page checkout.
</p>

## Visual Storefront Tour

Browse the complete shopper journey shipped out of the box with the Starter Site template and local seed data (click any screenshot to zoom):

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

Every storefront request lands on either a normal Umbraco content node (with a route-hijacked controller) or one of Merchello's virtual content finders:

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
| `/` | Umbraco content node (`Home`) | `HomeController` | `Views/Home.cshtml` | `IReportingService.GetBestSellersAsync()` |
| `/clothing` | Umbraco content node (`Category`) | `CategoryController` | `Views/Category.cshtml` | `IProductService.QueryProducts()` + `IProductFilterService` |
| `/classic-cotton-tee` | `ProductContentFinder` (virtual) | `MerchelloProductController` | `Views/Products/Default.cshtml` | `MerchelloPublishedProduct` / `MerchelloProductViewModel` |
| `/basket` | Umbraco content node (`Basket`) | `BasketController` | `Views/Basket.cshtml` | `ICheckoutService.GetBasket()` + `IStorefrontDtoMapper` |
| `/checkout` | `CheckoutContentFinder` (virtual) | `MerchelloCheckoutController` | Built-in RCL `Checkout/SinglePage.cshtml` | Self-hosted Light-DOM Lit checkout app + Checkout API |

## First-Run Flow

1. Run `dotnet run` and complete the Umbraco installer.
2. **Verify section access:** `EnsureAdminSectionAccessHandler` grants the **Merchello** section (`Merchello.Section`) to the built-in **Administrators** group automatically on first run, only custom non-Administrator user groups need manual access granted under **Settings > User Groups**.
3. **Complete the Setup Wizard:** Open the **Merchello** section. Fresh installs start in **Simple Mode** (single-location store with a guided Setup Wizard); switch to **Advanced Mode** anytime under **Merchello > Settings** if you want multi-warehouse, suppliers, and 3PL fulfilment (see [Store Settings & Modes](../store-configuration/store-settings.md)).
4. **Import starter content:** Open **Settings > uSync** and run an import to load the sample Umbraco document types, templates, and content tree.
5. **Install sample commerce data (optional, dev only):** Check **Install sample store data** on Step 5 of the Setup Wizard, or open the **Merchello** root node (`Merchello > Settings`) and click **Install Sample Data** (see [Seed Data](./seed-data.md)). Seeded collections use deterministic IDs matching all six Starter Site uSync categories, so `/clothing`, `/headwear`, `/bags-totes`, `/drinkware`, `/accessories`, and `/digital-products` populate automatically. On first boot after seeding, `StarterProductMediaSyncService` automatically imports the bundled starter photography from `wwwroot/images/starter/products/` into **Media > Starter Products** and attaches real Umbraco Media keys to product roots and color variants (including color swatches and size pills) once, leaving merchants in full control afterward.
6. **Test the full shopping flow:** Browse `/`, open a category (e.g. `/clothing`), open a product (e.g. `/classic-cotton-t-shirt` in Simple Mode, or `/classic-cotton-tee` in Advanced Mode), add an item to `/basket`, and complete a test order at `/checkout` by selecting **Purchase Order** and entering any test PO number (e.g. `PO-2026-0042`).

!!! info "Why does the starter site use Alpine.js?"
    The starter site uses **Alpine.js** for lightweight HTML-first interactivity (variant switching, category filters, basket quantity updates, and mini-cart state) with **zero frontend build step** in your web project. Alpine.js is strictly a starter-template convenience. Merchello's storefront APIs are plain JSON REST endpoints, so you can swap Alpine.js for vanilla JavaScript, HTMX, React, Vue, or plain Razor form posts without changing anything in Merchello. The built-in `/checkout` app is completely independent and runs its own self-hosted Light-DOM Lit bundle.

## Project Layout

```text
Merchello.Site/
  Home/
    Controllers/HomeController.cs
    Models/Home.cs                      # Partial adding BestSellers, FeaturedCategories & preloaded images
    Models/HomeCategoryCard.cs
  Basket/
    Controllers/BasketController.cs
    Models/Basket.cs                    # Partial (data passed via ViewBag.BasketData & ViewBag.BasketItemMeta)
  Category/
    Controllers/CategoryController.cs
    Models/Category.cs                  # Partial adding CategoryPageViewModel
    Models/CategoryPageViewModel.cs
    Models/ActiveFilterItem.cs
  Shared/
    Composers/StarterSiteComposer.cs
    Controllers/BaseController.cs
    Services/StarterProductImageCatalog.cs
    Services/StarterProductMediaSyncService.cs # One-time Umbraco Media import for seeded starter products
    Components/                         # 8 ViewComponents (ProductBox, ProductFilters,
                                        # PriceRangeSlider, SortDropdown, Pagination,
                                        # ProductOptionSelector, ProductAddonSelector,
                                        # StorefrontCurrency)
  wwwroot/
    images/starter/                     # Bundled hero, category, and color-variant studio photography
  Views/
    Website.cshtml                      # Shared layout (header, country picker, mini-cart)
    Home.cshtml, Basket.cshtml, Category.cshtml
    Products/
      Default.cshtml                    # Virtual product detail template
      Partials/                         # _ProductGallery, _ProductPurchasePanel, _ProductUpsells
    Emails/                             # Overridable Razor email templates
```

## BaseController

All storefront controllers inherit [BaseController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Shared/Controllers/BaseController.cs), which extends `SurfaceController` and implements `IRenderController` for Umbraco route hijacking:

```csharp
public class BaseController(/* Umbraco dependencies */)
    : SurfaceController(/* ... */), IRenderController
{
    protected ActionResult CurrentTemplate<T>(T model, string viewName = "")
    {
        if (string.IsNullOrEmpty(viewName))
            viewName = ControllerContext.RouteData.Values["action"]?.ToString();
        return View(viewName, model);
    }
}
```

## HomeController

[HomeController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Home/Controllers/HomeController.cs) populates `FeaturedCategories` (Umbraco category nodes enriched with live collection counts and bundled category photography), deduplicates `BestSellers` by `ProductRootId` (falling back to catalog products when no orders exist yet), and batch-loads product images and a shared `StorefrontDisplayContext` onto [Home.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Home/Models/Home.cs) to avoid N+1 database queries.

[Views/Home.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Home.cshtml) renders the full-bleed photographic hero, visual category cards, Best Sellers grid via `ProductBox`, editorial lookbook banner, and shopper value strip.

## BasketController

[BasketController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Basket/Controllers/BasketController.cs) loads the basket, display context, and stock/shipping availability, then maps them to a display-ready `StorefrontBasketDto` via `IStorefrontDtoMapper`:

```csharp
public async Task<IActionResult> Basket(Basket model, CancellationToken cancellationToken = default)
{
    var basket = await checkoutService.GetBasket(new GetBasketParameters(), cancellationToken);
    var displayContext = await storefrontContext.GetDisplayContextAsync(cancellationToken);
    var currencySymbol = (await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)).Merchello.CurrencySymbol;

    if (basket == null || basket.LineItems.Count == 0)
    {
        ViewBag.BasketData = storefrontDtoMapper.MapBasket(
            null, displayContext, currencySymbol);
    }
    else
    {
        var availability = await storefrontContext.GetBasketAvailabilityAsync(
            basket.LineItems, ct: cancellationToken);
        ViewBag.BasketData = storefrontDtoMapper.MapBasket(
            basket, displayContext, currencySymbol, availability);
    }

    return CurrentTemplate(model);
}
```

- `GetDisplayContextAsync()` returns `StorefrontDisplayContext` (currency code/symbol/decimals, store-to-presentment `ExchangeRate`, `StoreCurrencyCode`, `DisplayPricesIncTax`, tax country/region, and shipping tax flags/mode).
- Basket totals stay in **store currency**: UI display multiplies by `displayContext.ExchangeRate` (store → presentment), while invoice creation divides by the locked `PricingExchangeRate` (presentment → store). See [Multi-Currency Overview](../multi-currency/multi-currency-overview.md).
- [Views/Basket.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Basket.cshtml) hydrates `ViewBag.BasketData` and `ViewBag.BasketItemMeta` (variant thumbnails and product links) from JSON `<script type="application/json">` blocks for quantity/removal controls, availability warnings, upsell suggestions, and a direct `/checkout` CTA.

!!! note "`/checkout` vs `/checkout/information`"
    `Views/Basket.cshtml` links directly to `/checkout`. `CheckoutContentFinder` resolves both `/checkout` and `/checkout/information` to the single-page checkout (`CheckoutStep.Information`).

## CategoryController

[CategoryController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Category/Controllers/CategoryController.cs) reads the Umbraco `"collection"` picker property (`ProductCollection`) and queries filtered, sorted, paginated products into [CategoryPageViewModel.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Category/Models/CategoryPageViewModel.cs):

```csharp
var collections = model.Value<IEnumerable<ProductCollection>>("collection");
var collection = collections?.FirstOrDefault();
if (collection == null) { model.ViewModel = new CategoryPageViewModel(); return CurrentTemplate(model); }

var filterGroups = await productFilterService.GetFilterGroupsForCollection(collection.Id, cancellationToken);
var filterKeyGroups = BuildFilterKeyGroups(filterKeys, filterGroups);
var priceRange = await productService.GetPriceRangeForCollection(collection.Id, cancellationToken);
var products = await productService.QueryProducts(new ProductQueryParameters
{
    CollectionIds = [collection.Id],
    FilterKeyGroups = filterKeyGroups,
    Search = normalizedSearch,
    MinPrice = minPrice,
    MaxPrice = maxPrice,
    OrderBy = orderBy,
    CurrentPage = page,
    AmountPerPage = 12,
    NoTracking = true,
    AvailabilityFilter = ProductAvailabilityFilter.Available
}, cancellationToken);
```

- `FilterKeyGroups` applies **OR within each filter group** (e.g., `Black` OR `Navy`) and **AND across different groups** (e.g., `Size: XS` AND `Color: Black`).
- `ProductOrderBy` supports `PriceAsc`, `PriceDesc`, `ProductRoot`, `ProductRootDesc`, `Popularity`, `DateCreated`, `DateUpdated`, and `WarehousePriority`.
- `ProductAvailabilityFilter.Available` restricts results to purchasable products.
- `GetFilterGroupsForCollection()` returns only filter groups used by products in that collection.
- [Views/Category.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Category.cshtml) renders the grid, sticky desktop / offcanvas mobile `PriceRangeSlider` and `ProductFilters`, in-collection search, active filter chips, `SortDropdown`, and bookmarkable `<a href>` `Pagination` links.

## Product Pages & Integrated Checkout

Product pages require no Umbraco content node. `ProductContentFinder` resolves `/{root-url}` (and `/{root-url}/{variant-url}`) to a virtual `MerchelloPublishedProduct`, and `MerchelloProductController` renders the Razor view matching `ProductRoot.ViewAlias` (default `Default.cshtml`) from `ProductViewLocations` ([Configuration Reference](./configuration-reference.md#option-type-ui-aliases-product-view-locations)).

[Views/Products/Default.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Products/Default.cshtml) demonstrates:

- Variant-aware gallery ([_ProductGallery.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Products/Partials/_ProductGallery.cshtml))
- Multi-currency & tax-inclusive display pricing (`GetDisplayContextAsync()`, `ITaxService.GetApplicableRateAsync()`, `ICurrencyService.Round()`)
- Variant selectors, add-ons (`IsVariant = false`), stock availability (`GetProductAvailabilityAsync()`), and Google Auto Discount banners ([_ProductPurchasePanel.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Products/Partials/_ProductPurchasePanel.cshtml))
- Product-page upsell/cross-sell suggestions ([_ProductUpsells.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Products/Partials/_ProductUpsells.cshtml))
- TipTap description rendering (`Description.ToTipTapHtml(RichTextRenderer)`), Schema.org JSON-LD, Open Graph meta tags, and storefront basket API integration

When the shopper clicks **Proceed to Checkout**, Merchello's built-in RCL takes over `/checkout` and `/checkout/confirmation/{invoiceId}` seamlessly:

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

- **Custom pages:** Add Umbraco document types with matching controllers inheriting `BaseController` and injecting Merchello services.
- **Custom product templates:** Drop `.cshtml` files into `~/Views/Products/` and assign `ViewAlias` on the product root.
- **Customer accounts:** Inject `ICustomerService` for profile and order history views.
- **Checkout styling:** Configure branding and order terms in **Merchello > Settings > Checkout** ([Store Settings & Modes](../store-configuration/store-settings.md)), or inject Razor snippets with `data-checkout-slot` ([Customizing Checkout Views](../checkout/checkout-razor.md)).
- **Custom grouping:** Implement `IOrderGroupingStrategy` and set `Merchello:OrderGroupingStrategy` (see [Custom Order Grouping](../extending/custom-order-grouping.md)).

!!! tip "Keep storefront controllers thin"
    Limit your controllers to reading request parameters, calling Merchello services, and returning views or DTOs. Avoid querying `MerchelloDbContext` directly or re-implementing basket totals, tax rates, shipping costs, or payment status calculations in controllers or JavaScript. Always delegate to Merchello's services (`ICheckoutService`, `ITaxService`, `IStorefrontContextService`, `IShippingQuoteService`, `IPaymentService`) so your storefront stays consistent with checkout and invoicing.

## Next Steps

<div class="grid cards" markdown="1">

-   :material-hammer-wrench:{ .lg .middle .merch-icon } **[Build Your Store](./build-your-store.md)**

    ---

    Build these storefront pieces from scratch inside your own existing Umbraco project.

-   :material-routes:{ .lg .middle .merch-icon } **[Product Routing](../products/product-routing.md)**

    ---

    Deep dive into virtual root-level product URLs and template resolution.

-   :material-file-code-outline:{ .lg .middle .merch-icon } **[Building Product Views](../products/product-views.md)**

    ---

    Create custom product Razor views with galleries, variants, and add-ons.

-   :material-cart-arrow-right:{ .lg .middle .merch-icon } **[Checkout Flow](../checkout/checkout-flow.md)**

    ---

    Understand inventory reservation, invoicing, and payment integration modes.

</div>
