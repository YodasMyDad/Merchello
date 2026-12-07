namespace Merchello.Core.Warehouses.Services.Parameters;

/// <summary>
/// Parameters for querying paginated warehouse inventory items.
/// </summary>
public class WarehouseInventoryQueryParameters
{
    public required Guid WarehouseId { get; init; }
    public string? Search { get; init; }
    public bool LowStockOnly { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 25;
}
