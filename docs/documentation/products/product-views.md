---
description: Build Razor product views in Umbraco with MerchelloProductViewModel, including customer-aware pricing, images, rich text, stock badges, interactive variant selection, and Add to Basket JavaScript.
---

# Building Product Views

Product pages are Razor `.cshtml` templates under `~/Views/Products/` matched by `ProductRoot.ViewAlias` (default `~/Views/Products/Default.cshtml`), strongly typed to `MerchelloProductViewModel`. Full starter reference: [Default.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Products/Default.cshtml).

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/classic-cotton-tee</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Starter Site Virtual Product View](../assets/screenshots/storefront-product-detail.png){ loading=lazy }

<figcaption><strong>Rendered Product View:</strong> <code>Views/Products/Default.cshtml</code> combining gallery thumbnails, customer-aware tax-inclusive price, stock count, variant selectors, and Add to Basket.</figcaption>
</figure>

## Anatomy of a Product Page

### 1. View Header & Customer-Aware Prices

Declare both `@model` and `@inherits UmbracoViewPage<MerchelloProductViewModel>` so Umbraco layouts, `Model.Content`, and helpers work. Never display raw `Model.Price` or hand-multiply by `1 + taxRate` (which double-taxes Gross Pricing catalogs and skips Market fixed Price Lists). Use `<merchello-price />` or `GetDisplayPriceAsync(...)` ([Price Display](../storefront/price-display.md)):

```razor
@model Merchello.Models.MerchelloProductViewModel
@inherits Umbraco.Cms.Web.Common.Views.UmbracoViewPage<Merchello.Models.MerchelloProductViewModel>
@using Merchello.Core.Products.Extensions
@inject Merchello.Core.Storefront.Services.Interfaces.IStorefrontContextService StorefrontContext
@inject Merchello.Core.Accounting.Services.Interfaces.ITaxService TaxService
@inject Merchello.Core.Shared.Services.Interfaces.ICurrencyService CurrencyService
@{
    Layout = "~/Views/Website.cshtml";
    var displayContext = await StorefrontContext.GetDisplayContextAsync();
    var displayPrice = await Model.SelectedVariant.GetDisplayPriceAsync(displayContext, TaxService, CurrencyService);
}

<h1>@Model.ProductRoot.RootName</h1>

<!-- Shortest option: built-in Market, Gross/Net VAT, and FX-aware Razor widget -->
<merchello-price product="Model.SelectedVariant"
                 display-context="displayContext"
                 show-compare-at="true"
                 show-tax-note="true" />

<!-- Or render manually from ProductDisplayPrice -->
<span class="price">@CurrencyService.FormatAmount(displayPrice.Amount, displayPrice.CurrencyCode)</span>
@if (Model.OnSale && displayPrice.CompareAtAmount.HasValue)
{
    <del>@CurrencyService.FormatAmount(displayPrice.CompareAtAmount.Value, displayPrice.CurrencyCode)</del>
}
```

### 2. Images & TipTap Rich Text

Resolve media GUIDs with `ToMedia(MediaCache)` and render `ProductRoot.Description` (TipTap JSON) asynchronously with `ToTipTapHtmlAsync(RichTextRenderer)`:

```razor
@using Merchello.Extensions
@using Umbraco.Cms.Core.Strings
@inject Umbraco.Cms.Core.PublishedCache.IPublishedMediaCache MediaCache
@inject Merchello.Services.IRichTextRenderer RichTextRenderer
@{
    var images = Model.Images.ToMedia(MediaCache).ToList();
    var elementDescription = Model.Content.Value<IHtmlEncodedString>("productDescription");
}
@foreach (var image in images) { <img src="@image.GetCropUrl(width: 800)" alt="@Model.ProductRoot.RootName" /> }
@if (elementDescription != null) { @elementDescription }
@if (!string.IsNullOrEmpty(Model.ProductRoot.Description)) { @(await Model.ProductRoot.Description.ToTipTapHtmlAsync(RichTextRenderer)) }
```

### 3. Location-Aware Stock Badges

Use `StorefrontContext.GetProductAvailabilityAsync()` (or `GetProductsAvailabilityAsync(Model.AllVariants)` for multi-variant PDPs) instead of `Model.TotalStock` so badges honor shipping region, warehouse eligibility, reservations, pre-orders, and backorders, and read `LowStockThreshold` from runtime `IMerchelloStoreSettingsService` (not static `IOptions<MerchelloSettings>`). Always check `availability.HasStock` (untracked items return `HasStock = true` with `AvailableStock = 0`; see [Product Availability](../storefront/product-availability.md)):

```razor
@inject Merchello.Core.Settings.Services.Interfaces.IMerchelloStoreSettingsService StoreSettingsService
@{
    var lowStockThreshold = (await StoreSettingsService.GetRuntimeSettingsAsync()).Merchello.LowStockThreshold;
    var availability = await StorefrontContext.GetProductAvailabilityAsync(Model.SelectedVariant, quantity: 1);
    var inStock = availability.CanShipToLocation && availability.HasStock;
    var isLowStock = Model.TrackStock && !availability.IsBackorder && !availability.IsPreOrder
        && availability.AvailableStock > 0 && availability.AvailableStock <= lowStockThreshold;
}
@if (!availability.CanShipToLocation) {
    <span class="badge bg-secondary">@availability.StatusMessage</span>
} else if (availability.IsPreOrder && availability.HasStock) {
    <span class="badge bg-info">@availability.StatusMessage</span>
} else if (availability.IsBackorder && availability.HasStock) {
    <span class="badge bg-warning">@availability.StatusMessage</span>
} else if (inStock) {
    <span class="badge bg-success">In Stock</span>
    @if (isLowStock) { <span class="text-warning">Low Stock</span> }
    @if (availability.ShowStockLevels && Model.TrackStock) { <span>@availability.AvailableStock available</span> }
} else {
    <span class="badge bg-danger">Out of Stock</span>
}
```

### 4. Interactive Variant Config & Add to Basket

For multi-variant pages, batch-resolve variant prices, volume tiers, and location availability in two single-pass calls (`StorefrontWidgetPriceResolver.ResolveDisplayPricesWithTiersBatchAsync(...)` and `StorefrontContext.GetProductsAvailabilityAsync(...)`) so you avoid N+1 database queries and client JS never duplicates Market, Gross/Net VAT, or FX math. For quick integration, drop in `@await Component.InvokeAsync("MerchelloAddToCart", new { productId = Model.SelectedVariant.Id, showQuantity = true, openCart = true })`—or when writing custom `fetch()` code, forward `X-Merchello-Store` and dispatch `merchello:cart-updated` so `<merchello-mini-cart>` stays synchronized:

```razor
@{
    var variants = new List<object>(Model.AllVariants.Count);
    foreach (var v in Model.AllVariants)
    {
        var dp = await v.GetDisplayPriceAsync(displayContext, TaxService, CurrencyService);
        variants.Add(new
        {
            id = v.Id.ToString(),
            name = v.Name,
            displayPrice = dp.Amount,
            formattedDisplayPrice = CurrencyService.FormatAmount(dp.Amount, dp.CurrencyCode),
            sku = v.Sku,
            variantOptionsKey = v.VariantOptionsKey,
            url = Model.GetVariantUrl(v)
        });
    }

    var configJson = System.Text.Json.JsonSerializer.Serialize(new
    {
        productRootId = Model.ProductRoot.Id.ToString(),
        selectedVariantId = Model.SelectedVariant.Id.ToString(),
        variants,
        variantOptions = Model.VariantOptions.OrderBy(o => o.SortOrder).Select(o => new
        {
            name = o.Name, alias = o.Alias ?? o.Id.ToString(), uiType = o.OptionUiAlias ?? "dropdown",
            values = o.ProductOptionValues.Select(val => new { id = val.Id.ToString(), name = val.Name, hexValue = val.HexValue })
        })
    });
}
<script id="product-config" type="application/json">@Html.Raw(configJson)</script>
<button type="button" id="add-to-basket" data-variant-id="@Model.SelectedVariant.Id">Add to Basket</button>
<p id="basket-status" role="status"></p>
<script>
document.getElementById('add-to-basket').addEventListener('click', async (e) => {
    const storeKey = document.querySelector('meta[name="merchello-store"]')?.content;
    const headers = { 'Content-Type': 'application/json' };
    if (storeKey) headers['X-Merchello-Store'] = storeKey;

    const res = await fetch('/api/merchello/storefront/basket/add', {
        method: 'POST', headers,
        body: JSON.stringify({ productId: e.currentTarget.dataset.variantId, quantity: 1, addons: [] })
    });
    const r = await res.json();
    document.getElementById('basket-status').textContent = r.success
        ? `Added! Basket now has ${r.itemCount} item(s) (${r.formattedDisplayTotal ?? r.formattedTotal}).` : r.message;
    if (r.success) {
        window.dispatchEvent(new CustomEvent('merchello:cart-updated', { detail: r }));
        window.dispatchEvent(new CustomEvent('merchello:open-cart'));
    }
});
</script>
```

!!! warning "#1 Gotcha: Pass `SelectedVariant.Id`, NOT `ProductRoot.Id`"
    `POST /api/merchello/storefront/basket/add` requires the purchasable **`Product.Id`** (e.g., `Model.SelectedVariant.Id`, optional `addons: [{ optionId, valueId }]`). Passing `ProductRoot.Id` fails with `400 Bad Request`.

## SEO Meta Tags, Structured Data & Starter Site Features

The starter template (`Views/Products/Default.cshtml`) wires Merchello's full PDP commerce features out of the box:

- **SEO, Open Graph & JSON-LD (`@section Head`):** Emits `<meta name="robots" content="noindex" />` (and suppresses `<link rel="canonical">` and `<link rel="alternate" hreflang="...">`) when `ProductRoot.NoIndex == true`; for indexable products emits a custom or self-referencing `<link rel="canonical">`, honors `ProductRoot.OpenGraphImage` (media GUID or safe URL, falling back to the primary gallery image) for `og:image`/`twitter:image`, emits multi-language `<link rel="alternate" hreflang="...">` entries (including `x-default` and matching non-default variant slugs) from `Model.AlternateUrls`, and outputs an enriched Schema.org `Product` JSON-LD block (`@id`, `brand`, `gtin`, `itemCondition`, and the resolved Market/Member/Google-Auto-Discount display price) that links cleanly by `@id` with `@await Component.InvokeAsync("MerchelloReviewSchema", ...)` so a single authoritative `aggregateRating` and `review[]` list attach without duplicate properties.
- **Reviews:** Renders `<merchello-star-rating />` in the purchase panel (smooth-scrolling to `#product-reviews`) and `<merchello-product-reviews />` in the reviews section below the description ([Product Reviews](product-reviews.md)).
- **Batch Volume Pricing, Availability & Bundles:** Batch-resolves variant availability (`StorefrontContext.GetProductsAvailabilityAsync`) and Market / Member Group / Segment prices + quantity breaks (`StorefrontWidgetPriceResolver.ResolveDisplayPricesWithTiersBatchAsync`) in a single pass per concern, rendering an interactive quantity-break table when `PriceListEntry.MinQuantity` tiers apply, and lists included items via `IProductBundleService.GetBundleConfigsAsync` when `variant.IsBundle == true`.
- **Selling Plans & Subscriptions:** Queries `ISellingPlanService.GetForProductRootAsync(productRoot.Id, activeOnly: true)` and computes upfront/recurring/trial display prices via `SellingPlanPricingHelper.ComputePrices(...)`. Supports both optional Subscribe & Save (`AllowOneTimePurchase == true`) and subscription-only (`RequiresSellingPlan == true`) products by passing `sellingPlanId` on `POST /api/merchello/storefront/basket/add` (or `selling-plan-id` on `<merchello-add-to-cart>`).
- **Back-in-Stock Waitlist:** When `runtimeSettings.BackInStock.Enabled` is `true` and a variant is out of stock, renders `MerchelloBackInStock` / `<merchello-back-in-stock>` (prefilled with the signed-in Umbraco Member email when available) so shoppers can opt into one-time restock alerts.
- **Personalization (`OptionInputType`) & Custom File Uploads:** The **Starter Site** ViewComponents `ProductOptionSelector` and `ProductAddonSelector` (located in `src/Merchello.Site/Shared/Components/`, not built-in RCL widgets) render variant selectors plus `Select`, `Text`, `TextArea`, `Date`, `Number`, and `FileUpload` personalization inputs. File uploads post multipart form data to `POST /api/merchello/storefront/custom-uploads?productId={variantId}&optionId={optionId}`:
  - Requires a `StorefrontCsrfValidator` header (`X-Requested-With: fetch` or `X-Merchello-Csrf`) and trusted `Origin`.
  - Enforces a **25 MB** request cap (`26,214,400` bytes), per-option `MaxFileSizeBytes` and `AllowedFileExtensions`, and per-IP rate limits (`10/min` and `50/hr`, plus the `"downloads"` ASP.NET Core rate limiter).
  - Returns `CustomFileUploadResult` (`{ success, opaqueToken, originalFileName, verifiedContentType, sizeBytes, errorMessage }`). Pass `opaqueToken` in the `customProperties` dictionary when posting to `POST /api/merchello/storefront/basket/add`; `<merchello-mini-cart>` and `/basket` format upload tokens cleanly as filenames/badges.

Pass precomputed values to partials via `ViewDataDictionary` to avoid duplicate service calls. Add extra templates under `~/Views/Products/` (e.g., `Gallery.cshtml`, `Digital.cshtml`) and select them via `ProductRoot.ViewAlias` (leaving **Default (auto)** renders `Default.cshtml`; `_`-prefixed files like `_ProductGallery.cshtml` or `_ViewImports.cshtml` are excluded from the selector).

## `MerchelloProductViewModel` Reference

| Group | Members | Notes |
| --- | --- | --- |
| **Identity & URLs** | `ProductRoot`, `StorePathPrefix`, `ProductUrl`, `SelectedVariantUrl` | `StorePathPrefix` holds the matched multi-store prefix (e.g. `"/uk"` or `""`); `ProductUrl` is `{StorePathPrefix}/{RootUrl}`; `SelectedVariantUrl` omits segment for default variant |
| **Localization** | `Culture`, `Translation`, `LocalizedRootName`, `LocalizedDescription`, `AlternateUrls` | `Translation` (`ProductRootTranslationDto?`) holds matched culture overrides; `AlternateUrls` drives `<link rel="alternate" hreflang="...">` |
| **Pricing (raw catalog)** | `Price`, `PreviousPrice`, `OnSale` | Effective store-currency catalog values from `SelectedVariant.GetEffectiveSalePricing()` (honors scheduled sale windows `SaleStartUtc`/`SaleEndUtc`; values are net or gross depending on `PricesIncludeTax`). Convert for display via `<merchello-price />`, `StorefrontWidgetPriceResolver`, or `DisplayPriceExtensions` |
| **Stock (raw)** | `TotalStock`, `AvailableForPurchase`, `TrackStock` | `TotalStock` ignores region filtering; use `GetProductAvailabilityAsync()` or `GetProductsAvailabilityAsync()` |
| **Media** | `Images` (`IReadOnlyList<string>`) | Variant `Images` + `RootImages` (unless `ExcludeRootProductImages = true`) |
| **SEO** | `MetaTitle`, `MetaDescription`, `CanonicalUrl` | `MetaTitle` prefers `Translation.PageTitle` → `Translation.RootName` → `ProductRoot.PageTitle` → `ProductRoot.RootName` |
| **Variants & Options** | `SelectedVariant`, `AllVariants`, `VariantOptions`, `AddOnOptions`, `GetVariantUrl(v)`, `IsVariantSelected(v)` | Splits `ProductOptions` by `IsVariant` |
| **Element Properties** | `Content` (`IPublishedContent`), `Properties` | Typed access via `Model.Content.Value<T>("alias")` |

## Next Steps

- [Price Display](../storefront/price-display.md) · [Product Availability](../storefront/product-availability.md)
- [Storefront API](../api/storefront-api.md): mini-cart updates, quantity changes, and shipping estimates
- [Element Type Properties](./element-type-properties.md) · [Variants, Options, and Add-ons](./variants-and-options.md)
