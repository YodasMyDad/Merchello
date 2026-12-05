# Storefront Context and Display

[`IStorefrontContextService`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Storefront/Services/Interfaces/IStorefrontContextService.cs) provides the customer's storefront context for every page render: shipping location, preferred currency, exchange rate, tax display settings, and location-aware product availability.

> **Invariant:** `GetDisplayContextAsync()` is the single source of truth for storefront price display. Basket amounts stay in **store currency**; display currency multiplies on the fly by `StorefrontDisplayContext.ExchangeRate` (store-to-presentment). Never charge from display amounts — invoice creation divides by the locked presentment-to-store `PricingExchangeRate`. See [Multi-Currency Overview](../multi-currency/multi-currency-overview.md).

## Dependency Injection

Inject `IStorefrontContextService` into controllers or Razor views:

```csharp
public class ProductController(IStorefrontContextService storefrontContext) { }
```

```razor
@inject Merchello.Core.Storefront.Services.Interfaces.IStorefrontContextService StorefrontContext
```

## Shipping Location

The customer's shipping location controls warehouse eligibility, shipping options, and tax rates.

```csharp
var location = await storefrontContext.GetShippingLocationAsync(ct);
// location.CountryCode  e.g. "GB"
// location.CountryName  e.g. "United Kingdom"
// location.RegionCode   e.g. "CA" (optional)
// location.RegionName   e.g. "California" (optional)
```

Resolution priority (cached per request in `HttpContext.Items`):

1. Same-request override (from `SetShippingCountry`) or the `Merchello.ShippingCountry` / `Merchello.ShippingRegion` cookies, validated against available shipping countries and regions.
2. `MerchelloSettings.DefaultShippingCountry` (if available for shipping).
3. Fallback to `"US"` (`Constants.FallbackCountryCode`) if available, otherwise the first available shipping country.

### Updating Location

```csharp
storefrontContext.SetShippingCountry("US", "CA");
```

`SetShippingCountry` writes the location cookies, invalidates per-request context caches, and automatically updates the customer's currency cookie using `ICountryCurrencyMappingService`.

## Currency and Exchange Rates

| Method | Return Type | Purpose |
|--------|-------------|---------|
| `GetCurrencyAsync(ct)` | `StorefrontCurrency` | Current `CurrencyCode`, `CurrencySymbol`, `DecimalPlaces` (override → `Merchello.Currency` cookie → `StoreCurrencyCode`) |
| `SetCurrency(currencyCode)` | `void` | Override currency independently of country (writes cookie and invalidates per-request display cache) |
| `GetExchangeRateAsync(ct)` | `decimal` | Store-to-customer exchange rate (`1.0m` if same currency or unavailable) |
| `ConvertToCustomerCurrencyAsync(amount, ct)` | `decimal` | Converts store amount (`amount * rate`) and rounds via `ICurrencyService.Round()` |
| `GetCurrencyContextAsync(ct)` | `StorefrontCurrencyContext` | `CurrencyCode`, `CurrencySymbol`, `DecimalPlaces`, `ExchangeRate`, `StoreCurrencyCode` |

```csharp
storefrontContext.SetCurrency("EUR");
var ctx = await storefrontContext.GetCurrencyContextAsync(ct);
var displayPrice = await storefrontContext.ConvertToCustomerCurrencyAsync(29.99m, ct);
```

## Display Context

`GetDisplayContextAsync(ct)` combines currency, tax-inclusive display, and shipping tax configuration into a per-request cached `StorefrontDisplayContext`:

```csharp
var displayContext = await storefrontContext.GetDisplayContextAsync(ct);
```

| Property | Type | Description |
|----------|------|-------------|
| `CurrencyCode` | `string` | Customer's selected currency (e.g. `"USD"`) |
| `CurrencySymbol` | `string` | Currency symbol (e.g. `"$"`) |
| `DecimalPlaces` | `int` | Decimal places for formatting |
| `ExchangeRate` | `decimal` | Store-to-customer exchange rate |
| `StoreCurrencyCode` | `string` | Store's base currency (e.g. `"GBP"`) |
| `DisplayPricesIncTax` | `bool` | Whether storefront prices include tax (from runtime store settings / `MerchelloSettings.DisplayPricesIncTax`) |
| `TaxCountryCode` | `string` | Country code for tax lookup |
| `TaxRegionCode` | `string?` | Optional region/state code for tax lookup |
| `IsShippingTaxable` | `bool` | `true` when `ShippingTaxMode != ShippingTaxMode.NotTaxed` |
| `ShippingTaxRate` | `decimal?` | Fixed shipping tax rate percentage when `ShippingTaxMode == FixedRate`; otherwise `null` |
| `ShippingTaxMode` | `ShippingTaxMode` | Resolved via `ITaxProviderManager.GetShippingTaxConfigurationAsync()` (`NotTaxed`, `FixedRate`, `Proportional`, `ProviderCalculated`) |

See [Price Display](price-display.md) for rendering prices with `StorefrontDisplayContext` and [Shipping Tax](../tax/shipping-tax.md) for shipping tax modes.

## Product and Basket Availability

All availability checks consider warehouse service regions, eligible shipping options, and stock at reachable warehouses (see [Product Availability](product-availability.md)):

```csharp
// Current customer location
var availability = await storefrontContext.GetProductAvailabilityAsync(product, quantity: 1, ct);
bool canShip = await storefrontContext.CanShipToCustomerAsync(product, ct);

// Specific country/region
var deAvailability = await storefrontContext.GetProductAvailabilityForLocationAsync(
    new ProductAvailabilityParameters
    {
        Product = product,
        CountryCode = "DE",
        RegionCode = null,
        Quantity = 2
    }, ct);

// Entire basket (pass basket.LineItems if already loaded to avoid a duplicate DB query)
var basketAvailability = await storefrontContext.GetBasketAvailabilityAsync(
    basket.LineItems, countryCode: "GB", regionCode: null, ct);
```

## Storefront REST API

[`StorefrontApiController`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/StorefrontApiController.cs) exposes context, location, currency, and availability endpoints at `/api/merchello/storefront` (see [Basket Storefront API](../shopping/basket-api.md) for basket endpoints):

| Method | Endpoint | Description |
|--------|----------|-------------|
| `GET` | `/context` | Bootstrap call returning country, region, currency, and basket summary |
| `GET` | `/shipping/countries` | Available shipping countries with current selection and currency |
| `GET` | `/shipping/country` | Current shipping country (`{ code, name }`) |
| `POST` | `/shipping/country` | Set shipping country/region (updates currency cookie and basket currency preference) |
| `GET` | `/shipping/countries/{countryCode}/regions` | Available shipping regions for a country |
| `GET` | `/currency` | Current storefront currency |
| `POST` | `/currency` | Override storefront currency and update basket currency preference |
| `GET` | `/products/{productId}/availability` | Product availability for a location |
| `GET` | `/basket/availability` | Per-item basket availability for a location |

```javascript
const context = await fetch('/api/merchello/storefront/context').then(r => r.json());
// context.country     -> { code: "GB", name: "United Kingdom" }
// context.regionCode  -> null (or e.g. "CA")
// context.currency    -> { currencyCode: "GBP", currencySymbol: "£", decimalPlaces: 2 }
// context.basket      -> { itemCount: 2, total: 45.00, formattedTotal: "£45.00" }
```

## Cookies

| Cookie (`Constants.Cookies`) | Purpose | Flags (30-day expiry) |
|------------------------------|---------|-----------------------|
| `Merchello.ShippingCountry` | Selected ISO country code | `HttpOnly = false`, `Secure = true`, `SameSite = Lax` |
| `Merchello.ShippingRegion` | Selected state/region code (deleted when cleared) | `HttpOnly = false`, `Secure = true`, `SameSite = Lax` |
| `Merchello.Currency` | Selected ISO 4217 currency code | `HttpOnly = false`, `Secure = true`, `SameSite = Lax` |
| `MerchBasketId` | Links anonymous visitor to a persisted basket | `HttpOnly = true`, `Secure = true`, `SameSite = Lax` |
