namespace Merchello.Automate.Bridge.Notifications;

public sealed class MerchelloAutomateOrderCustomStatusChangedNotification : MerchelloAutomateBridgeNotificationBase
{
    public required Guid OrderId { get; init; }
    public required Guid InvoiceId { get; init; }
    public string InvoiceNumber { get; init; } = string.Empty;
    public required Guid WarehouseId { get; init; }
    public string? WarehouseName { get; init; }
    public string CoreOrderStatus { get; init; } = string.Empty;
    public Guid? PreviousCustomStatusId { get; init; }
    public string? PreviousCustomStatusAlias { get; init; }
    public string? PreviousCustomStatusName { get; init; }
    public Guid? NewCustomStatusId { get; init; }
    public string? NewCustomStatusAlias { get; init; }
    public string? NewCustomStatusName { get; init; }
    public string? Reason { get; init; }
    public Guid? CustomerId { get; init; }
    public string? CustomerEmail { get; init; }
    public decimal TotalInStoreCurrency { get; init; }
    public string StoreCurrencyCode { get; init; } = string.Empty;
    public DateTime DateUpdatedUtc { get; init; }
}
