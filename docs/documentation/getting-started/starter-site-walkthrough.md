---
description: Visual tour of the modern Merchello Starter Site (Merchello.Site) for Umbraco 17 LTS, Umbraco 18, and Umbraco 19, showcasing drop-in widgets (live search, country switcher, slide-over mini-cart), faceted categories, studio product photography, virtual product pages, and built-in checkout.
---

# Starter Site Walkthrough

<p class="merch-lead">
  <a href="https://github.com/YodasMyDad/Merchello/tree/main/src/Merchello.Site">src/Merchello.Site</a> is a complete reference storefront for <strong>Umbraco 17 LTS (<code>2.x</code>), Umbraco 18 (<code>3.x</code>), and Umbraco 19 (<code>4.x</code>)</strong> combining editorial Umbraco pages, Merchello's built-in storefront widgets (live search, country/currency switcher, slide-over mini-cart, overridable product cards), faceted category filtering, studio variant photography, and integrated single-page checkout.
</p>

## Visual Storefront Tour

Browse the shopper journey shipped out of the box with `dotnet new merchello-starter` and local seed data (click any screenshot to zoom):

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Starter Site Homepage with Search, Country Switcher, and Mini-Cart](../assets/screenshots/storefront-home.png){ loading=lazy }

<figcaption><strong>1. Homepage (<code>Home.cshtml</code>):</strong> Editorial photographic hero, single-line category navigation, <code>&lt;merchello-country-switcher&gt;</code>, live <code>&lt;merchello-product-search&gt;</code>, <code>&lt;merchello-mini-cart&gt;</code>, Shop by Category cards, and deduplicated Best Sellers.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/ (Instant Search)</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Starter Site Live Product Search Dropdown](../assets/screenshots/storefront-product-search.png){ loading=lazy }

<figcaption><strong>2. Instant Header Search (<code>MerchelloProductSearch</code>):</strong> Live autocomplete with suggestion chips, studio thumbnails, currency-converted prices, and out-of-stock indicators—zero custom JS required.</figcaption>
</figure>
</div>

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/clothing</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Starter Site Category Page](../assets/screenshots/storefront-category.png){ loading=lazy }

<figcaption><strong>3. Category Page (<code>Category.cshtml</code>):</strong> Tax-aware price range slider, cross-group AND / within-group OR size &amp; color facets, search-within-category, active filter chips, sort dropdown, and <code>&lt;merchello-product-card /&gt;</code> grid.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/classic-cotton-tee</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Starter Site Product Detail Page](../assets/screenshots/storefront-product-detail.png){ loading=lazy }

<figcaption><strong>4. Virtual Product Page (<code>Products/Default.cshtml</code>):</strong> Breadcrumb, color-switching variant photography, color swatches &amp; size pills, SKU, tax/FX-aware display price, live stock badge, add-ons, and upsells.</figcaption>
</figure>
</div>

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/ (Mini-Cart Drawer)</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Drop-In Mini-Cart Slide-Over Drawer](../assets/screenshots/storefront-mini-cart-drawer.png){ loading=lazy }

<figcaption><strong>5. Slide-Over Mini-Cart (<code>MerchelloMiniCart</code>):</strong> Instant slide-over drawer with product thumbnails, live quantity steppers, discount code entry, subtotal breakdown, and one-click Proceed to Checkout.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/basket</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Starter Site Basket Page](../assets/screenshots/storefront-basket.png){ loading=lazy }

<figcaption><strong>6. Full Basket Page (<code>Basket.cshtml</code>):</strong> Shipping destination picker, real-time stock/shipping availability checks, automatic discounts, and inline upsell recommendations.</figcaption>
</figure>
</div>

??? video "Watch the Starter Site Setup Video on YouTube"
    [![Starter Site YouTube Video](https://img.youtube.com/vi/jRSXaJpZekE/0.jpg)](https://www.youtube.com/watch?v=jRSXaJpZekE)

## URL-to-File Request Map

```mermaid
flowchart LR
    Req["Incoming HTTP Request"] --> Home["/ (Home node)\nHomeController → Home.cshtml"]
    Req --> Cat["/clothing (Category node)\nCategoryController → Category.cshtml"]
    Req --> Prod["/classic-cotton-tee (Virtual)\nProductContentFinder → Products/Default.cshtml"]
    Req --> Bsk["/basket (Basket node)\nBasketController → Basket.cshtml"]
    Req --> Chk["/checkout/* (Virtual)\nCheckoutContentFinder → Built-in RCL SinglePage.cshtml"]
```

| URL | Resolved By | Controller | Razor View | Data Source |
| --- | --- | --- | --- | --- |
| `/` | Umbraco node (`Home`) | `HomeController` | `Views/Home.cshtml` | `IReportingService.GetBestSellersAsync()` + `<merchello-product-card />` |
| `/clothing` | Umbraco node (`Category`) | `CategoryController` | `Views/Category.cshtml` | `IProductService.QueryProducts()` + `IProductFilterService` |
| `/classic-cotton-tee` | `ProductContentFinder` (virtual) | `MerchelloProductController` | `Views/Products/Default.cshtml` | `MerchelloPublishedProduct` / `MerchelloProductViewModel` |
| `/basket` | Umbraco node (`Basket`) | `BasketController` | `Views/Basket.cshtml` | `ICheckoutService.GetBasket()` + `IStorefrontDtoMapper` |
| `/checkout` | `CheckoutContentFinder` (virtual) | `MerchelloCheckoutController` | Built-in RCL `Checkout/SinglePage.cshtml` | Self-hosted Light-DOM Lit checkout app + Checkout API |

## Built-In Merchello Widgets Wired Into the Starter Site

Instead of hand-coding header search, currency dropdowns, or mini-cart drawers, the Starter Site demonstrates Merchello's native [Storefront Widgets](../widgets/index.md):

- **`Views/Website.cshtml` (`<head>`):** `<merchello-storefront-head home-url="..." basket-url="..." checkout-url="..." path-prefix="..." />` loads `widgets.css`, `widgets.js`, `<meta name="merchello-store">`, `window.merchelloStore`, and `window.merchelloCurrency` automatically.
- **Header Utilities & Footer (`Views/Website.cshtml`):** `MerchelloCountrySwitcher` (desktop topbar + mobile compact), `MerchelloProductSearch` (desktop header + mobile drawer), `MerchelloMiniCart` (header badge + slide-over drawer), and a **Customer Care → Track Order** link (`/checkout/order-lookup`) in the footer for persistent guest order tracking.
- **Product Cards (`Views/Home.cshtml` & `Views/Category.cshtml`):** `<merchello-product-card product="product" ... />` using the Starter Site's custom Razor override at `Views/Shared/Merchello/Widgets/ProductCard.cshtml` (which adds sale %, Digital, Subscription, and Bundle badges plus optional `<merchello-add-to-cart>`).
- **Product Detail Reviews (`Views/Products/Default.cshtml` & `_ProductPurchasePanel.cshtml`):** `MerchelloReviewSchema` (JSON-LD in `<head>`), `MerchelloStarRating` (aggregate rating summary link), and `MerchelloProductReviews` (full review list, histogram, photo gallery, verified-buyer badges, and submission form).

## Starter-Specific First-Run Notes

Follow [Installing Merchello](./installation.md#first-run-quickstart) to boot and complete the Setup Wizard — Step 5 can automatically import the starter storefront uSync package (`uSync/v17/`, `uSync/v18/`, or `uSync/v19/` matching your Umbraco major line) along with sample store data. If you skip auto-import in the wizard, run **Import** from the **uSync** dashboard (**Settings → uSync** on Umbraco 17/18, or the top-level **Synchronisation** section on Umbraco 19) to load `Home`, `Clothing`, `Headwear`, `Bags & Totes`, `Drinkware`, `Accessories`, `Digital Products`, and `Basket`. When you install [Seed Data](./seed-data.md):

- Seeded collections use deterministic IDs matching all six uSync category nodes so `/clothing`, `/headwear`, `/bags-totes`, `/drinkware`, `/accessories`, and `/digital-products` populate automatically.
- Shortly after seeding, `StarterProductMediaSyncService` imports bundled photography from `wwwroot/images/starter/products/` into **Media → Starter Products** and links it to the sample products and their color variants, once. It only touches products that the sample data itself made and that nobody has saved since: your own products, and sample products you have edited, keep the pictures and options you gave them. A product without a picture shows a neutral placeholder on every page (`Views/Shared/_ProductImagePlaceholder.cshtml`), never a stock photo.

!!! info "Why does the starter site use Alpine.js alongside Merchello Widgets?"
    The starter site uses **Alpine.js** for lightweight HTML-first interactivity on the product detail and basket pages with **zero frontend build step** in your web project, syncing seamlessly with `<merchello-mini-cart>` over the `merchello:cart-updated` browser event. Alpine is strictly a starter convenience—Merchello's widgets and REST APIs work identically with vanilla JS, HTMX, React, Vue, or Razor posts.

## Project Layout

```text
Merchello.Site/
  Home/         Controllers/HomeController.cs, Models/{FeaturedProducts,Home,HomeCategoryCard}.cs,
                Services/FeaturedProductService.cs  # Best sellers, then the rest of the catalog
  Basket/       Controllers/BasketController.cs, Models/Basket.cs (ViewBag.BasketData & BasketItemMeta)
  Category/     Controllers/CategoryController.cs, Models/{Category,CategoryPageViewModel,ActiveFilterItem}.cs,
                Services/CategoryPriceService.cs  # Price slider in step with the prices on the cards
  Shared/
    Composers/{StarterProductComposer,StarterSiteComposer}.cs, Controllers/BaseController.cs
    Helpers/StorefrontSiteHelper.cs  # Multi-store path-prefix & Umbraco site-root URL helper
    Services/{StarterProductImageCatalog,StarterProductLedger,StarterProductMediaSyncService,StarterProductTracker}.cs
    Components/ # Active ViewComponents: PriceRangeSlider, ProductFilters, SortDropdown,
                # Pagination, ProductOptionSelector, ProductAddonSelector
  wwwroot/
    images/starter/   # Hero, category, and 39 color-variant studio JPGs
    scripts/          # merchello-api.js + Alpine storefront modules (synced with merchello:cart-updated)
    js/checkout-analytics.js  # Sample GA4/Meta Pixel listener for window.MerchelloCheckout
  Views/
    Website.cshtml, Home.cshtml, Basket.cshtml, Category.cshtml, Emails/
    Products/{Default.cshtml, Partials/{_ProductGallery,_ProductPurchasePanel,_ProductUpsells}.cshtml}
    Shared/Merchello/Widgets/ProductCard.cshtml  # Custom override of Merchello's built-in ProductCard widget
```

## Controllers & Views

### `BaseController` & `HomeController`

Storefront controllers inherit [BaseController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Shared/Controllers/BaseController.cs) (`SurfaceController`, `IRenderController`) which exposes `CurrentTemplate<T>(model, viewName)`.

[HomeController.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Home/Controllers/HomeController.cs) populates `FeaturedCategories` (Umbraco category nodes with live counts), deduplicates `BestSellers` by `ProductRootId` (falling back to catalog products before orders exist), and batch-loads images + `StorefrontDisplayContext` onto [Home.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Home/Models/Home.cs) to prevent N+1 queries.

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
- `ProductOrderBy`: `PriceAsc`, `PriceDesc`, `ProductRoot`, `ProductRootDesc`, `Popularity`, `DateCreated`, `DateUpdated`, `WarehousePriority`, `Featured`.
- **Sorting by price:** by default `PriceAsc` / `PriceDesc` use the store price before tax. Set `GetShownPricesAsync = StorefrontWidgetPriceResolver.CreateShownPriceLookup(displayContext, taxService, currencyService, priceResolutionService)` to sort by the prices on the page. You need this with several tax rates or with market price lists.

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

### Product Pages & Integrated Checkout

`ProductContentFinder` resolves `/{root-url}` (and `/{root-url}/{variant-url}`) to virtual `MerchelloPublishedProduct`, and `MerchelloProductController` renders `ProductRoot.ViewAlias` (default `Default.cshtml`) from `ProductViewLocations` ([Configuration Reference](./configuration-reference.md#top-level-infrastructure-merchello)).

[Views/Products/Default.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Products/Default.cshtml) and [Partials/_ProductPurchasePanel.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Products/Partials/_ProductPurchasePanel.cshtml) demonstrate:

- **Variant Galleries, Swatches & Add-Ons:** `_ProductGallery.cshtml`, color-switching photography, variant/add-on selectors, and upsells (`_ProductUpsells.cshtml`).
- **Pricing, Volume Tiers & Bundles:** Multi-currency/tax-inclusive display pricing (`GetDisplayContextAsync()`, `ITaxService`, `ICurrencyService`, `IPriceResolutionService`), interactive **Volume Price Tiers** table (`ResolveDisplayPricesWithTiersBatchAsync`), **Bundle Components** ("What's Included" via `IProductBundleService`), and Google Auto Discount banners.
- **Selling Plans & `$0` Free Trials:** One-time vs. **Subscribe & Save** delivery-frequency selector (`ISellingPlanService`) with `$0` due-today free-trial summaries and savings badges.
- **Pre-Order, Backorder & Back-in-Stock Waitlist:** Dynamic **Pre-Order** and **Backorder** status pills/CTAs plus an automatic **Back-in-Stock Waitlist** email signup form when a variant is out of stock (`BackInStock.Enabled`).
- **Product Reviews & SEO:** `MerchelloReviewSchema` (JSON-LD in `<head>` alongside Product Schema.org and `hreflang`), `MerchelloStarRating` summary badge, `MerchelloProductReviews` review section (`#product-reviews`), and async TipTap rendering (`await productRootDescription.ToTipTapHtmlAsync(RichTextRenderer)`).

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/checkout</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Integrated Single-Page Checkout](../assets/screenshots/checkout-single-page.png){ loading=lazy }

<figcaption><strong>Built-In Checkout:</strong> Self-hosted Light-DOM Lit app with zero CDN dependencies, studio thumbnails, gift cards, automatic discounts, and order bumps.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/checkout/confirmation/inv-0115</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Order Confirmation Receipt](../assets/screenshots/checkout-confirmation.png){ loading=lazy }

<figcaption><strong>Order Confirmation:</strong> Signed receipt page displaying invoice number, shipping details, studio thumbnails, and savings breakdown.</figcaption>
</figure>
</div>

## Extending the Starter Site

- **Add a Customer Account Page:** Create an Umbraco `/account` page and drop in `@await Component.InvokeAsync("MerchelloAccountPortal", new { loginUrl = "/login" })` (see [Customer Account Portal](../storefront/drop-in-widgets.md)).
- **Add Gift Card Balance Lookup:** Drop `@await Component.InvokeAsync("MerchelloGiftCardBalance")` onto a `/gift-cards` page (see [Gift Cards](../products/gift-cards.md)).
- **Custom Pages & Product Templates:** Inherit `BaseController` for new document types; drop custom `.cshtml` files into `~/Views/Products/` and assign `ViewAlias`.
- **Checkout & Multi-Store:** Customize branding/terms in **Configuration → Store Settings → Checkout**, inject snippets via `data-checkout-slot` ([Customizing Checkout Views](../checkout/checkout-razor.md)), or bind regional stores via `StorefrontSiteHelper` ([Multi-Store Storefront](../global-commerce/multi-store-storefront.md)).

!!! tip "Keep storefront controllers thin"
    Never query `MerchelloDbContext` directly or re-implement basket totals, tax, shipping, or payment status math in controllers or JS—always delegate to `ICheckoutService`, `ITaxService`, `IStorefrontContextService`, `IShippingQuoteService`, and `IPaymentService`.

## Next Steps

- [Choose Your Storefront Approach](./ways-to-build.md) · [Widgets Overview](../widgets/index.md) · [Add a Store to an Existing Site](./build-your-store.md)
- [Product Routing](../products/product-routing.md) · [Building Product Views](../products/product-views.md) · [Checkout Flow](../checkout/checkout-flow.md)
