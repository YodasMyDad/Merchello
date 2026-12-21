---
description: Configure Merchello warehouses and suppliers for physical inventory, ship-from origins, delivery service regions, priority selection, carrier overrides, and Supplier Direct drop-ship fulfilment.
---

# Warehouses & Suppliers

**Warehouses** represent physical storage and dispatch locations (shipping origins, eligible delivery regions, per-variant inventory, carrier markups, and fulfilment overrides). **Suppliers** (vendors) represent companies that own one or more warehouses and are optional for single-vendor stores—primarily used for drop-ship / Supplier Direct fulfilment and multi-vendor setups.

!!! note "Simple Mode vs Advanced Mode"
    **Merchello → Logistics → Warehouses** and **Merchello → Logistics → Suppliers** appear in **Advanced Mode**. In **Simple Mode** (default for fresh installs), Merchello manages a single default warehouse behind **Merchello → Logistics → Shipping**—including single-location **Click & Collect (local pickup)**—while hiding Suppliers, 3PL Fulfilment Providers, and multi-warehouse settings. **Advanced Mode** unlocks multi-location **Click & Collect**, per-warehouse dynamic carrier overrides (`WarehouseProviderConfig`), multiple warehouses, Suppliers, and 3PL fulfilment. Switch modes anytime under **Merchello → Configuration & Developer → Store Settings** (see [Store Settings & Modes](./store-settings.md#simple-mode-vs-advanced-mode-setup-wizard)).

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/warehouses</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Merchello Warehouses Workspace](../assets/screenshots/backoffice-warehouses.png){ loading=lazy }

<figcaption><strong>Multi-Warehouse Management:</strong> Configure regional warehouses across the UK, EU, and US with linked suppliers, service regions, and flat/live shipping options.</figcaption>
</figure>

## Warehouses

Source: [Warehouse.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Warehouses/Models/Warehouse.cs)

| Property | Purpose |
| --- | --- |
| `Name`, `Code` | Internal label and reference code (e.g. `UK-FC-01`). |
| `Address` | Owned `Address` used as the ship-from origin for live carrier quotes. |
| `ServiceRegions` | JSON-stored `WarehouseServiceRegion` list defining eligible delivery destinations. |
| `ShippingOptions` | Flat-rate shipping options attached to this warehouse. |
| `ProviderConfigs` | JSON-stored `WarehouseProviderConfig` list (markups, transit-day overrides, service exclusions for dynamic carriers). |
| `SupplierId` | Optional owning [supplier](#suppliers). |
| `FulfilmentProviderConfigurationId` | Optional fulfilment provider override (overrides the supplier's default). |
| `AllowLocalPickup` | Opt-in Click & Collect (local pickup) flag (defaults to `false`). Pickup-only locations can operate without shipping options or service regions, and `LocalPickup` orders are automatically excluded from 3PL fulfilment submissions. |
| `ExpectedReadyTimeLabel`, `PickupInstructions`, `PickupOperatingHours` | Customer-facing preparation estimate (e.g. `"Usually ready in 2 hours"`), pickup instructions, and validated Mon–Sun collection hours (with Monday copy shortcuts in Backoffice) shown in checkout, order status pages, and pickup emails. |

### Service Regions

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
- **Specificity (`State > Country > Wildcard`):** Region rules override country rules, which override `"*"`; excludes beat includes at equal specificity (e.g. `("GB", null, false)` + `("GB", "NIR", true)` serves Great Britain while excluding Northern Ireland).
- **Wildcard exclusions:** Combine `CountryCode = "*"` with `IsExcluded = true` entries to express "ship everywhere except X".

### Warehouse Selection Priority (Invariant)

`WarehouseService.SelectWarehouseForProduct()` ([WarehouseService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Warehouses/Services/WarehouseService.cs), [SelectWarehouseForProductParameters.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Warehouses/Services/Parameters/SelectWarehouseForProductParameters.cs)) evaluates candidate warehouses in strict order:

1. **`ProductRootWarehouse.PriorityOrder`:** ascending priority of warehouses linked to the product root.
2. **Service region eligibility:** `warehouse.CanServeRegion(countryCode, regionCode)` must be `true`.
3. **Stock availability:** passes immediately when `TrackStock == false`; otherwise requires `Stock - ReservedStock >= quantity`.

If no single eligible warehouse can fulfil the full quantity, Phase 2 allocates proportionally across multiple eligible warehouses (`DefaultOrderGroupingStrategy`). Custom `IOrderGroupingStrategy` implementations must preserve this order.

### Storefront, Checkout & Stock Controls

- **Availability:** `IStorefrontContextService.GetProductAvailabilityAsync()` counts stock only from warehouses serving the customer's shipping location.
- **Shipping quotes:** `DefaultOrderGroupingStrategy` groups items by warehouse + compatible shipping options and quotes live carriers from each warehouse's origin `Address`.
- **Inventory Ledger:** Each warehouse detail workspace includes an **Inventory** view for exact stock counts, positive/negative adjustments with reasons, inter-warehouse transfers, and the immutable [Inventory Movement Ledger](../products/inventory-and-stock.md#immutable-inventory-movement-ledger).

## Suppliers

Source: [Supplier.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Suppliers/Models/Supplier.cs); admin DTOs in [SupplierDetailDto.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Warehouses/Dtos/SupplierDetailDto.cs), `CreateSupplierDto`, and `UpdateSupplierDto`.

| Field | Purpose |
| --- | --- |
| `Name`, `Code` | Supplier display name and reference code (e.g. `MERCH-UK`). |
| `ContactName`, `ContactEmail`, `ContactPhone` | Primary supplier contact details. |
| `Address` | Business/contact address (warehouses own ship-from origins, not suppliers). |
| `Warehouses` | Warehouses owned by this supplier (`Warehouse.SupplierId`). |
| `DefaultFulfilmentProviderConfigurationId` | Default fulfilment provider for the supplier's warehouses (overridable per warehouse). |
| `SupplierDirectProfile` (DTO) | Delivery profile for Supplier Direct (`Email`, `Ftp`, or `Sftp`, plus optional CSV formatting). |

### Vendor-Based Order Grouping

`DefaultOrderGroupingStrategy` (`"default-warehouse"`) groups basket items by warehouse. To split baskets by vendor/supplier instead, implement `IOrderGroupingStrategy` (grouping by `Warehouse.SupplierId` or `ProductRoot.ExtendedData["VendorId"]`) and set `Merchello:OrderGroupingStrategy` in `appsettings.json` (e.g. `"vendor-grouping"`). Unmatched keys log a warning and fall back to `"default-warehouse"`. See [Shipping Overview](../shipping/shipping-overview.md) and [Custom Order Grouping](../extending/custom-order-grouping.md).

### Supplier Direct Fulfilment

With the built-in `"supplier-direct"` fulfilment provider, Merchello transmits purchase orders via **Email**, **FTP**, or **SFTP** (with optional CSV generation) and auto-creates a `Preparing` shipment on submission (tracking numbers are entered manually; no polling/webhooks). Supported `SupplierDirectSubmissionTrigger` modes:

- **`OnPaid`:** submits automatically from the payment-created flow once paid.
- **`ExplicitRelease`:** held until staff release the paid order via `POST /umbraco/api/v1/orders/{orderId}/fulfillment/release` (paid-gated, Supplier Direct only).

See [Fulfilment Overview](../fulfilment/fulfilment-overview.md) and [Supplier Direct](../fulfilment/supplier-direct.md).

## Next Steps

- [Store Settings & Modes](./store-settings.md): Simple vs Advanced Mode
- [Product Availability](../storefront/product-availability.md) & [Inventory and Stock](../products/inventory-and-stock.md)
- [Shipping Overview](../shipping/shipping-overview.md): flat-rate, live-rate, and order grouping
- [Supplier Direct](../fulfilment/supplier-direct.md): Email, FTP/SFTP, and CSV profiles
