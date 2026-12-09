namespace Merchello.Automate.Bridge.Notifications;

public sealed class MerchelloAutomateCustomerCreatedNotification : MerchelloAutomateBridgeNotificationBase
{
    public required Guid CustomerId { get; init; }
    public string Email { get; init; } = string.Empty;
    public string? FirstName { get; init; }
    public string? LastName { get; init; }
    public string? Phone { get; init; }
    public Guid? MemberKey { get; init; }
    public bool AcceptsMarketing { get; init; }
    public bool HasAccountTerms { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public DateTime DateCreatedUtc { get; init; }
}
