---
title: Customizable Razor Widgets
description: Built-in RCL Razor ViewComponents and TagHelpers in Umbraco.Community.Merchello with zero-friction template overrides in ~/Views/Shared/Merchello/Widgets/.
---

# Customizable Razor Widgets

`Umbraco.Community.Merchello` ships **14 Razor ViewComponents** and **4 ergonomic TagHelpers** directly inside the package's Razor Class Library (RCL). Use them out of the box for instant server-side rendering, or copy any single `.cshtml` file into your web project to completely customize the HTML and CSS.

## Setup

Add Merchello's TagHelpers and widget models to `Views/_ViewImports.cshtml`:

```razor
@using Merchello.Widgets.Models
@addTagHelper *, Merchello
```

Include `<merchello-storefront-head />` once in `<head>` of your master layout:

```razor
<merchello-storefront-head />
```

---

## TagHelpers & ViewComponents Reference

### 1. Storefront Head (`<merchello-storefront-head />`)

Emits `<meta name="merchello-store">`, `window.merchelloCurrency`, `window.merchelloStore`, the opt-in `/App_Plugins/Merchello/css/widgets.css` stylesheet, and `/App_Plugins/Merchello/js/storefront/widgets.js`.

```razor
<!-- Default: loads widgets.css + full widgets.js bundle -->
<merchello-storefront-head />

<!-- Opt out of default CSS and load only specific widget scripts -->
<merchello-storefront-head
    include-styles="false"
    scripts="mini-cart,country-switcher,product-search"
    checkout-url="/checkout"
    basket-url="/basket" />
```

| Parameter | Default | Description |
|-----------|---------|-------------|
| `home-url` / `checkout-url` | Auto (store-prefix aware) | Override home and checkout URLs exposed on `window.merchelloStore` |
| `basket-url` | `null` (optional) | Optional full basket page URL (only emitted on `window.merchelloStore` when supplied, so sites without a `/basket` page never get a 404 link in `<merchello-mini-cart>`) |
| `path-prefix` | Auto | Explicit multi-store path prefix (for example `/uk`) |
| `include-scripts` | `true` | Emit `<script type="module">` tags for web components |
| `include-styles` | `true` | Emit `<link rel="stylesheet" href="/App_Plugins/Merchello/css/widgets.css">` |
| `scripts` | `widgets.js` | Comma-separated widget names (e.g. `"mini-cart,add-to-cart"`) or full URLs |
| `view-name` | `null` | Custom view override name or `~/...` path |

---

### 2. Tax-Aware Price (`<merchello-price />`)

Computes gross/net tax-aware, multi-currency pricing through `IPriceResolutionService` (supporting Markets, fixed Price Lists, Member Group/Segment tiers, and Market rounding rules) with `DisplayPriceExtensions` fallback so your views never duplicate tax or FX math.

```razor
<merchello-price product="product" />

<!-- Hide compare-at price or tax note -->
<merchello-price product="product" show-compare-at="false" show-tax-note="false" class="fs-4" />
```

**Model:** `MerchelloPriceViewModel` (`DisplayPrice`, `FormattedPrice`, `FormattedCompareAtPrice`, `IsOnSale`, `ShowCompareAt`, `ShowTaxNote`, `CssClass`).

---

### 3. Product Card (`<merchello-product-card />`)

SEO-friendly server-side product card with Umbraco Media crop resolution, sale discount badges, digital/subscription/bundle badges, multi-store URL prefixing, tax-aware price, and optional quick `<merchello-add-to-cart>`.

```razor
<merchello-product-card product="product" show-add-to-cart="true" />
```

| Parameter | Default | Description |
|-----------|---------|-------------|
| `product` | *(required)* | `Merchello.Core.Products.Models.Product` |
| `display-context` | Auto | Pass pre-fetched `StorefrontDisplayContext` in loops to skip repeated lookups |
| `preloaded-image-guid` | `null` | Pre-fetched image GUID (pair with `has-preloaded-image="true"` to avoid N+1 queries) |
| `fallback-image-url` | `null` | Fallback image URL when no Umbraco media is assigned |
| `heading-tag` | `"h3"` | Semantic heading level (`"h2"`, `"h3"`, or `"h4"`) |
| `prefer-variant-url` | `false` | Link directly to the variant URL when non-default |
| `show-add-to-cart` | `false` | Render a quick buy button on single-variant in-stock items |
| `open-cart-on-add` | `true` | Open mini-cart drawer after quick-adding |
| `show-tax-note` | `true` | Show `inc. X% tax` note when `DisplayPricesIncTax` is active |
| `view-name` | `null` | Optional custom card view name |

**Model:** `MerchelloProductCardViewModel`.

---

### 4. Product Grid (`<merchello-products />`)

Renders a responsive SSR grid of published, store-allowed products from a collection slug, collection GUID, best sellers, or an explicit `IEnumerable<Product>`, batch-fetching images and sibling variant counts in a single query.

```razor
<!-- By collection slug -->
<merchello-products collection-slug="clothing" take="4" columns="4" show-add-to-cart="true" />

<!-- Best sellers (automatically backfills from catalog on new stores) -->
<merchello-products best-sellers="true" take="8" columns="4" />

<!-- Explicit product list -->
<merchello-products products="Model.FeaturedProducts" columns="3" />
```

**Model:** `MerchelloProductGridViewModel` (`Products`, `Columns`, `EmptyMessage`, `CardViewName`, `CssClass`).

---

### 5. Pre-Wired Interactive Razor Wrappers

Invoke any of the 8 interactive storefront ViewComponents via `@await Component.InvokeAsync(...)` to automatically inject `store-key`, store-prefixed `checkout-url`/`store-prefix`, and product purchasability checks:

```razor
@await Component.InvokeAsync("MerchelloMiniCart", new { triggerLabel = "Basket", freeShippingThreshold = 75m })
@await Component.InvokeAsync("MerchelloCountrySwitcher", new { appearance = "dark", reloadOnChange = true })
@await Component.InvokeAsync("MerchelloProductSearch", new { placeholder = "Search store...", resultsUrl = "/search" })
@await Component.InvokeAsync("MerchelloAddToCart", new { product = Model.SelectedVariant, showQuantity = true })
@await Component.InvokeAsync("MerchelloUpsells", new { productId = Model.SelectedVariant.Id })
@await Component.InvokeAsync("MerchelloProductAvailability", new { product = Model.SelectedVariant })
@await Component.InvokeAsync("MerchelloBackInStock", new { product = Model.SelectedVariant })
@await Component.InvokeAsync("MerchelloGiftCardBalance", new { heading = "Check Gift Card Balance" })
@await Component.InvokeAsync("MerchelloAccountPortal", new { loginUrl = "/login" })
@await Component.InvokeAsync("MerchelloProductReviews", new { productRootId = Model.ProductRoot.Id, sort = "MostHelpful" })
```

`<merchello-product-reviews />` is also available as a TagHelper:

```razor
<!-- Uses Store Settings > Reviews > Default Review Sort Order -->
<merchello-product-reviews product-root-id="Model.ProductRoot.Id" product-id="Model.SelectedVariant.Id" />

<!-- Override initial sort for this placement (case-insensitive: MostRecent, HighestRated, LowestRated, MostHelpful) -->
<merchello-product-reviews product-root-id="Model.ProductRoot.Id" sort="MostHelpful" />
```

Pass `includeScript = true` on any wrapper if you are **not** using `<merchello-storefront-head />` and want that component to emit its own `<script type="module">` tag inline. Existing site overrides at `~/Views/Shared/Merchello/Widgets/ProductReviews.cshtml` that do not forward `sort="@Model.Sort"` continue to work and automatically honour the store's **Default Review Sort Order**.

---

## How to Customize Any Razor Widget

Every Merchello Razor widget resolves its `.cshtml` view in this exact priority order:

1. **Explicit `view-name`** (for example `view-name="CompactProductCard"` or `view-name="~/Views/Partials/CustomCard.cshtml"`).
2. **Site override folder:** `~/Views/Shared/Merchello/Widgets/{WidgetName}.cshtml` *(recommended)*.
3. **Standard MVC ViewComponent override:** `~/Views/Shared/Components/Merchello{WidgetName}/Default.cshtml`.
4. **Built-in RCL default:** `/App_Plugins/Merchello/Views/Widgets/{WidgetName}.cshtml`.

| Widget Name (`{WidgetName}`) | ViewModel Type |
|------------------------------|----------------|
| `StorefrontHead` | `MerchelloStorefrontHeadViewModel` |
| `Price` | `MerchelloPriceViewModel` |
| `ProductCard` | `MerchelloProductCardViewModel` |
| `ProductGrid` | `MerchelloProductGridViewModel` |
| `AddToCart` | `MerchelloAddToCartViewModel` |
| `MiniCart` | `MerchelloMiniCartViewModel` |
| `CountrySwitcher` | `MerchelloCountrySwitcherViewModel` |
| `ProductSearch` | `MerchelloProductSearchViewModel` |
| `Upsells` | `MerchelloUpsellsViewModel` |
| `AccountPortal` | `MerchelloAccountPortalViewModel` |
| `GiftCardBalance` | `MerchelloGiftCardBalanceViewModel` |
| `ProductAvailability` | `MerchelloProductAvailabilityViewModel` |
| `BackInStock` | `MerchelloBackInStockViewModel` |
| `ProductReviews` | `MerchelloProductReviewsViewModel` |

### Starter Site Example

The Merchello Starter Site demonstrates this exact pattern out of the box:

- `src/Merchello.Site/Views/Home.cshtml` and `Category.cshtml` render `<merchello-product-card ... />`.
- `src/Merchello.Site/Views/Shared/Merchello/Widgets/ProductCard.cshtml` overrides the default template with Bootstrap/editorial styling while letting Merchello compute pricing, badges, media crops, and multi-store URLs.

### Copy-Paste Starter Templates

??? example "Default `Price.cshtml` (copy to `~/Views/Shared/Merchello/Widgets/Price.cshtml`)"
    ```razor
    @model Merchello.Widgets.Models.MerchelloPriceViewModel
    @using System.Globalization
    @{
        var dp = Model.DisplayPrice;
        var classes = string.IsNullOrWhiteSpace(Model.CssClass)
            ? "merchello-price"
            : $"merchello-price {Model.CssClass}";
    }
    <div class="@classes">
        @if (Model.ShowCompareAt && Model.IsOnSale && !string.IsNullOrEmpty(Model.FormattedCompareAtPrice))
        {
            <span class="merchello-price__current merchello-price__current--sale">@Model.FormattedPrice</span>
            <span class="merchello-price__compare">@Model.FormattedCompareAtPrice</span>
        }
        else
        {
            <span class="merchello-price__current">@Model.FormattedPrice</span>
        }
        @if (Model.ShowTaxNote && dp.IncludesTax)
        {
            <span class="merchello-price__tax-note">inc. @dp.TaxRate.ToString("0.##", CultureInfo.InvariantCulture)% tax</span>
        }
    </div>
    ```

??? example "Default `ProductGrid.cshtml` (copy to `~/Views/Shared/Merchello/Widgets/ProductGrid.cshtml`)"
    ```razor
    @model Merchello.Widgets.Models.MerchelloProductGridViewModel
    @{
        var classes = string.IsNullOrWhiteSpace(Model.CssClass)
            ? "merchello-product-grid"
            : $"merchello-product-grid {Model.CssClass}";
        var cardView = string.IsNullOrWhiteSpace(Model.CardViewName)
            ? "/App_Plugins/Merchello/Views/Widgets/ProductCard.cshtml"
            : Model.CardViewName;
    }
    @if (Model.Products.Count == 0 && !string.IsNullOrWhiteSpace(Model.EmptyMessage))
    {
        <div class="merchello-product-grid__empty">@Model.EmptyMessage</div>
    }
    else
    {
        <div class="@classes" style="--merchello-grid-columns: @Model.Columns">
            @foreach (var product in Model.Products)
            {
                @await Html.PartialAsync(cardView, product)
            }
        </div>
    }
    ```

??? example "Tailwind CSS `ProductCard.cshtml` override (`~/Views/Shared/Merchello/Widgets/ProductCard.cshtml`)"
    ```razor
    @model Merchello.Widgets.Models.MerchelloProductCardViewModel
    <article class="group flex flex-col overflow-hidden rounded-xl border border-slate-200 bg-white shadow-sm">
        <a href="@Model.ProductUrl" class="relative aspect-square overflow-hidden bg-slate-100">
            @if (!string.IsNullOrEmpty(Model.ImageUrl))
            {
                <img src="@Model.ImageUrl" alt="@Model.Name" loading="lazy"
                     class="h-full w-full object-cover transition duration-300 group-hover:scale-105" />
            }
            @if (Model.OnSale && Model.DiscountPercentage.HasValue)
            {
                <span class="absolute left-3 top-3 rounded-full bg-rose-600 px-2.5 py-0.5 text-xs font-semibold text-white">
                    -@Model.DiscountPercentage%
                </span>
            }
        </a>
        <div class="flex flex-1 flex-col gap-2 p-4">
            <h3 class="text-sm font-semibold text-slate-900">
                <a href="@Model.ProductUrl" class="hover:underline">@Model.Name</a>
            </h3>
            <div class="mt-auto flex items-baseline gap-2">
                <span class="text-base font-bold text-slate-900">@Model.FormattedPrice</span>
                @if (!string.IsNullOrEmpty(Model.FormattedCompareAtPrice))
                {
                    <span class="text-sm text-slate-400 line-through">@Model.FormattedCompareAtPrice</span>
                }
            </div>
            @if (Model.ShowAddToCart && !Model.HasMultipleVariants && Model.CanPurchase)
            {
                <merchello-add-to-cart product-id="@Model.ProductId" store-key="@Model.StoreKey"></merchello-add-to-cart>
            }
        </div>
    </article>
    ```
