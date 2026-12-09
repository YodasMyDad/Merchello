namespace Merchello.Automate.Bridge.Notifications;

public sealed class MerchelloAutomateGiftCardCreatedNotification : MerchelloAutomateBridgeNotificationBase
{
    public required Guid GiftCardId { get; init; }
    public string MaskedCode { get; init; } = string.Empty;
    public string CardType { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public decimal InitialBalance { get; init; }
    public decimal CurrentBalance { get; init; }
    public string CurrencyCode { get; init; } = string.Empty;
    public Guid? PurchasedByCustomerId { get; init; }
    public Guid? IssuedToCustomerId { get; init; }
    public string? RecipientEmail { get; init; }
    public string? RecipientName { get; init; }
    public DateTime? ExpirationDateUtc { get; init; }
    public DateTime DateCreatedUtc { get; init; }
}
