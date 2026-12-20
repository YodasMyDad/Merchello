namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Complete portable GDPR Art. 15 / Art. 20 Data Subject Access Request (DSAR) export package.
/// </summary>
public class CustomerDsarExportDto
{
    public DsarExportMetadataDto ExportMetadata { get; set; } = new();

    public DsarCustomerProfileDto Profile { get; set; } = new();

    public List<CustomerAddressDto> Addresses { get; set; } = [];

    public List<DsarSegmentMembershipDto> Segments { get; set; } = [];

    public List<DsarInvoiceDto> InvoicesAndOrders { get; set; } = [];

    public List<DsarSavedPaymentMethodDto> SavedPaymentMethods { get; set; } = [];

    public DsarBasketsAndAbandonedCheckoutsDto BasketsAndAbandonedCheckouts { get; set; } = new();

    public List<DsarDownloadLinkDto> DigitalDownloads { get; set; } = [];

    public List<DsarReturnDto> Returns { get; set; } = [];

    public List<DsarSubscriptionDto> Subscriptions { get; set; } = [];

    public List<DsarGiftCardDto> GiftCards { get; set; } = [];

    public List<DsarDiscountUsageDto> DiscountUsages { get; set; } = [];

    public List<DsarBackInStockSubscriptionDto> BackInStockSubscriptions { get; set; } = [];

    public List<DsarOutboundCommunicationDto> OutboundCommunications { get; set; } = [];

    public List<DsarAuditTrailEntryDto> MarketingConsentHistory { get; set; } = [];

    public List<DsarAuditTrailEntryDto> AuditTrail { get; set; } = [];

    public CustomerMemberAccountSummaryDto? UmbracoMemberAccount { get; set; }

    public List<ExternalProcessorChecklistItemDto> ExternalSystemsNotice { get; set; } = [];

    public Dictionary<string, object> ContributedData { get; set; } = [];
}
