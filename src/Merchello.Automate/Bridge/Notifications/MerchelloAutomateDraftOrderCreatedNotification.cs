namespace Merchello.Automate.Bridge.Notifications;

public sealed class MerchelloAutomateDraftOrderCreatedNotification : MerchelloAutomateBridgeNotificationBase
{
    public required Guid DraftOrderId { get; init; }
    public string DraftNumber { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public Guid? CustomerId { get; init; }
    public string? CustomerEmail { get; init; }
    public decimal Total { get; init; }
    public string CurrencyCode { get; init; } = string.Empty;
    public int ItemCount { get; init; }
    public bool ReserveInventory { get; init; }
    public DateTime DateCreatedUtc { get; init; }
}
