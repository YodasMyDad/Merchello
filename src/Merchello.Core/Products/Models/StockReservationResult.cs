namespace Merchello.Core.Products.Models;

/// <summary>
/// Detailed outcome of a stock reservation attempt, indicating whether the reservation
/// exceeded on-hand stock into backorder capacity.
/// </summary>
public sealed record StockReservationResult(
    bool Reserved,
    bool IsBackordered,
    int RemainingAvailableStock)
{
    /// <summary>
    /// True when nothing was reserved because there is too little stock. The message then says how much there is, which a
    /// store that does not show its stock levels keeps from shoppers.
    /// </summary>
    public bool IsStockShort { get; init; }
}
