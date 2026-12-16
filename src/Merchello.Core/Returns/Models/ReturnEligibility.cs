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
    public decimal RemainingUnsettledInvoiceAmount { get; set; }
    public bool SelfServiceEnabled { get; set; } = true;
    public int ReturnWindowDays { get; set; }
    public List<ReturnType> AllowedReturnTypes { get; set; } = [ReturnType.Refund, ReturnType.StoreCredit, ReturnType.Exchange];
    public List<ReturnLineItemEligibility> LineItems { get; set; } = [];
}
