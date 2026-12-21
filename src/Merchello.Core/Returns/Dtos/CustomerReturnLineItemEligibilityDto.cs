namespace Merchello.Core.Returns.Dtos;

/// <summary>
/// Customer-facing per-line-item return eligibility DTO for the storefront Account Portal.
/// </summary>
public class CustomerReturnLineItemEligibilityDto
{
    public Guid LineItemId { get; set; }
    public string? Sku { get; set; }
    public string Name { get; set; } = string.Empty;
    public int QuantityOrdered { get; set; }
    public int QuantityAlreadyReturned { get; set; }
    public int QuantityReturnable { get; set; }
    public decimal EffectiveRefundableUnitAmount { get; set; }
    public string FormattedEffectiveRefundableUnitAmount { get; set; } = string.Empty;
    public decimal NetLineTotal { get; set; }
    public decimal AlreadyReturnedRefundAmount { get; set; }
    public bool IsEligible { get; set; }
    public string? IneligibleReason { get; set; }
}
