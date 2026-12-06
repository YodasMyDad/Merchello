# Building Product Views

Product views are Razor `.cshtml` templates in `~/Views/Products/` selected by `ProductRoot.ViewAlias`. Each view receives a `MerchelloProductViewModel`. See the starter site's [Default.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Products/Default.cshtml) for a full reference implementation.

## Minimal View

Views must declare both `@model` and `@inherits` for Umbraco layout compatibility:

```html
@model MerchelloProductViewModel
@inherits UmbracoViewPage<MerchelloProductViewModel>
@{
    Layout = "~/Views/Website.cshtml";
}

<h1>@Model.ProductRoot.RootName</h1>
<p>@Model.SelectedVariant.Sku — @Model.Price</p>
```

## `MerchelloProductViewModel` Reference

| Group | Members | Notes |
|-------|---------|-------|
| **Identity & URLs** | `ProductRoot`, `ProductUrl`, `SelectedVariantUrl` | `ProductUrl` is `/{RootUrl}`; `SelectedVariantUrl` omits variant segment for default variant |
| **Pricing (raw net)** | `Price`, `PreviousPrice`, `OnSale` | Store-currency net values from `SelectedVariant`; convert for display below |
| **Stock (raw)** | `TotalStock`, `AvailableForPurchase`, `TrackStock` | `TotalStock` sums `ProductWarehouses.Stock` across all warehouses (unreserved, non-location-filtered); use `GetProductAvailabilityAsync()` for storefront display |
| **Media** | `Images` (`IReadOnlyList<string>`) | Variant `Images` + `RootImages` (unless `ExcludeRootProductImages` is `true`) |
| **SEO** | `MetaTitle`, `MetaDescription`, `CanonicalUrl` | `MetaTitle` falls back from `PageTitle` to `RootName` |
| **Variants & Options** | `SelectedVariant`, `AllVariants`, `VariantOptions`, `AddOnOptions`, `GetVariantUrl(v)`, `IsVariantSelected(v)` | Splits `ProductOptions` by `IsVariant` |
| **Element Properties** | `Content` (`IPublishedContent`), `Properties` | Use `Model.Content.Value<T>("alias")` for typed access |

## Displaying Prices with Tax and Currency

`Model.Price` is a net price in store currency. Combine `IStorefrontContextService`, `ITaxService`, and `ICurrencyService` for customer-facing prices ([Default.cshtml#L23](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Products/Default.cshtml#L23)):

> **Invariant:** Stored prices never change when display currency changes. Display multiplies (`amount * ExchangeRate`); checkout/invoice creation divides via the invoice conversion path. Never charge from display amounts. See [Storefront Context](../storefront/storefront-context.md) and [Price Display](../storefront/price-display.md).

```html
@inject Merchello.Core.Storefront.Services.Interfaces.IStorefrontContextService StorefrontContext
@inject Merchello.Core.Accounting.Services.Interfaces.ITaxService TaxService
@inject Merchello.Core.Shared.Services.Interfaces.ICurrencyService CurrencyService

@{
    var displayContext = await StorefrontContext.GetDisplayContextAsync();

    decimal taxRate = 0m;
    if (displayContext.DisplayPricesIncTax && Model.ProductRoot.TaxGroupId != Guid.Empty)
    {
        taxRate = await TaxService.GetApplicableRateAsync(
            Model.ProductRoot.TaxGroupId,
            displayContext.TaxCountryCode,
            displayContext.TaxRegionCode);
    }

    var taxMultiplier = displayContext.DisplayPricesIncTax ? 1m + (taxRate / 100m) : 1m;
    var includesTax = displayContext.DisplayPricesIncTax && taxRate > 0;

    decimal CalculateDisplayPrice(decimal netPrice) =>
        CurrencyService.Round(netPrice * taxMultiplier * displayContext.ExchangeRate, displayContext.CurrencyCode);

    var displayPrice = CalculateDisplayPrice(Model.Price);
    var priceFormat = $"N{displayContext.DecimalPlaces}";
}

<span class="price">@displayContext.CurrencySymbol@displayPrice.ToString(priceFormat)</span>
@if (Model.OnSale && Model.PreviousPrice.HasValue)
{
    var displayPreviousPrice = CalculateDisplayPrice(Model.PreviousPrice.Value);
    <span class="previous-price">@displayContext.CurrencySymbol@displayPreviousPrice.ToString(priceFormat)</span>
}
```

`StorefrontDisplayContext` carries 11 fields: `CurrencyCode`, `CurrencySymbol`, `DecimalPlaces`, `ExchangeRate` (store-to-presentment), `StoreCurrencyCode`, `DisplayPricesIncTax`, `TaxCountryCode`, `TaxRegionCode`, `IsShippingTaxable`, `ShippingTaxRate`, and `ShippingTaxMode` (resolved via `ITaxProviderManager.GetShippingTaxConfigurationAsync()`).

## Rendering Images and Rich Text

Resolve Umbraco media GUID strings with `ToMedia()`, and TipTap JSON descriptions with `ToTipTapHtml()`:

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

## Stock Availability

Use `IStorefrontContextService.GetProductAvailabilityAsync()` instead of `Model.TotalStock` so availability accounts for customer shipping region, warehouse eligibility, and reserved stock:

```html
@inject Microsoft.Extensions.Options.IOptions<Merchello.Core.Shared.Models.MerchelloSettings> Settings
@{
    var settings = Settings.Value;
    var availability = await StorefrontContext.GetProductAvailabilityAsync(Model.SelectedVariant, quantity: 1);
    var inStock = availability.CanShipToLocation && availability.HasStock;
    var isLowStock = Model.TrackStock
        && availability.AvailableStock > 0
        && availability.AvailableStock <= settings.LowStockThreshold;
}

@if (inStock)
{
    <span class="badge bg-success">In Stock</span>
    @if (isLowStock) { <span class="text-warning">Low Stock</span> }
    @if (availability.ShowStockLevels) { <span>@availability.AvailableStock available</span> }
}
else if (!availability.CanShipToLocation)
{
    <span class="badge bg-secondary">Not available in your region</span>
}
else
{
    <span class="badge bg-danger">Out of Stock</span>
}
```

See [Product Availability](../storefront/product-availability.md) for location-aware stock rules.

## Interactive Variant Selectors

Serialize variant and option data to JSON for your frontend framework (the starter site uses Alpine.js, but React, Vue, or vanilla JS work identically):

```html
@{
    var config = new
    {
        productId = Model.ProductRoot.Id.ToString(),
        selectedVariantId = Model.SelectedVariant.Id.ToString(),
        variants = Model.AllVariants.Select(v => new
        {
            id = v.Id.ToString(),
            name = v.Name,
            price = v.Price,
            sku = v.Sku,
            variantOptionsKey = v.VariantOptionsKey,
            url = Model.GetVariantUrl(v)
        }).ToList(),
        variantOptions = Model.VariantOptions.OrderBy(o => o.SortOrder).Select(o => new
        {
            name = o.Name,
            alias = o.Alias ?? o.Id.ToString(),
            uiType = o.OptionUiAlias ?? "dropdown",
            values = o.ProductOptionValues.Select(v => new
            {
                id = v.Id.ToString(),
                name = v.Name,
                hexValue = v.HexValue
            }).ToList()
        }).ToList()
    };
    var configJson = System.Text.Json.JsonSerializer.Serialize(config);
}

<div x-data='productPage(@Html.Raw(configJson))'>...</div>
```

## SEO Meta Tags and Partials

Render SEO metadata in `@section Head` and split complex layouts into partials ([Default.cshtml#L261](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Products/Default.cshtml#L261)):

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
    <meta property="product:price:amount" content="@Model.Price" />
    <meta property="product:price:currency" content="@settings.StoreCurrencyCode" />
}

<div class="row">
    @await Html.PartialAsync("~/Views/Products/Partials/_ProductGallery.cshtml", Model)
    @await Html.PartialAsync("~/Views/Products/Partials/_ProductPurchasePanel.cshtml", Model,
        new ViewDataDictionary(ViewData)
        {
            ["Settings"] = settings,
            ["DisplayContext"] = displayContext,
            ["IncludesTax"] = includesTax,
            ["SsrDisplayPrice"] = displayPrice
        })
</div>
```

## Multiple Views

Add additional `.cshtml` files under `~/Views/Products/` (e.g., `Gallery.cshtml`, `Digital.cshtml`) and assign the matching `ViewAlias` per product root in the backoffice.

## Next Steps

- [Product Page Routing](./product-routing.md) -- URL-to-view pipeline
- [Element Type Properties](./element-type-properties.md) -- custom Umbraco properties on products
- [Variants, Options, and Add-ons](./variants-and-options.md) -- option configuration and pre-selection
