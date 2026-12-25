using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Services;

/// <summary>
/// The stock figures of a variant at one warehouse that decide whether it can be bought.
/// </summary>
internal sealed record VariantStockFigures(
    Guid WarehouseId,
    int Stock,
    int ReservedStock,
    bool TrackStock,
    bool AllowBackorder,
    int? BackorderLimit)
{
    public static VariantStockFigures From(ProductWarehouse row) =>
        new(row.WarehouseId, row.Stock, row.ReservedStock, row.TrackStock, row.AllowBackorder, row.BackorderLimit);
}
