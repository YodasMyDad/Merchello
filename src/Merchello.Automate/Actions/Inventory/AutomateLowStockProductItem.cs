namespace Merchello.Automate.Actions.Inventory;

public sealed class AutomateLowStockProductItem
{
    public Guid ProductId { get; init; }
    public string? ProductName { get; init; }
    public string? Sku { get; init; }
    public int Stock { get; init; }
    public int ReservedStock { get; init; }
    public int AvailableStock { get; init; }
    public int? ReorderPoint { get; init; }
    public int? ReorderQuantity { get; init; }
}
