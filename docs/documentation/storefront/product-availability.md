# Product Availability and Stock Display

Merchello evaluates product availability per shipping destination by combining warehouse service regions, shipping option eligibility, warehouse stock levels, and store display settings.

## How Availability Works

For a product and target country/region, `IStorefrontContextService`:

1. Resolves the location (customer cookie/settings or explicit `countryCode`/`regionCode`).
2. Checks whether any assigned warehouse (`Product.ProductWarehouses`, falling back to `ProductRoot.ProductRootWarehouses`, or unrestricted if none assigned) services that location.
3. Checks whether at least one allowed shipping option (`product.GetAllowedShippingOptions()`) is eligible for that destination via `IShippingOptionEligibilityService` (when shipping options are configured).
4. Sums available stock (`Stock - ReservedStock`) across reachable warehouses only. If any reachable warehouse has `TrackStock = false` (or no `ProductWarehouses` rows exist), stock is treated as unlimited.

A product can be in stock in a US warehouse yet unavailable for a customer in Germany if no reachable warehouse or shipping option serves Germany.

## `ProductLocationAvailability`

[`ProductLocationAvailability`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Storefront/Models/ProductLocationAvailability.cs) is returned by `GetProductAvailabilityAsync` and `GetProductAvailabilityForLocationAsync`:

```csharp
public record ProductLocationAvailability(
    bool CanShipToLocation,
    bool HasStock,
    int AvailableStock,    // 0 when untracked/unlimited (never exposes int.MaxValue)
    string StatusMessage,
    bool ShowStockLevels); // From runtime store settings / MerchelloSettings.ShowStockLevels
```

| Condition | `StatusMessage` |
|-----------|-----------------|
| Cannot ship to destination | `"Not available in {countryName}"` |
| Untracked stock or `availableStock >= quantity` | `"In Stock"` |
| `availableStock <= 0` | `"Out of Stock"` |
| `0 < availableStock < quantity` | `"Only {availableStock} available"` |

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

Query parameters: `countryCode` (optional, defaults to current location), `regionCode` (optional), `quantity` (default `1`). Returns `404` if the product is not found.

```javascript
const response = await fetch(
    '/api/merchello/storefront/products/abc-123/availability?countryCode=DE&quantity=2'
);
const availability = await response.json();
// { canShipToLocation: true, hasStock: true, availableStock: 15, message: "In Stock", showStockLevels: true }
```

## Displaying Stock on Product Pages

From the starter site ([Default.cshtml](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Site/Views/Products/Default.cshtml#L37-L49)):

```csharp
var variantAvailability = new Dictionary<Guid, ProductLocationAvailability>();
foreach (var variant in viewModel.AllVariants)
{
    variantAvailability[variant.Id] = await StorefrontContext.GetProductAvailabilityAsync(variant, 1);
}

var selected = variantAvailability[viewModel.SelectedVariant.Id];
var trackStock = viewModel.SelectedVariant.ProductWarehouses.Any(pw => pw.TrackStock);
var totalStock = selected?.AvailableStock ?? 0;
var canShip = selected?.CanShipToLocation ?? false;
var isLowStock = trackStock && totalStock > 0 && totalStock <= settings.LowStockThreshold;
var inStock = canShip && (selected?.HasStock ?? false);
```

Two store settings control display behavior:

- `ShowStockLevels` (default `false`): propagated on `ProductLocationAvailability.ShowStockLevels`; controls whether exact counts are shown to shoppers.
- `LowStockThreshold` (default `10`): threshold used to flag low stock in templates and backoffice filters.

```razor
@if (availability.HasStock)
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

## Basket Availability

Check all items in the basket before checkout:

```csharp
var availability = await storefrontContext.GetBasketAvailabilityAsync(
    countryCode: "GB", regionCode: null, ct);
// availability.AllItemsAvailable, availability.Items (LineItemId, ProductId, CanShipToLocation, HasStock, StatusMessage)
```

Or pass `basket.LineItems` to avoid reloading the basket. Via REST:

- `GET /api/merchello/storefront/basket/availability?countryCode=GB`
- `GET /api/merchello/storefront/basket?includeAvailability=true` (bundles availability with the basket response in a single call)
