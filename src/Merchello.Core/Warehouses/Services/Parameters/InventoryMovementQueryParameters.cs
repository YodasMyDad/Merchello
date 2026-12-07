using Merchello.Core.Products.Models;

namespace Merchello.Core.Warehouses.Services.Parameters;

/// <summary>
/// Parameters for querying paginated inventory movements.
/// </summary>
public class InventoryMovementQueryParameters
{
    public Guid? WarehouseId { get; init; }
    public Guid? ProductId { get; init; }
    public InventoryMovementType? MovementType { get; init; }
    public string? Search { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 25;
}
