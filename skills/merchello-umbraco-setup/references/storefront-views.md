# Storefront Razor Views & Headless API Patterns

## 1. Product Page View (`~/Views/Products/Default.cshtml`)

Every Merchello product view receives `MerchelloProductViewModel`. Never display raw `Model.Price` (net store currency) or `Model.TotalStock` directly — always compute customer-aware price and location-aware availability through Merchello's services:

```html
@model MerchelloProductViewModel
@inherits UmbracoViewPage<MerchelloProductViewModel>
@using Merchello.Extensions
@inject Merchello.Core.Storefront.Services.Interfaces.IStorefrontContextService StorefrontContext
@inject Merchello.Core.Accounting.Services.Interfaces.ITaxService TaxService
@inject Merchello.Core.Shared.Services.Interfaces.ICurrencyService CurrencyService
@inject Merchello.Services.IRichTextRenderer RichTextRenderer
@inject Umbraco.Cms.Core.PublishedCache.IPublishedMediaCache MediaCache
@{
    Layout = "~/Views/Website.cshtml";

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
    string FormatPrice(decimal amount) =>
        $"{displayContext.CurrencySymbol}{amount.ToString($"N{displayContext.DecimalPlaces}")}";

    var availability = await StorefrontContext.GetProductAvailabilityAsync(Model.SelectedVariant, quantity: 1);
    var images = Model.Images.ToMedia(MediaCache).ToList();
}

<article class="product-page">
    <h1>@Model.ProductRoot.RootName</h1>
    <p class="price">@FormatPrice(ToDisplayPrice(Model.Price))</p>

    @if (availability.CanShipToLocation && availability.HasStock)
    {
        <button type="button" onclick="addToBasket('@Model.SelectedVariant.Id', 1)">Add to Basket</button>
    }
    else
    {
        <p class="out-of-stock">Currently unavailable for @displayContext.TaxCountryCode</p>
    }

    @if (!string.IsNullOrEmpty(Model.ProductRoot.Description))
    {
        <div class="description">@Model.ProductRoot.Description.ToTipTapHtml(RichTextRenderer)</div>
    }
</article>

<script>
async function addToBasket(productId, quantity) {
    const res = await fetch('/api/merchello/storefront/basket/add', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ productId, quantity })
    });
    if (!res.ok) throw new Error('Failed to add to basket');
    return res.json();
}
</script>
```

## 2. Storefront & Checkout REST Endpoints

- **Basket & Context:**
  - `GET /api/merchello/storefront/context` — current currency, country, exchange rate, tax display mode
  - `POST /api/merchello/storefront/currency` — switch shopper display currency
  - `POST /api/merchello/storefront/shipping/country` — switch shopper shipping country/region
  - `GET /api/merchello/storefront/basket`, `POST /api/merchello/storefront/basket/add`, `POST /api/merchello/storefront/basket/update`, `DELETE /api/merchello/storefront/basket/{lineItemId}`
- **Checkout:**
  - Built-in single-page checkout is mounted at `/checkout` automatically (`EnableCheckout = true`).
  - Headless SPAs can call `/api/merchello/checkout/*` (OpenAPI spec at `/umbraco/swagger/merchello-storefront/swagger.json`).

## 3. Multi-Currency Math Invariant

- Basket amounts remain in **store currency**; display amounts are computed on-the-fly.
- Exchange rate is presentment-to-store (e.g., `1.25` means `1 GBP = 1.25 USD`):
  - **Display:** `storeAmount * exchangeRate`
  - **Invoice conversion:** `storeAmount / exchangeRate` (handled automatically by Merchello's checkout service — never charge from display amounts).
