---
description: Evaluate region-aware product and basket stock availability in Merchello, display accurate stock badges, and avoid untracked-stock and N+1 query pitfalls.
---

# Product Availability and Stock Display

Merchello's availability service combines warehouse service regions, shipping eligibility, and unreserved stock into one destination-aware check (stock in a US warehouse is unavailable to a German shopper unless a warehouse serving Germany holds stock and has an eligible shipping option).

!!! warning "Always check `availability.HasStock`, NEVER `availability.AvailableStock > 0`"
    When a product does **not** track stock (`TrackStock = false` or no `ProductWarehouses` rows), Merchello returns **`HasStock = true`** and **`AvailableStock = 0`** (never exposing `int.MaxValue` in views or JSON). Checking `AvailableStock > 0` falsely marks untracked and digital products out of stock.

## Evaluation Rules & Model

For a `Product` and destination, `IStorefrontContextService`: (1) resolves destination (cookies/settings or explicit `countryCode`/`regionCode`), (2) finds assigned warehouses (`Product.ProductWarehouses` → `ProductRoot.ProductRootWarehouses`, or unrestricted) serving that location, (3) confirms at least one allowed shipping option (`product.GetAllowedShippingOptions()`) or dynamic carrier reaches it, and (4) sums unreserved stock (`Stock - ReservedStock`) across reachable warehouses (any reachable warehouse with `TrackStock = false`, or no `ProductWarehouses` rows, counts as unlimited).

[`ProductLocationAvailability`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Storefront/Models/ProductLocationAvailability.cs):

```csharp
public record ProductLocationAvailability(
    bool CanShipToLocation, bool HasStock, int AvailableStock,
    string StatusMessage, bool ShowStockLevels,
    bool IsBackorder = false, bool IsPreOrder = false,
    DateTime? ExpectedReleaseDateUtc = null);
```

| Condition | `CanShipToLocation` | `HasStock` | `IsBackorder` | `StatusMessage` |
|-----------|---------------------|------------|---------------|-----------------|
| Cannot ship to destination | `false` | `false` | `false` | `"Not available in {countryName}"` |
| Untracked stock or `availableStock >= quantity` (non-pre-order) | `true` | `true` | `false` | `"In Stock"` |
| Pre-order (`Product.IsPreOrder == true`) with stock or backorder capacity | `true` | `true` | `true`/`false` | `"Pre-Order — Expected {date}"` or `"Pre-Order"` |
| Backorder-enabled (`AllowBackorder == true`) with remaining backorder capacity | `true` | `true` | `true` | `"Available on Backorder"` |
| `availableStock <= 0` (and backorder not allowed/exhausted) | `true` | `false` | `false` | `"Out of Stock"` |
| `0 < availableStock < quantity` (and backorder not allowed/exhausted) | `true` | `false` | `false` | `"Only {availableStock} available"` |

## Displaying Stock Badges in Razor

`ShowStockLevels` (default **`false`**) is returned on `availability.ShowStockLevels`; `LowStockThreshold` (default **`5`**) is read via `IMerchelloStoreSettingsService.GetRuntimeSettingsAsync()`:

```html
@inject Merchello.Core.Storefront.Services.Interfaces.IStorefrontContextService StorefrontContext
@inject Merchello.Core.Settings.Services.Interfaces.IMerchelloStoreSettingsService StoreSettingsService

@{
    var lowStockThreshold = (await StoreSettingsService.GetRuntimeSettingsAsync()).Merchello.LowStockThreshold;
    var availability = await StorefrontContext.GetProductAvailabilityAsync(Model.SelectedVariant, quantity: 1);
    var trackStock = Model.SelectedVariant.ProductWarehouses.Any(pw => pw.TrackStock);
    var inStock = availability.CanShipToLocation && availability.HasStock;
    var isLowStock = trackStock && availability.AvailableStock > 0 && availability.AvailableStock <= lowStockThreshold;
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
    `GetProductAvailabilityAsync(product)` inspects `product.ProductWarehouses` and `product.ProductRoot.ProductRootWarehouses` in memory—eagerly load them upfront. On category grids, filter with `ProductQueryParameters.AvailabilityFilter = ProductAvailabilityFilter.Available` instead of calling availability endpoints per card.

## C# Service & REST API

```csharp
var availability = await storefrontContext.GetProductAvailabilityAsync(product, quantity: 1, ct);
var deAvailability = await storefrontContext.GetProductAvailabilityForLocationAsync(
    new ProductAvailabilityParameters { Product = product, CountryCode = "DE", RegionCode = null, Quantity = 2 }, ct);
bool canShip = await storefrontContext.CanShipToCustomerAsync(product, ct);
int available = await storefrontContext.GetAvailableStockAsync(product, ct); // int.MaxValue if untracked
int deAvailable = await storefrontContext.GetAvailableStockForLocationAsync(
    new GetStockForLocationParameters { Product = product, CountryCode = "DE" }, ct);

// Validate all basket items together (pass already-loaded LineItems to avoid reloading)
var basketAvail = await storefrontContext.GetBasketAvailabilityAsync(
    basket.LineItems, countryCode: "GB", regionCode: null, ct);
// basketAvail.AllItemsAvailable, basketAvail.Items (LineItemId, ProductId, CanShipToLocation, HasStock, StatusMessage)
```

REST endpoints (full schemas in [Storefront & Basket REST API](../api/storefront-api.md)):

- `GET /api/merchello/storefront/products/{productId}/availability?countryCode=DE&regionCode=&quantity=2` → `{ canShipToLocation, hasStock, availableStock, message, showStockLevels, isBackorder, isPreOrder, expectedReleaseDateUtc }` (`404` if missing)
- `GET /api/merchello/storefront/basket/availability?countryCode=GB`
- `GET /api/merchello/storefront/basket?includeAvailability=true` *(recommended—bundles availability with basket totals)*

## Next Steps

- [Basket Service (C#)](../shopping/basket-service.md) · [Inventory and Stock](../products/inventory-and-stock.md) · [Store Settings](../store-configuration/store-settings.md)
