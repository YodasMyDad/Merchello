namespace Merchello.Automate.Bridge.Notifications;

public sealed class MerchelloAutomateDiscountCodeAppliedNotification : MerchelloAutomateBridgeNotificationBase
{
    public required Guid BasketId { get; init; }
    public required Guid DiscountId { get; init; }
    public required string DiscountName { get; init; }
    public string? DiscountCode { get; init; }
    public required string ValueType { get; init; }
    public decimal Value { get; init; }
    public Guid? CustomerId { get; init; }
    public decimal BasketTotal { get; init; }
    public string CurrencyCode { get; init; } = string.Empty;
    public DateTime AppliedAtUtc { get; init; }
}
