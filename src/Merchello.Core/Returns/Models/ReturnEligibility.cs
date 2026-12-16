namespace Merchello.Core.Returns.Models;

/// <summary>
/// Return eligibility evaluation for an invoice and its returnable line items.
/// </summary>
public class ReturnEligibility
{
    public Guid InvoiceId { get; set; }
    public string InvoiceNumber { get; set; } = string.Empty;
    public bool IsEligible { get; set; }
    public string? IneligibleReason { get; set; }
    public string CurrencyCode { get; set; } = "USD";
    public string CurrencySymbol { get; set; } = "$";
    public bool PricesIncludeTax { get; set; }
    public decimal RemainingRefundablePaymentAmount { get; set; }
    public List<ReturnLineItemEligibility> LineItems { get; set; } = [];
}
