namespace Merchello.Core.Returns.Dtos;

public class CustomerReturnLineItemDto
{
    public Guid Id { get; set; }
    public Guid OriginalLineItemId { get; set; }
    public string? Sku { get; set; }
    public string? Name { get; set; }
    public int QuantityRequested { get; set; }
    public int QuantityReceived { get; set; }
    public decimal UnitPrice { get; set; }
    public string FormattedUnitPrice { get; set; } = string.Empty;
    public decimal RefundAmount { get; set; }
    public string FormattedRefundAmount { get; set; } = string.Empty;
    public string? ReturnReasonName { get; set; }
    public string? CustomerComments { get; set; }
}
