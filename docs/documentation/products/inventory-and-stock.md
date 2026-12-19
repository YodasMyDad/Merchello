---
description: Track per-warehouse product stock, reservations, allocations, and concurrency-safe updates through IInventoryService.
---

# Inventory and Stock Management

Merchello tracks inventory per product variant per warehouse via `ProductWarehouse`.

> **Invariant:** All stock mutations must go through `IInventoryService`. Never modify `Stock`, `ReservedStock`, or `TrackStock` directly; the service enforces lifecycle math, optimistic concurrency retries, default-variant failover, and domain notifications.

Sources: [IInventoryService.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Products/Services/Interfaces/IInventoryService.cs), [ProductWarehouse.cs](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Products/Models/ProductWarehouse.cs).

## Stock Tracking Model

Each `ProductWarehouse` row stores:

| Property | Description |
|----------|-------------|
| `Stock` | Total physical units on hand |
| `ReservedStock` | Units held by unshipped orders |
| `TrackStock` | Defaults to `false`. When `false`, available stock is `int.MaxValue` and all stock mutations succeed as no-ops |
| `ReorderPoint` / `ReorderQuantity` | Optional per-warehouse low-stock threshold and reorder quantity. When `ReorderPoint` is `null` on tracked items, `LowStockNotification`, `IWarehouseService.GetLowStockProducts`, `IWarehouseService.GetWarehouseInventory`, `IProductService.QueryProducts(StockStatusFilter = LowStock)`, and the AI `merchello_get_stock_alerts` tool automatically fall back to the Store's `LowStockThreshold` (**Merchello > Store Settings > Store**, default `5`) |
| `AllowBackorder` / `BackorderLimit` | Opt-in backorder policy (`AllowBackorder` defaults to `false`). When `true`, tracked items may reserve beyond physical `Stock` up to `BackorderLimit` (`null` = unlimited), routing orders to `OrderStatus.AwaitingStock` |
| `RowVersion` | Concurrency token for optimistic locking |

**Available stock** is `Math.Max(0, Stock - ReservedStock)`. Never check `Stock` alone.

## Stock Lifecycle

| Stage | Method (`IInventoryService`) | Mutation | Notes |
|-------|------------------------------|----------|-------|
| Order placed | `ReserveStockAsync(productId, warehouseId, qty, ct)` / `ReserveStockDetailedAsync(...)` | `ReservedStock += qty` | Requires `Stock - ReservedStock >= qty` unless `AllowBackorder == true` (in which case `(ReservedStock + qty) - Stock <= BackorderLimit`, or unlimited when `BackorderLimit == null`) |
| Order shipped | `AllocateStockAsync(productId, warehouseId, qty, ct)` | `Stock -= qty`, `ReservedStock -= qty` (clamped at 0) | Fires `LowStockNotification` if `Stock <= (ReorderPoint ?? Store.LowStockThreshold)`; if default variant hits 0, calls `IProductService.EnsureDefaultVariantIsAvailableAsync()` (reassigns to cheapest available variant) |
| Order cancelled | `ReleaseReservationAsync(productId, warehouseId, qty, ct)` | `ReservedStock -= qty` (clamped at 0) | Undoes reservation before shipment |
| Shipment returned | `ReverseAllocationAsync(productId, warehouseId, qty, ct)` | `Stock += qty` | Restores physical stock; leaves `ReservedStock` untouched |

All four mutations return `CrudResult<bool>`. Always verify `result.Success`.

## Checking Availability

```csharp
// Single variant + warehouse (returns int.MaxValue if TrackStock == false)
int available = await inventoryService.GetAvailableStockAsync(productId, warehouseId, ct);
bool isTracked = await inventoryService.IsStockTrackedAsync(productId, warehouseId, ct);

// Validate all line items on an Order
var orderCheck = await inventoryService.ValidateStockAvailabilityAsync(order, ct);

// Bulk basket validation in a single DB round-trip (aggregates split quantities)
var items = basketLineItems.Select(li => (li.ProductId, li.WarehouseId, li.Quantity));
var basketCheck = await inventoryService.ValidateBasketStockAsync(items, ct);
if (!basketCheck.IsValid)
{
    foreach (var issue in basketCheck.UnavailableItems)
    {
        // StockValidationItem: issue.ProductId, issue.ProductName, issue.Requested, issue.Available, issue.WarehouseId
    }
}
```

For customer-facing availability filtered by shipping region, use `IStorefrontContextService.GetProductAvailabilityAsync()` (see [Product Availability](../storefront/product-availability.md)).

## Concurrency Handling

All stock mutations use `ProductWarehouse.RowVersion` optimistic concurrency. On `DbUpdateConcurrencyException`, `InventoryService` makes up to **3 attempts** (`MaxRetryAttempts = 3`), delaying `10ms` after attempt 1 and `20ms` after attempt 2 before returning a concurrency error on attempt 3.

## Inventory Notifications

| Operation | Before (Cancelable) | After |
|-----------|---------------------|-------|
| Reserve | `StockReservingNotification` | `StockReservedNotification` |
| Release | `StockReleasingNotification` | `StockReleasedNotification` |
| Allocate | `StockAllocatingNotification` | `StockAllocatedNotification` |
| Reverse | - | `StockAdjustedNotification` |
| Low stock | - | `LowStockNotification` (`ProductId`, `WarehouseId`, `ProductName`, `CurrentStock`, `Threshold`) |

Cancel a stock operation by implementing `INotificationAsyncHandler<T>` and calling `CancelOperation(reason)`:

```csharp
using Merchello.Core.Notifications.Inventory;
using Umbraco.Cms.Core.Events;

public class HoldStockHandler : INotificationAsyncHandler<StockReservingNotification>
{
    public Task HandleAsync(StockReservingNotification notification, CancellationToken ct)
    {
        if (IsHeld(notification.ProductId))
        {
            notification.CancelOperation("Product is temporarily held.");
        }
        return Task.CompletedTask;
    }
}
```

## Multi-Warehouse Selection

When a product is assigned to multiple warehouses, warehouse selection follows a strict priority order (preserved by custom grouping strategies; see [Order Grouping Strategies](../shipping/shipping-overview.md#order-grouping-strategies)):

1. **`ProductRootWarehouse.PriorityOrder`:** lowest value first.
2. **Service region eligibility:** warehouse must serve the destination country/region.
3. **Stock availability:** `Stock - ReservedStock >= requested quantity` (with multi-warehouse splitting if no single warehouse can cover the full quantity).

Use [`IWarehouseService.SelectWarehouseForProduct()`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Warehouses/Services/WarehouseService.cs#L35), as called by [`DefaultOrderGroupingStrategy`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Checkout/Strategies/DefaultOrderGroupingStrategy.cs#L84).

## Backorders, Pre-Orders & Automatic FIFO Promotion

Enable backorders per variant & location on `ProductWarehouse` (`AllowBackorder = true`, optional `BackorderLimit`) and optionally mark variants as pre-orders on `Product` (`IsPreOrder = true`, `ExpectedReleaseDateUtc`):

1. **Checkout & Reservation:** When on-hand stock cannot cover the requested quantity, `IWarehouseService.SelectWarehouseForProduct` and `IStorefrontContextService.GetBasketAvailabilityAsync` evaluate backorder-enabled warehouses (including exploded bundle components via `IProductBundleService.CalculateBundleStockCapacityAsync`) and `IInventoryService.ReserveStockDetailedAsync()` reserves beyond zero up to `BackorderLimit`. Backorder/pre-order status and expected release dates are disclosed to shoppers prior to payment across PDP, Basket, Mini-Cart, Checkout, and Order Confirmation.
2. **Awaiting Stock Routing & 3PL Guard:** `InvoiceService` routes any order containing a backordered item to `OrderStatus.AwaitingStock` and stamps `IsBackorder`, `IsPreOrder`, and `ExpectedReleaseDateUtc` onto `LineItem.ExtendedData` (localized in confirmation emails and storefront/headless availability APIs). Both `FulfilmentSubmissionService` and `IShipmentService` block premature 3PL submission or shipment creation while an order is `AwaitingStock`, and `FulfilmentSyncService` excludes `AwaitingStock` demand from `ReservedStock` so 3PL inventory syncs never fabricate phantom stock.
3. **Strict FIFO Replenishment Promotion:** Whenever physical stock is increased (`StockAdjustedNotification` from manual adjustments, exact counts, transfers, return restocks, disabling `TrackStock`, or 3PL `FulfilmentSyncService`), a reservation is released (`StockReleasedNotification`), or payment settles (`PaymentCreatedNotification`/`PaymentCapturedNotification`), `BackorderPromotionHandler` invokes `IBackorderPromotionService.PromoteAwaitingStockOrdersAsync()`. Under sorted stock locks, it ignores unpaid abandoned checkouts, protects reservations held by non-awaiting orders/draft holds and blocked multi-line older orders, and strictly promotes the oldest settled/approved-terms `AwaitingStock` orders (FIFO) atomically to `OrderStatus.ReadyToFulfill`. For paid 3PL orders, `FulfilmentHoldReleaseHandler` automatically submits promoted orders to the configured fulfilment provider.

## Dedicated Inventory Screen (Simple & Enterprise Modes)

**Merchello > Catalog & Marketing > Inventory** is available in **both Simple Mode and Enterprise Mode**:

- Search across all tracked & untracked physical SKUs by product name, SKU, vendor, or location, and filter by stock status (`In Stock`, `Low Stock`, `Out of Stock`, `Backordered / Backorder Open`, `Untracked`).
- Apply inline **Adjust (+/-)** or **Set Exact** stock changes with preset or custom reasons (plus **Transfer** between locations in multi-warehouse Enterprise Mode).
- Inspect the cross-location **Movement History** tab filtered by location, movement type, or search query.
- Manage shopper restock alerts in the **Back-in-Stock Waitlist** tab (KPI cards, top waitlisted products, status/search filtering, delete, and manual **Process Restock Alerts** trigger).

## Back-in-Stock Waitlist ("Notify Me")

Capture shopper demand when tracked products or exploded bundles sell out and automatically notify waitlisted shoppers FIFO when stock returns above your threshold:

- **Store Configuration (**Merchello &rarr; Store Settings &rarr; Back-in-Stock Waitlist**):** Toggle `Enabled`, set `MinStockToNotify` (default `1`), `BatchSize`, `MaxNotificationsPerRun`, and `ExpireAfterDays` (auto-expiring stale active requests). Settings are store-scoped and round-trip through `StoreConfigSyncService`.
- **Storefront Capture &amp; Drop-In Widget:** Out-of-stock variants render the "Notify me when back in stock" form on the Starter Site PDP, or embed `<merchello-back-in-stock product-id="..." />` / `@await Component.InvokeAsync("MerchelloBackInStock", new { product = Model.SelectedVariant })` anywhere in your storefront. Public endpoints (`GET /api/merchello/storefront/back-in-stock/product/{productId}/status`, `POST /subscribe`, `POST /unsubscribe`) enforce per-IP rate limiting, silent bot honeypot trapping, store-scoped deduplication (`StoreId` + `ProductId` + normalized email), and RFC 8058 one-click unsubscribe at `/waitlist/unsubscribe`.
- **Batched Restock Alerts &amp; GDPR Parity:** Whenever stock increases (`StockAdjustedNotification` or `StockReleasedNotification`), `BackInStockTriggerHandler` signals `BackInStockNotificationJob` to dispatch FIFO batched `BackInStockNotification` alerts using the built-in `inventory.back_in_stock` MJML template (`BackInStock.cshtml`), including for `ExplodeComponents` bundles when component inventory becomes sufficient. Subscriptions are fully integrated with GDPR DSAR export, Right-to-Erasure (including `OutboundDelivery` scrubbing), customer hard-delete, and customer merge.

| Method | Route | Surface | Purpose |
| --- | --- | --- | --- |
| `GET` | `/api/merchello/storefront/back-in-stock/product/{productId}/status` | Storefront | Check waitlist availability and stock status for a variant |
| `POST` | `/api/merchello/storefront/back-in-stock/subscribe` | Storefront (`10/min` + `40/hr` per IP) | Register email for restock alert (deduplicated per store + variant) |
| `POST` | `/api/merchello/storefront/back-in-stock/unsubscribe` | Storefront (`20/min/IP`) | Token-based opt-out (plus `/waitlist/unsubscribe` browser + RFC 8058 one-click) |
| `GET` | `/umbraco/api/v1/back-in-stock` | Backoffice (`Catalog.Read`) | Paginated waitlist subscriptions (`?status=&productId=&search=`) |
| `GET` | `/umbraco/api/v1/back-in-stock/summary` | Backoffice (`Catalog.Read`) | Waitlist KPIs &amp; top waitlisted products |
| `DELETE` | `/umbraco/api/v1/back-in-stock/{id}` | Backoffice (`Catalog.Write`) | Remove a subscription |
| `POST` | `/umbraco/api/v1/back-in-stock/process` | Backoffice (`Catalog.Write`) | Trigger immediate restock alert dispatch pass |

## Immutable Inventory Movement Ledger

Every tracked stock and reservation mutation records an immutable [`InventoryMovement`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Products/Models/InventoryMovement.cs) ledger row storing `MovementType`, `QuantityDelta`, `ReservedDelta`, `StockBefore` / `StockAfter`, `ReservedBefore` / `ReservedAfter`, optional `Reason`, `ReferenceId` / `ReferenceType` (e.g., paired `"Transfer"` correlation GUID, `"Order"`, or `"FulfilmentSync"`), `ActorName`, and `DateCreatedUtc`.

| `InventoryMovementType` | Value | Trigger |
| --- | ---: | --- |
| `ManualSet` | `0` | Explicit stock count set in backoffice or API |
| `ManualAdjustment` | `10` | Positive or negative delta adjustment (restock, shrinkage, damage) |
| `Reserved` | `20` | Stock reserved for an order |
| `ReservationReleased` | `30` | Reservation released (e.g., order cancelled before shipment) |
| `Allocated` | `40` | Reserved stock deducted on shipment |
| `AllocationReversed` | `50` | Allocated stock returned/restocked to on-hand inventory |
| `AllocationRestoredToReservation` | `60` | Allocated stock restored to both on-hand and reserved inventory (e.g., shipment cancelled) |
| `TransferOut` / `TransferIn` | `70` / `80` | Stock transferred between two warehouses (correlated by a shared `ReferenceId`) |
| `FulfilmentSync` | `90` | Stock updated by a 3PL fulfilment inventory sync |

### Warehouse Stock & Ledger Admin API (`/umbraco/api/v1`)

| Method | Route | Permission | Purpose |
| --- | --- | --- | --- |
| `GET` | `/inventory` | `Settings.Read` / `Catalog.Read` / `Orders.Read` | Paginated cross-location variant stock levels (`?warehouseId=&search=&stockStatus=&lowStockOnly=true`) |
| `GET` | `/inventory/movements` | `Settings.Read` / `Catalog.Read` / `Orders.Read` | Paginated cross-location immutable movement ledger (`?warehouseId=&productId=&movementType=&search=`) |
| `GET` | `/warehouses/{warehouseId}/inventory` | `Settings.Read` / `Catalog.Read` / `Orders.Read` | Paginated variant stock levels (`?search=&lowStockOnly=true`) |
| `POST` | `/warehouses/{warehouseId}/stock/set` | `Settings.Write` / `Catalog.Write` | Set exact stock quantity, reorder point/quantity, and reason |
| `POST` | `/warehouses/{warehouseId}/stock/adjust` | `Settings.Write` / `Catalog.Write` | Apply a non-zero positive/negative stock adjustment with reason |
| `POST` | `/warehouses/stock/transfer` | `Settings.Write` / `Catalog.Write` | Transfer stock between two warehouses (records paired `TransferOut` + `TransferIn` rows) |
| `GET` | `/warehouses/{warehouseId}/stock/movements` | `Settings.Read` / `Catalog.Read` / `Orders.Read` | Paginated immutable movement ledger (`?productId=&movementType=&search=`) |
