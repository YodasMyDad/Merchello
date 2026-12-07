---
description: Manage customer shipping location, display currency, exchange rates, tax display rules, and location-aware stock availability via IStorefrontContextService and the Storefront API.
---

# Storefront Context

## Why Storefront Context Exists

Every storefront page needs to answer the same three questions for the current shopper:

1. **What price should they see?** (Currency conversion + tax-inclusive vs. net display for their country/state.)
2. **Can we ship this item to them?** (Warehouse service regions + eligible shipping options.)
3. **Is it in stock for their region?** (Available stock at warehouses that can actually reach them.)

Instead of querying cookies, warehouses, tax providers, and exchange rates separately on every page, [`IStorefrontContextService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Storefront/Services/Interfaces/IStorefrontContextService.cs) turns one shopper preference (shipping destination and currency) into a per-request cached context used across product pages, baskets, and checkout.

!!! warning "Display vs. charging invariant"
    `GetDisplayContextAsync()` is the single source of truth for storefront price display. Basket amounts always stay in **store currency**; display prices multiply on the fly by `StorefrontDisplayContext.ExchangeRate` (store → customer). Never charge a customer from display amounts. Invoice creation locks the presentment-to-store `PricingExchangeRate` and divides. See [Multi-Currency Overview](../multi-currency/multi-currency-overview.md).

## Building a Country & Currency Switcher (JavaScript)

Most storefronts put a country/currency picker in the site header. Three Storefront API calls power the whole widget:

```javascript
// 1. Populate the switcher on page load
const data = await fetch('/api/merchello/storefront/shipping/countries', {
    credentials: 'include'
}).then(r => r.json());
// data.countries -> [{ code: "GB", name: "United Kingdom" }, ...]
// data.current   -> { code: "GB", name: "United Kingdom" }
// data.currency  -> { currencyCode: "GBP", currencySymbol: "£", decimalPlaces: 2 }

// 2. When the shopper picks a country (also auto-maps currency & updates basket preference)
async function selectCountry(countryCode, regionCode = null) {
    const res = await fetch('/api/merchello/storefront/shipping/country', {
        method: 'POST',
        credentials: 'include',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ countryCode, regionCode })
    });
    if (res.ok) {
        location.reload(); // Refresh SSR prices and availability (or re-fetch in an SPA)
    }
}

// 3. Optional: let shoppers override currency independently of their shipping country
async function selectCurrency(currencyCode) {
    const res = await fetch('/api/merchello/storefront/currency', {
        method: 'POST',
        credentials: 'include',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ currencyCode })
    });
    if (res.ok) {
        location.reload();
    }
}
```

!!! tip "Single-request header & SPA bootstrap"
    Need the shopper's country, currency, tax display flag, member auth status, and mini-cart summary all at once? Call `GET /api/merchello/storefront/context` (with `credentials: 'include'`). It returns `{ country, regionCode, regionName, currency, displayPricesIncTax, isLoggedIn, memberEmail, basket }` (including `basket.displayTotal`, `basket.formattedDisplayTotal`, `basket.displayCurrencyCode`, and `basket.displayCurrencySymbol`) in one round-trip.

## Using `IStorefrontContextService` in C# and Razor

Inject `IStorefrontContextService` into controllers, services, or Razor views:

```csharp
public class ProductController(IStorefrontContextService storefrontContext) { }
```

```razor
@inject Merchello.Core.Storefront.Services.Interfaces.IStorefrontContextService StorefrontContext
```

### Display Context (`GetDisplayContextAsync`)

Call `GetDisplayContextAsync(ct)` once per request to get currency, tax-inclusive display, and shipping tax settings together:

```csharp
var displayContext = await storefrontContext.GetDisplayContextAsync(ct);
```

| Property | Type | Description |
|----------|------|-------------|
| `CurrencyCode` | `string` | Customer's selected currency (e.g., `"USD"`) |
| `CurrencySymbol` | `string` | Currency symbol (e.g., `"$"`) |
| `DecimalPlaces` | `int` | Currency decimal precision (`2` for GBP/USD, `0` for JPY, `3` for BHD) |
| `ExchangeRate` | `decimal` | Store-to-customer display rate (`1.0m` when same currency) |
| `StoreCurrencyCode` | `string` | Store's base currency (e.g., `"GBP"`) |
| `DisplayPricesIncTax` | `bool` | Whether storefront prices include tax (from runtime store settings) |
| `TaxCountryCode` | `string` | Country code used for tax lookups |
| `TaxRegionCode` | `string?` | Optional state/region code used for tax lookups |
| `IsShippingTaxable` | `bool` | `true` when `ShippingTaxMode != ShippingTaxMode.NotTaxed` |
| `ShippingTaxRate` | `decimal?` | Fixed shipping tax percentage when `ShippingTaxMode == FixedRate`; otherwise `null` |
| `ShippingTaxMode` | `ShippingTaxMode` | Resolved via `ITaxProviderManager.GetShippingTaxConfigurationAsync()` (`NotTaxed`, `FixedRate`, `Proportional`, `ProviderCalculated`) |

### Shipping Location

```csharp
var location = await storefrontContext.GetShippingLocationAsync(ct);
// location.CountryCode  e.g. "GB"
// location.CountryName  e.g. "United Kingdom"
// location.RegionCode   e.g. "CA" (optional)
// location.RegionName   e.g. "California" (optional)

// Update programmatically (writes cookies, clears per-request cache, and maps currency)
storefrontContext.SetShippingCountry("US", "CA");
```

Resolution priority (cached per request in `HttpContext.Items`):

1. Same-request `SetShippingCountry` override or the `Merchello.ShippingCountry` / `Merchello.ShippingRegion` cookies (validated against available shipping countries and regions).
2. Runtime Backoffice Store Settings `DefaultShippingCountry` (`IMerchelloStoreSettingsService`, if available for shipping).
3. Fallback to `"US"` (`Constants.FallbackCountryCode`) if available, otherwise the first available shipping country.

### Currency & Exchange Rates

| Method | Return Type | Purpose |
|--------|-------------|---------|
| `GetCurrencyAsync(ct)` | `StorefrontCurrency` | Current `CurrencyCode`, `CurrencySymbol`, `DecimalPlaces` (override → `Merchello.Currency` cookie → `StoreCurrencyCode`) |
| `SetCurrency(currencyCode)` | `void` | Override currency independently of country (writes cookie and invalidates per-request display cache) |
| `GetExchangeRateAsync(ct)` | `decimal` | Store-to-customer exchange rate (`1.0m` if same currency or unavailable) |
| `ConvertToCustomerCurrencyAsync(amount, ct)` | `decimal` | Converts a store amount (`amount * rate`) and rounds via `ICurrencyService.Round()` |
| `GetCurrencyContextAsync(ct)` | `StorefrontCurrencyContext` | `CurrencyCode`, `CurrencySymbol`, `DecimalPlaces`, `ExchangeRate`, `StoreCurrencyCode` |

### Product and Basket Availability

```csharp
// Current customer location
var availability = await storefrontContext.GetProductAvailabilityAsync(product, quantity: 1, ct);
bool canShip = await storefrontContext.CanShipToCustomerAsync(product, ct);

// Explicit destination
var deAvailability = await storefrontContext.GetProductAvailabilityForLocationAsync(
    new ProductAvailabilityParameters
    {
        Product = product,
        CountryCode = "DE",
        RegionCode = null,
        Quantity = 2
    }, ct);

// Entire basket (pass basket.LineItems if already loaded to avoid a duplicate query)
var basketAvailability = await storefrontContext.GetBasketAvailabilityAsync(
    basket.LineItems, countryCode: "GB", regionCode: null, ct);
```

## Storefront API Summary

[`StorefrontApiController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/StorefrontApiController.cs) serves context, location, currency, and availability endpoints under `/api/merchello/storefront`:

- **Bootstrap:** `GET /context`
- **Countries & regions:** `GET /shipping/countries`, `GET /shipping/country`, `POST /shipping/country`, `GET /shipping/countries/{countryCode}/regions`
- **Currency:** `GET /currency`, `POST /currency`
- **Availability:** `GET /products/{productId}/availability`, `GET /basket/availability`

For complete request and response JSON schemas, see the [Storefront API Reference](../api/storefront-api.md).

## Cookies Reference

| Cookie (`Constants.Cookies`) | Purpose | Default Flags (30-day expiry) |
|------------------------------|---------|-------------------------------|
| `Merchello.ShippingCountry` | Selected ISO country code | `HttpOnly = false`, `Secure = true`, `SameSite = Lax` |
| `Merchello.ShippingRegion` | Selected state/region code (deleted when cleared) | `HttpOnly = false`, `Secure = true`, `SameSite = Lax` |
| `Merchello.Currency` | Selected ISO 4217 currency code | `HttpOnly = false`, `Secure = true`, `SameSite = Lax` |
| `MerchBasketId` | Links anonymous visitor to a persisted basket | `HttpOnly = true`, `Secure = true`, `SameSite = Lax` |

For split-origin headless SPAs, `SameSite`, `Domain`, and `Path` can be overridden globally via `Merchello:Cookies` in `appsettings.json` (setting `"SameSite": "None"` automatically enforces `Secure = true` and aligns ASP.NET Core `SessionOptions.Cookie`). See the [Headless & SPA Guide](../getting-started/headless-spa-guide.md).

## Next Steps

- [Price Display](./price-display.md): render tax-inclusive and multi-currency prices cleanly
- [Product Availability](./product-availability.md): location-aware stock badges and pitfalls to avoid
- [Basket Service (C#)](../shopping/basket-service.md): manage server-side baskets with `ICheckoutService`
