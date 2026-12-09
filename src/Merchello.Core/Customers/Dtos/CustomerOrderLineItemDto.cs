namespace Merchello.Core.Customers.Dtos;

public class CustomerOrderLineItemDto
{
    public Guid Id { get; set; }
    public Guid? ProductId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Sku { get; set; }
    public int Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal Total { get; set; }
    public string FormattedUnitPrice { get; set; } = string.Empty;
    public string FormattedTotal { get; set; } = string.Empty;
    public string? ImageUrl { get; set; }
}
