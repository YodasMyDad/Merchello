using Merchello.Core.Notifications.Base;

namespace Merchello.Core.Notifications.CustomerNotifications;

/// <summary>
/// Zero-PII notification published after GDPR customer erasure / anonymization completes.
/// Intentionally excludes the customer's original email, name, and address so downstream
/// webhooks and CRM integrations propagate erasure without re-broadcasting erased PII.
/// </summary>
public class CustomerErasedNotification(
    Guid customerId,
    DateTime anonymizedAtUtc,
    string? anonymizedBy,
    bool linkedMemberDeleted,
    int invoicesPreservedAndScrubbed) : MerchelloNotification
{
    public Guid CustomerId { get; } = customerId;

    public DateTime AnonymizedAtUtc { get; } = anonymizedAtUtc;

    public string? AnonymizedBy { get; } = anonymizedBy;

    public bool LinkedMemberDeleted { get; } = linkedMemberDeleted;

    public int InvoicesPreservedAndScrubbed { get; } = invoicesPreservedAndScrubbed;
}
