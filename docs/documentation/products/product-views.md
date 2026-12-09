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

Declare both `@model` and `@inherits UmbracoViewPage<MerchelloProductViewModel>` so Umbraco layouts, `Model.Content`, and helpers work. Never display raw `Model.Price` (store-currency net); convert via `IStorefrontContextService.GetDisplayContextAsync()`, `ITaxService`, and `ICurrencyService` ([Price Display](../storefront/price-display.md)):

```html
@model MerchelloProductViewModel
@inherits UmbracoViewPage<MerchelloProductViewModel>
@inject Merchello.Core.Storefront.Services.Interfaces.IStorefrontContextService StorefrontContext
@inject Merchello.Core.Accounting.Services.Interfaces.ITaxService TaxService
@inject Merchello.Core.Shared.Services.Interfaces.ICurrencyService CurrencyService
@{
    Layout = "~/Views/Website.cshtml";
    var displayContext = await StorefrontContext.GetDisplayContextAsync();
    var taxRate = displayContext.DisplayPricesIncTax && Model.ProductRoot.TaxGroupId != Guid.Empty
        ? await TaxService.GetApplicableRateAsync(Model.ProductRoot.TaxGroupId, displayContext.TaxCountryCode, displayContext.TaxRegionCode)
        : 0m;
    var taxMultiplier = displayContext.DisplayPricesIncTax ? 1m + (taxRate / 100m) : 1m;
    decimal ToDisplayPrice(decimal net) => CurrencyService.Round(net * taxMultiplier * displayContext.ExchangeRate, displayContext.CurrencyCode);
    string FormatPrice(decimal amt) => $"{displayContext.CurrencySymbol}{amt.ToString($"N{displayContext.DecimalPlaces}")}";
    var displayPrice = ToDisplayPrice(Model.Price);
}

<h1>@Model.ProductRoot.RootName</h1>
<span class="price">@FormatPrice(displayPrice)</span>
@if (Model.OnSale && Model.PreviousPrice.HasValue) { <del>@FormatPrice(ToDisplayPrice(Model.PreviousPrice.Value))</del> }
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

### 4. Interactive Variant Config & Add to Basket

Pre-calculate `displayPrice` and `formattedDisplayPrice` server-side for every variant so client JS never duplicates tax/FX math:

```html
@{
    var configJson = System.Text.Json.JsonSerializer.Serialize(new
    {
        productRootId = Model.ProductRoot.Id.ToString(),
        selectedVariantId = Model.SelectedVariant.Id.ToString(),
        variants = Model.AllVariants.Select(v =>
        {
            var dp = ToDisplayPrice(v.Price);
            return new { id = v.Id.ToString(), name = v.Name, displayPrice = dp, formattedDisplayPrice = FormatPrice(dp), sku = v.Sku, variantOptionsKey = v.VariantOptionsKey, url = Model.GetVariantUrl(v) };
        }),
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
    const res = await fetch('/api/merchello/storefront/basket/add', {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ productId: e.currentTarget.dataset.variantId, quantity: 1, addons: [] })
    });
    const r = await res.json();
    document.getElementById('basket-status').textContent = r.success
        ? `Added! Basket now has ${r.itemCount} item(s) (${r.formattedTotal}).` : r.message;
});
</script>
```

!!! warning "#1 Gotcha: Pass `SelectedVariant.Id`, NOT `ProductRoot.Id`"
    `POST /api/merchello/storefront/basket/add` requires the purchasable **`Product.Id`** (e.g., `Model.SelectedVariant.Id`, optional `addons: [{ optionId, valueId }]`). Passing `ProductRoot.Id` fails with `400 Bad Request`.

## SEO Meta Tags, Partials & Multiple Views

Render SEO/Open Graph tags in `@section Head` (`Model.MetaTitle`, `Model.MetaDescription`, `Model.CanonicalUrl`, `og:title`, `og:type="product"`, `product:price:amount`, `product:price:currency`), and pass precomputed values to partials via `ViewDataDictionary` to avoid duplicate service calls.

Add extra templates under `~/Views/Products/` (e.g., `Gallery.cshtml`, `Digital.cshtml`) and select them via `ProductRoot.ViewAlias` (leaving **Default (auto)** renders `Default.cshtml`; `_`-prefixed files like `_ProductGallery.cshtml` or `_ViewImports.cshtml` are excluded from the selector).

## `MerchelloProductViewModel` Reference

| Group | Members | Notes |
| --- | --- | --- |
| **Identity & URLs** | `ProductRoot`, `ProductUrl`, `SelectedVariantUrl` | `ProductUrl` is `/{RootUrl}`; `SelectedVariantUrl` omits segment for default variant |
| **Pricing (raw net)** | `Price`, `PreviousPrice`, `OnSale` | Store-currency net values from `SelectedVariant`; convert via `StorefrontDisplayContext` |
| **Stock (raw)** | `TotalStock`, `AvailableForPurchase`, `TrackStock` | `TotalStock` ignores region filtering; use `GetProductAvailabilityAsync()` |
| **Media** | `Images` (`IReadOnlyList<string>`) | Variant `Images` + `RootImages` (unless `ExcludeRootProductImages = true`) |
| **SEO** | `MetaTitle`, `MetaDescription`, `CanonicalUrl` | `MetaTitle` falls back from `PageTitle` to `RootName` |
| **Variants & Options** | `SelectedVariant`, `AllVariants`, `VariantOptions`, `AddOnOptions`, `GetVariantUrl(v)`, `IsVariantSelected(v)` | Splits `ProductOptions` by `IsVariant` |
| **Element Properties** | `Content` (`IPublishedContent`), `Properties` | Typed access via `Model.Content.Value<T>("alias")` |

## Next Steps

- [Price Display](../storefront/price-display.md) · [Product Availability](../storefront/product-availability.md)
- [Storefront API](../api/storefront-api.md): mini-cart updates, quantity changes, and shipping estimates
- [Element Type Properties](./element-type-properties.md) · [Variants, Options, and Add-ons](./variants-and-options.md)
