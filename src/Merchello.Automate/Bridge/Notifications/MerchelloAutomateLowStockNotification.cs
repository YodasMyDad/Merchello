namespace Merchello.Automate.Bridge.Notifications;

public sealed class MerchelloAutomateLowStockNotification : MerchelloAutomateBridgeNotificationBase
{
    public required Guid ProductId { get; init; }
    public Guid? ProductRootId { get; init; }
    public string? Sku { get; init; }
    public string? ProductName { get; init; }
    public required Guid WarehouseId { get; init; }
    public string? WarehouseName { get; init; }
    public int CurrentStock { get; init; }
    public int Threshold { get; init; }
}
