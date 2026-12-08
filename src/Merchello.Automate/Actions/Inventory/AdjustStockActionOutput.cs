namespace Merchello.Automate.Actions.Inventory;

public sealed class AdjustStockActionOutput
{
    public Guid ProductId { get; init; }
    public Guid WarehouseId { get; init; }
    public string Mode { get; init; } = string.Empty;
    public int Quantity { get; init; }
    public int AvailableStock { get; init; }
}
