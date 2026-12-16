namespace Merchello.Core.Returns.Dtos;

public class ReturnEligibilityDto
{
    public Guid InvoiceId { get; set; }
    public string InvoiceNumber { get; set; } = string.Empty;
    public bool IsEligible { get; set; }
    public string? IneligibleReason { get; set; }
    public string CurrencyCode { get; set; } = "USD";
    public string CurrencySymbol { get; set; } = "$";
    public bool PricesIncludeTax { get; set; }
    public decimal RemainingRefundablePaymentAmount { get; set; }
    public string FormattedRemainingRefundablePaymentAmount { get; set; } = string.Empty;
    public List<ReturnLineItemEligibilityDto> LineItems { get; set; } = [];
}
