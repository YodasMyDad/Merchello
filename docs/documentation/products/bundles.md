---
title: Product Bundles & Composite Kits
description: Sell fixed kits and configurable component bundles with dynamic warehouse floor-stock calculation, atomic component inventory reservation, COGS rollups, and exploded packing slips.
---

# Product Bundles &amp; Composite Kits

Selling gift sets, starter kits, or multi-SKU furniture sets usually breaks inventory accuracy: either you manually pre-allocate stock into a separate SKU or risk overselling a component that just ran out individually.

Merchello supports both **`PrePacked`** and **`ExplodeComponents`** bundles—calculating real-time warehouse availability dynamically from component stock (`min(floor(componentAvailable / qty))`), atomically reserving and allocating every component SKU through `IInventoryService`, rolling up component COGS, and exploding component pick lines onto PDF Packing Slips and Pick Lists.

## Dynamic Floor-Stock &amp; Fulfilment Flow

```mermaid
flowchart LR
    B["Bundle SKU: Starter Kit\n(2x Coffee Bag + 1x Mug)"] --> Stock["Dynamic Stock Calculator\nCoffee: 11 avail -> floor(11/2) = 5\nMug: 8 avail -> floor(8/1) = 8\nBundle Available = min(5, 8) = 5"]
    Stock --> Inv["IInventoryService (ExplodeComponents)\nAtomically reserves 2x Coffee + 1x Mug\nEmits linked InventoryMovements"]
    Inv --> Doc["PDF Packing Slip &amp; Pick List\nRenders component SKUs + quantities\nfor warehouse pickers"]
```

## Two Fulfilment Modes

| Mode | When to Use | Inventory Behavior |
| --- | --- | --- |
| **`PrePacked`** | Kits already boxed on the shelf under their own barcode | Tracks stock directly on the bundle SKU's own `ProductWarehouse` rows. |
| **`ExplodeComponents`** | Kits picked on demand from individual component bins | Computes available quantity live from component stock across warehouses, atomically reserves/allocates/releases components via `IInventoryService`, and explodes pick lines onto Packing Slips &amp; 3PL payloads. |

## Merchant Setup (Backoffice First)

1. Open any product under **Catalog &amp; Marketing &gt; Products** (select the target variant if the product has multiple variants) and open the **Product Bundle &amp; Kit Configuration** panel.
2. Enable **This product is a Bundle / Kit** and choose **Pre-Packed** or **Explode Components** from the fulfilment mode selector.
3. Click **Select Component Products** to choose component variants from Merchello's built-in Product Picker modal (self and already-added variants are automatically excluded), then set the required **Qty**, optional **Optional** toggle, and optional **Price Adjustment** per row.
4. Review the live **Component COGS** and **Available Floor Stock** metrics and click **Save Bundle Configuration**.

!!! tip "Automatic COGS Rollup"
    When `ExplodeComponents` is active, Merchello can compute the bundle's total component cost of goods automatically so margin reports stay accurate even when component costs change.

## Developer Customization (C#)

```csharp
// Calculate live bundle availability for a specific warehouse
var availableUnits = await productBundleService.CalculateBundleAvailableStockAsync(
    bundleProductId,
    warehouseId,
    cancellationToken);

// Explode an order's bundle line items for custom 3PL / warehouse integrations
var pickLines = await productBundleService.ExplodeBundleAsync(
    bundleProductId,
    bundleQuantity: 3,
    cancellationToken);
```

## Related Guides

- [Inventory and Stock](inventory-and-stock.md)
- [Custom Order Statuses &amp; Print/Export Documents](../orders/custom-statuses-and-documents.md)
- [Variants, Options, and Add-ons](variants-and-options.md)
