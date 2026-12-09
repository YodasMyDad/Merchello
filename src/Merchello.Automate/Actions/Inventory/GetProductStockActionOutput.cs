namespace Merchello.Automate.Actions.Inventory;

public sealed class GetProductStockActionOutput
{
    public Guid ProductId { get; init; }
    public Guid? WarehouseId { get; init; }
    public bool TrackStock { get; init; }
    public int TotalStock { get; init; }
    public int TotalReserved { get; init; }
    public int TotalAvailable { get; init; }
    public int EffectiveLowStockThreshold { get; init; }
    public string StockState { get; init; } = string.Empty;
    public IReadOnlyList<AutomateWarehouseStockItem> Warehouses { get; init; } = [];
}
