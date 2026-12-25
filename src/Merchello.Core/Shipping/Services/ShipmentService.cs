using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Handlers.Interfaces;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Aggregate;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shipping.Dtos;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Factories;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Shipping.Services;

/// <summary>
/// Service for managing shipments and fulfillment operations.
/// </summary>
public class ShipmentService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IInventoryService inventoryService,
    IOrderStatusHandler statusHandler,
    IProductService productService,
    IMerchelloNotificationPublisher notificationPublisher,
    ShipmentFactory shipmentFactory,
    ILogger<ShipmentService> logger,
    IStoreContext? storeContext = null) : IShipmentService
{
    internal const string UnallocatedLineItemIdsExtendedDataKey = "Merchello:UnallocatedLineItemIds";
    private const string ExplodedBundleComponentsExtendedDataKey = "Fulfilment:ExplodedBundleComponents";

    /// <inheritdoc />
    public Task<List<Shipment>> CreateShipmentsFromOrderAsync(
        CreateShipmentsParameters parameters,
        CancellationToken cancellationToken = default) =>
        OrderShipmentLocks.ExecuteLockedAsync(
            parameters.OrderId,
            () => CreateShipmentsFromOrderCoreAsync(parameters, cancellationToken),
            cancellationToken);

    private async Task<List<Shipment>> CreateShipmentsFromOrderCoreAsync(
        CreateShipmentsParameters parameters,
        CancellationToken cancellationToken)
    {
        List<(Guid ProductId, Guid WarehouseId, int Quantity, Guid LineItemId)> allocations = [];
        Dictionary<Guid, List<AllocateStockItem>>? neededStock = null;
        (Order Order, OrderStatus Before)? orderChange = null;

        List<Shipment> shipments;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            shipments = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            // Load the order with its line items and shipments
            var order = await db.Orders
                .ApplyStoreScope(storeContext, o => o.StoreId)
                .Include(o => o.LineItems)
                .Include(o => o.Shipments)
                .Include(o => o.Invoice)
                .AsSplitQuery()
                .FirstOrDefaultAsync(o => o.Id == parameters.OrderId, cancellationToken);

            if (order == null)
            {
                throw new InvalidOperationException($"Order {parameters.OrderId} not found");
            }

            // Validate order can be shipped
            if (order.Status == OrderStatus.Cancelled)
            {
                throw new InvalidOperationException("Cannot create shipment for cancelled order");
            }

            if (order.Status is OrderStatus.OnHold or OrderStatus.AwaitingStock)
            {
                throw new InvalidOperationException($"Cannot create shipment while order status is {order.Status.ToLabel()}");
            }

            if (order.Status == OrderStatus.Shipped || order.Status == OrderStatus.Completed)
            {
                throw new InvalidOperationException("Order has already been fully shipped");
            }

            var readOrderStatus = order.Status;

            // Load products separately for fallback warehouse lookup only when order.WarehouseId is empty
            var productIds = order.LineItems?
                .Where(li => li.ProductId.HasValue)
                .Select(li => li.ProductId!.Value)
                .Distinct()
                .ToList() ?? [];

            var products = order.WarehouseId == Guid.Empty && productIds.Count > 0
                ? await db.Products
                    .Include(p => p.ShippingOptions)
                    .Where(p => productIds.Contains(p.Id))
                    .ToDictionaryAsync(p => p.Id, cancellationToken)
                : [];

            var lineItemsToShip = order.LineItems?.ToList() ?? [];

            // Filter by specific line items if requested
            if (parameters.LineItemsToShip?.Any() == true)
            {
                lineItemsToShip = lineItemsToShip
                    .Where(li => parameters.LineItemsToShip.ContainsKey(li.Id))
                    .ToList();
            }

            // Group by warehouse (honor order.WarehouseId as canonical source of truth)
            Dictionary<Guid, List<LineItem>> warehouseGroups = [];

            foreach (var lineItem in lineItemsToShip.Where(li => li.ProductId.HasValue && IsShippableLineItem(li)))
            {
                var warehouseId = order.WarehouseId;
                if (warehouseId == Guid.Empty)
                {
                    if (!products.TryGetValue(lineItem.ProductId!.Value, out var product) ||
                        product.ShippingOptions == null ||
                        !product.ShippingOptions.Any())
                    {
                        logger.LogWarning("Unable to resolve warehouse for product {ProductId} in line item {LineItemId}",
                            lineItem.ProductId, lineItem.Id);
                        continue;
                    }

                    warehouseId = product.ShippingOptions.First().WarehouseId;
                }

                // If specific warehouse requested, filter
                if (parameters.WarehouseId.HasValue && warehouseId != parameters.WarehouseId.Value)
                {
                    continue;
                }

                // Account for quantities already assigned to non-cancelled shipments
                var alreadyShipped = order.Shipments?
                    .Where(s => s.Status != ShipmentStatus.Cancelled)
                    .SelectMany(s => s.LineItems ?? [])
                    .Where(sli => sli.Id == lineItem.Id)
                    .Sum(sli => sli.Quantity) ?? 0;

                var remaining = lineItem.Quantity - alreadyShipped;
                if (remaining <= 0)
                {
                    continue;
                }

                var quantityToShip = remaining;
                if (parameters.LineItemsToShip?.TryGetValue(lineItem.Id, out var requestedQuantity) == true)
                {
                    quantityToShip = Math.Min(requestedQuantity, remaining);
                }

                if (quantityToShip <= 0)
                {
                    continue;
                }

                if (!warehouseGroups.ContainsKey(warehouseId))
                {
                    warehouseGroups[warehouseId] = [];
                }

                // Preserve source LineItem.Id so partial shipment tracking and cancellation release math remain accurate
                var shipmentLineItem = LineItemFactory.CreateShipmentTrackingLineItem(lineItem, quantityToShip);
                warehouseGroups[warehouseId].Add(shipmentLineItem);

                if (warehouseId != Guid.Empty)
                {
                    allocations.Add((lineItem.ProductId!.Value, warehouseId, quantityToShip, lineItem.Id));
                }
            }

            if (OrderGoods.HasStockRecords(order))
            {
                neededStock = await ShipmentStock.GetNeededAsync(
                    db, order, allocations.ToDictionary(x => x.LineItemId, x => x.Quantity), cancellationToken);
            }

            // Create shipments
            List<Shipment> newShipments = [];

            foreach (var (warehouseId, lineItems) in warehouseGroups)
            {
                var shipment = shipmentFactory.Create(
                    order,
                    warehouseId,
                    parameters.ShippingAddress,
                    lineItems,
                    parameters.TrackingNumber,
                    parameters.TrackingUrl,
                    parameters.Carrier);

                db.Shipments.Add(shipment);
                newShipments.Add(shipment);
            }

            if (newShipments.Count > 0)
            {
                // Transition order to Processing when shipments are created in Preparing status
                if (order.Status == OrderStatus.ReadyToFulfill || order.Status == OrderStatus.Pending)
                {
                    var canTransition = await statusHandler.CanTransitionAsync(order, OrderStatus.Processing, cancellationToken);
                    if (canTransition)
                    {
                        var oldStatus = order.Status;
                        await statusHandler.OnStatusChangingAsync(order, oldStatus, OrderStatus.Processing, cancellationToken);
                        order.Status = OrderStatus.Processing;
                        await statusHandler.OnStatusChangedAsync(order, oldStatus, OrderStatus.Processing, cancellationToken);
                    }
                }

                order.DateUpdated = DateTime.UtcNow;

                var orderLockError = await LockOrderStatusForShipmentWriteAsync(db, order, readOrderStatus, cancellationToken);
                if (orderLockError != null)
                {
                    throw new InvalidOperationException(orderLockError);
                }

                await db.SaveChangesAsync(cancellationToken);
                orderChange = (order, readOrderStatus);
            }

            logger.LogInformation("Created {ShipmentCount} shipments for order {OrderId}. Order status: {Status}",
                newShipments.Count, order.Id, order.Status);

            return newShipments;
            });

            scope.Complete();
        }

        // Allocate stock outside the shipment write scope so retries and inventory notifications are isolated.
        // The shipments are already committed: never observe the request token, isolate each line, and record
        // failed lines on their shipment so cancel/delete can never restore unallocated stock.
        List<(Guid WarehouseId, Guid LineItemId)> failedAllocations = [];
        foreach (var (productId, warehouseId, quantity, lineItemId) in allocations)
        {
            var allocationError = await AllocateCommittedShipmentLineAsync(
                productId,
                warehouseId,
                quantity,
                lineItemId,
                neededStock,
                parameters.OrderId);

            if (allocationError != null)
            {
                failedAllocations.Add((warehouseId, lineItemId));
            }
        }

        foreach (var shipment in shipments)
        {
            var failedLineIds = failedAllocations
                .Where(f => f.WarehouseId == shipment.WarehouseId)
                .Select(f => f.LineItemId)
                .ToHashSet();

            if (failedLineIds.Count > 0)
            {
                await RecordUnallocatedLineItemsAsync(shipment, failedLineIds, CancellationToken.None);
            }
        }

        await PublishOrderStatusChangeAsync(orderChange);

        return shipments;
    }

    /// <inheritdoc />
    public Task<CrudResult<Shipment>> CreateShipmentAsync(
        CreateShipmentParameters parameters,
        CancellationToken cancellationToken = default) =>
        OrderShipmentLocks.ExecuteLockedAsync(
            parameters.OrderId,
            () => CreateShipmentCoreAsync(parameters, cancellationToken),
            cancellationToken);

    private async Task<CrudResult<Shipment>> CreateShipmentCoreAsync(
        CreateShipmentParameters parameters,
        CancellationToken cancellationToken)
    {
        var result = new CrudResult<Shipment>();

        if (parameters.LineItems == null || parameters.LineItems.Count == 0)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "At least one line item is required to create a shipment",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        if (!IsValidTrackingUrl(parameters.TrackingUrl))
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Tracking URL must be a valid http or https URL",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        // Phase 1 (short read scope): Validate order, remaining quantities, stock, and build candidate Shipment
        Shipment? candidateShipment = null;
        List<(Guid ProductId, Guid WarehouseId, int Quantity, Guid LineItemId)> allocations = [];
        Dictionary<Guid, List<AllocateStockItem>>? neededStock = null;

        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            var valid = await readScope.ExecuteWithContextAsync<bool>(async db =>
            {
                var order = await db.Orders
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, o => o.StoreId)
                    .Include(o => o.LineItems)
                    .Include(o => o.Shipments)
                    .Include(o => o.Invoice)
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(o => o.Id == parameters.OrderId, cancellationToken);

                if (!ValidateOrderForShipmentCreation(order, parameters, result))
                {
                    return false;
                }

                List<LineItem> shipmentLineItems = [];
                foreach (var (lineItemId, quantity) in parameters.LineItems)
                {
                    var sourceLineItem = order!.LineItems!.First(li => li.Id == lineItemId);
                    shipmentLineItems.Add(LineItemFactory.CreateShipmentTrackingLineItem(sourceLineItem, quantity));

                    if (sourceLineItem.ProductId.HasValue && order.WarehouseId != Guid.Empty)
                    {
                        allocations.Add((sourceLineItem.ProductId.Value, order.WarehouseId, quantity, sourceLineItem.Id));
                    }
                }

                if (OrderGoods.HasStockRecords(order!))
                {
                    neededStock = await ShipmentStock.GetNeededAsync(db, order!, parameters.LineItems, cancellationToken);
                }

                if (allocations.Count > 0 &&
                    !await ValidateTrackedStockForAllocationsAsync(db, allocations, neededStock, result, cancellationToken))
                {
                    return false;
                }

                var isLocalPickupOrder = order!.FulfillmentType == ShipmentType.LocalPickup;
                candidateShipment = shipmentFactory.Create(
                    order!,
                    order!.WarehouseId,
                    order.Invoice?.ShippingAddress ?? new Locality.Models.Address(),
                    shipmentLineItems,
                    isLocalPickupOrder ? null : NormalizeOptionalField(parameters.TrackingNumber),
                    isLocalPickupOrder ? null : NormalizeOptionalField(parameters.TrackingUrl),
                    isLocalPickupOrder ? null : NormalizeOptionalField(parameters.Carrier));

                if (isLocalPickupOrder)
                {
                    if (parameters.MarkAsReadyForPickup || parameters.MarkAsShipped)
                    {
                        candidateShipment.Status = ShipmentStatus.ReadyForPickup;
                        candidateShipment.ReadyForPickupDate = DateTime.UtcNow;
                    }
                }
                else if (parameters.MarkAsShipped)
                {
                    candidateShipment.Status = ShipmentStatus.Shipped;
                    candidateShipment.ShippedDate = DateTime.UtcNow;
                }

                return true;
            });
            readScope.Complete();

            if (!valid || candidateShipment == null)
            {
                return result;
            }
        }

        // Phase 2 (OUTSIDE any EFCoreScope): Publish cancelable ShipmentCreatingNotification
        var creatingNotification = new ShipmentCreatingNotification(candidateShipment);
        if (await notificationPublisher.PublishCancelableAsync(creatingNotification, cancellationToken))
        {
            result.Messages.Add(new ResultMessage
            {
                Message = creatingNotification.CancelReason ?? "Shipment creation cancelled",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        // Phase 3 (short write scope): Re-validate under OrderShipmentLocks and persist Shipment
        Shipment? createdShipment = null;
        Invoice? invoiceForNotification = null;

        (Order Order, OrderStatus Before)? orderChange = null;
        bool created;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            created = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var order = await db.Orders
                    .ApplyStoreScope(storeContext, o => o.StoreId)
                    .Include(o => o.LineItems)
                    .Include(o => o.Shipments)
                    .Include(o => o.Invoice)
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(o => o.Id == parameters.OrderId, cancellationToken);

                if (!ValidateOrderForShipmentCreation(order, parameters, result))
                {
                    return false;
                }

                var readOrderStatus = order!.Status;

                neededStock = OrderGoods.HasStockRecords(order)
                    ? await ShipmentStock.GetNeededAsync(db, order, parameters.LineItems, cancellationToken)
                    : null;
                if (allocations.Count > 0 &&
                    !await ValidateTrackedStockForAllocationsAsync(db, allocations, neededStock, result, cancellationToken))
                {
                    return false;
                }

                // Re-attach the candidate shipment (preserving any handler modifications from ShipmentCreatingNotification)
                candidateShipment.Order = order!;
                candidateShipment.OrderId = order!.Id;

                db.Shipments.Add(candidateShipment);
                order.Shipments ??= [];
                if (!order.Shipments.Contains(candidateShipment))
                {
                    order.Shipments.Add(candidateShipment);
                }

                if (candidateShipment.Status == ShipmentStatus.Shipped || parameters.MarkAsShipped)
                {
                    await UpdateOrderStatusFromShipmentsAsync(order, db, cancellationToken);
                }
                else if (order.Status == OrderStatus.ReadyToFulfill || order.Status == OrderStatus.Pending)
                {
                    // Transition order to Processing when shipments are created in Preparing status
                    var canTransition = await statusHandler.CanTransitionAsync(order, OrderStatus.Processing, cancellationToken);
                    if (canTransition)
                    {
                        var oldStatus = order.Status;
                        await statusHandler.OnStatusChangingAsync(order, oldStatus, OrderStatus.Processing, cancellationToken);
                        order.Status = OrderStatus.Processing;
                        await statusHandler.OnStatusChangedAsync(order, oldStatus, OrderStatus.Processing, cancellationToken);
                    }
                }

                order.DateUpdated = DateTime.UtcNow;

                var orderLockError = await LockOrderStatusForShipmentWriteAsync(db, order, readOrderStatus, cancellationToken);
                if (orderLockError != null)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = orderLockError,
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                await db.SaveChangesAsync(cancellationToken);

                // Populate Warehouse snapshot after commit so email/notification handlers can render
                // {{shipment.warehouse.name}}, PickupInstructions, and PickupOperatingHours.
                var resolvedWarehouseId = candidateShipment.WarehouseId != Guid.Empty
                    ? candidateShipment.WarehouseId
                    : order.WarehouseId;
                if (resolvedWarehouseId != Guid.Empty && candidateShipment.Warehouse == null)
                {
                    var loadedWarehouse = await db.Warehouses
                        .AsNoTracking()
                        .FirstOrDefaultAsync(w => w.Id == resolvedWarehouseId, cancellationToken);
                    if (loadedWarehouse != null)
                    {
                        candidateShipment.Warehouse = loadedWarehouse;
                    }
                }

                orderChange = (order, readOrderStatus);
                result.ResultObject = candidateShipment;
                createdShipment = candidateShipment;
                invoiceForNotification = order.Invoice;
                return true;
            });

            if (created)
            {
                scope.Complete();
            }
        }

        if (!created)
        {
            return result;
        }

        // Allocate inventory outside the shipment write scope so retries and inventory notifications are isolated.
        // The shipment is already committed: never observe the request token, isolate each line, and record
        // any failed line items on the shipment so cancel/delete can never restore unallocated stock.
        var failedAllocationLineIds = new HashSet<Guid>();
        foreach (var (productId, warehouseId, quantity, lineItemId) in allocations)
        {
            var allocationError = await AllocateCommittedShipmentLineAsync(
                productId,
                warehouseId,
                quantity,
                lineItemId,
                neededStock,
                parameters.OrderId);

            if (allocationError != null)
            {
                failedAllocationLineIds.Add(lineItemId);
                result.Messages.Add(new ResultMessage
                {
                    Message = $"Shipment created, but stock allocation failed for line item {lineItemId}: {allocationError}",
                    ResultMessageType = ResultMessageType.Warning
                });
            }
        }

        if (failedAllocationLineIds.Count > 0 && createdShipment != null)
        {
            await RecordUnallocatedLineItemsAsync(createdShipment, failedAllocationLineIds, CancellationToken.None);
        }

        // Publish notifications AFTER scope completion to avoid nested scope issues
        await PublishOrderStatusChangeAsync(orderChange);

        if (createdShipment != null)
        {
            await notificationPublisher.PublishAsync(new ShipmentCreatedNotification(createdShipment), cancellationToken);

            // When created directly as Shipped or ReadyForPickup, publish status transition so emails/webhooks fire
            if (createdShipment.Status is ShipmentStatus.Shipped or ShipmentStatus.ReadyForPickup)
            {
                await notificationPublisher.PublishAsync(
                    new ShipmentStatusChangedNotification(createdShipment, ShipmentStatus.Preparing, createdShipment.Status),
                    cancellationToken);
            }

            if (invoiceForNotification != null)
            {
                await notificationPublisher.PublishAsync(
                    new InvoiceAggregateChangedNotification(invoiceForNotification, AggregateChangeType.Created, AggregateChangeSource.Shipment, createdShipment),
                    cancellationToken);
            }
        }

        return result;
    }

    private static bool ValidateOrderForShipmentCreation(
        Order? order,
        CreateShipmentParameters parameters,
        CrudResult<Shipment> result)
    {
        if (order == null)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Order not found",
                ResultMessageType = ResultMessageType.Error
            });
            return false;
        }

        if (order.Status == OrderStatus.Cancelled || order.Invoice?.IsCancelled == true)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Cannot create shipment for cancelled order",
                ResultMessageType = ResultMessageType.Error
            });
            return false;
        }

        if (order.Status is OrderStatus.OnHold or OrderStatus.AwaitingStock)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = $"Cannot create shipment while order status is {order.Status.ToLabel()}",
                ResultMessageType = ResultMessageType.Error
            });
            return false;
        }

        if (order.Status is OrderStatus.Shipped or OrderStatus.Completed)
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Order has already been fully shipped",
                ResultMessageType = ResultMessageType.Error
            });
            return false;
        }

        foreach (var (lineItemId, quantity) in parameters.LineItems)
        {
            if (quantity <= 0)
            {
                result.Messages.Add(new ResultMessage
                {
                    Message = "Quantity to ship must be greater than zero",
                    ResultMessageType = ResultMessageType.Error
                });
                return false;
            }

            var lineItem = order.LineItems?.FirstOrDefault(li => li.Id == lineItemId);
            if (lineItem == null)
            {
                result.Messages.Add(new ResultMessage
                {
                    Message = $"Line item {lineItemId} not found in order",
                    ResultMessageType = ResultMessageType.Error
                });
                return false;
            }

            if (!IsShippableLineItem(lineItem))
            {
                result.Messages.Add(new ResultMessage
                {
                    Message = $"Line item {lineItem.Name ?? lineItemId.ToString()} cannot be shipped",
                    ResultMessageType = ResultMessageType.Error
                });
                return false;
            }

            var alreadyShipped = order.Shipments?
                .Where(s => s.Status != ShipmentStatus.Cancelled)
                .SelectMany(s => s.LineItems ?? [])
                .Where(li => li.Id == lineItemId)
                .Sum(li => li.Quantity) ?? 0;

            var remaining = lineItem.Quantity - alreadyShipped;
            if (quantity > remaining)
            {
                result.Messages.Add(new ResultMessage
                {
                    Message = $"Cannot ship {quantity} of {lineItem.Name}. Only {remaining} remaining",
                    ResultMessageType = ResultMessageType.Error
                });
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc />
    public async Task<CrudResult<Shipment>> UpdateShipmentAsync(
        UpdateShipmentParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var lockOrderId = await ResolveOrderIdForShipmentAsync(parameters.ShipmentId, cancellationToken);
        return await OrderShipmentLocks.ExecuteLockedAsync(
            lockOrderId ?? Guid.Empty,
            () => UpdateShipmentCoreAsync(parameters, cancellationToken),
            cancellationToken);
    }

    private async Task<CrudResult<Shipment>> UpdateShipmentCoreAsync(
        UpdateShipmentParameters parameters,
        CancellationToken cancellationToken)
    {
        var result = new CrudResult<Shipment>();

        if (!IsValidTrackingUrl(parameters.TrackingUrl))
        {
            result.Messages.Add(new ResultMessage
            {
                Message = "Tracking URL must be a valid http or https URL",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        // Phase 1 (short read scope): Load detached snapshot & apply proposed updates
        Shipment? candidateShipment = null;
        ShipmentStatus? previousStatus = null;
        (Order Order, OrderStatus Before)? orderChange = null;

        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            var valid = await readScope.ExecuteWithContextAsync<bool>(async db =>
            {
                candidateShipment = await db.Shipments
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, s => s.Order != null ? s.Order.StoreId : null)
                    .FirstOrDefaultAsync(s => s.Id == parameters.ShipmentId, cancellationToken);

                if (candidateShipment == null)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Shipment not found",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                if (candidateShipment.Status == ShipmentStatus.Cancelled)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Cannot update a cancelled shipment",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                if (candidateShipment.ShipmentType == ShipmentType.LocalPickup &&
                    (parameters.Carrier != null ||
                     parameters.TrackingNumber != null ||
                     parameters.TrackingUrl != null ||
                     parameters.ActualDeliveryDate.HasValue ||
                     parameters.ClearActualDeliveryDate))
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Parcel carrier, tracking, and delivery date fields cannot be updated on a local pickup shipment",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                if (parameters.ActualDeliveryDate.HasValue && candidateShipment.Status == ShipmentStatus.Preparing)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Cannot set delivery date on a shipment that has not been shipped",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                previousStatus = candidateShipment.Status;
                ApplyShipmentUpdateFields(candidateShipment, parameters);
                return true;
            });
            readScope.Complete();

            if (!valid || candidateShipment == null)
            {
                return result;
            }
        }

        // Phase 2 (OUTSIDE any EFCoreScope): Publish cancelable ShipmentSavingNotification
        var savingNotification = new ShipmentSavingNotification(candidateShipment);
        if (await notificationPublisher.PublishCancelableAsync(savingNotification, cancellationToken))
        {
            result.Messages.Add(new ResultMessage
            {
                Message = savingNotification.CancelReason ?? "Shipment update cancelled",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        // Phase 3 (short write scope): Re-load tracked shipment, apply final mutations, save
        Invoice? invoiceForNotification = null;

        bool updated;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            updated = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var shipment = await db.Shipments
                    .ApplyStoreScope(storeContext, s => s.Order != null ? s.Order.StoreId : null)
                    .Include(s => s.Order)
                        .ThenInclude(o => o!.Shipments)
                    .Include(s => s.Order)
                        .ThenInclude(o => o!.Invoice)
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(s => s.Id == parameters.ShipmentId, cancellationToken);

                if (shipment == null)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Shipment not found",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                if (shipment.Status == ShipmentStatus.Cancelled)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Cannot update a cancelled shipment",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                if (shipment.ShipmentType == ShipmentType.LocalPickup &&
                    (parameters.Carrier != null ||
                     parameters.TrackingNumber != null ||
                     parameters.TrackingUrl != null ||
                     parameters.ActualDeliveryDate.HasValue ||
                     parameters.ClearActualDeliveryDate))
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Parcel carrier, tracking, and delivery date fields cannot be updated on a local pickup shipment",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                previousStatus = shipment.Status;
                shipment.Carrier = candidateShipment.Carrier;
                shipment.TrackingNumber = candidateShipment.TrackingNumber;
                shipment.TrackingUrl = candidateShipment.TrackingUrl;
                shipment.ActualDeliveryDate = candidateShipment.ActualDeliveryDate;
                shipment.Status = candidateShipment.Status;
                shipment.ExtendedData = candidateShipment.ExtendedData;

                await db.SaveChangesAsync(cancellationToken);

                // Auto-complete/uncomplete order based on delivery status (excluding cancelled shipments)
                var order = shipment.Order;
                var activeShipments = order?.Shipments?
                    .Where(s => s.Status != ShipmentStatus.Cancelled)
                    .ToList();
                if (order != null && activeShipments is { Count: > 0 })
                {
                    orderChange = (order, order.Status);
                    var allDelivered = activeShipments.All(s => s.ActualDeliveryDate.HasValue);

                    if (allDelivered && order.Status == OrderStatus.Shipped)
                    {
                        var oldStatus = order.Status;
                        await statusHandler.OnStatusChangingAsync(order, oldStatus, OrderStatus.Completed, cancellationToken);
                        order.Status = OrderStatus.Completed;
                        order.CompletedDate = DateTime.UtcNow;
                        await db.SaveChangesAsync(cancellationToken);
                        await statusHandler.OnStatusChangedAsync(order, oldStatus, OrderStatus.Completed, cancellationToken);

                        logger.LogInformation("Order {OrderId} auto-completed: all shipments delivered", order.Id);
                    }
                    else if (!allDelivered && order.Status == OrderStatus.Completed)
                    {
                        var oldStatus = order.Status;
                        await statusHandler.OnStatusChangingAsync(order, oldStatus, OrderStatus.Shipped, cancellationToken);
                        order.Status = OrderStatus.Shipped;
                        order.CompletedDate = null;
                        await db.SaveChangesAsync(cancellationToken);
                        await statusHandler.OnStatusChangedAsync(order, oldStatus, OrderStatus.Shipped, cancellationToken);

                        logger.LogInformation("Order {OrderId} reverted to Shipped: shipment delivery status changed", order.Id);
                    }
                }

                result.ResultObject = shipment;
                invoiceForNotification = order?.Invoice;
                return true;
            });

            if (updated)
            {
                scope.Complete();
            }
        }

        if (!updated)
        {
            return result;
        }

        // Publish "After" notifications
        await PublishOrderStatusChangeAsync(orderChange);

        if (result.ResultObject != null)
        {
            await notificationPublisher.PublishAsync(
                new ShipmentSavedNotification(result.ResultObject),
                cancellationToken);

            if (previousStatus.HasValue && previousStatus.Value != result.ResultObject.Status)
            {
                await notificationPublisher.PublishAsync(
                    new ShipmentStatusChangedNotification(result.ResultObject, previousStatus.Value, result.ResultObject.Status),
                    cancellationToken);
            }

            if (invoiceForNotification != null)
            {
                await notificationPublisher.PublishAsync(
                    new InvoiceAggregateChangedNotification(
                        invoiceForNotification,
                        AggregateChangeType.Updated,
                        AggregateChangeSource.Shipment,
                        result.ResultObject),
                    cancellationToken);
            }
        }

        return result;
    }

    private static void ApplyShipmentUpdateFields(Shipment shipment, UpdateShipmentParameters parameters)
    {
        if (parameters.Carrier != null) shipment.Carrier = NormalizeOptionalField(parameters.Carrier);
        if (parameters.TrackingNumber != null) shipment.TrackingNumber = NormalizeOptionalField(parameters.TrackingNumber);
        if (parameters.TrackingUrl != null) shipment.TrackingUrl = NormalizeOptionalField(parameters.TrackingUrl);

        if (parameters.ClearActualDeliveryDate)
        {
            shipment.ActualDeliveryDate = null;
            if (shipment.Status == ShipmentStatus.Delivered)
            {
                shipment.Status = ShipmentStatus.Shipped;
            }
        }
        else if (parameters.ActualDeliveryDate.HasValue)
        {
            shipment.ActualDeliveryDate = parameters.ActualDeliveryDate;
            if (shipment.Status == ShipmentStatus.Shipped)
            {
                shipment.Status = ShipmentStatus.Delivered;
            }
        }
    }

    /// <inheritdoc />
    public async Task<CrudResult<Shipment>> UpdateShipmentStatusAsync(
        UpdateShipmentStatusParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var lockOrderId = await ResolveOrderIdForShipmentAsync(parameters.ShipmentId, cancellationToken);
        return await OrderShipmentLocks.ExecuteLockedAsync(
            lockOrderId ?? Guid.Empty,
            () => UpdateShipmentStatusCoreAsync(parameters, lockOrderId, cancellationToken),
            cancellationToken);
    }

    private async Task<CrudResult<Shipment>> UpdateShipmentStatusCoreAsync(
        UpdateShipmentStatusParameters parameters,
        Guid? orderId,
        CancellationToken cancellationToken)
    {
        var result = new CrudResult<Shipment>();

        // Phase 1 (short read scope): Load detached snapshot & validate transition before cancelable notification
        Shipment? candidateShipment = null;
        ShipmentStatus oldStatus = default;
        var newStatus = parameters.NewStatus;

        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            var canProceed = await readScope.ExecuteWithContextAsync<bool>(async db =>
            {
                candidateShipment = await db.Shipments
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, s => s.Order != null ? s.Order.StoreId : null)
                    .Include(s => s.Warehouse)
                    .Include(s => s.Order)
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(s => s.Id == parameters.ShipmentId, cancellationToken);

                if (candidateShipment == null)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Shipment not found",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                if (candidateShipment.Order is { } shipmentOrder)
                {
                    // Read separately: joined to the order it can deadlock with an invoice edit on SQL Server.
                    shipmentOrder.Invoice = await db.Invoices
                        .AsNoTracking()
                        .FirstOrDefaultAsync(i => i.Id == shipmentOrder.InvoiceId, cancellationToken);
                }

                oldStatus = candidateShipment.Status;
                if (oldStatus == newStatus)
                {
                    result.ResultObject = candidateShipment;
                    return false;
                }

                if (!oldStatus.CanTransitionTo(newStatus, candidateShipment.ShipmentType))
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Cannot transition shipment from " + oldStatus.ToLabel() + " to " + newStatus.ToLabel(),
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                if (newStatus is ShipmentStatus.Shipped or ShipmentStatus.Delivered or ShipmentStatus.ReadyForPickup or ShipmentStatus.PickedUp &&
                    (candidateShipment.Order?.Status == OrderStatus.Cancelled || candidateShipment.Order?.Invoice?.IsCancelled == true))
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Cannot advance shipment status for a cancelled order",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                if (GetHeldOrderDispatchError(candidateShipment.Order, newStatus) is { } heldError)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = heldError,
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                if (newStatus == ShipmentStatus.Shipped && !IsValidTrackingUrl(parameters.TrackingUrl))
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Tracking URL must be a valid http or https URL",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                return true;
            });
            readScope.Complete();

            if (!canProceed || candidateShipment == null)
            {
                return result;
            }
        }

        // Phase 2 (OUTSIDE any EFCoreScope): Publish cancelable ShipmentStatusChangingNotification
        var changingNotification = new ShipmentStatusChangingNotification(candidateShipment, oldStatus, newStatus);
        if (await notificationPublisher.PublishCancelableAsync(changingNotification, cancellationToken))
        {
            result.Messages.Add(new ResultMessage
            {
                Message = changingNotification.CancelReason ?? "Shipment status change cancelled",
                ResultMessageType = ResultMessageType.Error
            });
            return result;
        }

        // Phase 3 (short write scope): Atomically claim status transition & persist
        Shipment? updatedShipment = null;
        ShipmentStatus? oldStatusForNotification = null;
        ShipmentStatus? newStatusForNotification = null;
        Invoice? invoiceForNotification = null;
        (Order Order, OrderStatus Before)? orderChange = null;
        List<(Guid ProductId, Guid WarehouseId, int Quantity, Guid LineItemId)> allocationsToRestore = [];
        List<(Guid ProductId, Guid WarehouseId, int Quantity, Guid LineItemId)> allocationsToFree = [];
        var restoreToCancelledOrder = false;

        bool committed;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            committed = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                if (orderId.HasValue)
                {
                    await OrderRowLock.AcquireAsync(db, orderId.Value, cancellationToken);
                }

                var shipment = await db.Shipments
                    .ApplyStoreScope(storeContext, s => s.Order != null ? s.Order.StoreId : null)
                    .Include(s => s.Warehouse)
                    .Include(s => s.Order)
                        .ThenInclude(o => o!.Shipments)
                    .Include(s => s.Order)
                        .ThenInclude(o => o!.LineItems)
                    .Include(s => s.Order)
                        .ThenInclude(o => o!.Invoice)
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(s => s.Id == parameters.ShipmentId, cancellationToken);

                if (shipment == null)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Shipment not found",
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                var currentStatus = shipment.Status;
                if (currentStatus == newStatus)
                {
                    result.ResultObject = shipment;
                    return false;
                }

                if (!currentStatus.CanTransitionTo(newStatus, shipment.ShipmentType))
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = "Cannot transition shipment from " + currentStatus.ToLabel() + " to " + newStatus.ToLabel(),
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                if (GetHeldOrderDispatchError(shipment.Order, newStatus) is { } heldError)
                {
                    result.Messages.Add(new ResultMessage
                    {
                        Message = heldError,
                        ResultMessageType = ResultMessageType.Error
                    });
                    return false;
                }

                if (newStatus == ShipmentStatus.Cancelled)
                {
                    await CollectReturnedStockAsync(db, shipment, shipment.Order, allocationsToRestore, allocationsToFree, cancellationToken);
                    restoreToCancelledOrder = shipment.Order?.Status == OrderStatus.Cancelled;
                }

                // For cancellations, atomically claim the state transition in SQL so concurrent cross-node
                // cancel/delete requests can never restore inventory twice.
                if (newStatus == ShipmentStatus.Cancelled)
                {
                    var newVersion = Guid.NewGuid().ToByteArray();
                    var claimed = await db.Shipments
                        .Where(s => s.Id == parameters.ShipmentId &&
                                    s.Status == currentStatus &&
                                    s.Status != ShipmentStatus.Cancelled)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(x => x.Status, ShipmentStatus.Cancelled)
                            .SetProperty(x => x.RowVersion, newVersion), cancellationToken);
                    if (claimed == 0)
                    {
                        result.ResultObject = shipment;
                        return false;
                    }

                    shipment.Status = ShipmentStatus.Cancelled;
                    shipment.RowVersion = newVersion;
                    var shipmentEntry = db.Entry(shipment);
                    shipmentEntry.Property(x => x.Status).OriginalValue = ShipmentStatus.Cancelled;
                    shipmentEntry.Property(x => x.Status).IsModified = false;
                    shipmentEntry.Property(x => x.RowVersion).OriginalValue = newVersion;
                    shipmentEntry.Property(x => x.RowVersion).IsModified = false;
                }
                else
                {
                    shipment.Status = newStatus;
                    switch (newStatus)
                    {
                        case ShipmentStatus.Shipped:
                            shipment.ShippedDate = DateTime.UtcNow;
                            if (parameters.Carrier != null) shipment.Carrier = NormalizeOptionalField(parameters.Carrier);
                            if (parameters.TrackingNumber != null) shipment.TrackingNumber = NormalizeOptionalField(parameters.TrackingNumber);
                            if (parameters.TrackingUrl != null) shipment.TrackingUrl = NormalizeOptionalField(parameters.TrackingUrl);
                            break;

                        case ShipmentStatus.Delivered:
                            shipment.ActualDeliveryDate = DateTime.UtcNow;
                            break;

                        case ShipmentStatus.ReadyForPickup:
                            shipment.ReadyForPickupDate = DateTime.UtcNow;
                            break;

                        case ShipmentStatus.PickedUp:
                            var pickedUpUtc = DateTime.UtcNow;
                            shipment.PickedUpDate = pickedUpUtc;
                            shipment.ActualDeliveryDate = pickedUpUtc;
                            shipment.PickedUpBy = TruncateField(NormalizeOptionalField(parameters.PickedUpBy), 200);
                            shipment.PickupConfirmedByUser = TruncateField(NormalizeOptionalField(parameters.PickupConfirmedByUser), 200);
                            break;
                    }
                }

                // Update order status based on shipment statuses (allow revert when cancelling a shipment)
                var order = shipment.Order;
                if (order != null)
                {
                    orderChange = (order, order.Status);
                    await UpdateOrderStatusFromShipmentsAsync(
                        order,
                        db,
                        cancellationToken,
                        allowRevert: newStatus == ShipmentStatus.Cancelled);
                }

                await db.SaveChangesAsync(cancellationToken);

                logger.LogInformation("Shipment {ShipmentId} status changed from {OldStatus} to {NewStatus}",
                    shipment.Id, currentStatus.ToLabel(), newStatus.ToLabel());

                result.ResultObject = shipment;
                updatedShipment = shipment;
                oldStatusForNotification = currentStatus;
                newStatusForNotification = newStatus;
                invoiceForNotification = order?.Invoice;
                return true;
            });

            if (committed)
            {
                scope.Complete();
            }
        }

        if (!committed)
        {
            return result;
        }

        // Restore inventory outside the shipment write scope so retries and inventory notifications are isolated
        await RestoreShipmentAllocationsAsync(
            allocationsToRestore,
            restoreToCancelledOrder,
            parameters.ShipmentId,
            "shipment cancellation");
        await RestoreShipmentAllocationsAsync(allocationsToFree, true, parameters.ShipmentId, "shipment cancellation");

        // Publish notifications AFTER scope completion to avoid nested scope issues
        await PublishOrderStatusChangeAsync(orderChange);

        if (updatedShipment != null && oldStatusForNotification.HasValue && newStatusForNotification.HasValue)
        {
            await notificationPublisher.PublishAsync(
                new ShipmentStatusChangedNotification(updatedShipment, oldStatusForNotification.Value, newStatusForNotification.Value),
                cancellationToken);

            if (invoiceForNotification != null)
            {
                await notificationPublisher.PublishAsync(
                    new InvoiceAggregateChangedNotification(invoiceForNotification, AggregateChangeType.Updated, AggregateChangeSource.Shipment, updatedShipment),
                    cancellationToken);
            }
        }

        return result;
    }

    /// <summary>
    /// Announces the order status that a committed shipment change led to.
    /// </summary>
    private Task PublishOrderStatusChangeAsync((Order Order, OrderStatus Before)? change) =>
        change is { } c
            ? OrderStatusChangePublisher.PublishAsync(
                notificationPublisher, c.Order, c.Before, c.Order.Status, OrderStatusChangeSource.Shipment)
            : Task.CompletedTask;

    /// <summary>
    /// Updates order status based on the current state of all its shipments.
    /// Called when shipment status changes or shipments are deleted.
    /// </summary>
    private async Task UpdateOrderStatusFromShipmentsAsync(
        Order order,
        MerchelloDbContext db,
        CancellationToken cancellationToken,
        bool allowRevert = false,
        Guid? excludedShipmentId = null)
    {
        // A hold or a stock wait is not about shipments, so a shipment change must never end it.
        if (order.Status is OrderStatus.OnHold or OrderStatus.AwaitingStock)
        {
            return;
        }

        var shipments = (order.Shipments ?? [])
            .Where(s => !excludedShipmentId.HasValue || s.Id != excludedShipmentId.Value)
            .ToList();

        if (!allowRevert && shipments.Count == 0)
        {
            return;
        }

        // Calculate quantities from shippable line items only.
        var totalOrdered = order.LineItems?
            .Where(IsShippableLineItem)
            .Sum(li => li.Quantity) ?? 0;

        if (totalOrdered <= 0)
        {
            return;
        }

        // Exclude cancelled shipments from active delivery/fulfillment calculations
        var activeShipments = shipments
            .Where(s => s.Status != ShipmentStatus.Cancelled)
            .ToList();

        // Count items in shipments that are Shipped, Delivered, or PickedUp (not Preparing, ReadyForPickup, or Cancelled)
        var totalShipped = activeShipments
            .Where(s => s.Status is ShipmentStatus.Shipped or ShipmentStatus.Delivered or ShipmentStatus.PickedUp)
            .SelectMany(s => s.LineItems ?? [])
            .Where(IsShippableLineItem)
            .Sum(li => li.Quantity);

        // Check if all active shipments are delivered or picked up
        var allDelivered = activeShipments.Count > 0 &&
                           activeShipments.All(s => s.Status is ShipmentStatus.Delivered or ShipmentStatus.PickedUp);

        // Determine target order status
        OrderStatus targetStatus;
        if (allDelivered && totalShipped >= totalOrdered)
        {
            targetStatus = OrderStatus.Completed;
        }
        else if (totalShipped >= totalOrdered)
        {
            targetStatus = OrderStatus.Shipped;
        }
        else if (totalShipped > 0)
        {
            targetStatus = OrderStatus.PartiallyShipped;
        }
        else
        {
            // No shipments are shipped/picked up yet - check if any are preparing or ready for pickup
            var anyPreparing = activeShipments.Any(s => s.Status is ShipmentStatus.Preparing or ShipmentStatus.ReadyForPickup);
            if (anyPreparing)
            {
                targetStatus = OrderStatus.Processing;
            }
            else if (allowRevert && order.Status != OrderStatus.Cancelled)
            {
                targetStatus = OrderStatus.ReadyToFulfill;
            }
            else
            {
                return;
            }
        }

        if (targetStatus != order.Status)
        {
            var canTransition = (allowRevert && order.Status != OrderStatus.Cancelled)
                || await statusHandler.CanTransitionAsync(order, targetStatus, cancellationToken);
            if (canTransition)
            {
                var oldStatus = order.Status;
                await statusHandler.OnStatusChangingAsync(order, oldStatus, targetStatus, cancellationToken);
                order.Status = targetStatus;
                order.DateUpdated = DateTime.UtcNow;

                // Set or clear date fields
                if (targetStatus == OrderStatus.Shipped && order.ShippedDate == null)
                {
                    order.ShippedDate = DateTime.UtcNow;
                }
                else if (targetStatus == OrderStatus.Completed)
                {
                    order.CompletedDate = DateTime.UtcNow;
                }
                else if (targetStatus == OrderStatus.ReadyToFulfill)
                {
                    order.ShippedDate = null;
                }

                if (oldStatus == OrderStatus.Completed && targetStatus != OrderStatus.Completed)
                {
                    order.CompletedDate = null;
                }

                await statusHandler.OnStatusChangedAsync(order, oldStatus, targetStatus, cancellationToken);

                logger.LogInformation("Order {OrderId} status changed from {OldStatus} to {NewStatus} based on shipment statuses",
                    order.Id, oldStatus.ToLabel(), targetStatus.ToLabel());
            }
        }
    }

    /// <summary>
    /// Why a shipment may not leave while its order is held, or null when it may. Delivered is allowed because
    /// that parcel had already left.
    /// </summary>
    private static string? GetHeldOrderDispatchError(Order? order, ShipmentStatus newStatus) =>
        order?.Status is OrderStatus.OnHold or OrderStatus.AwaitingStock &&
        newStatus is ShipmentStatus.Shipped or ShipmentStatus.ReadyForPickup or ShipmentStatus.PickedUp
            ? $"Cannot dispatch a shipment while the order is {order.Status.ToLabel()}"
            : null;

    /// <inheritdoc />
    public async Task<bool> DeleteShipmentAsync(
        Guid shipmentId,
        CancellationToken cancellationToken = default)
    {
        var lockOrderId = await ResolveOrderIdForShipmentAsync(shipmentId, cancellationToken);
        return await OrderShipmentLocks.ExecuteLockedAsync(
            lockOrderId ?? Guid.Empty,
            () => DeleteShipmentCoreAsync(shipmentId, lockOrderId, cancellationToken),
            cancellationToken);
    }

    private async Task<bool> DeleteShipmentCoreAsync(
        Guid shipmentId,
        Guid? orderId,
        CancellationToken cancellationToken)
    {
        List<(Guid ProductId, Guid WarehouseId, int Quantity, Guid LineItemId)> allocationsToRestore = [];
        List<(Guid ProductId, Guid WarehouseId, int Quantity, Guid LineItemId)> allocationsToFree = [];
        var restoreToCancelledOrder = false;
        Shipment? deletedShipment = null;
        Invoice? invoiceForNotification = null;
        (Order Order, OrderStatus Before)? orderChange = null;

        bool success;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            success = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                if (orderId.HasValue)
                {
                    await OrderRowLock.AcquireAsync(db, orderId.Value, cancellationToken);
                }

                var shipment = await db.Shipments
                    .ApplyStoreScope(storeContext, s => s.Order != null ? s.Order.StoreId : null)
                    .Include(s => s.Order)
                        .ThenInclude(o => o.Shipments)
                    .Include(s => s.Order)
                        .ThenInclude(o => o.LineItems)
                    .Include(s => s.Order)
                        .ThenInclude(o => o.Invoice)
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(s => s.Id == shipmentId, cancellationToken);

                if (shipment == null)
                {
                    return false;
                }

                var expectedStatus = shipment.Status;
                var order = shipment.Order;

                // Capture stock allocations to restore if the deleted shipment was not already Cancelled
                if (expectedStatus != ShipmentStatus.Cancelled)
                {
                    await CollectReturnedStockAsync(db, shipment, order, allocationsToRestore, allocationsToFree, cancellationToken);
                    restoreToCancelledOrder = order?.Status == OrderStatus.Cancelled;
                }

                // Atomically claim the row deletion conditioned on expectedStatus so concurrent
                // cancel + delete or double delete across nodes can never double-restore stock.
                var deletedRows = await db.Shipments
                    .Where(s => s.Id == shipmentId && s.Status == expectedStatus)
                    .ExecuteDeleteAsync(cancellationToken);

                if (deletedRows == 0)
                {
                    return false;
                }

                // Detach deleted shipment so EF does not attempt a redundant DELETE during SaveChangesAsync
                db.Entry(shipment).State = EntityState.Detached;

                if (order != null)
                {
                    orderChange = (order, order.Status);
                    await UpdateOrderStatusFromShipmentsAsync(
                        order,
                        db,
                        cancellationToken,
                        allowRevert: true,
                        excludedShipmentId: shipmentId);
                    order.DateUpdated = DateTime.UtcNow;
                    await db.SaveChangesAsync(cancellationToken);
                }

                deletedShipment = shipment;
                invoiceForNotification = order?.Invoice;
                return true;
            });

            if (success)
            {
                scope.Complete();
            }
        }

        if (success)
        {
            await RestoreShipmentAllocationsAsync(
                allocationsToRestore,
                restoreToCancelledOrder,
                shipmentId,
                "shipment deletion");
            await RestoreShipmentAllocationsAsync(allocationsToFree, true, shipmentId, "shipment deletion");

            await PublishOrderStatusChangeAsync(orderChange);

            if (deletedShipment != null && invoiceForNotification != null)
            {
                await notificationPublisher.PublishAsync(
                    new InvoiceAggregateChangedNotification(
                        invoiceForNotification,
                        AggregateChangeType.Deleted,
                        AggregateChangeSource.Shipment,
                        deletedShipment),
                    cancellationToken);
            }
        }

        return success;
    }

    private async Task<Guid?> ResolveOrderIdForShipmentAsync(Guid shipmentId, CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var orderId = await scope.ExecuteWithContextAsync(async db =>
            await db.Shipments
                .AsNoTracking()
                .Where(s => s.Id == shipmentId)
                .Select(s => (Guid?)s.OrderId)
                .FirstOrDefaultAsync(cancellationToken));
        scope.Complete();
        return orderId;
    }

    /// <summary>
    /// Guards a shipment write against an order status this write scope did not read. Touches the order row,
    /// only while it still holds <paramref name="readStatus"/>; on SQL Server the UPDATE holds the order row lock
    /// until commit, so it serialises with order/invoice cancellation's status compare-and-swap (which runs
    /// under InvoicePaymentLocks, not OrderShipmentLocks). Call it right before the write scope's SaveChanges.
    /// Returns <c>null</c> when the write may proceed, otherwise the reason it must be aborted.
    /// </summary>
    internal static async Task<string?> LockOrderStatusForShipmentWriteAsync(
        MerchelloDbContext db,
        Order order,
        OrderStatus readStatus,
        CancellationToken cancellationToken)
    {
        var touchedUtc = DateTime.UtcNow;
        var touchedRows = await db.Orders
            .Where(o => o.Id == order.Id && o.Status == readStatus)
            .ExecuteUpdateAsync(setters => setters.SetProperty(o => o.DateUpdated, touchedUtc), cancellationToken);

        if (touchedRows > 0)
        {
            return null;
        }

        var currentStatus = await db.Orders
            .AsNoTracking()
            .Where(o => o.Id == order.Id)
            .Select(o => (OrderStatus?)o.Status)
            .FirstOrDefaultAsync(cancellationToken);

        return currentStatus == OrderStatus.Cancelled
            ? "Cannot create shipment for cancelled order"
            : "The order was changed by another process while the shipment was being created. Please retry.";
    }

    /// <summary>
    /// Allocates stock for one line of an already-committed shipment. Never observes the request token and
    /// never throws: returns <c>null</c> on success, otherwise the failure reason so the caller records the
    /// line as unallocated.
    /// </summary>
    private async Task<string?> AllocateCommittedShipmentLineAsync(
        Guid productId,
        Guid warehouseId,
        int quantity,
        Guid lineItemId,
        Dictionary<Guid, List<AllocateStockItem>>? neededStock,
        Guid orderId)
    {
        const string defaultError = "Stock allocation failed.";
        try
        {
            if (neededStock != null && !neededStock.ContainsKey(lineItemId))
            {
                // It left stock before this parcel was made.
                return null;
            }

            var allocationResult = neededStock == null
                ? await inventoryService.AllocateStockAsync(productId, warehouseId, quantity, CancellationToken.None)
                : await inventoryService.AllocateStockAsync(
                    new AllocateStockParameters { WarehouseId = warehouseId, Items = neededStock[lineItemId] },
                    CancellationToken.None);

            if (allocationResult.ResultObject)
            {
                return null;
            }

            var allocationError = allocationResult.Messages.FirstOrDefault()?.Message ?? defaultError;
            logger.LogWarning(
                "Failed to allocate stock for line item {LineItemId} in order {OrderId}: {Error}",
                lineItemId,
                orderId,
                allocationError);
            return allocationError;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Stock allocation threw for line item {LineItemId} in order {OrderId}; recording the line as unallocated.",
                lineItemId,
                orderId);
            return defaultError;
        }
    }

    private async Task RecordUnallocatedLineItemsAsync(
        Shipment shipment,
        HashSet<Guid> failedLineItemIds,
        CancellationToken cancellationToken)
    {
        try
        {
            var json = JsonSerializer.Serialize(failedLineItemIds);
            shipment.ExtendedData[UnallocatedLineItemIdsExtendedDataKey] = json;

            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var tracked = await db.Shipments.FirstOrDefaultAsync(s => s.Id == shipment.Id, cancellationToken);
                if (tracked == null)
                {
                    return false;
                }

                tracked.ExtendedData[UnallocatedLineItemIdsExtendedDataKey] = json;
                await db.SaveChangesAsync(cancellationToken);
                return true;
            });
            scope.Complete();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to persist unallocated line item markers on shipment {ShipmentId}", shipment.Id);
        }
    }

    /// <summary>
    /// Works out what a parcel that is about to be cancelled or deleted gives back: what the order keeps reserved, and what
    /// is free for everybody.
    /// </summary>
    private static async Task CollectReturnedStockAsync(
        MerchelloDbContext db,
        Shipment shipment,
        Order? order,
        List<(Guid ProductId, Guid WarehouseId, int Quantity, Guid LineItemId)> toReserve,
        List<(Guid ProductId, Guid WarehouseId, int Quantity, Guid LineItemId)> toFree,
        CancellationToken cancellationToken)
    {
        var warehouseId = shipment.WarehouseId != Guid.Empty ? shipment.WarehouseId : order?.WarehouseId ?? Guid.Empty;
        if (order == null || warehouseId == Guid.Empty || !OrderGoods.HasStockRecords(order))
        {
            CollectShipmentAllocationsToRestore(shipment, order, toReserve);
            return;
        }

        var (reserved, free) = ShipmentStock.TakeBack(await OrderGoods.LoadAsync(db, order, cancellationToken), order, shipment);
        toReserve.AddRange(reserved.Select(item => (item.ProductId, warehouseId, item.Quantity, item.LineId)));
        toFree.AddRange(free.Select(item => (item.ProductId, warehouseId, item.Quantity, item.LineId)));
    }

    private static void CollectShipmentAllocationsToRestore(
        Shipment shipment,
        Order? order,
        List<(Guid ProductId, Guid WarehouseId, int Quantity, Guid LineItemId)> allocationsToRestore)
    {
        var warehouseId = shipment.WarehouseId != Guid.Empty
            ? shipment.WarehouseId
            : order?.WarehouseId ?? Guid.Empty;
        if (warehouseId == Guid.Empty)
        {
            return;
        }

        // Skip any line items whose stock allocation originally failed so cancel/delete never inflates stock
        HashSet<Guid>? unallocatedLineIds = null;
        if (shipment.ExtendedData.TryGetValue(UnallocatedLineItemIdsExtendedDataKey, out var rawUnalloc))
        {
            var unallocJson = rawUnalloc?.UnwrapJsonElement()?.ToString();
            if (!string.IsNullOrWhiteSpace(unallocJson))
            {
                try
                {
                    unallocatedLineIds = JsonSerializer.Deserialize<HashSet<Guid>>(unallocJson);
                }
                catch (JsonException)
                {
                    // Ignore malformed marker
                }
            }
        }

        // Honor Fulfilment:ExplodedBundleComponents recorded by 3PL partial bundle shipments:
        // restore ONLY the exact components allocated by THIS shipment and skip synthetic whole-bundle tracking entries.
        var explodedBundleLineIds = new HashSet<Guid>();
        if (shipment.ExtendedData.TryGetValue(ExplodedBundleComponentsExtendedDataKey, out var rawBundleMap))
        {
            var bundleJson = rawBundleMap?.UnwrapJsonElement()?.ToString();
            if (!string.IsNullOrWhiteSpace(bundleJson))
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize<Dictionary<Guid, Dictionary<Guid, int>>>(bundleJson);
                    if (parsed != null)
                    {
                        foreach (var (bundleLineId, components) in parsed)
                        {
                            explodedBundleLineIds.Add(bundleLineId);
                            if (unallocatedLineIds?.Contains(bundleLineId) == true)
                            {
                                continue;
                            }

                            foreach (var (componentProductId, qty) in components)
                            {
                                if (componentProductId != Guid.Empty && qty > 0)
                                {
                                    allocationsToRestore.Add((componentProductId, warehouseId, qty, bundleLineId));
                                }
                            }
                        }
                    }
                }
                catch (JsonException)
                {
                    // Fall back to shipment.LineItems below
                }
            }
        }

        var orderLineItemsById = (order?.LineItems ?? [])
            .ToDictionary(li => li.Id);

        foreach (var lineItem in (shipment.LineItems ?? []).Where(li => li.Quantity > 0 && IsShippableLineItem(li)))
        {
            if (explodedBundleLineIds.Contains(lineItem.Id) || unallocatedLineIds?.Contains(lineItem.Id) == true)
            {
                continue;
            }

            var productId = lineItem.ProductId;
            if (!productId.HasValue && orderLineItemsById.TryGetValue(lineItem.Id, out var sourceOrderLine))
            {
                productId = sourceOrderLine.ProductId;
            }

            if (productId.HasValue)
            {
                allocationsToRestore.Add((productId.Value, warehouseId, lineItem.Quantity, lineItem.Id));
            }
        }
    }

    /// <summary>
    /// Returns the stock of an already cancelled/deleted shipment. Runs strictly after the shipment write
    /// scope committed, so it never observes the request token and one failing line never strands the rest.
    /// </summary>
    private async Task RestoreShipmentAllocationsAsync(
        List<(Guid ProductId, Guid WarehouseId, int Quantity, Guid LineItemId)> allocationsToRestore,
        bool isFreeForEverybody,
        Guid shipmentId,
        string context)
    {
        foreach (var (productId, warehouseId, quantity, lineItemId) in allocationsToRestore)
        {
            try
            {
                var restoreResult = isFreeForEverybody
                    ? await inventoryService.ReverseAllocationAsync(productId, warehouseId, quantity, CancellationToken.None)
                    : await inventoryService.RestoreAllocationToReservationAsync(productId, warehouseId, quantity, CancellationToken.None);

                if (!restoreResult.ResultObject)
                {
                    logger.LogWarning(
                        "Failed to restore allocated stock for line item {LineItemId} on shipment {ShipmentId} ({Context}): {Error}",
                        lineItemId,
                        shipmentId,
                        context,
                        restoreResult.Messages.FirstOrDefault()?.Message);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Error restoring allocated stock for line item {LineItemId} on shipment {ShipmentId} ({Context})",
                    lineItemId,
                    shipmentId,
                    context);
            }
        }
    }

    /// <inheritdoc />
    public async Task<Shipment?> GetShipmentByIdAsync(
        Guid shipmentId,
        CancellationToken cancellationToken = default)
    {
        if (shipmentId == Guid.Empty)
        {
            return null;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var shipment = await scope.ExecuteWithContextAsync(async db =>
            await db.Shipments
                .ApplyStoreScope(storeContext, s => s.Order != null ? s.Order.StoreId : null)
                .AsNoTracking()
                .Include(s => s.Order)
                    .ThenInclude(o => o!.Invoice)
                .AsSplitQuery()
                .FirstOrDefaultAsync(
                    s => s.Id == shipmentId && s.Order != null && s.Order.Invoice != null && !s.Order.Invoice.IsDeleted,
                    cancellationToken));
        scope.Complete();
        return shipment;
    }

    /// <inheritdoc />
    public async Task<FulfillmentSummaryDto?> GetFulfillmentSummaryAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default)
    {
        Invoice? invoice;
        Dictionary<Guid, (string Name, string? ProviderKey, string? ProviderName, string? AddressSummary, string? PickupInstructions, string? ExpectedReadyTimeLabel)> warehouseContexts;
        Dictionary<Guid, string> shippingOptionNames;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (invoice, warehouseContexts, shippingOptionNames) = await scope.ExecuteWithContextAsync(async db =>
            {
                var foundInvoice = await db.Invoices
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .AsNoTracking()
                    .Include(i => i.Orders)!
                        .ThenInclude(o => o.LineItems)
                    .Include(i => i.Orders)!
                        .ThenInclude(o => o.Shipments)
                    .Include(i => i.Orders)!
                        .ThenInclude(o => o.FulfilmentProviderConfiguration)
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(i => i.Id == invoiceId && !i.IsDeleted, cancellationToken);

                if (foundInvoice == null)
                {
                    return (
                        (Invoice?)null,
                        new Dictionary<Guid, (string Name, string? ProviderKey, string? ProviderName, string? AddressSummary, string? PickupInstructions, string? ExpectedReadyTimeLabel)>(),
                        new Dictionary<Guid, string>());
                }

                // Load warehouse names, pickup details, and default fulfilment provider context
                var warehouseIds = foundInvoice.Orders?.Select(o => o.WarehouseId).Distinct().ToList() ?? [];
                var warehouses = warehouseIds.Count > 0
                    ? await db.Warehouses
                        .AsNoTracking()
                        .Include(w => w.FulfilmentProviderConfiguration)
                        .Include(w => w.Supplier)
                            .ThenInclude(s => s!.DefaultFulfilmentProviderConfiguration)
                        .Where(w => warehouseIds.Contains(w.Id))
                        .ToListAsync(cancellationToken)
                    : [];

                var loadedWarehouseContexts = warehouses.ToDictionary(
                    w => w.Id,
                    w => (
                        Name: w.Name ?? "Unknown Warehouse",
                        ProviderKey: w.FulfilmentProviderConfiguration?.ProviderKey
                                     ?? w.Supplier?.DefaultFulfilmentProviderConfiguration?.ProviderKey,
                        ProviderName: w.FulfilmentProviderConfiguration?.DisplayName
                                      ?? w.Supplier?.DefaultFulfilmentProviderConfiguration?.DisplayName,
                        AddressSummary: FormatAddressSummary(w.Address),
                        PickupInstructions: w.PickupInstructions,
                        ExpectedReadyTimeLabel: w.ExpectedReadyTimeLabel));

                // Load shipping option names
                var shippingOptionIds = foundInvoice.Orders?.Select(o => o.ShippingOptionId).Distinct().ToList() ?? [];
                var loadedShippingOptionNames = shippingOptionIds.Count > 0
                    ? await db.ShippingOptions
                        .AsNoTracking()
                        .Where(so => shippingOptionIds.Contains(so.Id))
                        .ToDictionaryAsync(so => so.Id, so => so.Name ?? "Unknown", cancellationToken)
                    : new Dictionary<Guid, string>();

                return (foundInvoice, loadedWarehouseContexts, loadedShippingOptionNames);
            });
            scope.Complete();
        }

        if (invoice == null)
        {
            return null;
        }

        // Load product images outside DB scope
        var productIds = invoice.Orders?
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => li.ProductId.HasValue)
            .Select(li => li.ProductId!.Value)
            .Distinct() ?? [];
        var productImages = await productService.GetProductImagesAsync(productIds, cancellationToken);

        return MapToFulfillmentSummary(invoice, warehouseContexts, shippingOptionNames, productImages);
    }

    #region Private Mapping Methods

    private static FulfillmentSummaryDto MapToFulfillmentSummary(
        Invoice invoice,
        Dictionary<Guid, (string Name, string? ProviderKey, string? ProviderName, string? AddressSummary, string? PickupInstructions, string? ExpectedReadyTimeLabel)> warehouseContexts,
        Dictionary<Guid, string> shippingOptionNames,
        Dictionary<Guid, string?> productImages)
    {
        var orders = invoice.Orders?.ToList() ?? [];

        var overallStatus = orders.GetFulfillmentStatus();

        return new FulfillmentSummaryDto
        {
            InvoiceId = invoice.Id,
            InvoiceNumber = invoice.InvoiceNumber,
            OverallStatus = overallStatus,
            OverallStatusCssClass = overallStatus.ToLowerInvariant(),
            Orders = orders.Select(o => MapToOrderFulfillment(o, invoice.IsCancelled, warehouseContexts, shippingOptionNames, productImages)).ToList()
        };
    }

    private static OrderFulfillmentDto MapToOrderFulfillment(
        Order order,
        bool invoiceIsCancelled,
        Dictionary<Guid, (string Name, string? ProviderKey, string? ProviderName, string? AddressSummary, string? PickupInstructions, string? ExpectedReadyTimeLabel)> warehouseContexts,
        Dictionary<Guid, string> shippingOptionNames,
        Dictionary<Guid, string?> productImages)
    {
        warehouseContexts ??= [];
        shippingOptionNames ??= [];
        productImages ??= [];

        if (order == null)
        {
            return new OrderFulfillmentDto
            {
                DeliveryMethod = "Unknown",
                LineItems = [],
                Shipments = []
            };
        }

        var lineItems = order.LineItems?
            .Where(li => li != null && IsShippableLineItem(li))
            .Select(li => li!)
            .ToList() ?? [];
        var addonLineItems = order.LineItems?
            .Where(li => li != null && li.LineItemType == LineItemType.Addon)
            .Select(li => li!)
            .ToList() ?? [];
        var shipments = order.Shipments?
            .Where(s => s != null)
            .Select(s => s!)
            .ToList() ?? [];

        // Calculate quantities per line item, split by shipment status
        Dictionary<Guid, int> shippedQuantities = [];
        Dictionary<Guid, int> preparingQuantities = [];
        foreach (var shipment in shipments.Where(s => s.Status != ShipmentStatus.Cancelled))
        {
            var isShipped = shipment.Status is ShipmentStatus.Shipped or ShipmentStatus.Delivered or ShipmentStatus.PickedUp;
            foreach (var li in shipment.LineItems ?? [])
            {
                if (li == null) continue;
                var dict = isShipped ? shippedQuantities : preparingQuantities;
                dict[li.Id] = dict.GetValueOrDefault(li.Id) + li.Quantity;
            }
        }

        var deliveryMethod = !string.IsNullOrWhiteSpace(order.ShippingServiceName)
            ? order.ShippingServiceName
            : shippingOptionNames.TryGetValue(order.ShippingOptionId, out var shippingName)
                ? shippingName
                : order.ShippingOptionId == Guid.Empty
                    ? "No Shipping"
                    : "Unknown";

        warehouseContexts.TryGetValue(order.WarehouseId, out var warehouseContext);
        var warehouseName = !string.IsNullOrWhiteSpace(warehouseContext.Name)
            ? warehouseContext.Name
            : "Unknown Warehouse";
        var isLocalPickup = order.FulfillmentType == ShipmentType.LocalPickup;
        var providerKey = isLocalPickup ? null : (order.FulfilmentProviderConfiguration?.ProviderKey ?? warehouseContext.ProviderKey);
        var providerName = isLocalPickup ? null : (order.FulfilmentProviderConfiguration?.DisplayName ?? warehouseContext.ProviderName);

        var statusLabel = order.Status.ToLabel();
        var statusCssClass = order.Status.ToCssClass();
        if (isLocalPickup)
        {
            if (order.Status == OrderStatus.Completed)
            {
                statusLabel = "Picked Up";
            }
            else if (order.Status == OrderStatus.Processing && shipments.Any(s => s.Status == ShipmentStatus.ReadyForPickup))
            {
                statusLabel = "Ready for Pickup";
                statusCssClass = "ready-for-pickup";
            }
        }

        return new OrderFulfillmentDto
        {
            OrderId = order.Id,
            WarehouseId = order.WarehouseId,
            WarehouseName = warehouseName,
            Status = order.Status,
            StatusLabel = statusLabel,
            StatusCssClass = statusCssClass,
            IsCancelled = invoiceIsCancelled || order.Status == OrderStatus.Cancelled,
            FulfillmentType = order.FulfillmentType,
            IsLocalPickup = isLocalPickup,
            PickupAddressSummary = isLocalPickup ? warehouseContext.AddressSummary : null,
            PickupInstructions = isLocalPickup ? warehouseContext.PickupInstructions : null,
            ExpectedReadyTimeLabel = isLocalPickup ? warehouseContext.ExpectedReadyTimeLabel : null,
            DeliveryMethod = deliveryMethod,
            FulfilmentProviderKey = providerKey,
            FulfilmentProviderName = providerName,
            FulfilmentProviderReference = isLocalPickup ? null : order.FulfilmentProviderReference,
            LineItems = lineItems.Select(li => new FulfillmentLineItemDto
            {
                Id = li.Id,
                Sku = li.Sku,
                Name = li.Name,
                ProductRootName = li.ExtendedData != null
                    ? li.GetProductRootName()
                    : li.Name ?? string.Empty,
                SelectedOptions = (li.ExtendedData != null ? li.GetSelectedOptions() : [])
                    .Select(o => new SelectedOptionDto
                    {
                        OptionName = o.OptionName,
                        ValueName = o.ValueName
                    }).ToList(),
                OrderedQuantity = li.Quantity,
                ShippedQuantity = shippedQuantities.GetValueOrDefault(li.Id),
                PreparingQuantity = preparingQuantities.GetValueOrDefault(li.Id),
                ImageUrl = li.ProductId.HasValue && productImages.TryGetValue(li.ProductId.Value, out var img) ? img : null,
                Amount = li.Amount,
                Addons = addonLineItems
                    .Where(addon => addon.IsAddonLinkedToParent(li))
                    .Select(addon => new FulfillmentAddonDto
                    {
                        Id = addon.Id,
                        Name = addon.Name ?? string.Empty,
                        Sku = addon.Sku,
                        Quantity = addon.Quantity
                    })
                    .ToList()
            }).ToList(),
            Shipments = shipments.Select(s => MapToShipmentDetail(s, productImages)).ToList()
        };
    }

    private static ShipmentDetailDto MapToShipmentDetail(Shipment shipment, Dictionary<Guid, string?> productImages)
    {
        var isLocalPickup = shipment.ShipmentType == ShipmentType.LocalPickup;
        return new ShipmentDetailDto
        {
            Id = shipment.Id,
            OrderId = shipment.OrderId,
            ShipmentType = shipment.ShipmentType,
            IsLocalPickup = isLocalPickup,
            Status = shipment.Status,
            StatusLabel = shipment.Status.ToLabel(),
            StatusCssClass = shipment.Status.ToCssClass(),
            Carrier = shipment.Carrier,
            TrackingNumber = shipment.TrackingNumber,
            TrackingUrl = shipment.TrackingUrl,
            DateCreated = shipment.DateCreated,
            ShippedDate = shipment.ShippedDate,
            ActualDeliveryDate = shipment.ActualDeliveryDate,
            ReadyForPickupDate = shipment.ReadyForPickupDate,
            PickedUpDate = shipment.PickedUpDate,
            PickedUpBy = shipment.PickedUpBy,
            PickupConfirmedByUser = shipment.PickupConfirmedByUser,
            CanMarkAsShipped = !isLocalPickup && shipment.Status == ShipmentStatus.Preparing,
            CanMarkAsDelivered = !isLocalPickup && shipment.Status == ShipmentStatus.Shipped,
            CanMarkAsReadyForPickup = isLocalPickup && shipment.Status == ShipmentStatus.Preparing,
            CanMarkAsPickedUp = isLocalPickup && shipment.Status == ShipmentStatus.ReadyForPickup,
            CanCancel = shipment.Status is not (ShipmentStatus.Delivered or ShipmentStatus.PickedUp or ShipmentStatus.Cancelled),
            LineItems = shipment.LineItems?
                .Where(IsShippableLineItem)
                .Select(li => new ShipmentLineItemDto
                {
                    Id = Guid.NewGuid(),
                    LineItemId = li.Id,
                    Sku = li.Sku,
                    Name = li.Name,
                    ProductRootName = li.GetProductRootName(),
                    SelectedOptions = li.GetSelectedOptions()
                        .Select(o => new SelectedOptionDto
                        {
                            OptionName = o.OptionName,
                            ValueName = o.ValueName
                        }).ToList(),
                    Quantity = li.Quantity,
                    ImageUrl = li.ProductId.HasValue && productImages.TryGetValue(li.ProductId.Value, out var img) ? img : null
                }).ToList() ?? []
        };
    }

    private static bool IsShippableLineItem(LineItem lineItem) =>
        lineItem.LineItemType is LineItemType.Product or LineItemType.Custom &&
        !IsDigitalLineItem(lineItem);

    private static bool IsDigitalLineItem(LineItem lineItem) =>
        lineItem.ExtendedData != null &&
        lineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.IsDigital, out var val) &&
        val.UnwrapJsonElement() is true or "true" or "True";

    private static bool IsValidTrackingUrl(string? trackingUrl)
    {
        if (string.IsNullOrWhiteSpace(trackingUrl))
        {
            return true;
        }

        return Uri.TryCreate(trackingUrl.Trim(), UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    private static async Task<bool> ValidateTrackedStockForAllocationsAsync(
        MerchelloDbContext db,
        List<(Guid ProductId, Guid WarehouseId, int Quantity, Guid LineItemId)> allocations,
        Dictionary<Guid, List<AllocateStockItem>>? neededStock,
        CrudResult<Shipment> result,
        CancellationToken cancellationToken)
    {
        Dictionary<(Guid ProductId, Guid WarehouseId), int> requiredByKey = [];
        Dictionary<(Guid ProductId, Guid WarehouseId), int> unreservedByKey = [];
        foreach (var (productId, warehouseId, quantity, lineItemId) in allocations)
        {
            if (warehouseId == Guid.Empty || quantity <= 0)
            {
                continue;
            }

            if (neededStock != null)
            {
                foreach (var item in neededStock.GetValueOrDefault(lineItemId) ?? [])
                {
                    var key = (item.ProductId, warehouseId);
                    requiredByKey[key] = requiredByKey.GetValueOrDefault(key) + item.Quantity;
                    unreservedByKey[key] = unreservedByKey.GetValueOrDefault(key) + item.UnreservedQuantity;
                }

                continue;
            }

            var exploded = await InventoryService.ResolveExplodedBundleComponentsInDbAsync(db, productId, cancellationToken);
            if (exploded.Count > 0)
            {
                foreach (var comp in exploded)
                {
                    var key = (comp.ComponentProductId, warehouseId);
                    requiredByKey[key] = requiredByKey.GetValueOrDefault(key) + (comp.Quantity * quantity);
                }
            }
            else
            {
                var key = (productId, warehouseId);
                requiredByKey[key] = requiredByKey.GetValueOrDefault(key) + quantity;
            }
        }

        if (requiredByKey.Count == 0)
        {
            return true;
        }

        var productIds = requiredByKey.Keys.Select(k => k.ProductId).Distinct().ToList();
        var warehouseIds = requiredByKey.Keys.Select(k => k.WarehouseId).Distinct().ToList();

        var stockRows = await db.ProductWarehouses
            .AsNoTracking()
            .Where(pw => productIds.Contains(pw.ProductId) && warehouseIds.Contains(pw.WarehouseId))
            .Select(pw => new { pw.ProductId, pw.WarehouseId, pw.TrackStock, pw.Stock, pw.ReservedStock })
            .ToListAsync(cancellationToken);

        var stockRowMap = stockRows.ToDictionary(r => (r.ProductId, r.WarehouseId));

        foreach (var (key, requiredQty) in requiredByKey)
        {
            if (!stockRowMap.TryGetValue(key, out var row))
            {
                result.Messages.Add(new ResultMessage
                {
                    Message = $"Product {key.ProductId} not found in warehouse {key.WarehouseId}.",
                    ResultMessageType = ResultMessageType.Error
                });
                return false;
            }

            if (!row.TrackStock)
            {
                continue;
            }

            if (row.Stock < requiredQty)
            {
                result.Messages.Add(new ResultMessage
                {
                    Message = $"Insufficient stock to allocate product {row.ProductId} from warehouse {row.WarehouseId}. Stock: {row.Stock}, Requested: {requiredQty}.",
                    ResultMessageType = ResultMessageType.Error
                });
                return false;
            }

            var unreservedQty = unreservedByKey.GetValueOrDefault(key);
            if (unreservedQty > 0 && row.Stock - row.ReservedStock < unreservedQty)
            {
                result.AddErrorMessage("Not all items of this shipment are reserved for this order, and the rest of the stock is reserved for other orders. Add stock first.");
                return false;
            }
        }

        return true;
    }

    private static string? NormalizeOptionalField(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? TruncateField(string? value, int maxLength) =>
        string.IsNullOrEmpty(value) || value.Length <= maxLength ? value : value[..maxLength];

    private static string? FormatAddressSummary(Locality.Models.Address? address)
    {
        if (address == null)
        {
            return null;
        }

        var parts = new[]
        {
            address.AddressOne,
            address.AddressTwo,
            address.TownCity,
            address.CountyState?.Name ?? address.CountyState?.RegionCode,
            address.PostalCode,
            address.Country ?? address.CountryCode
        }
        .Where(p => !string.IsNullOrWhiteSpace(p))
        .Select(p => p!.Trim());

        var summary = string.Join(", ", parts);
        return string.IsNullOrWhiteSpace(summary) ? null : summary;
    }

    #endregion
}
