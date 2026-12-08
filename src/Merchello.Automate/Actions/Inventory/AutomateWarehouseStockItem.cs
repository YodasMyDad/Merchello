namespace Merchello.Automate.Actions.Inventory;

public sealed class AutomateWarehouseStockItem
{
    public Guid WarehouseId { get; init; }
    public string? WarehouseName { get; init; }
    public int Stock { get; init; }
    public int ReservedStock { get; init; }
    public int AvailableStock { get; init; }
    public bool TrackStock { get; init; }
    public int? ReorderPoint { get; init; }
    public bool IsLowStock { get; init; }
}
