namespace Merchello.Core.Warehouses.Dtos;

/// <summary>
/// Request DTO for transferring variant stock between two warehouses.
/// </summary>
public class TransferWarehouseStockDto
{
    public Guid ProductId { get; set; }
    public Guid FromWarehouseId { get; set; }
    public Guid ToWarehouseId { get; set; }
    public int Quantity { get; set; }
    public string? Reason { get; set; }
}
