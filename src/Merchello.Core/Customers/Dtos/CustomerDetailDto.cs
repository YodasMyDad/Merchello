using Merchello.Core.Accounting.Dtos;

namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Full unified customer profile DTO for the routable Backoffice Customer Detail workspace.
/// </summary>
public class CustomerDetailDto : CustomerListItemDto
{
    public DateTime DateUpdated { get; set; }
    public string? AnonymizedBy { get; set; }
    public DateTime? FirstOrderDate { get; set; }
    public int CancelledOrderCount { get; set; }
    public decimal TotalStoreCreditBalance { get; set; }
    public decimal TotalGiftCardBalance { get; set; }
    public CustomerMemberAccountSummaryDto? LinkedMember { get; set; }
    public OutstandingBalanceDto? OutstandingBalance { get; set; }
    public List<CustomerSegmentBadgeDto> Segments { get; set; } = [];
    public List<CustomerAddressDto> Addresses { get; set; } = [];
    public List<CustomerMarketingConsentEventDto> MarketingConsentHistory { get; set; } = [];
    public List<CustomerSavedPaymentMethodDto> SavedPaymentMethods { get; set; } = [];
    public List<CustomerGiftCardItemDto> GiftCards { get; set; } = [];
    public List<CustomerSubscriptionSummaryDto> Subscriptions { get; set; } = [];
    public List<CustomerAbandonedCheckoutSummaryDto> AbandonedCheckouts { get; set; } = [];
    public List<CustomerEmailDeliveryDto> EmailDeliveries { get; set; } = [];
}
