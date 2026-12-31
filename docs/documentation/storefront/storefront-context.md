---
description: Manage customer shipping location, display currency, exchange rates, tax display rules, and location-aware stock availability via IStorefrontContextService and the Storefront API.
---

# Storefront Context

[`IStorefrontContextService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Storefront/Services/Interfaces/IStorefrontContextService.cs) resolves a shopper's shipping destination, currency, tax display mode, and warehouse reachability into a per-request cached context used across product pages, baskets, and checkout.

!!! warning "Display vs. charging invariant"
    `GetDisplayContextAsync()` is the single source of truth for price display. Basket amounts stay in **store currency**; display prices multiply by `StorefrontDisplayContext.ExchangeRate` (store → customer). Never charge from display amounts—invoice creation locks presentment-to-store `PricingExchangeRate` and divides ([Multi-Currency Overview](../multi-currency/multi-currency-overview.md)).

## Country & Currency Switcher (JavaScript)

```javascript
// 1. Populate switcher (returns { countries, current, currency })
const data = await fetch('/api/merchello/storefront/shipping/countries', { credentials: 'include' }).then(r => r.json());

// 2. Pick country (auto-maps currency & updates basket preference)
await fetch('/api/merchello/storefront/shipping/country', {
    method: 'POST', credentials: 'include', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ countryCode, regionCode })
});

// 3. Optional independent currency override
await fetch('/api/merchello/storefront/currency', {
    method: 'POST', credentials: 'include', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ currencyCode })
});
```

For single-request SPA/header bootstrap, call `GET /api/merchello/storefront/context` (`credentials: 'include'`; include `X-Merchello-Store` on multi-store sites) → `{ store: { id, storeKey, displayName, storeCurrencyCode, storeCurrencySymbol, pathPrefix }, country, regionCode, regionName, currency, displayPricesIncTax, isLoggedIn, memberEmail, culture, marketId, pendingDiscountCode, basket }` (see [Storefront & Basket REST API](../api/storefront-api.md) for all Storefront REST schemas).

## `IStorefrontContextService` in C# and Razor

Inject `IStorefrontContextService` in controllers/services or `@inject Merchello.Core.Storefront.Services.Interfaces.IStorefrontContextService StorefrontContext` in Razor.

### Display Context (`GetDisplayContextAsync`)

| Property | Type | Description |
|----------|------|-------------|
| `CurrencyCode`, `CurrencySymbol`, `DecimalPlaces` | `string`, `string`, `int` | Customer currency (`2` GBP/USD, `0` JPY, `3` BHD) |
| `ExchangeRate` | `decimal` | Store-to-customer display rate (`1.0m` when same currency) |
| `StoreCurrencyCode` | `string` | Store's base currency (e.g. `"GBP"`) |
| `DisplayPricesIncTax` | `bool` | Whether storefront prices display tax-inclusive (`runtime.DisplayPricesIncTax \|\| CatalogPricesIncludeTax`) |
| `CatalogPricesIncludeTax` | `bool` | Whether catalog prices are stored gross (`activeMarket.PricesIncludeTax ?? runtime.Merchello.PricesIncludeTax` — an active Market's tax-inclusivity setting overrides the store default) |
| `ShippingPricesIncludeTax` | `bool` | Whether shipping rates are stored gross (`activeMarket.ShippingPricesIncludeTax ?? runtime.Merchello.ShippingPricesIncludeTax` — overridden by the active Market when configured) |
| `TaxCountryCode`, `TaxRegionCode` | `string`, `string?` | Country and optional state/region used for tax lookups |
| `IsShippingTaxable`, `ShippingTaxRate`, `ShippingTaxMode` | `bool`, `decimal?`, `ShippingTaxMode` | Resolved via `ITaxProviderManager.GetShippingTaxConfigurationAsync()` (`NotTaxed`, `FixedRate`, `Proportional`, `ProviderCalculated`) |

### Shipping Location, Currency & Availability

```csharp
var location = await storefrontContext.GetShippingLocationAsync(ct); // CountryCode, CountryName, RegionCode?, RegionName?
storefrontContext.SetShippingCountry("US", "CA");                    // writes cookies, clears cache, maps currency
```

Location resolution priority (cached in `HttpContext.Items`): (1) same-request `SetShippingCountry` or `Merchello.ShippingCountry` / `Merchello.ShippingRegion` cookies (validated against serviceable countries/regions), (2) runtime Backoffice Store Settings `DefaultShippingCountry`, (3) `"US"` (`Constants.FallbackCountryCode`) or first available shipping country.

| Method | Return Type | Purpose |
|--------|-------------|---------|
| `SetShippingCountry(countryCode, regionCode?, currencyCodeOverride?)` | `void` | Writes shipping country/region (and optional explicit currency) cookies and clears per-request cache |
| `ResolveCurrencyForCountryAsync(countryCode, ct)` | `StorefrontCurrency` | Resolves the target currency for a country (active Market currency → country-to-currency mapping → store currency fallback) without writing cookies |
| `GetCurrencyAsync(ct)` | `StorefrontCurrency` | `CurrencyCode`, `CurrencySymbol`, `DecimalPlaces` (override → `Merchello.Currency` cookie → `StoreCurrencyCode`) |
| `SetCurrency(currencyCode)` | `void` | Override currency independently of country (writes cookie, clears per-request cache) |
| `GetExchangeRateAsync(ct)` | `decimal` | Store-to-customer exchange rate (`1.0m` if same/unavailable) |
| `ConvertToCustomerCurrencyAsync(amount, ct)` | `decimal` | Converts (`amount * rate`) and rounds via `ICurrencyService.Round()` |
| `GetCurrencyContextAsync(ct)` | `StorefrontCurrencyContext` | `CurrencyCode`, `CurrencySymbol`, `DecimalPlaces`, `ExchangeRate`, `StoreCurrencyCode` |
| `GetDisplayContextForLocationAsync(countryCode, regionCode?, ct)` | `StorefrontDisplayContext` | Builds a complete display context (shipping tax config + Market tax inclusivity) for an explicit destination country/region |
| `GetProductAvailabilityAsync` / `GetProductsAvailabilityAsync` / `GetProductAvailabilityForLocationAsync` | `ProductLocationAvailability` / `Dictionary<Guid, ProductLocationAvailability>` | Single-product, batch multi-variant, or explicit-location availability checks ([Product Availability](./product-availability.md)) |
| `CanShipToCustomerAsync` / `GetBasketAvailabilityAsync` | `bool` / `BasketLocationAvailability` | Location-aware shipping reachability and whole-basket availability checks ([Product Availability](./product-availability.md)) |

## Cookies Reference

| Cookie (`Constants.Cookies`) | Purpose | Multi-Store Non-Default Name | Default Flags |
|------------------------------|---------|------------------------------|---------------|
| `Merchello.ShippingCountry` | Selected ISO country code | `Merchello.ShippingCountry_{storeKey}` | `HttpOnly = false`, `Secure = true`, `SameSite = Lax`, 30 days |
| `Merchello.ShippingRegion` | Selected state/region code (deleted when cleared) | `Merchello.ShippingRegion_{storeKey}` | `HttpOnly = false`, `Secure = true`, `SameSite = Lax`, 30 days |
| `Merchello.Currency` | Selected ISO 4217 currency code | `Merchello.Currency_{storeKey}` | `HttpOnly = false`, `Secure = true`, `SameSite = Lax`, 30 days |
| `MerchBasketId` | Links anonymous visitor to a persisted basket | `MerchBasketId_{storeKey}` | `HttpOnly = true`, `Secure = true`, `SameSite = Lax`, 30 days |
| `Merchello.SetAsideBaskets` | Other baskets of a visitor who used a recovery link while one of them was being paid; the shop returns to them when the current basket is ordered | `Merchello.SetAsideBaskets_{storeKey}` | `HttpOnly = true`, `Secure = true`, `SameSite = Lax`, 30 days |
| `MerchOwnBasketId` | Remembers a guest's own basket while they pay a draft order or the checkout of an AI agent | `MerchOwnBasketId_{storeKey}` | `HttpOnly = true`, `Secure = true`, `SameSite = Lax`, 30 days |
| `MerchAgentCheckout` | Marks the checkout of an AI agent that this visitor opened | `MerchAgentCheckout_{storeKey}` | `HttpOnly = true`, `Secure = true`, `SameSite = Lax`, 7 days |
| `Merchello.ConfirmationToken` | Signed order receipt cookie | `Merchello.ConfirmationToken_{storeKey}` | `HttpOnly = true`, `Secure = true`, `SameSite = Strict`, 30 days |
| `Merchello.PendingDiscount` | DataProtection-signed pending discount code captured from shareable discount links | `Merchello.PendingDiscount_{storeKey}` | `HttpOnly = true`, `SameSite = Lax`, `IsEssential = true`, 7 days |
| `Merchello.Attribution` | DataProtection-signed UTM, click ID (`gclid`/`fbclid`/etc.), and landing-page order attribution | `Merchello.Attribution_{storeKey}` | `HttpOnly = true`, `SameSite = Lax`, `IsEssential = false`, 30 days |

Single-store installations and the default store (`default`) keep exact legacy cookie names; non-default stores automatically append `_{storeKey}` via `StorefrontCookieHelper.ResolveCookieName` so shared-host path-prefix storefronts (`/uk`, `/eu`) never collide ([Multi-Store Storefront, Routing & Checkout](../global-commerce/multi-store-storefront.md)). For split-origin SPAs, override `SameSite`, `Domain`, and `Path` globally via `Merchello:Cookies` in `appsettings.json` (`"SameSite": "None"` enforces `Secure = true` and aligns `SessionOptions.Cookie`; see [Headless & SPA Guide](../getting-started/headless-spa-guide.md)).

## Next Steps

- [Price Display](./price-display.md) · [Product Availability](./product-availability.md) · [Basket Service (C#)](../shopping/basket-service.md) · [Storefront & Basket REST API](../api/storefront-api.md)
