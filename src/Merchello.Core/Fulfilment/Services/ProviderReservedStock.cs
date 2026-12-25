using Merchello.Core.Products.Models;

namespace Merchello.Core.Fulfilment.Services;

/// <summary>
/// What <see cref="ProviderReservations"/> found, by product and warehouse.
/// </summary>
internal sealed class ProviderReservedStock(
    IReadOnlyDictionary<(Guid ProductId, Guid WarehouseId), byte[]?> versions,
    IReadOnlyDictionary<(Guid ProductId, Guid WarehouseId), (int Certain, int Uncertain)> totals)
{
    /// <summary>
    /// Whether nobody changed the stock record since, so that the reservations are still the same.
    /// </summary>
    public bool IsCurrent(ProductWarehouse stock) =>
        versions.TryGetValue((stock.ProductId, stock.WarehouseId), out var version) &&
        (version ?? []).AsSpan().SequenceEqual(stock.RowVersion ?? []);

    /// <summary>
    /// How many items the provider left out of its number: what the orders it certainly knew have reserved, and as much of
    /// the uncertain ones as explains the difference with our stock. Never more than there are: an order that waits for
    /// stock takes nothing from the provider's shelf.
    /// </summary>
    public int GetLeftOut(ProductWarehouse stock, int reportedAvailable)
    {
        var (certain, uncertain) = totals.GetValueOrDefault((stock.ProductId, stock.WarehouseId));
        var inStock = Math.Max(0, stock.Stock);
        return Math.Clamp(
            inStock - reportedAvailable,
            Math.Min(inStock, certain),
            Math.Min(inStock, certain + uncertain));
    }
}
