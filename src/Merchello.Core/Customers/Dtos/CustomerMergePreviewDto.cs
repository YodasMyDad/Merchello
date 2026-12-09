namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Dry-run preview showing what will be merged, deduplicated, re-signed, or require conflict resolution
/// when merging a source customer into a target customer.
/// </summary>
public class CustomerMergePreviewDto
{
    public required CustomerListItemDto SourceCustomer { get; set; }

    public required CustomerListItemDto TargetCustomer { get; set; }

    public int InvoicesToTransfer { get; set; }

    public int AddressesToTransfer { get; set; }

    public int DuplicateAddressesToSkip { get; set; }

    public int SavedPaymentMethodsToTransfer { get; set; }

    public int DuplicatePaymentMethodsToSkip { get; set; }

    public int SegmentMembershipsToTransfer { get; set; }

    public int DuplicateSegmentMembershipsToSkip { get; set; }

    public int BasketsToTransfer { get; set; }

    public int AbandonedCheckoutsToTransfer { get; set; }

    public int DownloadLinksToTransfer { get; set; }

    public int DownloadLinksToReSignCount { get; set; }

    public int DiscountUsagesToTransfer { get; set; }

    public int UpsellEventsToTransfer { get; set; }

    public int ReturnsToTransfer { get; set; }

    public int SubscriptionsToTransfer { get; set; }

    public int GiftCardsToTransfer { get; set; }

    public int DraftOrdersToTransfer { get; set; }

    public int EligibilityRulesToUpdate { get; set; }

    public List<CustomerMergeConflictDto> Conflicts { get; set; } = [];

    public List<string> Warnings { get; set; } = [];

    public bool CanMerge { get; set; } = true;
}
