using Merchello.Automate.Triggers.Base;
namespace Merchello.Automate.Triggers.Inventory;

public sealed class StockAdjustedTriggerOutput : MerchelloTriggerOutputBase
{
    public Guid ProductId { get; init; }
    public Guid? ProductRootId { get; init; }
    public string? Sku { get; init; }
    public string? ProductName { get; init; }
    public Guid WarehouseId { get; init; }
    public string? WarehouseName { get; init; }
    public int PreviousStock { get; init; }
    public int NewStock { get; init; }
    public int Change { get; init; }
    public string Direction { get; init; } = string.Empty;
    public string? Reason { get; init; }
    public DateTime AdjustedAtUtc { get; init; }
}
