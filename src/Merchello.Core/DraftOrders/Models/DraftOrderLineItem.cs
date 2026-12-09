using Merchello.Core.Accounting.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.DraftOrders.Models;

public class DraftOrderLineItem
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;
    public Guid DraftOrderId { get; set; }
    public virtual DraftOrder? DraftOrder { get; set; }

    public Guid? ProductId { get; set; }
    public Guid? WarehouseId { get; set; }
    public string? Sku { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Quantity { get; set; } = 1;
    public decimal UnitPrice { get; set; }
    public decimal Cost { get; set; }
    public bool IsTaxable { get; set; } = true;
    public Guid? TaxGroupId { get; set; }
    public decimal TaxRate { get; set; }
    public LineItemType LineItemType { get; set; } = LineItemType.Product;
    public int SortOrder { get; set; }
    public Dictionary<string, object> ExtendedData { get; set; } = [];
}
