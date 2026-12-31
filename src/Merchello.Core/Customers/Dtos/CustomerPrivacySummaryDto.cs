namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Summary of a customer's personal data footprint, active operational blockers, and lifecycle eligibility
/// (hard-delete vs GDPR anonymization).
/// </summary>
public class CustomerPrivacySummaryDto
{
    public Guid CustomerId { get; set; }

    public string Email { get; set; } = string.Empty;

    public string? FullName { get; set; }

    public bool IsAnonymized { get; set; }

    public DateTime? DateAnonymizedUtc { get; set; }

    public string? AnonymizedBy { get; set; }

    public int InvoiceCount { get; set; }

    public int OpenOrderCount { get; set; }

    public List<string> OpenOrderInvoiceNumbers { get; set; } = [];

    /// <summary>
    /// Invoices with a payment, capture or refund that the payment provider gave no clear answer about. They need the same
    /// override as open orders.
    /// </summary>
    public List<string> UnansweredPaymentInvoiceNumbers { get; set; } = [];

    public int AddressCount { get; set; }

    public int SavedPaymentMethodCount { get; set; }

    public int SegmentMembershipCount { get; set; }

    public int BasketCount { get; set; }

    public int AbandonedCheckoutCount { get; set; }

    public int DownloadLinkCount { get; set; }

    public int ReturnCount { get; set; }

    public int SubscriptionCount { get; set; }

    public int ActiveSubscriptionCount { get; set; }

    public int GiftCardCount { get; set; }

    public int ActiveBalanceGiftCardCount { get; set; }

    public int DiscountUsageCount { get; set; }

    public int DraftOrderCount { get; set; }

    public int OutboundCommunicationCount { get; set; }

    public bool HasLinkedMember { get; set; }

    public Guid? LinkedMemberKey { get; set; }

    public CustomerMemberAccountSummaryDto? LinkedMember { get; set; }

    public bool CanHardDelete { get; set; }

    public List<string> HardDeleteBlockers { get; set; } = [];

    public bool CanErase { get; set; }

    public List<string> ErasureBlockers { get; set; } = [];
}
