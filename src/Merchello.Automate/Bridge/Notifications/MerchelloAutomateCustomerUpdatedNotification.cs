namespace Merchello.Automate.Bridge.Notifications;

public sealed class MerchelloAutomateCustomerUpdatedNotification : MerchelloAutomateBridgeNotificationBase
{
    public required Guid CustomerId { get; init; }
    public required string Email { get; init; }
    public string? FirstName { get; init; }
    public string? LastName { get; init; }
    public string? Phone { get; init; }
    public Guid? MemberKey { get; init; }
    public bool AcceptsMarketing { get; init; }
    public bool IsFlagged { get; init; }
    public bool HasAccountTerms { get; init; }
    public bool TaxExempt { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public DateTime DateUpdatedUtc { get; init; }
}
