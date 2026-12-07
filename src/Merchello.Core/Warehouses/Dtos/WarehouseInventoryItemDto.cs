namespace Merchello.Core.Warehouses.Dtos;

/// <summary>
/// DTO representing a single product variant's stock status at a warehouse.
/// </summary>
public class WarehouseInventoryItemDto
{
    public Guid ProductId { get; set; }
    public Guid ProductRootId { get; set; }
    public string? ProductName { get; set; }
    public string? Sku { get; set; }
    public int Stock { get; set; }
    public int ReservedStock { get; set; }
    public int AvailableStock { get; set; }
    public bool TrackStock { get; set; }
    public int? ReorderPoint { get; set; }
    public int? ReorderQuantity { get; set; }
    public bool IsLowStock { get; set; }
}
