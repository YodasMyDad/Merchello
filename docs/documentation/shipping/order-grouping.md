---
description: Understand how Merchello splits baskets into shipping groups, when to customize grouping via notifications vs a custom strategy, and the OrderGroupingContext contract.
---

# Order Grouping Strategies

Order grouping strategies determine how a customer's basket is split into one or more **OrderGroups** at checkout — each group gets its own shipping options at checkout and becomes a separate `Order` (and shipment plan) under the customer's single `Invoice`.

## What Multi-Group Checkout Looks Like

- **Single-warehouse store (Simple Mode or one warehouse):** All physical items land in **one group** (labelled `"Shipping"` in Simple Mode), so the customer picks one shipping method for the entire basket.
- **Multi-warehouse or multi-vendor store (Advanced Mode):** Suppose a customer buys a jacket stocked in your London warehouse and a framed print stocked in your US warehouse. Merchello presents **two shipping groups** at checkout — `"Shipment from London"` and `"Shipment from New York"` — each showing only the shipping options available from that warehouse, summing both shipping costs into one checkout total and creating two `Order` records under one `Invoice`.
- **Digital products:** Items with `ProductRoot.IsDigitalProduct = true` are skipped during grouping and never require a shipping selection.

## Should You Customize?

Pick the lightest mechanism that fits your requirement:

| Need | Recommended Approach |
|------|----------------------|
| Single or multi-warehouse stock routing, priority warehouses, split-stock fulfilment | **Keep the default (`default-warehouse`)** — works out of the box. |
| Rename shipment groups, filter or hide options for specific customers, add a handling fee, or block delivery under custom business rules | **Handle `OrderGroupingModifyingNotification`** — tweak the `OrderGroupingResult` without reimplementing warehouse allocation or rate quoting. |
| Group items by a completely different axis (marketplace `VendorId`, chilled vs ambient cold-chain, or pre-order release dates) | **Implement a custom `IOrderGroupingStrategy`** — see [Custom Order Grouping Strategies](../extending/custom-order-grouping.md). |

## How It Works

During checkout, [`IShippingService.GetShippingOptionsForBasket()`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Services/Interfaces/IShippingService.cs) preloads products and warehouses into an `OrderGroupingContext`, runs the active [`IOrderGroupingStrategy`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Strategies/Interfaces/IOrderGroupingStrategy.cs), and publishes grouping notifications around the returned `OrderGroupingResult`.

!!! important "Always enter through IShippingService"
    `IShippingService.GetShippingOptionsForBasket()` is the basket-level entry point and resolves the active strategy internally. Never call grouping strategies directly from controllers.

Each `OrderGroup` contains:

| Property | Type | Description |
| -------- | ---- | ----------- |
| `GroupId` | `Guid` | Deterministic ID stable across requests (default: MD5 of `warehouseId` + sorted option IDs) |
| `GroupName` | `string` | Customer-facing label (e.g., `"Shipment from London"`, or `"Shipping"` in Simple Mode) |
| `WarehouseId` | `Guid?` | Fulfilling warehouse (`null` allowed for non-warehouse/vendor strategies) |
| `LineItems` | `List<ShippingLineItem>` | Basket items and allocated quantities assigned to this group |
| `AvailableShippingOptions` | `List<ShippingOptionInfo>` | Flat-rate and dynamic shipping options for this group |
| `SelectedShippingOptionId` | `string?` | Selected `SelectionKey` (`so:{guid}` or `dyn:{provider}:{serviceCode}`) |
| `Metadata` | `Dictionary<string, object>` | Extensible strategy metadata (e.g., `VendorId`) |

## Default Strategy: Warehouse Grouping

[`DefaultOrderGroupingStrategy`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Strategies/DefaultOrderGroupingStrategy.cs) (key: `"default-warehouse"`) groups shippable items by warehouse:

1. **Validates destination:** Fails fast if `ShippingAddress.CountryCode` is empty.
2. **Skips digital items:** Line items with `ProductRoot.IsDigitalProduct = true` are excluded.
3. **Selects warehouse:** Calls `IWarehouseService.SelectWarehouseForProduct()` using priority: `ProductRootWarehouse.PriorityOrder` → service region eligibility → stock (`Stock - Reserved >= quantity`).
4. **Splits multi-warehouse stock:** If no single warehouse can cover the quantity, allocates across multiple warehouses cleanly across separate groups.
5. **Groups items:** Combines items sharing the same warehouse and compatible shipping options (or per-line-item `LineItemShippingSelections` during order editing).
6. **Applies flat-rate weight & postcode pricing:** Recalculates flat-rate option costs from each group's combined package weight and postcode rules so weight tiers apply accurately.
7. **Fetches dynamic rates:** Queries `IShippingQuoteService.GetQuotesForWarehouseAsync()` sequentially per group — skipped for any group containing a product with `ProductRoot.AllowExternalCarrierShipping = false`.

## Selection Keys

Customer selections use a stable key contract parsed into `Order.ShippingProviderKey`, `Order.ShippingServiceCode`, and `Order.ShippingServiceName`:

- **Flat-rate:** `so:{shippingOptionGuid}` (e.g., `so:a1b2c3d4-...`)
- **Dynamic:** `dyn:{provider}:{serviceCode}` (e.g., `dyn:fedex:FEDEX_GROUND`)

## Configuring a Custom Strategy

Configure the active strategy in `appsettings.json` by metadata **key** or fully qualified type name (`OrderGroupingStrategyResolver` matches key first, then `FullName` / `AssemblyQualifiedName`, falling back to `"default-warehouse"`):

```json
{
  "Merchello": {
    "OrderGroupingStrategy": "vendor-grouping"
  }
}
```

`ExtensionManager` discovers `IOrderGroupingStrategy` implementations automatically and injects constructor dependencies (for external assemblies not loaded at startup, pass them to `AddMerchello(pluginAssemblies)`).

!!! tip "Key invariants for custom strategies"
    - Fail fast with `OrderGroupingResult.Fail("Country required")` when `ShippingAddress.CountryCode` is empty.
    - Generate **deterministic `GroupId` values** (for example, hashed from the grouping key) so customer shipping selections persist across recalculations.
    - Call `.UnwrapJsonElement()` before `.ToString()` or `Convert.*` when reading `ExtendedData` dictionaries.
    - Enforce `ProductRoot.AllowExternalCarrierShipping = false` and skip `ProductRoot.IsDigitalProduct = true`.
    - See [Custom Order Grouping Strategies](../extending/custom-order-grouping.md) for a complete vendor-grouping implementation.

## OrderGroupingContext Reference

| Property | Description |
| -------- | ----------- |
| `Basket` | Basket with line items to group |
| `BillingAddress` / `ShippingAddress` | Customer addresses |
| `CustomerId` / `CustomerEmail` | Authenticated customer details (if available) |
| `Products` | Preloaded `IReadOnlyDictionary<Guid, Product>` keyed by `ProductId` (avoids N+1) |
| `Warehouses` | Preloaded `IReadOnlyDictionary<Guid, Warehouse>` keyed by `WarehouseId` |
| `SelectedShippingOptions` | Existing selections keyed by `GroupId` (`SelectionKey` values) |
| `LineItemShippingSelections` | Per-line-item `(WarehouseId, SelectionKey)` overrides (order edit flow) |
| `ExtendedData` | Custom context dictionary |

## Notifications

`ShippingService` and `CheckoutService` publish two notifications centrally around every strategy pass (individual strategies — including `DefaultOrderGroupingStrategy` — do **not** publish these directly):

- **`OrderGroupingModifyingNotification`** (cancelable) — modify groups, add surcharges, rename groups, or cancel grouping before options reach checkout.
- **`OrderGroupingNotification`** (read-only) — post-grouping observation, telemetry, and logging.

## Next Steps

- [Custom Order Grouping Strategies](../extending/custom-order-grouping.md) — step-by-step custom strategy walkthrough
- [Notification System](../notifications/notification-system.md) — handling `OrderGroupingModifyingNotification`
- [Shipping Overview](shipping-overview.md) — warehouse allocation and selection keys
- [Checkout Shipping Selection](../checkout/checkout-shipping.md) — rendering shipping groups on your storefront
