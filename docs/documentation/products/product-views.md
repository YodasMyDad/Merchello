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

### 1. View Header &amp; Customer-Aware Prices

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

Resolve media GUIDs with `ToMedia(MediaCache)` and render `ProductRoot.Description` (TipTap JSON) with `ToTipTapHtml(RichTextRenderer)`:

```html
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
@if (!string.IsNullOrEmpty(Model.ProductRoot.Description)) { @Model.ProductRoot.Description.ToTipTapHtml(RichTextRenderer) }
```

### 3. Location-Aware Stock Badges

Use `StorefrontContext.GetProductAvailabilityAsync()` instead of `Model.TotalStock` so badges honor shipping region, warehouse eligibility, and reservations, and read `LowStockThreshold` from runtime `IMerchelloStoreSettingsService` (not static `IOptions<MerchelloSettings>`). Always check `availability.HasStock` (untracked items return `HasStock = true` with `AvailableStock = 0`; see [Product Availability](../storefront/product-availability.md)):

```html
@inject Merchello.Core.Settings.Services.Interfaces.IMerchelloStoreSettingsService StoreSettingsService
@{
    var lowStockThreshold = (await StoreSettingsService.GetRuntimeSettingsAsync()).Merchello.LowStockThreshold;
    var availability = await StorefrontContext.GetProductAvailabilityAsync(Model.SelectedVariant, quantity: 1);
    var inStock = availability.CanShipToLocation && availability.HasStock;
    var isLowStock = Model.TrackStock && availability.AvailableStock > 0 && availability.AvailableStock <= lowStockThreshold;
}
@if (inStock) {
    <span class="badge bg-success">In Stock</span>
    @if (isLowStock) { <span class="text-warning">Low Stock</span> }
    @if (availability.ShowStockLevels && Model.TrackStock) { <span>@availability.AvailableStock available</span> }
} else if (!availability.CanShipToLocation) {
    <span class="badge bg-secondary">@availability.StatusMessage</span>
} else {
    <span class="badge bg-danger">Out of Stock</span>
}
```

### 4. Interactive Variant Config &amp; Add to Basket

Pre-calculate `displayPrice` and `formattedDisplayPrice` sequentially on the server using `GetDisplayPriceAsync` so client JS never duplicates Gross/Net VAT or FX math. For quick integration, drop in `@await Component.InvokeAsync("MerchelloAddToCart", new { productId = Model.SelectedVariant.Id, showQuantity = true, openCart = true })`—or when writing custom `fetch()` code, forward `X-Merchello-Store` and dispatch `merchello:cart-updated` so `<merchello-mini-cart>` stays synchronized:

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
        ? `Added! Basket now has ${r.itemCount} item(s) (${r.formattedTotal}).` : r.message;
    if (r.success) {
        window.dispatchEvent(new CustomEvent('merchello:cart-updated', { detail: r }));
        window.dispatchEvent(new CustomEvent('merchello:open-cart'));
    }
});
</script>
```

!!! warning "#1 Gotcha: Pass `SelectedVariant.Id`, NOT `ProductRoot.Id`"
    `POST /api/merchello/storefront/basket/add` requires the purchasable **`Product.Id`** (e.g., `Model.SelectedVariant.Id`, optional `addons: [{ optionId, valueId }]`). Passing `ProductRoot.Id` fails with `400 Bad Request`.

## SEO Meta Tags, Structured Data &amp; Starter Site Features

The starter template (`Views/Products/Default.cshtml`) wires Merchello's full PDP commerce features out of the box:

- **SEO, Open Graph &amp; JSON-LD (`@section Head`):** Emits `<meta name="robots" content="noindex" />` (and suppresses `<link rel="canonical">` and `<link rel="alternate" hreflang="...">`) when `ProductRoot.NoIndex == true`; for indexable products emits a custom or self-referencing `<link rel="canonical">`, honors `ProductRoot.OpenGraphImage` (media GUID or safe URL, falling back to the primary gallery image) for `og:image`/`twitter:image`, emits multi-language `<link rel="alternate" hreflang="...">` entries (including `x-default` and matching non-default variant slugs) from `Model.AlternateUrls`, and outputs an enriched Schema.org `Product` JSON-LD block (`@id`, `brand`, `gtin`, `itemCondition`, and the resolved Market/Member/Google-Auto-Discount display price) that links cleanly by `@id` with `@await Component.InvokeAsync("MerchelloReviewSchema", ...)` so a single authoritative `aggregateRating` and `review[]` list attach without duplicate properties.
- **Reviews:** Renders `MerchelloStarRating` in the purchase panel (smooth-scrolling to `#product-reviews`) and `MerchelloProductReviews` in the reviews section below the description.
- **Volume Pricing &amp; Bundles:** Resolves Market and Member Group/Segment pricing and quantity breaks via `StorefrontWidgetPriceResolver.ResolveDisplayPriceAsync` / `ResolveDisplayPriceTiersAsync`, rendering an interactive quantity-break table when `PriceListEntry.MinQuantity` tiers apply, and lists included items via `IProductBundleService` when `variant.IsBundle == true`.
- **Personalization (`OptionInputType`):** `ProductAddonSelector` renders `Text`, `TextArea`, `Date`, `Number`, and `FileUpload` (posting to `POST /api/merchello/storefront/custom-uploads`) inputs alongside standard `Select` add-ons, submitting `customProperties` to `/api/merchello/storefront/basket/add` and displaying chips on `/basket` and `<merchello-mini-cart>`.

Pass precomputed values to partials via `ViewDataDictionary` to avoid duplicate service calls. Add extra templates under `~/Views/Products/` (e.g., `Gallery.cshtml`, `Digital.cshtml`) and select them via `ProductRoot.ViewAlias` (leaving **Default (auto)** renders `Default.cshtml`; `_`-prefixed files like `_ProductGallery.cshtml` or `_ViewImports.cshtml` are excluded from the selector).

## `MerchelloProductViewModel` Reference

| Group | Members | Notes |
| --- | --- | --- |
| **Identity & URLs** | `ProductRoot`, `ProductUrl`, `SelectedVariantUrl` | `ProductUrl` is `/{RootUrl}`; `SelectedVariantUrl` omits segment for default variant |
| **Pricing (raw net)** | `Price`, `PreviousPrice`, `OnSale` | Store-currency net values from `SelectedVariant`; convert via `StorefrontDisplayContext` |
| **Stock (raw)** | `TotalStock`, `AvailableForPurchase`, `TrackStock` | `TotalStock` ignores region filtering; use `GetProductAvailabilityAsync()` |
| **Media** | `Images` (`IReadOnlyList<string>`) | Variant `Images` + `RootImages` (unless `ExcludeRootProductImages = true`) |
| **SEO** | `MetaTitle`, `MetaDescription`, `CanonicalUrl`, `AlternateUrls`, `LocalizedRootName`, `LocalizedDescription` | `MetaTitle` falls back from `PageTitle` to `RootName`; `AlternateUrls` drives `<link rel="alternate" hreflang="...">` |
| **Variants & Options** | `SelectedVariant`, `AllVariants`, `VariantOptions`, `AddOnOptions`, `GetVariantUrl(v)`, `IsVariantSelected(v)` | Splits `ProductOptions` by `IsVariant` |
| **Element Properties** | `Content` (`IPublishedContent`), `Properties` | Typed access via `Model.Content.Value<T>("alias")` |

## Next Steps

- [Price Display](../storefront/price-display.md) · [Product Availability](../storefront/product-availability.md)
- [Storefront API](../api/storefront-api.md): mini-cart updates, quantity changes, and shipping estimates
- [Element Type Properties](./element-type-properties.md) · [Variants, Options, and Add-ons](./variants-and-options.md)
