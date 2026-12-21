using Merchello.Core.Returns.Models;

namespace Merchello.Core.Returns.Dtos;

public class ReturnLineItemDto
{
    public Guid Id { get; set; }
    public Guid OriginalLineItemId { get; set; }
    public Guid? ProductId { get; set; }
    public Guid? WarehouseId { get; set; }
    public string? WarehouseName { get; set; }
    public string? Sku { get; set; }
    public string? Name { get; set; }
    public int QuantityRequested { get; set; }
    public int QuantityReceived { get; set; }
    public int QuantityRestocked { get; set; }
    public decimal UnitPrice { get; set; }
    public string FormattedUnitPrice { get; set; } = string.Empty;
    public decimal RefundAmount { get; set; }
    public string FormattedRefundAmount { get; set; } = string.Empty;
    public Guid ReturnReasonId { get; set; }
    public string? ReturnReasonName { get; set; }
    public string? CustomerComments { get; set; }
    public ReturnLineItemCondition Condition { get; set; }
    public string ConditionLabel { get; set; } = string.Empty;
    public bool ShouldRestock { get; set; }
    public bool IsOrderShipped { get; set; }
    public bool CanRestock { get; set; }
}
