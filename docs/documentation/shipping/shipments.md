---
description: Track physical order fulfilment through Preparing, Shipped, Delivered, and Cancelled shipment lifecycles.
---

# Shipments

Shipments track physical fulfilment of an order: picking, packing, carrier handoff, and delivery. Each order supports one or more shipments for full or partial fulfilment.

## Shipment Lifecycle

[`ShipmentStatus`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Models/ShipmentStatus.cs) supports both **Parcel** (`ShipmentType.Parcel = 0`) and **Click & Collect Local Pickup** (`ShipmentType.LocalPickup = 1`) lifecycles validated by [`ShipmentStatusExtensions.CanTransitionTo()`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello.Core/Shipping/Extensions/ShipmentStatusExtensions.cs):

| Status | Value | Applies To | Allowed Next States | Notes |
| ------ | ----- | ---------- | ------------------- | ----- |
| `Preparing` | `0` | Parcel & Pickup | Parcel: `Shipped`, `Cancelled` · Pickup: `ReadyForPickup`, `Cancelled` | Created; staff picking/packing |
| `Shipped` | `10` | Parcel | `Delivered`, `Cancelled` | Handed to carrier; sets `ShippedDate` |
| `ReadyForPickup` | `15` | Pickup | `PickedUp`, `Cancelled` | Packed & awaiting in-store collection; sets `ReadyForPickupDate`, fires `shipment.ready_for_pickup` email, keeps order in `Processing` |
| `Delivered` | `20` | Parcel | *(terminal)* | Delivered to customer; sets `ActualDeliveryDate` |
| `PickedUp` | `25` | Pickup | *(terminal)* | Collected in store; sets `PickedUpDate`, `ActualDeliveryDate`, optional `PickedUpBy` (scrubbed on GDPR erasure), and `PickupConfirmedByUser`; fires `shipment.picked_up` email and completes the order |
| `Cancelled` | `30` | Parcel & Pickup | *(terminal)* | Shipment cancelled |

You cannot jump directly from `Preparing` to `Delivered` or `PickedUp`, parcel shipments cannot transition to pickup states (and vice versa), and terminal states (`Delivered`, `PickedUp`, `Cancelled`) cannot transition further. For pickup orders, passing `MarkAsReadyForPickup = true` on `CreateShipmentParameters` creates the shipment directly in `ReadyForPickup` and strips carrier/tracking fields.

## Creating Shipments

### Single Shipment (Standard & Partial)

Use `IShipmentService.CreateShipmentAsync()` for specific line items and quantities (returns `CrudResult<Shipment>`):

```csharp
var result = await shipmentService.CreateShipmentAsync(new CreateShipmentParameters
{
    OrderId = orderId,
    LineItems = new Dictionary<Guid, int>
    {
        [lineItemId1] = 2,
        [lineItemId2] = 1
    },
    Carrier = "UPS",
    TrackingNumber = "1Z999AA10123456784",
    TrackingUrl = "https://tracking.ups.com/..."
}, ct);
```

Validates that the order exists, each line item belongs to the order, each item is shippable (`LineItemType.Product` or `LineItemType.Custom`), and requested quantities do not exceed remaining unshipped quantities.

### Batch Shipments by Warehouse

Use `IShipmentService.CreateShipmentsFromOrderAsync()` to ship all (or specified) items grouped by warehouse and allocate inventory automatically:

```csharp
var shipments = await shipmentService.CreateShipmentsFromOrderAsync(new CreateShipmentsParameters
{
    OrderId = orderId,
    ShippingAddress = shippingAddress,
    TrackingNumber = "TRACK123"
}, ct);
```

Throws `InvalidOperationException` if the order does not exist, is `Cancelled`, or is already `Shipped`/`Completed`. For each shipped product item, it calls `IInventoryService.AllocateStockAsync()` (`Stock -= qty`, `Reserved -= qty`); insufficient stock logs a warning without aborting shipment creation. (`CreateShipmentAsync()` does not allocate stock directly.)

## Automatic Order Status Updates

Shipments start in `Preparing` status, and `IShipmentService` keeps `Order.Status` synchronized automatically:

| Shipment Event | Resulting Order Status |
| -------------- | ---------------------- |
| First shipment created (`Preparing`) on `Pending` / `ReadyToFulfill` order | `Processing` |
| Partial shipment marked `Shipped` (some shippable items still unshipped) | `PartiallyShipped` |
| All shippable quantities in `Shipped` or `Delivered` shipments | `Shipped` (sets `Order.ShippedDate`) |
| All shipments `Delivered` (or all have `ActualDeliveryDate` while order is `Shipped`) | `Completed` (sets `Order.CompletedDate`) |
| Shipment deleted | Recalculates to `Shipped`, `PartiallyShipped`, `Processing` (if `Preparing` shipments remain), or `ReadyToFulfill` (clears `ShippedDate`/`CompletedDate`) |

For partial fulfilment (e.g., shipping 3 of 5 units now), create a shipment for 3 units (order enters `Processing`), then mark it `Shipped` (order enters `PartiallyShipped`). Once the remaining 2 units are shipped, the order moves to `Shipped`.

## Updating & Deleting Shipments

```csharp
// Update tracking details (null fields are left unchanged; auto-completes order if all shipments have ActualDeliveryDate)
await shipmentService.UpdateShipmentAsync(new UpdateShipmentParameters
{
    ShipmentId = shipmentId,
    Carrier = "FedEx",
    TrackingNumber = "NEW_TRACKING_123",
    TrackingUrl = "https://carrier.com/track/NEW_TRACKING_123"
}, ct);

// Advance status (sets ShippedDate on Shipped, ActualDeliveryDate on Delivered)
await shipmentService.UpdateShipmentStatusAsync(new UpdateShipmentStatusParameters
{
    ShipmentId = shipmentId,
    NewStatus = ShipmentStatus.Shipped,
    Carrier = "Royal Mail",
    TrackingNumber = "TRACK_456"
}, ct);

// Delete shipment and recalculate order status
var deleted = await shipmentService.DeleteShipmentAsync(shipmentId, ct);
```

## Fulfillment Summary & Backoffice API

`IShipmentService.GetFulfillmentSummaryAsync(invoiceId, ct)` returns a `FulfillmentSummaryDto` with overall invoice fulfilment status, per-order warehouse/delivery-method breakdown, per-line-item `OrderedQuantity`/`ShippedQuantity`/`PreparingQuantity`, and shipment details.

Admin API endpoints under `/umbraco/api/v1` ([`OrdersApiController.cs`](https://github.com/YodasMyDad/Merchello/blob/main/src/Merchello/Controllers/OrdersApiController.cs)):

| Method | Endpoint | Action |
| ------ | -------- | ------ |
| `GET` | `/orders/{invoiceId}/fulfillment-summary` | Get invoice fulfilment summary |
| `POST` | `/orders/{orderId}/shipments` | Create shipment |
| `PUT` | `/shipments/{shipmentId}` | Update tracking/delivery info |
| `PUT` | `/shipments/{shipmentId}/status` | Transition shipment status |
| `DELETE` | `/shipments/{shipmentId}` | Delete shipment |

## Notifications

| Notification | Timing | Cancelable |
| ------------ | ------ | ---------- |
| `ShipmentCreatingNotification` / `ShipmentCreatedNotification` | Before / after create | Yes / No |
| `ShipmentSavingNotification` / `ShipmentSavedNotification` | Before / after update | Yes / No |
| `ShipmentStatusChangingNotification` / `ShipmentStatusChangedNotification` | Before / after status change | Yes / No |
| `InvoiceAggregateChangedNotification` | After create or status change | No |

!!! warning "Post-scope notification publishing"
    After-notifications (`Created`, `Saved`, `StatusChanged`, `InvoiceAggregateChanged`) are published **after** the `EFCoreScope` completes to avoid nested-scope conflicts when handlers perform DB queries.

!!! note "Shipping vs Fulfilment"
    Shipments record physical dispatch from a warehouse. Fulfilment providers can create them automatically via webhook (e.g., ShipBob) or on submission (e.g., Supplier Direct). See [Fulfilment Overview](../fulfilment/fulfilment-overview.md).

## Related Topics

- [Shipping Overview](shipping-overview.md)
- [Fulfilment Overview](../fulfilment/fulfilment-overview.md)
- [ShipBob Integration](../fulfilment/shipbob.md)
- [Supplier Direct Fulfilment](../fulfilment/supplier-direct.md)
- [Orders](../orders/orders-overview.md)
