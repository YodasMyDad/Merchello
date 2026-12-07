---
description: Build Razor product views in Umbraco with MerchelloProductViewModel, including customer-aware pricing, images, rich text, stock badges, interactive variant selection, and Add to Basket JavaScript.
---

# Building Product Views

Product pages are standard Razor `.cshtml` templates placed in `~/Views/Products/` and matched by `ProductRoot.ViewAlias` (defaulting to `~/Views/Products/Default.cshtml`). Each view receives a `MerchelloProductViewModel`.

For a complete production example, browse the starter site's [Default.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Products/Default.cshtml).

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

### 1. Start with a Minimal `Default.cshtml`

Every product view must declare both `@model` and `@inherits UmbracoViewPage<MerchelloProductViewModel>` so Umbraco layouts, `Model.Content`, and view helpers work seamlessly:

```html
@model MerchelloProductViewModel
@inherits UmbracoViewPage<MerchelloProductViewModel>
@{
    Layout = "~/Views/Website.cshtml";
}

<h1>@Model.ProductRoot.RootName</h1>
<p>SKU: @Model.SelectedVariant.Sku</p>
```

### 2. Render Customer-Aware Prices

`Model.Price` is always the **net price in store currency**. Never display it raw. Use `IStorefrontContextService.GetDisplayContextAsync()`, `ITaxService`, and `ICurrencyService` so prices respect the shopper's currency, exchange rate, and tax-inclusive setting:

```html
@inject Merchello.Core.Storefront.Services.Interfaces.IStorefrontContextService StorefrontContext
@inject Merchello.Core.Accounting.Services.Interfaces.ITaxService TaxService
@inject Merchello.Core.Shared.Services.Interfaces.ICurrencyService CurrencyService

@{
    var displayContext = await StorefrontContext.GetDisplayContextAsync();

    var taxRate = displayContext.DisplayPricesIncTax && Model.ProductRoot.TaxGroupId != Guid.Empty
        ? await TaxService.GetApplicableRateAsync(
            Model.ProductRoot.TaxGroupId,
            displayContext.TaxCountryCode,
            displayContext.TaxRegionCode)
        : 0m;

    var taxMultiplier = displayContext.DisplayPricesIncTax ? 1m + (taxRate / 100m) : 1m;

    decimal ToDisplayPrice(decimal netPrice) =>
        CurrencyService.Round(netPrice * taxMultiplier * displayContext.ExchangeRate, displayContext.CurrencyCode);

    string FormatPrice(decimal displayAmount) =>
        $"{displayContext.CurrencySymbol}{displayAmount.ToString($"N{displayContext.DecimalPlaces}")}";

    var displayPrice = ToDisplayPrice(Model.Price);
}

<span class="price">@FormatPrice(displayPrice)</span>
@if (Model.OnSale && Model.PreviousPrice.HasValue)
{
    <del class="previous-price">@FormatPrice(ToDisplayPrice(Model.PreviousPrice.Value))</del>
}
```

See [Price Display](../storefront/price-display.md) for the full tax-inclusive pipeline, multi-currency rules, and a reusable helper/ViewComponent tip.

### 3. Render Images and Rich Text Descriptions

Product images are stored as Umbraco media GUID strings and resolved via `ToMedia(MediaCache)`. Built-in `ProductRoot.Description` stores TipTap JSON and renders via `ToTipTapHtml(RichTextRenderer)`:

```html
@using Merchello.Extensions
@using Umbraco.Cms.Core.Strings
@inject Umbraco.Cms.Core.PublishedCache.IPublishedMediaCache MediaCache
@inject Merchello.Services.IRichTextRenderer RichTextRenderer

@{
    var images = Model.Images.ToMedia(MediaCache).ToList();
    var elementDescription = Model.Content.Value<IHtmlEncodedString>("productDescription");
}

<div class="product-gallery">
    @foreach (var image in images)
    {
        <img src="@image.GetCropUrl(width: 800)" alt="@Model.ProductRoot.RootName" />
    }
</div>

@if (elementDescription != null) { @elementDescription }
@if (!string.IsNullOrEmpty(Model.ProductRoot.Description))
{
    @Model.ProductRoot.Description.ToTipTapHtml(RichTextRenderer)
}
```

### 4. Show Location-Aware Stock Badges

Always use `IStorefrontContextService.GetProductAvailabilityAsync()` instead of `Model.TotalStock` so the badge respects the customer's shipping region, warehouse eligibility, and reserved inventory. Read `LowStockThreshold` from runtime store settings (`IMerchelloStoreSettingsService`), not static `IOptions<MerchelloSettings>`, so backoffice changes take effect immediately:

```html
@inject Merchello.Core.Settings.Services.Interfaces.IMerchelloStoreSettingsService StoreSettingsService

@{
    var runtimeSettings = await StoreSettingsService.GetRuntimeSettingsAsync();
    var lowStockThreshold = runtimeSettings.Merchello.LowStockThreshold;

    var availability = await StorefrontContext.GetProductAvailabilityAsync(Model.SelectedVariant, quantity: 1);
    var inStock = availability.CanShipToLocation && availability.HasStock;
    var isLowStock = Model.TrackStock
        && availability.AvailableStock > 0
        && availability.AvailableStock <= lowStockThreshold;
}

@if (inStock)
{
    <span class="badge bg-success">In Stock</span>
    @if (isLowStock) { <span class="text-warning">Low Stock</span> }
    @if (availability.ShowStockLevels && Model.TrackStock) { <span>@availability.AvailableStock available</span> }
}
else if (!availability.CanShipToLocation)
{
    <span class="badge bg-secondary">@availability.StatusMessage</span>
}
else
{
    <span class="badge bg-danger">Out of Stock</span>
}
```

!!! tip "Always check `availability.HasStock`"
    Untracked products return `HasStock = true` with `AvailableStock = 0`. See [Product Availability](../storefront/product-availability.md) for all stock and region rules.

### 5. Serialize Variant Data for Interactive Switching

Pre-calculate `displayPrice` and `formattedDisplayPrice` server-side for every variant so client-side JavaScript can update prices instantly when a shopper picks another size or colour, without duplicating tax or currency math in the browser:

```html
@{
    var config = new
    {
        productRootId = Model.ProductRoot.Id.ToString(),
        selectedVariantId = Model.SelectedVariant.Id.ToString(),
        variants = Model.AllVariants.Select(v =>
        {
            var variantDisplayPrice = ToDisplayPrice(v.Price);
            return new
            {
                id = v.Id.ToString(),
                name = v.Name,
                displayPrice = variantDisplayPrice,
                formattedDisplayPrice = FormatPrice(variantDisplayPrice),
                sku = v.Sku,
                variantOptionsKey = v.VariantOptionsKey,
                url = Model.GetVariantUrl(v)
            };
        }).ToList(),
        variantOptions = Model.VariantOptions.OrderBy(o => o.SortOrder).Select(o => new
        {
            name = o.Name,
            alias = o.Alias ?? o.Id.ToString(),
            uiType = o.OptionUiAlias ?? "dropdown",
            values = o.ProductOptionValues.Select(val => new
            {
                id = val.Id.ToString(),
                name = val.Name,
                hexValue = val.HexValue
            }).ToList()
        }).ToList()
    };
    var configJson = System.Text.Json.JsonSerializer.Serialize(config);
}

<script id="product-config" type="application/json">@Html.Raw(configJson)</script>
```

### 6. Wire Up "Add to Basket" (Vanilla JavaScript)

Submit the selected variant to `POST /api/merchello/storefront/basket/add`. This works with vanilla JS, Alpine.js, HTMX, React, or any frontend stack:

```html
<button type="button" id="add-to-basket" data-variant-id="@Model.SelectedVariant.Id">
    Add to Basket
</button>
<p id="basket-status" role="status"></p>

<script>
document.getElementById('add-to-basket').addEventListener('click', async (event) => {
    const button = event.currentTarget;
    const response = await fetch('/api/merchello/storefront/basket/add', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
            productId: button.dataset.variantId, // Selected Product (variant) ID, NOT ProductRoot.Id!
            quantity: 1,
            addons: [] // Optional: [{ optionId: '...', valueId: '...' }]
        })
    });
    const result = await response.json();
    document.getElementById('basket-status').textContent = result.success
        ? `Added! Basket now has ${result.itemCount} item(s) (${result.formattedTotal}).`
        : result.message;
});
</script>
```

!!! warning "#1 Gotcha: Pass `SelectedVariant.Id`, NOT `ProductRoot.Id`"
    `POST /api/merchello/storefront/basket/add` expects the purchasable **`Product.Id`** (for example, `Model.SelectedVariant.Id` or the active variant's `id` after an option change). Passing `Model.ProductRoot.Id` fails validation with `400 Bad Request`.

## SEO Meta Tags, Partials, and Multiple Views

Render SEO and Open Graph tags in your layout's `@section Head` and break large product pages into partials (passing precomputed values via `ViewDataDictionary` to avoid duplicate service calls):

```html
@section Head {
    <title>@Model.MetaTitle</title>
    @if (!string.IsNullOrEmpty(Model.MetaDescription))
    {
        <meta name="description" content="@Model.MetaDescription" />
    }
    @if (!string.IsNullOrEmpty(Model.CanonicalUrl))
    {
        <link rel="canonical" href="@Model.CanonicalUrl" />
    }
    <meta property="og:title" content="@Model.MetaTitle" />
    <meta property="og:type" content="product" />
    <meta property="product:price:amount" content="@displayPrice" />
    <meta property="product:price:currency" content="@displayContext.CurrencyCode" />
}
```

To offer multiple layouts (such as `Gallery.cshtml` or `Digital.cshtml`), add extra `.cshtml` files under `~/Views/Products/` and select the matching **Product View** (`ProductRoot.ViewAlias`) in the backoffice. Leaving **Product View** on **Default (auto)** renders `~/Views/Products/Default.cshtml`, and Razor partial/special views prefixed with `_` (such as `_ProductGallery.cshtml` or `_ViewImports.cshtml`) are automatically excluded from the selector.

## `MerchelloProductViewModel` Reference

| Group | Members | Notes |
|-------|---------|-------|
| **Identity & URLs** | `ProductRoot`, `ProductUrl`, `SelectedVariantUrl` | `ProductUrl` is `/{RootUrl}`; `SelectedVariantUrl` omits the variant segment for the default variant |
| **Pricing (raw net)** | `Price`, `PreviousPrice`, `OnSale` | Store-currency net values from `SelectedVariant`; convert via `StorefrontDisplayContext` before display |
| **Stock (raw)** | `TotalStock`, `AvailableForPurchase`, `TrackStock` | `TotalStock` sums `ProductWarehouses.Stock` across all warehouses without region filtering; use `GetProductAvailabilityAsync()` for storefront display |
| **Media** | `Images` (`IReadOnlyList<string>`) | Variant `Images` + `RootImages` (unless `ExcludeRootProductImages` is `true`) |
| **SEO** | `MetaTitle`, `MetaDescription`, `CanonicalUrl` | `MetaTitle` falls back from `PageTitle` to `RootName` |
| **Variants & Options** | `SelectedVariant`, `AllVariants`, `VariantOptions`, `AddOnOptions`, `GetVariantUrl(v)`, `IsVariantSelected(v)` | Splits `ProductOptions` by `IsVariant` |
| **Element Properties** | `Content` (`IPublishedContent`), `Properties` | Use `Model.Content.Value<T>("alias")` for typed access |

## Next Steps

- [Price Display](../storefront/price-display.md): tax-inclusive pricing, multi-currency conversion, and formatting helpers
- [Product Availability](../storefront/product-availability.md): location-aware stock and warehouse rules
- [Basket API (JavaScript)](../shopping/basket-api.md): mini-cart updates, quantity changes, and shipping estimates
- [Element Type Properties](./element-type-properties.md): custom Umbraco properties on products
- [Variants, Options, and Add-ons](./variants-and-options.md): variant matrices and add-on configuration
