namespace Merchello.Core.Products.Services.Interfaces;

/// <summary>
/// Promotes <see cref="Accounting.Models.OrderStatus.AwaitingStock"/> orders to
/// <see cref="Accounting.Models.OrderStatus.ReadyToFulfill"/> in strict FIFO order
/// when stock is replenished or reservations are released.
/// </summary>
public interface IBackorderPromotionService
{
    /// <summary>
    /// Evaluates awaiting-stock orders at <paramref name="warehouseId"/> and promotes eligible orders
    /// in oldest-first FIFO order whenever newly available stock covers all tracked items on an order.
    /// </summary>
    /// <returns>The number of orders promoted to <see cref="Accounting.Models.OrderStatus.ReadyToFulfill"/>.</returns>
    Task<int> PromoteAwaitingStockOrdersAsync(
        Guid productId,
        Guid warehouseId,
        CancellationToken cancellationToken = default);
}
