---
description: Render tax-inclusive and multi-currency product prices in Merchello Razor views and JavaScript storefronts without duplicating money math or breaking rounding.
---

# Price Display and Tax-Inclusive Pricing

Product prices in Merchello's database are always stored as **net amounts in your store currency**. When rendering a storefront page, `StorefrontDisplayContext` handles two layers on top of that net price:

1. **Tax-inclusive display** (for regions like the UK, EU, AU, and NZ where shoppers expect VAT/GST included).
2. **Multi-currency display** (converting store currency to the shopper's selected currency on the fly).

## The Display Pipeline

```mermaid
flowchart LR
    Net["Net Price<br/>(Store Currency)"] --> Tax["Apply Tax Rate<br/>(if DisplayPricesIncTax)"]
    Tax --> FX["Multiply by ExchangeRate<br/>(Store → Customer)"]
    FX --> Round["ICurrencyService.Round()"]
    Round --> Fmt["Format with Symbol<br/>&amp; DecimalPlaces"]
```

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Tax-Inclusive Multi-Currency Product Cards](../assets/screenshots/storefront-home.png){ loading=lazy }

<figcaption><strong>Storefront Price Display:</strong> Header country/currency switcher paired with real-time tax-inclusive pricing (<code>$23.99 inc. 20.0% VAT</code>) computed via <code>StorefrontDisplayContext</code>.</figcaption>
</figure>

!!! note "Configuring tax-inclusive display"
    `DisplayPricesIncTax` defaults to `false` (net pricing) and is configured automatically during the first-run Setup Wizard based on your store's country preset (for example, `true` for UK/EU/AU/NZ and `false` for US/CA). You can toggle it anytime under **Merchello → Settings** (see [Store Settings](../store-configuration/store-settings.md)).

## Rendering Prices in Razor

Combine `IStorefrontContextService`, `ITaxService`, and `ICurrencyService` to calculate and format customer-facing prices (based on the starter site's [Default.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Products/Default.cshtml#L23-L79)):

```csharp
var displayContext = await StorefrontContext.GetDisplayContextAsync();

decimal taxRate = 0m;
if (displayContext.DisplayPricesIncTax && productRoot.TaxGroupId != Guid.Empty)
{
    taxRate = await TaxService.GetApplicableRateAsync(
        productRoot.TaxGroupId,
        displayContext.TaxCountryCode,
        displayContext.TaxRegionCode);
}

var taxMultiplier = displayContext.DisplayPricesIncTax ? 1m + (taxRate / 100m) : 1m;
var includesTax = displayContext.DisplayPricesIncTax && taxRate > 0;

decimal CalculateDisplayPrice(decimal netPrice)
{
    var priceWithTax = netPrice * taxMultiplier;
    return CurrencyService.Round(
        priceWithTax * displayContext.ExchangeRate,
        displayContext.CurrencyCode);
}

var displayPrice = CalculateDisplayPrice(product.Price);
var formattedPrice = $"{displayContext.CurrencySymbol}{displayPrice.ToString($"N{displayContext.DecimalPlaces}")}";
```

`ICurrencyService.Round()` applies the currency's decimal precision (`0` for JPY, `3` for BHD, `2` by default) using `MerchelloSettings.DefaultRounding`.

!!! tip "Avoid copy-pasting pricing logic across views"
    If you render prices in product cards, search results, quick-view modals, and product detail pages, extract the snippet above into a shared Razor `@helper` / static extension or an ASP.NET Core `ViewComponent` (for example, `<vc:product-price product="product" />`). `GetDisplayContextAsync()` is already cached per HTTP request, so calling it inside a ViewComponent adds zero extra database queries.

## Tax-Inclusive vs. Net Display

| Setting | Price Shown | Typical Use |
|---------|-------------|-------------|
| `DisplayPricesIncTax = true` *(DB default)* | Gross price including VAT/GST | B2C UK, EU, AU/NZ storefronts |
| `DisplayPricesIncTax = false` | Net price (tax added at checkout) | B2B, US/Canada storefronts |

Show a clear tax cue next to the price when VAT/GST is included:

```razor
<span class="price">@formattedPrice</span>
@if (includesTax)
{
    <span class="text-sm text-gray-500">inc. VAT</span>
}
```

## Multi-Currency Display

Display conversion multiplies by `StorefrontDisplayContext.ExchangeRate` (**store → customer** direction):

```text
Store currency: GBP   | Customer currency: USD
Display rate (GBP → USD): 1.25  →  20.00 GBP * 1.25 = $25.00 USD
Invoice rate (USD → GBP): 0.80  →  20.00 GBP / 0.80 = $25.00 USD
```

!!! warning "Never charge from display amounts"
    Display conversion is for presentation only. When checkout creates an invoice, Merchello locks the presentment-to-store `PricingExchangeRate` and divides (`storeAmount / PricingExchangeRate`). See [Multi-Currency Overview](../multi-currency/multi-currency-overview.md).

## Pre-Calculating Variant Prices for JavaScript

When building an interactive variant picker, pre-calculate display prices and formatted strings for every variant server-side so your browser JavaScript simply swaps strings instead of re-implementing tax and currency math:

```csharp
var variantData = viewModel.AllVariants.Select(v =>
{
    var price = CalculateDisplayPrice(v.Price);
    var prev = v.PreviousPrice.HasValue ? CalculateDisplayPrice(v.PreviousPrice.Value) : (decimal?)null;
    return new
    {
        v.Id,
        DisplayPrice = price,
        FormattedDisplayPrice = $"{displayContext.CurrencySymbol}{price.ToString($"N{displayContext.DecimalPlaces}")}",
        DisplayPreviousPrice = prev,
        FormattedDisplayPreviousPrice = prev.HasValue
            ? $"{displayContext.CurrencySymbol}{prev.Value.ToString($"N{displayContext.DecimalPlaces}")}"
            : null
    };
});
```

## Formatting Currencies

- **Server-side (C#/Razor):** Use `ICurrencyService.FormatAmount(amount, displayContext.CurrencyCode)` or `$"{displayContext.CurrencySymbol}{price.ToString($"N{displayContext.DecimalPlaces}")}"`.
- **Storefront & Headless JavaScript:** Prefer the pre-formatted strings already returned on Merchello API DTOs (`formattedDisplayPrice`, `formattedDisplayTotal`, `formattedDisplayLineTotal`). When you must format a dynamic client-side total (for example, base price + add-on price), use the browser's built-in `Intl.NumberFormat`:

```javascript
function formatPrice(amount, currencyCode, locale = navigator.language) {
    return new Intl.NumberFormat(locale, {
        style: 'currency',
        currency: currencyCode
    }).format(amount);
}
```

- **Umbraco Backoffice UI TypeScript extensions only:** Import `formatCurrency` / `formatNumber` from `@shared/utils/formatting.js` (not available on the public storefront).

!!! warning "Avoid JavaScript `.toFixed()`"
    Never use `.toFixed(2)` for currency formatting — it breaks zero-decimal (JPY) and three-decimal (BHD) currencies, drops locale separators, and exposes floating-point rounding quirks.

## Stock Count Display

Whether to expose exact numeric stock counts is controlled by `ShowStockLevels` (default **`true`** in Backoffice Store Settings on fresh installs, `false` fallback in `appsettings.json`) and returned on `ProductLocationAvailability.ShowStockLevels` rather than `StorefrontDisplayContext`. See [Product Availability](./product-availability.md).

## Next Steps

- [Product Availability](./product-availability.md) — show accurate, region-aware stock badges
- [Basket Service (C#)](../shopping/basket-service.md) — calculate cart totals and discounts server-side
- [Multi-Currency Overview](../multi-currency/multi-currency-overview.md) — exchange rate providers and invoice rate locking
