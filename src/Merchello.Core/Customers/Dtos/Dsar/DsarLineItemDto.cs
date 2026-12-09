namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Line item record inside a DSAR exported order.
/// </summary>
public class DsarLineItemDto
{
    public Guid Id { get; set; }

    public string? Sku { get; set; }

    public string? Name { get; set; }

    public string LineItemType { get; set; } = string.Empty;

    public int Quantity { get; set; }

    public decimal UnitAmount { get; set; }

    public decimal TaxRate { get; set; }

    public Dictionary<string, string>? CustomProperties { get; set; }
}
