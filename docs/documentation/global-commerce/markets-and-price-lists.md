---
title: Markets & Fixed Price Lists
description: Set exact per-currency prices (£19.99 / $24.99 / €22.99) with zero FX rounding drift, psychological rounding rules, B2B Member Group / Customer Segment tier pricing, quantity breaks, and basket price freezing.
---

# Markets & Fixed Price Lists

<p class="merch-lead">
  Live FX conversion turns a clean <code>£19.99</code> product into an awkward <code>$25.43</code> or <code>€23.17</code>—and B2B wholesale buyers expect negotiated contract prices and bulk quantity breaks. <strong>Markets &amp; Fixed Price Lists</strong> give merchants exact regional and B2B price control with zero reverse-FX rounding drift at checkout.
</p>

<div class="merch-gallery" markdown="1">
<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-markets</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Regional Markets Configuration](../assets/screenshots/backoffice-markets.png){ loading=lazy }

<figcaption><strong>Regional Markets:</strong> Group destination countries with local currency, default culture, percentage uplift/discount, psychological rounding (<code>.99</code> / <code>.95</code>), and optional tax-mode overrides.</figcaption>
</figure>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/workspace/merchello-markets (Price Lists)</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Fixed Per-Currency Price Lists with Product Picker](../assets/screenshots/backoffice-price-lists.png){ loading=lazy }

<figcaption><strong>Fixed Price Lists:</strong> Pin exact presentment prices (<code>€22.99</code> / <code>€14.99</code>), compare-at prices, and minimum-quantity bulk breaks per Market, Customer Segment, or Umbraco Member Group.</figcaption>
</figure>
</div>

## Price Resolution Priority Pipeline

```mermaid
flowchart TD
    Start["IPriceResolutionService.ResolveProductPriceAsync()"] --> S1{"1. Member Group or Customer Segment<br/>Fixed PriceListEntry (matching MinQuantity)?"}
    S1 -- Found --> Exact["Return Exact Fixed Price<br/>(PresentmentUnitPriceOverride locked to checkout)"]
    S1 -- None --> S2{"2. Active Market Fixed<br/>PriceListEntry for (Product, Currency)?"}
    S2 -- Found --> Exact
    S2 -- None --> S3{"3. Active Market % Adjustment<br/>+ FX Rate + MarketRoundingRule?"}
    S3 -- Found --> MarketCalc["basePrice * (1 + pct%) * fxRate<br/>→ Apply None / NearestWhole / Dot99 / Dot95"]
    S3 -- None --> Fallback["4. Standard Live FX Conversion<br/>(ICurrencyConversionService)"]
```

## Exact Presentment Charging, Locked Reporting & Price Freeze

When a shopper matches a **Fixed Price List** (for example, Store base currency `USD`, EU Market fixed price `€22.99`):

1. Merchello stores `PresentmentUnitPriceOverride = 22.99`, `PriceListId`, and `MarketId` on the basket line item.
2. The customer is charged **exactly `€22.99`**—never drifting to `€22.98` or `€23.00` from reverse FX division.
3. At invoice creation, Merchello locks `PricingExchangeRate` and populates `Invoice.*InStoreCurrency` (`Round(22.99 / fxRate)`) for accurate single-currency accounting and analytics.
4. **Optional Basket Price Freeze (`IPriceFreezerService`):** Enable `FreezeBasketPrices` (`PriceFreezeDurationMinutes`, default `1440` min = 24h) under **Merchello → Configuration → Store Settings → General & Policies → Store & Currency** to lock `FrozenUnitPrice` / `PriceFrozenAtUtc` on basket items so mid-session catalog edits or flash-sale changes never surprise shoppers during checkout.
   - The price stays frozen while the shopper changes the quantity within the same quantity break. In another break the item gets the price of that break, frozen for the time that was left.
   - Another country or currency is a different offer: the item gets the price, tax and market of that country, and is frozen again.

## Merchant Setup (Backoffice First)

In multi-store installations, Markets and Price Lists are **scoped per store**—select the target store in the sidebar **Active Store** switcher first.

1. Navigate to **Merchello → Catalog & Marketing → Markets & Price Lists**.
2. Click **Create market**, enter a **Name**, pick covered **Countries**, choose the **Currency**, optional **Default Culture** (`de-DE`), optional **Gross/Net Tax Mode** override, **Percentage Adjustment** (e.g. `+5%`), and **Rounding Rule** (`MarketRoundingRule`: `None = 0`, `NearestWhole = 10`, `Dot99 = 20`, `Dot95 = 30`).
3. Switch to the **Price Lists** tab to create fixed per-currency or B2B price lists:
   - Assign via `PriceListAssignmentType`: **`Market` (`0`)**, **`CustomerSegment` (`10`)**, or **`MemberGroup` (`20`)** (B2B/VIP tiers).
   - Click **Entries** → **Select product variant...** to add exact SKU overrides with optional `CompareAtPrice` (strike-through retail price) and `MinQuantity` bulk breaks (e.g., `1+` at `€22.99`, `10+` at `€19.99`, `50+` at `€16.50`).

!!! tip "Zero Impact on Existing Single-Currency Stores"
    If no Markets or Price Lists are created, Merchello falls back automatically to your store's base prices and live `ICurrencyConversionService` FX rates with zero configuration overhead.

## Developer Usage (C# & Admin API)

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
        Quantity = 10 // automatically matches MinQuantity = 10 bulk break if configured
    },
    cancellationToken);

// resolved.UnitPrice                  -> exact Price List override or rounded Market price
// resolved.CompareAtPrice             -> optional PriceListEntry.CompareAtPrice
// resolved.IsFixedPresentmentOverride -> true when backed by a PriceListEntry
// resolved.PriceListId / resolved.MarketId -> provenance for checkout & analytics
```

### Backoffice REST Endpoints (`MarketsApiController`, `/umbraco/api/v1`)

| Resource | Endpoints |
| --- | --- |
| **Markets** | `GET /markets?includeInactive=true`, `GET /markets/{id}`, `POST /markets`, `PUT /markets/{id}`, `DELETE /markets/{id}` |
| **Price Lists** | `GET /price-lists?includeInactive=true`, `GET /price-lists/{id}`, `POST /price-lists`, `PUT /price-lists/{id}`, `DELETE /price-lists/{id}` |
| **Price List Entries** | `PUT /price-lists/{id}/entries` (`List<UpsertPriceListEntryDto>`), `DELETE /price-lists/{id}/entries/{entryId}` |

## Related Guides

- [Multi-Store Overview & Backoffice Setup](multi-store.md) · [Multi-Store Storefront & Routing](multi-store-storefront.md)
- [Multi-Currency Overview](../multi-currency/multi-currency-overview.md) · [Tax Overview (Gross & Net)](../tax/tax-overview.md) · [Price Display](../storefront/price-display.md)
