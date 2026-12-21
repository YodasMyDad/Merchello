namespace Merchello.Core.Products.Models;

/// <summary>
/// Detailed outcome of a stock reservation attempt, indicating whether the reservation
/// exceeded on-hand stock into backorder capacity.
/// </summary>
public sealed record StockReservationResult(
    bool Reserved,
    bool IsBackordered,
    int RemainingAvailableStock);
