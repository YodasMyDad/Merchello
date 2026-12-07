namespace Merchello.Core.Warehouses.Dtos;

/// <summary>
/// Paginated response DTO for warehouse inventory items.
/// </summary>
public class WarehouseInventoryPageDto
{
    public List<WarehouseInventoryItemDto> Items { get; set; } = [];
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int TotalItems { get; set; }
    public int TotalPages { get; set; }
}
