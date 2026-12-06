---
description: Evaluate region-aware product and basket stock availability in Merchello, display accurate stock badges, and avoid untracked-stock and N+1 query pitfalls.
---

# Product Availability and Stock Display

A product can have 50 units sitting in a US warehouse yet still be **unavailable** to a shopper in Germany if no warehouse serving Germany holds stock or has an eligible shipping option. Merchello's availability service combines warehouse service regions, shipping eligibility, and unreserved stock into a single check.

!!! warning "Always check `availability.HasStock` — NEVER `availability.AvailableStock > 0`"
    When a product does **not** track stock (`TrackStock = false` or no `ProductWarehouses` rows), Merchello returns **`HasStock = true`** and **`AvailableStock = 0`** (so `int.MaxValue` is never exposed in Razor templates or JSON APIs). Checking `availability.AvailableStock > 0` will falsely mark untracked and digital products as out of stock!

## How Availability Is Evaluated

For a `Product` and destination country/region, `IStorefrontContextService`:

1. Resolves the shopper's destination (from cookies/settings or explicit `countryCode`/`regionCode`).
2. Finds assigned warehouses (`Product.ProductWarehouses`, falling back to `ProductRoot.ProductRootWarehouses`, or unrestricted if none are assigned) that serve that location.
3. Verifies at least one allowed shipping option (`product.GetAllowedShippingOptions()`) or dynamic live-rate carrier can ship to that destination.
4. Sums unreserved stock (`Stock - ReservedStock`) across reachable warehouses only. If any reachable warehouse has `TrackStock = false` (or no `ProductWarehouses` rows exist), stock is treated as unlimited.

## `ProductLocationAvailability`

[`ProductLocationAvailability`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Storefront/Models/ProductLocationAvailability.cs) is returned by `GetProductAvailabilityAsync` and `GetProductAvailabilityForLocationAsync`:

```csharp
public record ProductLocationAvailability(
    bool CanShipToLocation,
    bool HasStock,
    int AvailableStock,    // 0 when untracked/unlimited (never exposes int.MaxValue)
    string StatusMessage,
    bool ShowStockLevels); // From runtime Backoffice Store Settings
```

| Condition | `CanShipToLocation` | `HasStock` | `StatusMessage` |
|-----------|---------------------|------------|-----------------|
| Cannot ship to destination | `false` | `false` | `"Not available in {countryName}"` |
| Untracked stock or `availableStock >= quantity` | `true` | `true` | `"In Stock"` |
| `availableStock <= 0` | `true` | `false` | `"Out of Stock"` |
| `0 < availableStock < quantity` | `true` | `false` | `"Only {availableStock} available"` |

## Displaying Stock Badges on Product Pages

Two Backoffice Store Settings control how stock appears to shoppers:

- **`ShowStockLevels`** — defaults to **`true`** in Backoffice Store Settings on fresh installs (`false` fallback in `appsettings.json`); surfaced directly on `availability.ShowStockLevels`.
- **`LowStockThreshold`** — defaults to **`5`** in Backoffice Store Settings on fresh installs (`10` fallback in `appsettings.json`); read via `IMerchelloStoreSettingsService.GetRuntimeSettingsAsync()`.

```html
@inject Merchello.Core.Storefront.Services.Interfaces.IStorefrontContextService StorefrontContext
@inject Merchello.Core.Settings.Services.Interfaces.IMerchelloStoreSettingsService StoreSettingsService

@{
    var runtime = await StoreSettingsService.GetRuntimeSettingsAsync();
    var lowStockThreshold = runtime.Merchello.LowStockThreshold;

    var availability = await StorefrontContext.GetProductAvailabilityAsync(Model.SelectedVariant, quantity: 1);
    var trackStock = Model.SelectedVariant.ProductWarehouses.Any(pw => pw.TrackStock);
    var inStock = availability.CanShipToLocation && availability.HasStock;
    var isLowStock = trackStock
        && availability.AvailableStock > 0
        && availability.AvailableStock <= lowStockThreshold;
}

@if (inStock)
{
    if (availability.ShowStockLevels && isLowStock)
    {
        <span class="text-orange-600">Only @availability.AvailableStock left</span>
    }
    else
    {
        <span class="text-green-600">In Stock</span>
    }
}
else if (!availability.CanShipToLocation)
{
    <span class="text-gray-500">@availability.StatusMessage</span>
}
else
{
    <span class="text-red-600">Out of Stock</span>
}
```

!!! warning "Avoid N+1 queries on `ProductWarehouses` and catalog grids"
    `GetProductAvailabilityAsync(product)` reads `product.ProductWarehouses` and `product.ProductRoot.ProductRootWarehouses` in memory — if you pass a lightly projected entity without `ProductWarehouses` loaded, it can fall back unexpectedly or force extra lookups. Likewise, avoid calling `GetProductAvailabilityAsync` or `GET /products/{id}/availability` once per card on a 50-item category page. On product listing pages, filter with `ProductQueryParameters.AvailabilityFilter = ProductAvailabilityFilter.Available` or load warehouse navigation properties upfront in a single query.

## Service Methods

```csharp
// 1. Current customer location (cookie/settings)
var availability = await storefrontContext.GetProductAvailabilityAsync(product, quantity: 1, ct);

// 2. Specific destination (e.g. country/region selector)
var deAvailability = await storefrontContext.GetProductAvailabilityForLocationAsync(
    new ProductAvailabilityParameters
    {
        Product = product,
        CountryCode = "DE",
        RegionCode = null,
        Quantity = 2
    }, ct);

// 3. Boolean shipping eligibility check
bool canShip = await storefrontContext.CanShipToCustomerAsync(product, ct);

// 4. Raw stock sum across reachable warehouses (returns int.MaxValue if untracked/unlimited)
int available = await storefrontContext.GetAvailableStockAsync(product, ct);
int deAvailable = await storefrontContext.GetAvailableStockForLocationAsync(
    new GetStockForLocationParameters { Product = product, CountryCode = "DE" }, ct);
```

## REST API

**`GET /api/merchello/storefront/products/{productId}/availability`**

Query parameters: `countryCode` (optional, defaults to current location), `regionCode` (optional), `quantity` (default `1`). Returns `404` if the variant does not exist.

```javascript
const response = await fetch(
    `/api/merchello/storefront/products/${variantId}/availability?countryCode=DE&quantity=2`
);
const availability = await response.json();
// { canShipToLocation: true, hasStock: true, availableStock: 15, message: "In Stock", showStockLevels: true }
```

## Basket Availability

Before sending shoppers to checkout, validate every line item in the basket together:

```csharp
// Pass basket.LineItems if already loaded to avoid reloading the basket
var availability = await storefrontContext.GetBasketAvailabilityAsync(
    basket.LineItems, countryCode: "GB", regionCode: null, ct);
// availability.AllItemsAvailable, availability.Items (LineItemId, ProductId, CanShipToLocation, HasStock, StatusMessage)
```

Via REST:

- `GET /api/merchello/storefront/basket/availability?countryCode=GB`
- `GET /api/merchello/storefront/basket?includeAvailability=true` *(recommended — bundles availability with basket totals in a single request)*

## Next Steps

- [Basket Service (C#)](../shopping/basket-service.md) — adding validated items to the basket
- [Inventory and Stock](../products/inventory-and-stock.md) — reserve, allocate, release, and reverse stock lifecycle
- [Store Settings](../store-configuration/store-settings.md) — configure `ShowStockLevels` and `LowStockThreshold`
