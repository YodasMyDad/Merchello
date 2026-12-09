namespace Merchello.Automate.Bridge.Notifications;

public sealed class MerchelloAutomateFulfilmentSubmissionFailedNotification : MerchelloAutomateBridgeNotificationBase
{
    public required Guid OrderId { get; init; }
    public required Guid InvoiceId { get; init; }
    public string InvoiceNumber { get; init; } = string.Empty;
    public required string ProviderKey { get; init; }
    public string ProviderName { get; init; } = string.Empty;
    public string ErrorMessage { get; init; } = string.Empty;
    public int RetryCount { get; init; }
}
