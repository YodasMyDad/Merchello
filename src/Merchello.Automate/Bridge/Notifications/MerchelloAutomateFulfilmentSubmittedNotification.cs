namespace Merchello.Automate.Bridge.Notifications;

public sealed class MerchelloAutomateFulfilmentSubmittedNotification : MerchelloAutomateBridgeNotificationBase
{
    public required Guid OrderId { get; init; }
    public required Guid InvoiceId { get; init; }
    public string InvoiceNumber { get; init; } = string.Empty;
    public required Guid WarehouseId { get; init; }
    public string? WarehouseName { get; init; }
    public required string ProviderKey { get; init; }
    public string? ProviderName { get; init; }
    public string? ProviderReference { get; init; }
    public string? CustomerEmail { get; init; }
    public decimal TotalInStoreCurrency { get; init; }
    public string StoreCurrencyCode { get; init; } = string.Empty;
    public DateTime SubmittedAtUtc { get; init; }
}
