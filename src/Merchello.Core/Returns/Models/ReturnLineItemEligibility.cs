namespace Merchello.Core.Returns.Models;

/// <summary>
/// Per-line-item return eligibility details for an invoice.
/// </summary>
public class ReturnLineItemEligibility
{
    public Guid LineItemId { get; set; }
    public Guid? OrderId { get; set; }
    public Guid? ProductId { get; set; }
    public Guid? WarehouseId { get; set; }
    public string? Sku { get; set; }
    public string Name { get; set; } = string.Empty;
    public int QuantityOrdered { get; set; }
    public int QuantityAlreadyReturned { get; set; }
    public int QuantityReturnable { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal EffectiveRefundableUnitAmount { get; set; }
    public decimal NetLineTotal { get; set; }
    public decimal AlreadyReturnedRefundAmount { get; set; }
    public bool IsOrderShipped { get; set; }
    public bool IsEligible { get; set; }
    public string? IneligibleReason { get; set; }
}
