namespace Merchello.Core.Warehouses.Dtos;

/// <summary>
/// Paginated response DTO for inventory ledger movements.
/// </summary>
public class InventoryMovementPageDto
{
    public List<InventoryMovementDto> Items { get; set; } = [];
    public int Page { get; set; }
    public int PageSize { get; set; }
    public int TotalItems { get; set; }
    public int TotalPages { get; set; }
}
