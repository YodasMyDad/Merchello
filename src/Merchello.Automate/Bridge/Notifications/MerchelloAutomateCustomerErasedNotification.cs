namespace Merchello.Automate.Bridge.Notifications;

/// <summary>
/// Strictly zero-PII GDPR erasure bridge notification.
/// Intentionally excludes email, name, phone, address, and tags so erased PII is never
/// written to Umbraco Automate run history or propagated to downstream workflows.
/// </summary>
public sealed class MerchelloAutomateCustomerErasedNotification : MerchelloAutomateBridgeNotificationBase
{
    public required Guid CustomerId { get; init; }
    public DateTime AnonymizedAtUtc { get; init; }
    public string? AnonymizedBy { get; init; }
    public bool LinkedMemberDeleted { get; init; }
    public int InvoicesPreservedAndScrubbed { get; init; }
}
