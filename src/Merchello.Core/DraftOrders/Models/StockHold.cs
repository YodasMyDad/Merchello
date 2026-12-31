namespace Merchello.Core.DraftOrders.Models;

/// <summary>Units of a product that are reserved in a warehouse.</summary>
/// <param name="ProductId">The product.</param>
/// <param name="WarehouseId">The warehouse.</param>
/// <param name="Quantity">How many units.</param>
/// <param name="IsBackordered">Whether some of them are not in the warehouse yet.</param>
internal sealed record StockHold(Guid ProductId, Guid WarehouseId, int Quantity, bool IsBackordered = false);
