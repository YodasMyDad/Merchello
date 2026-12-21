using Merchello.Core.Returns.Models;

namespace Merchello.Core.Returns.Dtos;

/// <summary>
/// Customer-facing return eligibility DTO for the storefront Account Portal (omits internal warehouse, order, and payment ceiling fields).
/// </summary>
public class CustomerReturnEligibilityDto
{
    public Guid InvoiceId { get; set; }
    public string InvoiceNumber { get; set; } = string.Empty;
    public bool IsEligible { get; set; }
    public string? IneligibleReason { get; set; }
    public string CurrencyCode { get; set; } = "USD";
    public string CurrencySymbol { get; set; } = "$";
    public bool PricesIncludeTax { get; set; }
    public int ReturnWindowDays { get; set; }
    public List<ReturnType> AllowedReturnTypes { get; set; } = [];
    public List<CustomerReturnLineItemEligibilityDto> LineItems { get; set; } = [];
}
