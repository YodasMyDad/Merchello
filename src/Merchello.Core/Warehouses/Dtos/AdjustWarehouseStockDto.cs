namespace Merchello.Core.Warehouses.Dtos;

/// <summary>
/// Request DTO for adjusting variant stock by a positive or negative delta at a warehouse.
/// </summary>
public class AdjustWarehouseStockDto
{
    public Guid ProductId { get; set; }
    public int Adjustment { get; set; }
    public string? Reason { get; set; }
}
