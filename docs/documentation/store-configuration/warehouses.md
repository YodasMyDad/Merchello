# Warehouses

Warehouses represent physical storage and dispatch locations. They define shipping origins, eligible delivery regions, per-variant inventory, and optional per-warehouse fulfilment/shipping overrides.

## The Warehouse Model

Source: [Warehouse.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Warehouses/Models/Warehouse.cs)

| Property | Purpose |
| --- | --- |
| `Name`, `Code` | Internal label and reference code (e.g. `UK-FC-01`). |
| `Address` | Owned `Address` used as the shipping "ship-from" origin. |
| `ServiceRegions` | JSON-stored list of `WarehouseServiceRegion` entries defining where the warehouse ships. |
| `ShippingOptions` | Flat-rate shipping options attached to this warehouse. |
| `ProviderConfigs` | JSON-stored `WarehouseProviderConfig` list (markups, days overrides, service exclusions for dynamic carriers). |
| `SupplierId` | Optional owning [supplier](./suppliers.md). |
| `FulfilmentProviderConfigurationId` | Optional fulfilment provider override (overrides the supplier's default). |

## Service Regions

Source: [WarehouseServiceRegion.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Warehouses/Models/WarehouseServiceRegion.cs)

```csharp
public class WarehouseServiceRegion
{
    public string CountryCode { get; set; } = null!; // "US", "GB", or "*" for all countries
    public string? RegionCode { get; set; }          // ISO 3166-2 suffix (e.g. "CA", "NIR") or null
    public bool IsExcluded { get; set; }             // true = explicitly cannot ship here
}
```

Resolution rules in `Warehouse.CanServeRegion(countryCode, regionCode)`:

- **Empty `ServiceRegions`:** serves everywhere.
- **Specificity:** region-specific rules override country-level rules (e.g. `("GB", null, false)` + `("GB", "NIR", true)` serves Great Britain while excluding Northern Ireland).
- **Wildcard:** combine `CountryCode = "*"` with `IsExcluded = true` entries to express "ship everywhere except X".

## Warehouse Selection Priority (Invariant)

`WarehouseService.SelectWarehouseForProduct()` ([WarehouseService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Warehouses/Services/WarehouseService.cs#L35), [SelectWarehouseForProductParameters.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Warehouses/Services/Parameters/SelectWarehouseForProductParameters.cs)) evaluates candidate warehouses in strict order:

1. **`ProductRootWarehouse.PriorityOrder`** — ascending priority of warehouses linked to the product root.
2. **Service region eligibility** — `warehouse.CanServeRegion(countryCode, regionCode)` must be `true`.
3. **Stock availability** — passes immediately when `TrackStock == false`; otherwise requires `Stock - ReservedStock >= quantity`.

If no single eligible warehouse can fulfil the full quantity, Phase 2 allocates across multiple eligible warehouses with available stock (split proportionally in `DefaultOrderGroupingStrategy`). Custom `IOrderGroupingStrategy` implementations should preserve this priority order.

## Storefront & Checkout Impact

- **Availability:** `IStorefrontContextService.GetProductAvailabilityAsync()` counts stock only from warehouses serving the customer's shipping location.
- **Shipping quotes:** `DefaultOrderGroupingStrategy` groups items by warehouse + compatible shipping options and quotes live carriers from each warehouse's origin `Address`.
- **Multi-vendor setups:** link warehouses to a `SupplierId` for supplier-scoped fulfilment defaults or custom vendor-based [order grouping](../shipping/order-grouping.md).

## Next Steps

- [Product Availability](../storefront/product-availability.md) — location-aware stock checks
- [Inventory and Stock](../products/inventory-and-stock.md) — Reserve, Allocate, Release, Reverse lifecycle
- [Shipping Overview](../shipping/shipping-overview.md) — flat-rate and live-rate shipping
- [Suppliers](./suppliers.md) — supplier defaults and Supplier Direct fulfilment
