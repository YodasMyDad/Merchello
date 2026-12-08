namespace Merchello.Automate.Bridge.Notifications;

public sealed class MerchelloAutomateOrderStatusChangedNotification : MerchelloAutomateBridgeNotificationBase
{
    public required Guid OrderId { get; init; }
    public required Guid InvoiceId { get; init; }
    public string InvoiceNumber { get; init; } = string.Empty;
    public required Guid WarehouseId { get; init; }
    public string? WarehouseName { get; init; }
    public required string OldStatus { get; init; }
    public required string NewStatus { get; init; }
    public string? Reason { get; init; }
    public Guid? CustomerId { get; init; }
    public string? CustomerEmail { get; init; }
    public decimal TotalInStoreCurrency { get; init; }
    public string StoreCurrencyCode { get; init; } = string.Empty;
    public DateTime DateUpdatedUtc { get; init; }
}
