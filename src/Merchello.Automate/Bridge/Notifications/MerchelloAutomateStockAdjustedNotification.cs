namespace Merchello.Automate.Bridge.Notifications;

public sealed class MerchelloAutomateStockAdjustedNotification : MerchelloAutomateBridgeNotificationBase
{
    public required Guid ProductId { get; init; }
    public Guid? ProductRootId { get; init; }
    public string? Sku { get; init; }
    public string? ProductName { get; init; }
    public required Guid WarehouseId { get; init; }
    public string? WarehouseName { get; init; }
    public int PreviousStock { get; init; }
    public int NewStock { get; init; }
    public int Change { get; init; }
    public required string Direction { get; init; }
    public string? Reason { get; init; }
    public DateTime AdjustedAtUtc { get; init; }
}
