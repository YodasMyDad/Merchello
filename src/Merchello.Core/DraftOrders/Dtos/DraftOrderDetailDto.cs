using Merchello.Core.Locality.Dtos;

namespace Merchello.Core.DraftOrders.Dtos;

public class DraftOrderDetailDto : DraftOrderListItemDto
{
    public AddressDto? BillingAddress { get; set; }
    public AddressDto? ShippingAddress { get; set; }
    public bool ShippingSameAsBilling { get; set; } = true;
    public bool TaxExempt { get; set; }
    public Guid? SelectedShippingOptionId { get; set; }
    public string? ShippingName { get; set; }
    public decimal ShippingAmount { get; set; }
    public decimal DiscountAmount { get; set; }
    public string? DiscountDescription { get; set; }
    public decimal SubTotal { get; set; }
    public decimal Tax { get; set; }

    /// <summary>Set when the tax provider gave no answer, so the tax is only an estimate. For staff, not for the customer.</summary>
    public DraftTaxEstimateDto? TaxEstimate { get; set; }
    public DateTime? ReserveInventoryUntilUtc { get; set; }

    /// <summary>The currency of the catalogue prices and the reports of the store.</summary>
    public string StoreCurrencyCode { get; set; } = string.Empty;

    public string StoreCurrencySymbol { get; set; } = string.Empty;
    public string? PaymentLinkToken { get; set; }
    public string? PaymentLinkUrl { get; set; }
    public string? PaymentLinkLandingUrl { get; set; }
    public string? PurchaseOrder { get; set; }
    public string? Notes { get; set; }
    public string? CreatedBy { get; set; }
    public List<DraftOrderLineItemDto> LineItems { get; set; } = [];

    /// <summary>What staff must know about the draft order they have just saved. Empty when it is only read.</summary>
    public List<string> Warnings { get; set; } = [];
}
