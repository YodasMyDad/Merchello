namespace Merchello.Automate.Bridge.Notifications;

public sealed class MerchelloAutomateProductCreatedNotification : MerchelloAutomateBridgeNotificationBase
{
    public required Guid ProductRootId { get; init; }
    public string? RootName { get; init; }
    public string? RootUrl { get; init; }
    public bool IsDigitalProduct { get; init; }
    public bool AllowExternalCarrierShipping { get; init; }
    public int VariantCount { get; init; }
    public string? PrimarySku { get; init; }
    public decimal? MinPrice { get; init; }
    public decimal? MaxPrice { get; init; }
}
