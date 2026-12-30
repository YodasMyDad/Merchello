using System.ComponentModel.DataAnnotations;
using Merchello.Core.Accounting.Models;

namespace Merchello.Core.DraftOrders.Dtos;

public class CreateDraftOrderLineItemDto
{
    /// <summary>
    /// The id of the saved line that this is, or null for a new line. A line that is found by its id keeps what the draft
    /// order knows about it, such as a tax rate that staff typed.
    /// </summary>
    public Guid? Id { get; set; }

    public Guid? ProductId { get; set; }
    public Guid? WarehouseId { get; set; }
    public string? Sku { get; set; }

    [Required]
    public string Name { get; set; } = string.Empty;

    [Range(1, 100000)]
    public int Quantity { get; set; } = 1;

    [Range(0, 10000000)]
    public decimal UnitPrice { get; set; }

    /// <summary>
    /// The currency of <see cref="UnitPrice"/>, or null when that is in the currency of the draft order. A price in the
    /// currency of the store, such as one from the catalogue, is converted when the draft order is saved.
    /// </summary>
    public string? UnitPriceCurrencyCode { get; set; }

    /// <summary>
    /// Whether <see cref="UnitPrice"/> includes tax. Null leaves a saved line as it is, and gives a new line the setting of
    /// the store.
    /// </summary>
    public bool? PricesIncludeTax { get; set; }

    public decimal Cost { get; set; }
    public bool IsTaxable { get; set; } = true;
    public Guid? TaxGroupId { get; set; }

    /// <summary>
    /// The tax rate in percent, or null to leave it as it is, or to the store and its tax provider for a new line. The rate
    /// the draft order already has counts as unchanged. Any other rate is a typed one for a line without a tax group.
    /// </summary>
    public decimal? TaxRate { get; set; }

    /// <summary>
    /// Whether <see cref="TaxRate"/> was typed, so it wins over the tax group and the tax provider.
    /// </summary>
    public bool IsManualTaxRateOverride { get; set; }

    public LineItemType LineItemType { get; set; } = LineItemType.Product;
}
