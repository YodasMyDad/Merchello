namespace Merchello.Automate.Bridge.Notifications;

public sealed class MerchelloAutomatePaymentDisputeResolvedNotification : MerchelloAutomateBridgeNotificationBase
{
    public required Guid InvoiceId { get; init; }
    public string InvoiceNumber { get; init; } = string.Empty;
    public required Guid PaymentId { get; init; }
    public string? PaymentProviderAlias { get; init; }
    public required string DisputeId { get; init; }
    public string? Outcome { get; init; }
    public decimal Amount { get; init; }
    public string CurrencyCode { get; init; } = string.Empty;
    public Guid? CustomerId { get; init; }
    public string? CustomerEmail { get; init; }
    public DateTime ResolvedAtUtc { get; init; }
}
