# Storefront Razor Views, Widgets & Headless APIs

## 1. Gross & Net-Safe Product View (`~/Views/Products/Default.cshtml`)

Product views receive `MerchelloProductViewModel`. Never render raw `Model.Price` or `Model.TotalStock`, and **never** multiply `Model.Price` by `(1 + taxRate / 100m)` when `displayContext.CatalogPricesIncludeTax == true` (catalog prices already include tax — multiplying again double-taxes shoppers!).

Use `IPriceResolutionService.ResolveProductPriceAsync(...)` when Markets / Fixed Per-Currency Price Lists / B2B Member Group tiers apply, and `DisplayPriceExtensions.GetDisplayPriceAsync(...)` for gross/net-safe tax & FX conversion:

```html
@model MerchelloProductViewModel
@inherits UmbracoViewPage<MerchelloProductViewModel>
@using Merchello.Core.Markets.Models
@using Merchello.Core.Markets.Services.Interfaces
@using Merchello.Core.Products.Extensions
@using Merchello.Extensions
@inject Merchello.Core.Storefront.Services.Interfaces.IStorefrontContextService StorefrontContext
@inject Merchello.Core.Accounting.Services.Interfaces.ITaxService TaxService
@inject Merchello.Core.Shared.Services.Interfaces.ICurrencyService CurrencyService
@inject IPriceResolutionService PriceResolution
@inject Merchello.Services.IRichTextRenderer RichTextRenderer
@inject Umbraco.Cms.Core.PublishedCache.IPublishedMediaCache MediaCache
@{
    Layout = "~/Views/Website.cshtml";
    var ct = Context.RequestAborted;
    var displayContext = await StorefrontContext.GetDisplayContextAsync(ct);

    // 1. Check Market / Fixed Price List / B2B Member Group pricing first (zero reverse-FX drift)
    var resolved = await PriceResolution.ResolveProductPriceAsync(new PriceResolutionRequest
    {
        ProductId = Model.SelectedVariant.Id,
        BasePriceInStoreCurrency = Model.Price,
        CompareAtPriceInStoreCurrency = Model.PreviousPrice,
        StoreCurrencyCode = displayContext.StoreCurrencyCode,
        TargetCurrencyCode = displayContext.CurrencyCode,
        CountryCode = displayContext.TaxCountryCode,
        StorePricesIncludeTax = displayContext.CatalogPricesIncludeTax
    }, ct);

    // 2. Apply tax display safely (NEVER multiply by 1 + taxRate/100m when prices already include tax)
    decimal displayAmount;
    if (resolved.IsFixedPresentmentOverride)
    {
        var taxRate = (displayContext.DisplayPricesIncTax || resolved.PricesIncludeTax) && Model.ProductRoot.TaxGroupId is Guid tgId && tgId != Guid.Empty
            ? await TaxService.GetApplicableRateAsync(tgId, displayContext.TaxCountryCode, displayContext.TaxRegionCode, ct)
            : 0m;
        var adjusted = resolved.PricesIncludeTax
            ? (displayContext.DisplayPricesIncTax || taxRate <= 0m ? resolved.UnitPrice : resolved.UnitPrice / (1m + (taxRate / 100m)))
            : (displayContext.DisplayPricesIncTax ? resolved.UnitPrice * (1m + (taxRate / 100m)) : resolved.UnitPrice);
        displayAmount = CurrencyService.Round(adjusted, displayContext.CurrencyCode);
    }
    else
    {
        // Handles both CatalogPricesIncludeTax (gross) and net catalogs + FX conversion
        displayAmount = (await Model.SelectedVariant.GetDisplayPriceAsync(displayContext, TaxService, CurrencyService, ct)).Amount;
    }

    var formattedPrice = $"{displayContext.CurrencySymbol}{displayAmount.ToString($"N{displayContext.DecimalPlaces}")}";
    var availability = await StorefrontContext.GetProductAvailabilityAsync(Model.SelectedVariant, 1, ct);
    var images = Model.Images.ToMedia(MediaCache).ToList();
}

<article class="product-page">
    <h1>@Model.LocalizedRootName</h1>
    <p class="price">@formattedPrice</p>
    @if (availability.CanShipToLocation && availability.HasStock)
    {
        <button type="button" onclick="addToBasket('@Model.SelectedVariant.Id', 1)">Add to Basket</button>
    }
    else
    {
        <p class="out-of-stock">Currently unavailable for @displayContext.TaxCountryCode</p>
    }
    @if (!string.IsNullOrEmpty(Model.LocalizedDescription))
    {
        <div class="description">@Model.LocalizedDescription.ToTipTapHtml(RichTextRenderer)</div>
    }
</article>

<script>
async function addToBasket(productId, quantity) {
    const res = await fetch('/api/merchello/storefront/basket/add', {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ productId, quantity })
    });
    if (!res.ok) throw new Error('Failed to add to basket');
    return res.json();
}
</script>
```

> Emit `<link rel="alternate" hreflang="@alt.Culture" href="@alt.Url" />` from `Model.AlternateUrls` in `<head>` for multi-language SEO.

## 2. Drop-In Storefront Web Components (Zero CDN)

```html
<script type="module" src="/App_Plugins/Merchello/js/storefront/mini-cart.js"></script>
<merchello-mini-cart checkout-url="/checkout" show-trigger></merchello-mini-cart>

<script type="module" src="/App_Plugins/Merchello/js/storefront/account-portal.js"></script>
<merchello-account-portal login-url="/login" checkout-url="/checkout"></merchello-account-portal>
```

Both support optional `api-base` for cross-origin headless sites.

## 3. Storefront, Catalog, Account & Checkout REST APIs

All 13 public controllers share `/umbraco/swagger/merchello-storefront/swagger.json` and honor optional **`X-Merchello-Store`** (multi-store key/ID) and **`Accept-Language`** (culture) headers:

- **Catalog & Search (`/api/merchello/storefront/catalog/*`, backed by `ISearchProvider`):** `GET products`, `products/{*slugOrId}`, `collections`, `collections/{slug}/products`, `product-types`, `filters`, `search`, `search/suggest`.
- **Basket & Context (`/api/merchello/storefront/*`):** `GET context`, `localization`, `products/{productId}/availability`; `POST currency`, `shipping/country`; `GET basket`, `basket/count`, `POST basket/add`, `basket/update`, `basket/clear`, `DELETE basket/{lineItemId}`.
- **Customer Account (`/api/merchello/account/*`, Member-authenticated):** `GET`/`PUT profile`; `GET orders`, `orders/{id}`, `POST orders/{id}/reorder`; `GET`/`POST`/`PUT`/`DELETE addresses` (`+ set-default`); `GET gift-cards`, `downloads`, `payment-methods`; `GET subscriptions`, `subscriptions/{id}`, `POST subscriptions/{id}/{cancel|pause|resume|portal}`.
- **Checkout:** Built-in SPA at `/checkout` (`EnableCheckout = true`); headless API at `/api/merchello/checkout/*`.

## 4. Multi-Currency & Gross Pricing Invariants

- Basket amounts stay in **store currency**; fixed `PriceListEntry` overrides persist `PresentmentUnitPriceOverride` + `PriceListId` + `MarketId` for zero FX rounding drift.
- Exchange rate is presentment-to-store (`1.25` ⇒ `1 GBP = 1.25 USD`): **display multiplies** (`storeAmount * exchangeRate`), **invoice creation divides** (`storeAmount / exchangeRate`). Never charge from display amounts.
- Under `CatalogPricesIncludeTax == true`, back out VAT via `net = Round(gross / (1 + rate))`, `tax = gross - net`; for `Customer.TaxExempt == true`, Merchello strips embedded home VAT automatically during checkout calculation.
