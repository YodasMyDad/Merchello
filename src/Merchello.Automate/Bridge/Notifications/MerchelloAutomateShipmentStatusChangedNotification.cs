namespace Merchello.Automate.Bridge.Notifications;

public sealed class MerchelloAutomateShipmentStatusChangedNotification : MerchelloAutomateBridgeNotificationBase
{
    public required Guid ShipmentId { get; init; }
    public required Guid OrderId { get; init; }
    public Guid? InvoiceId { get; init; }
    public string InvoiceNumber { get; init; } = string.Empty;
    public Guid WarehouseId { get; init; }
    public required string OldStatus { get; init; }
    public required string NewStatus { get; init; }
    public string? Carrier { get; init; }
    public string? TrackingNumber { get; init; }
    public string? TrackingUrl { get; init; }
    public string? CustomerEmail { get; init; }
}
