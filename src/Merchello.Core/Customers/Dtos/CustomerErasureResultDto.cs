namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Compliance summary returned after executing GDPR customer erasure / anonymization.
/// Contains zero original customer PII.
/// </summary>
public class CustomerErasureResultDto
{
    public Guid CustomerId { get; set; }

    public string AnonymizedEmail { get; set; } = string.Empty;

    public DateTime AnonymizedAtUtc { get; set; }

    public string? AnonymizedBy { get; set; }

    public int InvoicesPreservedAndScrubbed { get; set; }

    public int OrdersScrubbed { get; set; }

    public int ShipmentsScrubbed { get; set; }

    public int PaymentsScrubbed { get; set; }

    public int AddressesDeleted { get; set; }

    public int SegmentMembershipsDeleted { get; set; }

    public int SavedPaymentMethodsRevoked { get; set; }

    public int SavedPaymentMethodRevocationFailures { get; set; }

    public int BasketsDeleted { get; set; }

    public int AbandonedCheckoutsScrubbed { get; set; }

    public int DownloadLinksDeleted { get; set; }

    public int OutboundDeliveriesScrubbed { get; set; }

    public int AttachmentFoldersDeleted { get; set; }

    public int ReturnsScrubbed { get; set; }

    public int SubscriptionsScrubbed { get; set; }

    public int GiftCardsScrubbed { get; set; }

    public int EligibilityRulesUpdated { get; set; }

    public bool LinkedMemberDeleted { get; set; }

    public List<ExternalProcessorChecklistItemDto> ExternalProcessorChecklist { get; set; } = [];

    public List<string> Warnings { get; set; } = [];
}
