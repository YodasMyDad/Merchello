namespace Merchello.Automate.Actions.Inventory;

public sealed class GetLowStockProductsActionOutput
{
    public Guid? WarehouseId { get; init; }
    public int TotalCount { get; init; }
    public int ReturnedCount { get; init; }
    public bool HasMore { get; init; }
    public IReadOnlyList<AutomateLowStockProductItem> Products { get; init; } = [];
}
