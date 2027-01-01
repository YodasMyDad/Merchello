---
title: Product Bundles & Composite Kits
description: Sell fixed kits and configurable component bundles with dynamic warehouse floor-stock calculation, atomic component inventory reservation, COGS rollups, cycle validation, and exploded packing slips.
---

# Product Bundles & Composite Kits

<p class="merch-lead">
  Sell gift sets, starter kits, and multi-SKU bundles without overselling individual components. Merchello computes live warehouse availability dynamically from component stock, atomically reserves every component SKU on checkout, rolls up live COGS, and explodes component pick lines onto Packing Slips and Pick Lists.
</p>

<figure class="merch-shot" markdown="1">
<div class="merch-shot__chrome">
  <span class="merch-shot__dots"><span></span><span></span><span></span></span>
  <span class="merch-shot__url">/umbraco/section/merchello/products (Product Bundle &amp; Kit)</span>
  <span class="merch-shot__zoom-hint">Click to zoom</span>
</div>

![Product Bundle and Kit Configuration Panel](../assets/screenshots/backoffice-product-bundles.png){ loading=lazy }

<figcaption><strong>Product Bundle &amp; Kit Configuration:</strong> Choose <code>Explode Components</code> or <code>Pre-Packed</code>, pick component variants via the built-in Product Picker, and monitor live Component COGS rollup automatically.</figcaption>
</figure>

## Dynamic Floor-Stock & Fulfilment Flow

```mermaid
flowchart LR
    B["Bundle SKU: Starter Kit<br/>(2x Coffee Bag + 1x Mug)"] --> Stock["Dynamic Stock Calculator<br/>Coffee: 11 avail → floor(11/2) = 5<br/>Mug: 8 avail → floor(8/1) = 8<br/>Bundle Available = min(5, 8) = 5"]
    Stock --> Inv["IInventoryService (ExplodeComponents)<br/>Atomically reserves 2x Coffee + 1x Mug<br/>Emits linked InventoryMovements"]
    Inv --> Doc["PDF Packing Slip & Pick List<br/>Renders component SKUs + quantities<br/>for warehouse pickers"]
```

## Two Fulfilment Modes (`BundleFulfilmentMode`)

| Mode | Enum Value | When to Use | Inventory Behavior |
| --- | :---: | --- | --- |
| **`PrePacked`** | `0` | Kits already boxed on the shelf under their own barcode | Tracks stock directly on the bundle SKU's own `ProductWarehouse` rows. |
| **`ExplodeComponents`** | `1` | Kits picked on demand from individual component bins | Computes available quantity live from component stock across warehouses, atomically reserves/allocates/releases components via `IInventoryService`, and explodes pick lines onto Packing Slips & 3PL payloads. |

### Changing a Bundle That Is on Open Orders

An order remembers what was in an **Explode Components** bundle when it was placed. If you change the bundle later, open orders keep the parts they were sold with: these are reserved, sent to a fulfilment provider, taken from stock when the order ships, and given back when it is cancelled or returned. New orders get the new parts. The same applies to a [draft order](../orders/draft-orders-and-quotes.md) that holds stock, and to each subscription renewal once it is made.

- If staff raise the quantity of a bundle on an order, the extra units have the same parts as the rest of the order. To send the new parts instead, remove the line and add the bundle again.
- Orders placed before version 2.17.0, 3.17.0 or 4.17.0 have no such record. They follow the bundle as it is now until they are sent to a fulfilment provider, so finish or check them before you change a bundle.
- A product with its own stock (**Pre-Packed**, or no bundle) cannot become an **Explode Components** bundle while it is on open orders or reserved for a draft order. Those reserved the stock of the product itself, which such a bundle does not use. Finish or cancel them first, or make a new product for the bundle. The other way round is possible: open orders remember their parts.

### Digital Parts

A component can be a [digital product](digital-products.md). In both modes the buyer gets its files the way they would if they bought it alone: download links and the delivery email when the order is paid, with the expiry and download limit of that digital product.

- The buyer needs a customer account, as for any digital product.
- The order still has to be sent. It is not completed when it is paid.
- Optional components are not delivered.
- An order remembers which digital products the bundle had when it was sold. If you change the bundle later, earlier buyers keep what they bought and do not get what you added. The files, expiry and download limit are those the digital product has when the links are made, so a new edition of a file also reaches earlier buyers when you regenerate their links.
- Each subscription renewal sells the bundle as it is at that renewal.
- Orders without this record, such as older or imported orders, get the digital components that the bundle has when their first links are made. After that, they keep those files. If the bundle is a digital product itself, its own files do not count for this: you can still send the files of its components with **Regenerate Download Links**.

Inside an **Explode Components** bundle, a digital product needs no stock and no warehouse: only the physical parts decide how many you can sell, and only they are reserved, sent to a fulfilment provider and taken from stock. A bundle with only digital parts goes by its own stock record, like any other product.

## Merchant Setup (Backoffice First)

1. Open any product under **Merchello → Catalog & Marketing → Products** (select the target variant if the product has multiple variants) and scroll to **Product Bundle & Kit Configuration**.
2. Enable **This product is a Bundle / Kit** and choose **Pre-Packed** or **Explode Components**.
3. Click **Select Component Products** to choose component variants from Merchello's built-in Product Picker modal (self and already-added variants are excluded automatically), then set **Qty**, optional **Optional** toggle, and optional **Price Adjustment** per row.
4. Review the live **Component COGS** rollup and click **Save Bundle Configuration**. The cost is explained below.

### Bundles in More Than One Store

All stores share a bundle. If a store [sells only assigned products](../global-commerce/multi-store-storefront.md), staff who select that store see only the parts it lists. The page says how many other parts there are, and they stay in the bundle when it is saved. Select **All Stores** to see and change every part.

### Bundle Cost

- **Explode Components:** the cost is always the sum of the components that are not optional. When the cost of a component changes, in the product editor, an import or an AI proposal, every bundle that contains it gets the new cost in the same save, also bundles inside bundles. A cost that you type on such a bundle is replaced by the sum. A bundle with only optional components has no sum: saving the bundle sets its cost to 0, and a cost that you type after that is kept.
- **Pre-Packed:** the bundle keeps its own cost, which you type in the product editor. Changes to its components do not affect it.
- Orders keep the cost that they were placed with.

### Graph & Validation Rules

`ProductBundleService` automatically guards against broken bundle graphs:

- Duplicate component IDs are deduplicated by summing quantities; entries with `Quantity <= 0` are dropped.
- Direct self-inclusion (`ComponentProductId == productId`) and indirect cycles (`A -> B -> A`, checked via BFS) are rejected with clear validation messages.
- Bundles can be nested up to `16` levels deep, with at most `2048` different **Explode Components** bundles in one bundle. Ordinary components do not count. A larger bundle is refused with an error, never cut short.

## Developer Usage (C# & Admin API)

### Backoffice API (`ProductsApiController`)

- `GET /umbraco/api/v1/products/{productId:guid}/bundle-components?warehouseId={optional}` → returns `ProductBundleConfigDto` (`ProductId`, `IsBundle`, `FulfilmentMode`, `ComputedComponentCogs`, `ComputedAvailableStock`, `Components`).
- `PUT /umbraco/api/v1/products/{productId:guid}/bundle-components` with `SaveProductBundleConfigDto` (`IsBundle`, `FulfilmentMode`, `Components`) → saves and returns the recalculated `ProductBundleConfigDto`.

### C# Service (`IProductBundleService`)

```csharp
// Save bundle configuration programmatically
var saved = await productBundleService.SaveBundleConfigAsync(
    bundleProductId,
    new SaveProductBundleConfigDto
    {
        IsBundle = true,
        FulfilmentMode = BundleFulfilmentMode.ExplodeComponents,
        Components =
        [
            new ProductBundleComponentInputDto { ComponentProductId = teeVariantId, Quantity = 1 },
            new ProductBundleComponentInputDto { ComponentProductId = mugVariantId, Quantity = 1 }
        ]
    },
    cancellationToken);

// Calculate live bundle availability for a specific warehouse
var availableUnits = await productBundleService.CalculateBundleAvailableStockAsync(
    bundleProductId, warehouseId, cancellationToken);

// Explode an order's bundle line items for custom 3PL / warehouse integrations
var pickLines = await productBundleService.ExplodeBundleAsync(
    bundleProductId, bundleQuantity: 3, cancellationToken);
```

### Storefront Rendering

- Merchello's built-in `ProductCard` widget (`Views/Shared/Merchello/Widgets/ProductCard.cshtml` in the Starter Site) automatically badges bundle products when `product.IsBundle` is `true`.
- Call `IProductBundleService.GetBundleConfigAsync(variant.Id)` on your product detail page (or inspect bundle component data in `CatalogProductDetailDto`) to display included items and savings to shoppers.

## Related Guides

- [Inventory and Stock](inventory-and-stock.md) · [Custom Order Statuses & Print/Export Documents](../orders/custom-statuses-and-documents.md) · [Variants, Options, and Add-ons](variants-and-options.md)
