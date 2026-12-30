using Merchello.Core.Accounting.Models;

namespace Merchello.Core.DraftOrders.Dtos;

public class DraftOrderLineItemDto
{
    public Guid Id { get; set; }
    public Guid? ProductId { get; set; }
    public Guid? WarehouseId { get; set; }
    public string? Sku { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Quantity { get; set; } = 1;
    public decimal UnitPrice { get; set; }

    /// <summary>
    /// Whether <see cref="UnitPrice"/> includes tax, or null for a line saved before that was kept.
    /// </summary>
    public bool? PricesIncludeTax { get; set; }

    public decimal Cost { get; set; }
    public bool IsTaxable { get; set; } = true;
    public Guid? TaxGroupId { get; set; }
    public decimal TaxRate { get; set; }
    public LineItemType LineItemType { get; set; } = LineItemType.Product;
    public decimal LineTotal { get; set; }
}
