namespace Merchello.Automate.Bridge.Notifications;

public sealed class MerchelloAutomateOrderCreatedNotification : MerchelloAutomateBridgeNotificationBase
{
    public required Guid OrderId { get; init; }
    public required Guid InvoiceId { get; init; }
    public required string InvoiceNumber { get; init; }
    public required Guid WarehouseId { get; init; }
    public string? WarehouseName { get; init; }
    public required string Status { get; init; }
    public Guid? CustomerId { get; init; }
    public string? CustomerEmail { get; init; }
    public Guid? MemberKey { get; init; }
    public string SourceType { get; init; } = Merchello.Core.Constants.InvoiceSources.Web;
    public decimal Total { get; init; }
    public string CurrencyCode { get; init; } = string.Empty;
    public decimal TotalInStoreCurrency { get; init; }
    public string StoreCurrencyCode { get; init; } = string.Empty;
    public decimal ShippingCost { get; init; }
    public int ItemCount { get; init; }
    public DateTime DateCreatedUtc { get; init; }
}
