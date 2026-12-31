namespace Merchello.Core.Products.Services.Parameters;

/// <summary>
/// Items that leave a warehouse together: all of them or none.
/// </summary>
public class AllocateStockParameters
{
    public required Guid WarehouseId { get; init; }

    public required IReadOnlyList<AllocateStockItem> Items { get; init; }
}
