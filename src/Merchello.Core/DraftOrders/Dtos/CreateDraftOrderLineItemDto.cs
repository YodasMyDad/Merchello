using System.ComponentModel.DataAnnotations;
using Merchello.Core.Accounting.Models;

namespace Merchello.Core.DraftOrders.Dtos;

public class CreateDraftOrderLineItemDto
{
    public Guid? ProductId { get; set; }
    public Guid? WarehouseId { get; set; }
    public string? Sku { get; set; }

    [Required]
    public string Name { get; set; } = string.Empty;

    [Range(1, 100000)]
    public int Quantity { get; set; } = 1;

    [Range(0, 10000000)]
    public decimal UnitPrice { get; set; }

    public decimal Cost { get; set; }
    public bool IsTaxable { get; set; } = true;
    public Guid? TaxGroupId { get; set; }
    public decimal? TaxRate { get; set; }
    public bool IsManualTaxRateOverride { get; set; }
    public LineItemType LineItemType { get; set; } = LineItemType.Product;
}
