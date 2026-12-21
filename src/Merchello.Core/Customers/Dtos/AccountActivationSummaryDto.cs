namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Summary of store-scoped migrated/unlinked customer account activation readiness.
/// </summary>
public class AccountActivationSummaryDto
{
    public int UnlinkedEligibleCount { get; set; }
    public int InvitedPendingCount { get; set; }
    public int LinkedMemberCount { get; set; }
    public bool HasEnabledEmailTemplate { get; set; }
    public bool HasStoreWebsiteUrl { get; set; }
}
