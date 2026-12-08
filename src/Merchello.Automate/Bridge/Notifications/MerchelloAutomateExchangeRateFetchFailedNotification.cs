namespace Merchello.Automate.Bridge.Notifications;

public sealed class MerchelloAutomateExchangeRateFetchFailedNotification : MerchelloAutomateBridgeNotificationBase
{
    public required string ProviderAlias { get; init; }
    public required string BaseCurrency { get; init; }
    public string? ErrorMessage { get; init; }
    public int ConsecutiveFailureCount { get; init; }
}
