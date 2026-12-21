namespace Merchello.Core.Warehouses.Dtos;

/// <summary>
/// DTO representing a single product variant's stock status at a warehouse.
/// </summary>
public class WarehouseInventoryItemDto
{
    public Guid ProductId { get; set; }
    public Guid ProductRootId { get; set; }
    public Guid WarehouseId { get; set; }
    public string? WarehouseName { get; set; }
    public string? ProductName { get; set; }
    public string? Sku { get; set; }
    public int Stock { get; set; }
    public int ReservedStock { get; set; }
    public int AvailableStock { get; set; }
    public bool TrackStock { get; set; }
    public int? ReorderPoint { get; set; }
    public int? ReorderQuantity { get; set; }
    public bool IsLowStock { get; set; }
    public bool AllowBackorder { get; set; }
    public int? BackorderLimit { get; set; }
    public int BackorderedQuantity { get; set; }
    public bool IsPreOrder { get; set; }
    public DateTime? ExpectedReleaseDateUtc { get; set; }
    public string StockStatus { get; set; } = "InStock";
    public string StockStatusLabel { get; set; } = "In Stock";
    public string StockStatusCssClass { get; set; } = "positive";
}
