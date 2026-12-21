namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Line-item detail within a DSAR Return / RMA record.
/// </summary>
public class DsarReturnLineItemDto
{
    public Guid Id { get; set; }
    public string? Sku { get; set; }
    public string? Name { get; set; }
    public int QuantityRequested { get; set; }
    public int QuantityReceived { get; set; }
    public string? ReturnReasonName { get; set; }
    public string? CustomerComments { get; set; }
}
