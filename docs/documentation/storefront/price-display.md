---
description: Render net, gross (tax-inclusive), and multi-currency product prices in Merchello Razor views and JavaScript storefronts without double-taxing or breaking rounding.
---

# Price Display and Tax-Inclusive Pricing

Merchello stores catalog prices in your **store currency** either **net** (`CatalogPricesIncludeTax = false`, default) or **gross / tax-inclusive** (`CatalogPricesIncludeTax = true`, configured via `MerchelloStore.PricesIncludeTax` in **Merchello → Store Settings → General & Policies → Store & Currency**). `StorefrontDisplayContext` pairs that catalog mode (including any active Market override) with customer-facing tax display (`DisplayPricesIncTax`) and live currency conversion.

## Display Pipeline

```mermaid
flowchart LR
    Base["Catalog Price\n(Store Currency: Net or Gross)"] --> Mode{"CatalogPricesIncludeTax?"}
    Mode -- "false (Net)" --> AddTax["Multiply by 1 + rate\n(if DisplayPricesIncTax)"]
    Mode -- "true (Gross)" --> KeepOrStrip["Keep gross if inc-tax;\nstrip VAT (gross / (1 + rate)) if net"]
    AddTax --> FX["Multiply by ExchangeRate\n(Store → Customer)"]
    KeepOrStrip --> FX
    FX --> Round["ICurrencyService.Round()"]
    Round --> Fmt["Format with Symbol & DecimalPlaces"]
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

## Gross vs. Net Pricing Modes

| Setting (`MerchelloStore` / `StorefrontDisplayContext`) | Behaviour |
|---------------------------------------------------------|-----------|
| `CatalogPricesIncludeTax = false`, `DisplayPricesIncTax = false` *(default)* | Net catalog prices displayed net; tax added at checkout (US/CA, B2B) |
| `CatalogPricesIncludeTax = false`, `DisplayPricesIncTax = true` | Net catalog prices multiplied by `1 + (taxRate / 100)` for display (UK/EU/AU/NZ B2C) |
| `CatalogPricesIncludeTax = true` (`MerchelloStore.PricesIncludeTax`) | Catalog prices already include tax (**never** multiply by `1 + rate` again!). `DisplayPricesIncTax` is forced `true` on `StorefrontDisplayContext`; VAT is backed out via `net = Round(gross / (1 + rate))`, `tax = gross - net` (discounts apply before VAT back-out) |
| `ShippingPricesIncludeTax = true` | Shipping rates are stored gross; `CalculateProportionalShippingTax` backs out embedded VAT |
| Active Market override (`Market.PricesIncludeTax` / `Market.ShippingPricesIncludeTax`) | When a destination country resolves to a configured Market that specifies `PricesIncludeTax` or `ShippingPricesIncludeTax`, that Market setting overrides the store default on `StorefrontDisplayContext` and during checkout |
| `Customer.TaxExempt = true` (B2B VAT stripping) | Under gross pricing, checkout strips embedded home VAT (`gross / (1 + homeRate)`, `tax = 0`) so exempt buyers never pay gross VAT. On storefront checkout, `TaxExempt` is granted **only** to authenticated member-linked customers (`MemberKey != null && basket.CustomerId == customer.Id`); Backoffice/Draft Orders remain unaffected. Note that when `GuestCheckoutPolicy` is set to **`GuestOnly`** (for non-digital, non-subscription baskets), checkout intentionally ignores member cookies, so `Customer.TaxExempt` does not apply during strict guest-only checkout. |

*Setup Wizard auto-selects `DisplayPricesIncTax` by country preset; change any time in **Merchello → Store Settings → General & Policies → Store & Currency** ([Store Settings](../store-configuration/store-settings.md)).*

## Rendering Prices in Razor

For most templates, use Merchello's built-in SSR `<merchello-price />` Razor widget—it handles **net**, **gross**, **Markets & Fixed Price Lists**, **Member Group / Customer Segment price tiers**, and **multi-currency conversion** automatically with zero boilerplate ([Customizable Razor Widgets](../widgets/razor-widgets.md)):

```razor
<merchello-price product="product" show-compare-at="true" show-tax-note="true" />
```

When writing custom C# or Razor formatting logic, use [`DisplayPriceExtensions`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Products/Extensions/DisplayPriceExtensions.cs) (`GetDisplayPriceAsync` and `GetDisplayPriceAdjustment`), which return `ProductDisplayPrice(Amount, CompareAtAmount, IncludesTax, TaxRate, TaxAmount, CurrencyCode, CurrencySymbol, DecimalPlaces)` without double-taxing:

!!! note "Scope of `DisplayPriceExtensions` vs. `IPriceResolutionService`"
    `DisplayPriceExtensions` resolves store-currency catalog prices, scheduled sale windows (`SaleStartUtc` / `SaleEndUtc`), gross/net tax math, and FX conversion (`ExchangeRate`). It does **not** apply Markets, Fixed Price Lists, Market rounding rules, or Member Group / Customer Segment tiers. Whenever your store uses Markets, Price Lists, or volume/member pricing, render with `<merchello-price />` or call `StorefrontWidgetPriceResolver` / `IPriceResolutionService` directly.

```csharp
var displayContext = await StorefrontContext.GetDisplayContextAsync();

// Works for both CatalogPricesIncludeTax = false (net) and true (gross)
var display = await product.GetDisplayPriceAsync(displayContext, TaxService, CurrencyService);
var formattedPrice = CurrencyService.FormatAmount(display.Amount, display.CurrencyCode);
// Also available: display.CompareAtAmount, display.IncludesTax, display.TaxRate, display.TaxAmount

// Add-on option price adjustment:
var addonDelta = DisplayPriceExtensions.GetDisplayPriceAdjustment(
    optionValue.PriceAdjustment, displayContext, display.TaxRate, CurrencyService);
```

```razor
<span class="price">@formattedPrice</span>
@if (display.IncludesTax)
{
    <span class="text-sm text-gray-500">inc. VAT</span>
}
```

`ICurrencyService.Round()` applies currency precision (`0` JPY, `3` BHD, `2` default) using `MerchelloSettings.DefaultRounding`. `GetDisplayContextAsync()` is cached per HTTP request so repeated `<merchello-price />` calls add zero extra DB queries.

## Multi-Currency & Variant Pre-Calculation

Display conversion multiplies by `StorefrontDisplayContext.ExchangeRate` (**store → customer**):

```text
Store currency: GBP   | Customer currency: USD
Display rate (GBP → USD): 1.25  →  20.00 GBP * 1.25 = $25.00 USD
Invoice rate (USD → GBP): 0.80  →  20.00 GBP / 0.80 = $25.00 USD
```

!!! warning "Never charge from display amounts"
    Display conversion is presentation-only. Invoice creation locks presentment-to-store `PricingExchangeRate` and divides (`storeAmount / PricingExchangeRate`), or charges the exact `PresentmentUnitPriceOverride` when a fixed `PriceListEntry` matches ([Multi-Currency Overview](../multi-currency/multi-currency-overview.md)).

For interactive variant pickers, pre-calculate display prices server-side sequentially (calling `GetDisplayPriceAsync` in a `foreach` loop—never `Task.WhenAll` over DB-touching services, which can corrupt `EFCoreScope` `AsyncLocal` state) so browser JS swaps formatted strings instead of duplicating tax/FX math:

```csharp
var variantData = new List<object>(viewModel.AllVariants.Count);
foreach (var v in viewModel.AllVariants)
{
    var p = await v.GetDisplayPriceAsync(displayContext, TaxService, CurrencyService);
    variantData.Add(new
    {
        v.Id,
        DisplayPrice = p.Amount,
        FormattedDisplayPrice = CurrencyService.FormatAmount(p.Amount, p.CurrencyCode),
        DisplayPreviousPrice = p.CompareAtAmount,
        FormattedDisplayPreviousPrice = p.CompareAtAmount.HasValue
            ? CurrencyService.FormatAmount(p.CompareAtAmount.Value, p.CurrencyCode)
            : null
    });
}
```

## Currency Formatting & Stock Display

- **C#/Razor:** `ICurrencyService.FormatAmount(amount, displayContext.CurrencyCode)` or `$"{displayContext.CurrencySymbol}{price.ToString($"N{displayContext.DecimalPlaces}")}"`.
- **Storefront / Headless JS:** Prefer pre-formatted DTO strings (`formattedDisplayPrice`, `formattedDisplayTotal`, `formattedDisplayLineTotal`); for dynamic client totals use `new Intl.NumberFormat(locale, { style: 'currency', currency: currencyCode }).format(amount)`. **Never use `.toFixed(2)`** (breaks zero-decimal JPY and 3-decimal BHD currencies).
- **Backoffice UI TS only:** `formatCurrency` / `formatNumber` from `@shared/utils/formatting.js`.
- **Stock display:** Controlled by `ShowStockLevels` (default `false`), returned on `ProductLocationAvailability.ShowStockLevels` ([Product Availability](./product-availability.md)).

## Next Steps

- [Storefront Context](./storefront-context.md) · [Product Availability](./product-availability.md) · [Basket Service (C#)](../shopping/basket-service.md) · [Multi-Currency Overview](../multi-currency/multi-currency-overview.md)
