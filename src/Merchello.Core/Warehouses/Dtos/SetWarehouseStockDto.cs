namespace Merchello.Core.Warehouses.Dtos;

/// <summary>
/// Request DTO for setting an exact stock quantity for a variant at a warehouse.
/// </summary>
public class SetWarehouseStockDto
{
    public Guid ProductId { get; set; }
    public int Stock { get; set; }
    public int? ReorderPoint { get; set; }
    public int? ReorderQuantity { get; set; }
    public string? Reason { get; set; }
}
