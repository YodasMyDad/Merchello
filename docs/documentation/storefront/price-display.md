# Price Display and Tax-Inclusive Pricing

Storefront price rendering combines tax-inclusive pricing, multi-currency display conversion, and currency-specific rounding through `StorefrontDisplayContext`.

## The Display Pipeline

```text
Net Price (store currency)
  -> Apply tax (if DisplayPricesIncTax = true)
  -> Multiply by StorefrontDisplayContext.ExchangeRate (store -> customer)
  -> Round via ICurrencyService.Round()
  -> Format with CurrencySymbol and DecimalPlaces
```

`DisplayPricesIncTax` (default `false`) is configured in store settings (via `IMerchelloStoreSettingsService` with fallback to `MerchelloSettings.DisplayPricesIncTax`) and exposed on `StorefrontDisplayContext`. Product prices in the database always remain **net amounts in store currency**.

## Reference Pattern (Starter Site)

From [Views/Products/Default.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Products/Default.cshtml#L23-L79):

```csharp
var displayContext = await StorefrontContext.GetDisplayContextAsync();

decimal taxRate = 0m;
if (displayContext.DisplayPricesIncTax && productRoot.TaxGroupId is Guid taxGroupId)
{
    taxRate = await TaxService.GetApplicableRateAsync(
        taxGroupId,
        displayContext.TaxCountryCode,
        displayContext.TaxRegionCode);
}

var taxMultiplier = displayContext.DisplayPricesIncTax ? 1 + (taxRate / 100m) : 1m;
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

`ICurrencyService.Round()` applies the currency's decimal precision (e.g. `0` for JPY, `3` for BHD, `2` by default) using `MerchelloSettings.DefaultRounding`.

## Tax-Inclusive vs Net Display

| Setting | Price Shown | Typical Use |
|---------|-------------|-------------|
| `DisplayPricesIncTax = false` | Net price only | B2B, US/Canada storefronts |
| `DisplayPricesIncTax = true` | Gross price including VAT/GST | B2C EU, UK, AU/NZ storefronts |

```razor
@if (includesTax)
{
    <span class="text-sm text-gray-500">inc. VAT</span>
}
```

## Multi-Currency Display

Display conversion happens on the fly using `StorefrontDisplayContext.ExchangeRate` (**store → customer** direction):

```text
Store currency: GBP   | Customer currency: USD
Display rate (GBP -> USD): 1.25  ->  20.00 GBP * 1.25 = $25.00 USD
Invoice rate (USD -> GBP): 0.80  ->  20.00 GBP / 0.80 = $25.00 USD
```

> **Warning:** Never charge a customer from display amounts. Display multiplies by the store-to-customer rate; invoice creation locks the presentment-to-store `PricingExchangeRate` and divides (`storeAmount / PricingExchangeRate`). See [Multi-Currency Overview](../multi-currency/multi-currency-overview.md).

## Variant Pricing

Pre-calculate display prices for every variant server-side so client JavaScript can switch prices immediately when options change without duplicating tax or rounding math:

```csharp
var variantData = viewModel.AllVariants.Select(v => new
{
    v.Id,
    DisplayPrice = CalculateDisplayPrice(v.Price),
    DisplayPreviousPrice = v.PreviousPrice.HasValue
        ? CalculateDisplayPrice(v.PreviousPrice.Value)
        : (decimal?)null
});
```

## Formatting Currencies

- **Server-side (C#/Razor):** Use `ICurrencyService.FormatAmount(amount, displayContext.CurrencyCode)` or `$"{displayContext.CurrencySymbol}{price.ToString($"N{displayContext.DecimalPlaces}")}"`.
- **Checkout / storefront JS:** Use `formatCurrency(value, symbol, decimals)` or `formatCurrencyLocale(value, locale, currencyCode)` from `/App_Plugins/Merchello/js/checkout/utils/formatters.js` (or `Intl.NumberFormat`).
- **Backoffice TypeScript:** Import `formatCurrency` / `formatNumber` from `@shared/utils/formatting.js`:

```typescript
import { formatCurrency } from "@shared/utils/formatting.js";

const formatted = formatCurrency(amount, currencyCode, currencySymbol);
```

> **Warning:** Never use JavaScript `.toFixed()` for prices — it suffers from floating-point rounding discrepancies and omits locale/currency formatting.

## Stock Count Display

Whether to expose numeric stock counts is controlled by store settings (`MerchelloSettings.ShowStockLevels`, default `false`) and returned on `ProductLocationAvailability.ShowStockLevels` (not on `StorefrontDisplayContext`). See [Product Availability](product-availability.md):

```csharp
var availability = await StorefrontContext.GetProductAvailabilityAsync(product, 1, ct);
// Use availability.ShowStockLevels and availability.AvailableStock
```
