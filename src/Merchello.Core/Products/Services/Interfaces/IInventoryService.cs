using Merchello.Core.Accounting.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Products.Services.Interfaces;

public interface IInventoryService
{
    /// <summary>
    /// Reserves stock for an order. Skips if TrackStock is false for the product-warehouse combination.
    /// </summary>
    Task<CrudResult<bool>> ReserveStockAsync(Guid productId, Guid warehouseId, int quantity, CancellationToken cancellationToken = default);

    /// <summary>
    /// Releases a stock reservation (e.g., when order is cancelled). Skips if TrackStock is false.
    /// </summary>
    Task<CrudResult<bool>> ReleaseReservationAsync(Guid productId, Guid warehouseId, int quantity, CancellationToken cancellationToken = default);

    /// <summary>
    /// Allocates stock (deducts from Stock and ReservedStock when item ships). Skips if TrackStock is false.
    /// </summary>
    Task<CrudResult<bool>> AllocateStockAsync(Guid productId, Guid warehouseId, int quantity, CancellationToken cancellationToken = default);

    /// <summary>
    /// Takes several items from stock when they leave together, all of them or none. Items without a reservation only use
    /// stock that nobody else has reserved.
    /// </summary>
    async Task<CrudResult<bool>> AllocateStockAsync(AllocateStockParameters parameters, CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool> { ResultObject = true };
        foreach (var item in parameters.Items)
        {
            if (item.UnreservedQuantity > 0)
            {
                result = await ReserveStockAsync(item.ProductId, parameters.WarehouseId, item.UnreservedQuantity, cancellationToken);
                if (!result.ResultObject)
                {
                    return result;
                }
            }

            result = await AllocateStockAsync(item.ProductId, parameters.WarehouseId, item.Quantity, cancellationToken);
            if (!result.ResultObject)
            {
                return result;
            }
        }

        return result;
    }

    /// <summary>
    /// Reverses a stock allocation (restores stock when shipment is returned/cancelled).
    /// Adds quantity back to Stock. Does not modify ReservedStock since allocation already removed it.
    /// </summary>
    Task<CrudResult<bool>> ReverseAllocationAsync(Guid productId, Guid warehouseId, int quantity, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reverses a stock allocation and atomically restores both Stock and ReservedStock
    /// (e.g., when a shipment is cancelled or deleted while the order remains active for re-fulfillment).
    /// Skips if TrackStock is false.
    /// </summary>
    Task<CrudResult<bool>> RestoreAllocationToReservationAsync(Guid productId, Guid warehouseId, int quantity, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets available stock (Stock - ReservedStock). Returns int.MaxValue if not tracked.
    /// </summary>
    Task<int> GetAvailableStockAsync(Guid productId, Guid warehouseId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates if an order can be fulfilled based on available stock for tracked items.
    /// </summary>
    Task<CrudResult<bool>> ValidateStockAvailabilityAsync(Order order, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks if stock tracking is enabled for a product-warehouse combination
    /// </summary>
    Task<bool> IsStockTrackedAsync(Guid productId, Guid warehouseId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates stock availability for multiple items across warehouses in a single round-trip.
    /// Returns detailed information about which items are unavailable.
    /// </summary>
    Task<ValidateBasketStockResult> ValidateBasketStockAsync(
        IEnumerable<(Guid ProductId, Guid WarehouseId, int Quantity)> items,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reserves stock for a bundle or standard product with an optional bundle <paramref name="referenceLineItemId"/>
    /// linked onto emitted <see cref="Models.InventoryMovement"/> rows (P5.2). Default interface method preserves backward compatibility.
    /// </summary>
    Task<CrudResult<bool>> ReserveStockWithReferenceAsync(
        Guid productId,
        Guid warehouseId,
        int quantity,
        Guid? referenceLineItemId = null,
        CancellationToken cancellationToken = default) =>
        ReserveStockAsync(productId, warehouseId, quantity, cancellationToken);

    /// <summary>
    /// Reserves stock (including backorder capacity when <see cref="ProductWarehouse.AllowBackorder"/> is enabled)
    /// and returns detailed metadata indicating whether the reservation entered backorder.
    /// Default interface method preserves backward compatibility for custom implementations.
    /// </summary>
    async Task<CrudResult<StockReservationResult>> ReserveStockDetailedAsync(
        Guid productId,
        Guid warehouseId,
        int quantity,
        Guid? referenceLineItemId = null,
        CancellationToken cancellationToken = default)
    {
        var inner = await ReserveStockWithReferenceAsync(productId, warehouseId, quantity, referenceLineItemId, cancellationToken);
        var detailed = new CrudResult<StockReservationResult>
        {
            ResultObject = new StockReservationResult(inner.ResultObject, false, 0)
        };
        detailed.Messages.AddRange(inner.Messages);
        return detailed;
    }
}

