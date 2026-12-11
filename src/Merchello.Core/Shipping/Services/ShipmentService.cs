using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Handlers.Interfaces;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Aggregate;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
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
    /// <inheritdoc />
    public async Task<List<Shipment>> CreateShipmentsFromOrderAsync(
        CreateShipmentsParameters parameters,
        CancellationToken cancellationToken = default)
    {
        List<(Guid ProductId, Guid WarehouseId, int Quantity, Guid LineItemId)> allocations = [];

        List<Shipment> shipments;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            shipments = await scope.ExecuteWithContextAsync(async db =>
        {
            // Load the order with its line items and shipments
            var order = await db.Orders
                .ApplyStoreScope(storeContext, o => o.StoreId)
                .Include(o => o.LineItems)
                .Include(o => o.Shipments)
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

            if (order.Status == OrderStatus.Shipped || order.Status == OrderStatus.Completed)
            {
                throw new InvalidOperationException("Order has already been fully shipped");
            }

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
                await db.SaveChangesAsync(cancellationToken);
            }

            logger.LogInformation("Created {ShipmentCount} shipments for order {OrderId}. Order status: {Status}",
                newShipments.Count, order.Id, order.Status);

            return newShipments;
            });

            scope.Complete();
        }

        // Allocate stock outside the shipment write scope so retries and inventory notifications are isolated
        foreach (var (productId, warehouseId, quantity, lineItemId) in allocations)
        {
            var allocationResult = await inventoryService.AllocateStockAsync(
                productId,
                warehouseId,
                quantity,
                cancellationToken);

            if (!allocationResult.ResultObject)
            {
                logger.LogWarning("Failed to allocate stock for line item {LineItemId} in order {OrderId}: {Error}",
                    lineItemId, parameters.OrderId, allocationResult.Messages.FirstOrDefault()?.Message);
            }
        }

        return shipments;
    }

    /// <inheritdoc />
    public async Task<CrudResult<Shipment>> CreateShipmentAsync(
        CreateShipmentParameters parameters,
        CancellationToken cancellationToken = default)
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

        Shipment? createdShipment = null;
        Invoice? invoiceForNotification = null;
        List<(Guid ProductId, Guid WarehouseId, int Quantity, Guid LineItemId)> allocations = [];

        bool created;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            created = await scope.ExecuteWithContextAsync<bool>(async db =>
        {
            var order = await db.Orders
                .ApplyStoreScope(storeContext, o => o.StoreId)
                .Include(o => o.LineItems)
                .Include(o => o.Shipments)
                .Include(o => o.Invoice)
                .AsSplitQuery()
                .FirstOrDefaultAsync(o => o.Id == parameters.OrderId, cancellationToken);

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

            // Validate quantities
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

            // Create shipment line items from validated shippable line items.
            List<LineItem> shipmentLineItems = [];
            foreach (var (lineItemId, quantity) in parameters.LineItems)
            {
                var sourceLineItem = order.LineItems!.First(li => li.Id == lineItemId);
                shipmentLineItems.Add(LineItemFactory.CreateShipmentTrackingLineItem(sourceLineItem, quantity));

                if (sourceLineItem.ProductId.HasValue && order.WarehouseId != Guid.Empty)
                {
                    allocations.Add((sourceLineItem.ProductId.Value, order.WarehouseId, quantity, sourceLineItem.Id));
                }
            }

            if (allocations.Count > 0 &&
                !await ValidateTrackedStockForAllocationsAsync(db, allocations, result, cancellationToken))
            {
                return false;
            }

            // Create shipment
            var shipment = shipmentFactory.Create(
                order,
                order.WarehouseId,
                order.Invoice?.ShippingAddress ?? new Locality.Models.Address(),
                shipmentLineItems,
                NormalizeOptionalField(parameters.TrackingNumber),
                NormalizeOptionalField(parameters.TrackingUrl),
                NormalizeOptionalField(parameters.Carrier));

            if (parameters.MarkAsShipped)
            {
                shipment.Status = ShipmentStatus.Shipped;
                shipment.ShippedDate = DateTime.UtcNow;
            }

            // Publish "Before" notification - handlers can modify shipment or cancel
            var creatingNotification = new ShipmentCreatingNotification(shipment);
            if (await notificationPublisher.PublishCancelableAsync(creatingNotification, cancellationToken))
            {
                result.Messages.Add(new ResultMessage
                {
                    Message = creatingNotification.CancelReason ?? "Shipment creation cancelled",
                    ResultMessageType = ResultMessageType.Error
                });
                return false;
            }

            db.Shipments.Add(shipment);
            order.Shipments ??= [];
            if (!order.Shipments.Contains(shipment))
            {
                order.Shipments.Add(shipment);
            }

            if (parameters.MarkAsShipped)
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

            await db.SaveChangesAsync(cancellationToken);

            result.ResultObject = shipment;
            createdShipment = shipment;
            invoiceForNotification = order.Invoice;
            return true;
            });

            scope.Complete();
        }

        if (!created)
        {
            return result;
        }

        // Allocate inventory outside the shipment write scope so retries and inventory notifications are isolated
        foreach (var (productId, warehouseId, quantity, lineItemId) in allocations)
        {
            var allocationResult = await inventoryService.AllocateStockAsync(
                productId,
                warehouseId,
                quantity,
                cancellationToken);

            if (!allocationResult.ResultObject)
            {
                var allocationError = allocationResult.Messages.FirstOrDefault()?.Message ?? "Stock allocation failed.";
                logger.LogWarning(
                    "Failed to allocate stock for line item {LineItemId} in order {OrderId}: {Error}",
                    lineItemId,
                    parameters.OrderId,
                    allocationError);
                result.Messages.Add(new ResultMessage
                {
                    Message = $"Shipment created, but stock allocation failed for line item {lineItemId}: {allocationError}",
                    ResultMessageType = ResultMessageType.Warning
                });
            }
        }

        // Publish notifications AFTER scope completion to avoid nested scope issues
        if (createdShipment != null)
        {
            await notificationPublisher.PublishAsync(new ShipmentCreatedNotification(createdShipment), cancellationToken);

            // When created directly as Shipped (MarkAsShipped = true), publish status transition so shipment.shipped emails/webhooks fire
            if (createdShipment.Status == ShipmentStatus.Shipped)
            {
                await notificationPublisher.PublishAsync(
                    new ShipmentStatusChangedNotification(createdShipment, ShipmentStatus.Preparing, ShipmentStatus.Shipped),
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

    /// <inheritdoc />
    public async Task<CrudResult<Shipment>> UpdateShipmentAsync(
        UpdateShipmentParameters parameters,
        CancellationToken cancellationToken = default)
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

        Shipment? shipment = null;
        ShipmentStatus? previousStatus = null;
        Invoice? invoiceForNotification = null;

        bool updated;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            updated = await scope.ExecuteWithContextAsync<bool>(async db =>
        {
            // Load shipment with order and all sibling shipments for delivery status check
            shipment = await db.Shipments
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

            if (parameters.ActualDeliveryDate.HasValue && shipment.Status == ShipmentStatus.Preparing)
            {
                result.Messages.Add(new ResultMessage
                {
                    Message = "Cannot set delivery date on a shipment that has not been shipped",
                    ResultMessageType = ResultMessageType.Error
                });
                return false;
            }

            previousStatus = shipment.Status;

            // Apply mutations BEFORE publishing "Before" notification so handlers inspect updated state.
            // Null leaves existing value untouched; empty/whitespace string explicitly clears to null.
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

            // Publish "Before" notification - handlers can modify shipment or cancel
            var savingNotification = new ShipmentSavingNotification(shipment);
            if (await notificationPublisher.PublishCancelableAsync(savingNotification, cancellationToken))
            {
                result.Messages.Add(new ResultMessage
                {
                    Message = savingNotification.CancelReason ?? "Shipment update cancelled",
                    ResultMessageType = ResultMessageType.Error
                });
                return false;
            }

            await db.SaveChangesAsync(cancellationToken);

            // Auto-complete/uncomplete order based on delivery status (excluding cancelled shipments)
            var order = shipment.Order;
            var activeShipments = order?.Shipments?
                .Where(s => s.Status != ShipmentStatus.Cancelled)
                .ToList();
            if (order != null && activeShipments is { Count: > 0 })
            {
                var allDelivered = activeShipments.All(s => s.ActualDeliveryDate.HasValue);

                if (allDelivered && order.Status == OrderStatus.Shipped)
                {
                    // All shipments delivered - transition to Completed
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
                    // Delivery status changed - revert to Shipped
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

            scope.Complete();
        }

        if (!updated)
        {
            return result;
        }

        // Publish "After" notifications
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

    /// <inheritdoc />
    public async Task<CrudResult<Shipment>> UpdateShipmentStatusAsync(
        UpdateShipmentStatusParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Shipment>();
        Shipment? updatedShipment = null;
        ShipmentStatus? oldStatusForNotification = null;
        ShipmentStatus? newStatusForNotification = null;
        Invoice? invoiceForNotification = null;
        List<(Guid ProductId, Guid WarehouseId, int Quantity, Guid LineItemId)> allocationsToRestore = [];
        var restoreToCancelledOrder = false;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync<bool>(async db =>
        {
            // Load shipment with order and all sibling shipments for status calculations
            var shipment = await db.Shipments
                .ApplyStoreScope(storeContext, s => s.Order != null ? s.Order.StoreId : null)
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

            var oldStatus = shipment.Status;
            var newStatus = parameters.NewStatus;

            // No-op if same status
            if (oldStatus == newStatus)
            {
                result.ResultObject = shipment;
                return false;
            }

            // Validate transition
            if (!oldStatus.CanTransitionTo(newStatus))
            {
                result.Messages.Add(new ResultMessage
                {
                    Message = "Cannot transition shipment from " + oldStatus.ToLabel() + " to " + newStatus.ToLabel(),
                    ResultMessageType = ResultMessageType.Error
                });
                return false;
            }

            if (newStatus is ShipmentStatus.Shipped or ShipmentStatus.Delivered &&
                (shipment.Order?.Status == OrderStatus.Cancelled || shipment.Order?.Invoice?.IsCancelled == true))
            {
                result.Messages.Add(new ResultMessage
                {
                    Message = "Cannot mark a shipment as shipped or delivered for a cancelled order",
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

            // Publish "Before" notification - handlers can modify shipment or cancel
            var changingNotification = new ShipmentStatusChangingNotification(shipment, oldStatus, newStatus);
            if (await notificationPublisher.PublishCancelableAsync(changingNotification, cancellationToken))
            {
                result.Messages.Add(new ResultMessage
                {
                    Message = changingNotification.CancelReason ?? "Shipment status change cancelled",
                    ResultMessageType = ResultMessageType.Error
                });
                return false;
            }

            // Update shipment status
            shipment.Status = newStatus;

            // Handle status-specific updates
            switch (newStatus)
            {
                case ShipmentStatus.Shipped:
                    shipment.ShippedDate = DateTime.UtcNow;
                    // Update tracking info if provided (empty string clears existing value)
                    if (parameters.Carrier != null) shipment.Carrier = NormalizeOptionalField(parameters.Carrier);
                    if (parameters.TrackingNumber != null) shipment.TrackingNumber = NormalizeOptionalField(parameters.TrackingNumber);
                    if (parameters.TrackingUrl != null) shipment.TrackingUrl = NormalizeOptionalField(parameters.TrackingUrl);
                    break;

                case ShipmentStatus.Delivered:
                    shipment.ActualDeliveryDate = DateTime.UtcNow;
                    break;
            }

            // Update order status based on shipment statuses (allow revert when cancelling a shipment)
            var order = shipment.Order;
            if (order != null)
            {
                await UpdateOrderStatusFromShipmentsAsync(
                    order,
                    db,
                    cancellationToken,
                    allowRevert: newStatus == ShipmentStatus.Cancelled);
            }

            // If transitioning to Cancelled from an allocated state, collect stock to restore after commit
            if (oldStatus != ShipmentStatus.Cancelled && newStatus == ShipmentStatus.Cancelled)
            {
                CollectShipmentAllocationsToRestore(shipment, order, allocationsToRestore);
                restoreToCancelledOrder = order?.Status == OrderStatus.Cancelled;
            }

            await db.SaveChangesAsync(cancellationToken);

            logger.LogInformation("Shipment {ShipmentId} status changed from {OldStatus} to {NewStatus}",
                shipment.Id, oldStatus.ToLabel(), newStatus.ToLabel());

            result.ResultObject = shipment;
            updatedShipment = shipment;
            oldStatusForNotification = oldStatus;
            newStatusForNotification = newStatus;
            invoiceForNotification = order?.Invoice;
            return true;
            });
            scope.Complete();
        }

        // Restore inventory outside the shipment write scope so retries and inventory notifications are isolated
        await RestoreShipmentAllocationsAsync(
            allocationsToRestore,
            restoreToCancelledOrder,
            parameters.ShipmentId,
            "shipment cancellation",
            cancellationToken);

        // Publish notifications AFTER scope completion to avoid nested scope issues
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

        // Count items in shipments that are Shipped or Delivered (not Preparing or Cancelled)
        var totalShipped = activeShipments
            .Where(s => s.Status == ShipmentStatus.Shipped || s.Status == ShipmentStatus.Delivered)
            .SelectMany(s => s.LineItems ?? [])
            .Where(IsShippableLineItem)
            .Sum(li => li.Quantity);

        // Check if all active shipments are delivered
        var allDelivered = activeShipments.Count > 0 &&
                           activeShipments.All(s => s.Status == ShipmentStatus.Delivered);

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
            // No shipments are shipped yet - check if any are still preparing
            var anyPreparing = activeShipments.Any(s => s.Status == ShipmentStatus.Preparing);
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

    /// <inheritdoc />
    public async Task<bool> DeleteShipmentAsync(
        Guid shipmentId,
        CancellationToken cancellationToken = default)
    {
        List<(Guid ProductId, Guid WarehouseId, int Quantity, Guid LineItemId)> allocationsToRestore = [];
        var restoreToCancelledOrder = false;
        Shipment? deletedShipment = null;
        Invoice? invoiceForNotification = null;

        bool success;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            success = await scope.ExecuteWithContextAsync(async db =>
        {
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

            var order = shipment.Order;

            // Capture stock allocations to restore if the deleted shipment was not already Cancelled
            if (shipment.Status != ShipmentStatus.Cancelled)
            {
                CollectShipmentAllocationsToRestore(shipment, order, allocationsToRestore);
                restoreToCancelledOrder = order?.Status == OrderStatus.Cancelled;
            }

            db.Shipments.Remove(shipment);

            if (order != null)
            {
                await UpdateOrderStatusFromShipmentsAsync(
                    order,
                    db,
                    cancellationToken,
                    allowRevert: true,
                    excludedShipmentId: shipmentId);
                order.DateUpdated = DateTime.UtcNow;
            }

            await db.SaveChangesAsync(cancellationToken);
            deletedShipment = shipment;
            invoiceForNotification = order?.Invoice;
            return true;
            });
            scope.Complete();
        }

        if (success)
        {
            await RestoreShipmentAllocationsAsync(
                allocationsToRestore,
                restoreToCancelledOrder,
                shipmentId,
                "shipment deletion",
                cancellationToken);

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

        var orderLineItemsById = (order?.LineItems ?? [])
            .ToDictionary(li => li.Id);

        foreach (var lineItem in (shipment.LineItems ?? []).Where(li => li.Quantity > 0 && IsShippableLineItem(li)))
        {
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

    private async Task RestoreShipmentAllocationsAsync(
        List<(Guid ProductId, Guid WarehouseId, int Quantity, Guid LineItemId)> allocationsToRestore,
        bool restoreToCancelledOrder,
        Guid shipmentId,
        string context,
        CancellationToken cancellationToken)
    {
        foreach (var (productId, warehouseId, quantity, lineItemId) in allocationsToRestore)
        {
            var restoreResult = restoreToCancelledOrder
                ? await inventoryService.ReverseAllocationAsync(productId, warehouseId, quantity, cancellationToken)
                : await inventoryService.RestoreAllocationToReservationAsync(productId, warehouseId, quantity, cancellationToken);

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
        Dictionary<Guid, (string Name, string? ProviderKey, string? ProviderName)> warehouseContexts;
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
                        new Dictionary<Guid, (string Name, string? ProviderKey, string? ProviderName)>(),
                        new Dictionary<Guid, string>());
                }

                // Load warehouse names and default fulfilment provider context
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
                                      ?? w.Supplier?.DefaultFulfilmentProviderConfiguration?.DisplayName));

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
        Dictionary<Guid, (string Name, string? ProviderKey, string? ProviderName)> warehouseContexts,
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
        Dictionary<Guid, (string Name, string? ProviderKey, string? ProviderName)> warehouseContexts,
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
            var isShipped = shipment.Status == ShipmentStatus.Shipped || shipment.Status == ShipmentStatus.Delivered;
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
        var providerKey = order.FulfilmentProviderConfiguration?.ProviderKey ?? warehouseContext.ProviderKey;
        var providerName = order.FulfilmentProviderConfiguration?.DisplayName ?? warehouseContext.ProviderName;

        return new OrderFulfillmentDto
        {
            OrderId = order.Id,
            WarehouseId = order.WarehouseId,
            WarehouseName = warehouseName,
            Status = order.Status,
            StatusLabel = order.Status.ToLabel(),
            StatusCssClass = order.Status.ToCssClass(),
            IsCancelled = invoiceIsCancelled || order.Status == OrderStatus.Cancelled,
            DeliveryMethod = deliveryMethod,
            FulfilmentProviderKey = providerKey,
            FulfilmentProviderName = providerName,
            FulfilmentProviderReference = order.FulfilmentProviderReference,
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
        return new ShipmentDetailDto
        {
            Id = shipment.Id,
            OrderId = shipment.OrderId,
            Status = shipment.Status,
            StatusLabel = shipment.Status.ToLabel(),
            StatusCssClass = shipment.Status.ToCssClass(),
            Carrier = shipment.Carrier,
            TrackingNumber = shipment.TrackingNumber,
            TrackingUrl = shipment.TrackingUrl,
            DateCreated = shipment.DateCreated,
            ShippedDate = shipment.ShippedDate,
            ActualDeliveryDate = shipment.ActualDeliveryDate,
            CanMarkAsShipped = shipment.Status == ShipmentStatus.Preparing,
            CanMarkAsDelivered = shipment.Status == ShipmentStatus.Shipped,
            CanCancel = shipment.Status != ShipmentStatus.Delivered && shipment.Status != ShipmentStatus.Cancelled,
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
        CrudResult<Shipment> result,
        CancellationToken cancellationToken)
    {
        Dictionary<(Guid ProductId, Guid WarehouseId), int> requiredByKey = [];
        foreach (var (productId, warehouseId, quantity, _) in allocations)
        {
            if (warehouseId == Guid.Empty || quantity <= 0)
            {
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
            .Select(pw => new { pw.ProductId, pw.WarehouseId, pw.TrackStock, pw.Stock })
            .ToListAsync(cancellationToken);

        foreach (var row in stockRows)
        {
            if (!row.TrackStock)
            {
                continue;
            }

            if (requiredByKey.TryGetValue((row.ProductId, row.WarehouseId), out var requiredQty) && row.Stock < requiredQty)
            {
                result.Messages.Add(new ResultMessage
                {
                    Message = $"Insufficient stock to allocate product {row.ProductId} from warehouse {row.WarehouseId}. Stock: {row.Stock}, Requested: {requiredQty}.",
                    ResultMessageType = ResultMessageType.Error
                });
                return false;
            }
        }

        return true;
    }

    private static string? NormalizeOptionalField(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    #endregion
}
