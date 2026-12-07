---
description: Configure Merchello warehouses for physical inventory, ship-from origins, delivery service regions, priority selection, and per-warehouse carrier overrides.
---

# Warehouses

Warehouses represent physical storage and dispatch locations. They define shipping origins, eligible delivery regions, per-variant inventory, and optional per-warehouse fulfilment and shipping carrier overrides.

!!! note "Simple Mode vs Advanced Mode"
    The **Warehouses** tree item is visible in **Advanced Mode**. In **Simple Mode** (the default for fresh installs), Merchello manages a single default warehouse automatically behind the streamlined **Shipping** workspace. If you need multiple locations, priority routing, or per-warehouse fulfilment, switch to Advanced Mode anytime under **Merchello > Settings** (see [Store Settings & Modes](./store-settings.md#simple-mode-vs-advanced-mode-setup-wizard)).

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/warehouses</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Warehouses Workspace](../assets/screenshots/backoffice-warehouses.png){ loading=lazy }

<figcaption><strong>Multi-Warehouse Management:</strong> Configure regional warehouses across the UK, EU, and US with linked suppliers, service regions, and flat/live shipping options.</figcaption>
</figure>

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

- **Empty `ServiceRegions`:** Serves everywhere.
- **Specificity:** Region-specific rules override country-level rules, which override wildcards (`State > Country > Wildcard`); excludes beat includes at equal specificity (e.g. `("GB", null, false)` + `("GB", "NIR", true)` serves Great Britain while excluding Northern Ireland).
- **Wildcard:** Combine `CountryCode = "*"` with `IsExcluded = true` entries to express "ship everywhere except X".

## Warehouse Selection Priority (Invariant)

`WarehouseService.SelectWarehouseForProduct()` ([WarehouseService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Warehouses/Services/WarehouseService.cs#L35), [SelectWarehouseForProductParameters.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Warehouses/Services/Parameters/SelectWarehouseForProductParameters.cs)) evaluates candidate warehouses in strict order:

1. **`ProductRootWarehouse.PriorityOrder`:** ascending priority of warehouses linked to the product root.
2. **Service region eligibility:** `warehouse.CanServeRegion(countryCode, regionCode)` must be `true`.
3. **Stock availability:** passes immediately when `TrackStock == false`; otherwise requires `Stock - ReservedStock >= quantity`.

If no single eligible warehouse can fulfil the full quantity, Phase 2 allocates across multiple eligible warehouses with available stock (split proportionally in `DefaultOrderGroupingStrategy`). Custom `IOrderGroupingStrategy` implementations should preserve this priority order.

## Storefront & Checkout Impact

- **Storefront & Checkout Impact:**
  - **Availability:** `IStorefrontContextService.GetProductAvailabilityAsync()` counts stock only from warehouses serving the customer's shipping location.
  - **Shipping quotes:** `DefaultOrderGroupingStrategy` groups items by warehouse + compatible shipping options and quotes live carriers from each warehouse's origin `Address`.
  - **Multi-vendor setups:** Link warehouses to a `SupplierId` for supplier-scoped fulfilment defaults or custom vendor-based [order grouping](../shipping/order-grouping.md).
- **Direct Stock Controls & Audit Ledger:** Each warehouse detail workspace includes an **Inventory** view for setting exact stock counts, applying positive/negative stock adjustments with reasons, transferring stock between warehouses, and inspecting the immutable [Inventory Movement Ledger](../products/inventory-and-stock.md#immutable-inventory-movement-ledger).

## Next Steps

- [Store Settings & Modes](./store-settings.md): switching between Simple and Advanced Mode
- [Product Availability](../storefront/product-availability.md): location-aware stock checks
- [Inventory and Stock](../products/inventory-and-stock.md): Reserve, Allocate, Release, Reverse lifecycle
- [Shipping Overview](../shipping/shipping-overview.md): flat-rate and live-rate shipping
- [Suppliers](./suppliers.md): supplier defaults and Supplier Direct fulfilment
