namespace Merchello.Automate.Triggers.Inventory;

public sealed class LowStockTriggerOutput
{
    public Guid ProductId { get; init; }
    public Guid? ProductRootId { get; init; }
    public string? Sku { get; init; }
    public string? ProductName { get; init; }
    public Guid WarehouseId { get; init; }
    public string? WarehouseName { get; init; }
    public int CurrentStock { get; init; }
    public int Threshold { get; init; }
}
