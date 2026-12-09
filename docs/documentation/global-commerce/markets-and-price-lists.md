---
title: Markets & Fixed Price Lists
description: Set exact per-currency prices (£19.99 / $24.99 / €22.99) with zero FX rounding drift, psychological rounding rules, and B2B Member Group / Customer Segment tier pricing.
---

# Markets &amp; Fixed Price Lists

Live FX conversion turns a clean `£19.99` product into an awkward `$25.43` or `€23.17`—and B2B wholesale buyers often expect dedicated negotiated contract pricing when signed in.

Merchello's **Markets &amp; Fixed Price Lists** engine gives merchants exact control over regional pricing, psychological rounding, gross/net tax overrides, and B2B member-tier pricing—while preserving Merchello's strict multi-currency accounting invariants (`*InStoreCurrency` reporting and zero reverse-FX rounding drift at checkout).

## Price Resolution Priority Pipeline

```mermaid
flowchart TD
    Start["IPriceResolutionService.ResolveProductPriceAsync()"] --> S1{"1. Member Group or Customer Segment\nFixed PriceListEntry?"}
    S1 -- Found --> Exact["Return Exact Fixed Price\n(PresentmentUnitPriceOverride locked to checkout)"]
    S1 -- None --> S2{"2. Active Market Fixed\nPriceListEntry for (Product, Currency)?"}
    S2 -- Found --> Exact
    S2 -- None --> S3{"3. Active Market % Adjustment\n+ FX Rate + Rounding Rule?"}
    S3 -- Found --> MarketCalc["basePrice * (1 + pct%) * fxRate\n-> Apply Dot99 / Dot95 / NearestWhole"]
    S3 -- None --> Fallback["4. Standard Live FX Conversion\n(ICurrencyConversionService)"]
```

## Exact Presentment Charging + Locked Store Reporting

When a shopper matches a **Fixed Price List** (for example, Store base currency `GBP`, US Market fixed price `$29.99`):

1. Merchello stores `PresentmentUnitPriceOverride = 29.99` and `PriceListId` on the basket line item.
2. The customer is charged **exactly `$29.99`**—never drifting to `$29.98` or `$30.00` from reverse FX division.
3. At invoice creation, Merchello locks `PricingExchangeRate` and populates `Invoice.*InStoreCurrency` (`Round(29.99 / fxRate)`) for accurate single-currency accounting and analytics.

## Merchant Setup (Backoffice First)

1. Navigate to **Merchello &gt; Catalog &amp; Marketing &gt; Markets**.
2. Click **Create Market**, choose a **Name** &amp; **Alias** (e.g., `European Union`, `eu`), select covered **Countries** (`DE`, `FR`, `NL`, `BE`, etc.), pick the **Currency** (`EUR`), optional **Default Culture** (`de-DE`), optional **Gross/Net Tax Override**, **Percentage Adjustment** (e.g., `+5%`), and **Rounding Rule** (`None`, `NearestWhole`, `Dot99`, `Dot95`).
3. Switch to the **Price Lists** tab to create fixed per-currency or B2B price lists:
   - Assign a Price List to a **Market**, a **Customer Segment**, or an **Umbraco Member Group** (B2B/VIP tiers).
   - Enter exact SKU prices directly in the inline grid, including optional `CompareAtPrice` and `MinQuantity` bulk breaks.

!!! tip "Zero Impact on Existing Single-Currency Stores"
    If no Markets or Price Lists are created, Merchello falls back automatically to your store's base prices and live `ICurrencyConversionService` FX rates with zero configuration overhead.

## Developer Customization (C#)

```csharp
var resolved = await priceResolutionService.ResolveProductPriceAsync(
    new PriceResolutionRequest
    {
        ProductId = product.Id,
        BasePriceInStoreCurrency = product.Price,
        StoreCurrencyCode = "GBP",
        TargetCurrencyCode = "EUR",
        CountryCode = "DE",
        CustomerId = currentCustomerId,
        Quantity = 5
    },
    cancellationToken);

// resolved.UnitPrice -> exact Price List override or rounded Market price
// resolved.IsFixedPresentmentOverride -> true when backed by a PriceListEntry
// resolved.PriceListId / resolved.MarketId -> provenance for checkout & analytics
```

## Related Guides

- [Multi-Store Guide](multi-store.md)
- [Multi-Currency Overview](../multi-currency/multi-currency-overview.md)
- [Tax Overview (Gross &amp; Net)](../tax/tax-overview.md)
- [Price Display](../storefront/price-display.md)
