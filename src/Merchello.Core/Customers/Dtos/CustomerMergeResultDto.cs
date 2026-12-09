namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Summary of a completed customer merge operation.
/// </summary>
public class CustomerMergeResultDto
{
    public Guid SourceCustomerId { get; set; }

    public Guid TargetCustomerId { get; set; }

    public required CustomerListItemDto TargetCustomer { get; set; }

    public int InvoicesTransferred { get; set; }

    public int AddressesTransferred { get; set; }

    public int DuplicateAddressesSkipped { get; set; }

    public int SavedPaymentMethodsTransferred { get; set; }

    public int DuplicatePaymentMethodsSkipped { get; set; }

    public int SegmentMembershipsTransferred { get; set; }

    public int DownloadLinksTransferred { get; set; }

    public int ReSignedDownloadLinkCount { get; set; }

    public int DiscountUsagesTransferred { get; set; }

    public int UpsellEventsTransferred { get; set; }

    public int ReturnsTransferred { get; set; }

    public int SubscriptionsTransferred { get; set; }

    public int GiftCardsTransferred { get; set; }

    public int DraftOrdersTransferred { get; set; }

    public int EligibilityRulesUpdated { get; set; }

    public DateTime MergedAtUtc { get; set; }

    public List<string> Warnings { get; set; } = [];
}
