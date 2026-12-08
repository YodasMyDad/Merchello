using Merchello.Core.Checkout.Dtos;

namespace Merchello.Core.Checkout.Models;

/// <summary>
/// Serializable snapshot of a product or custom line item captured for an abandoned checkout.
/// Stored in ExtendedData["LineItemsSnapshotJson"] so recovery emails and backoffice details
/// remain accurate even after the live basket is deleted.
/// </summary>
public class AbandonedCheckoutLineItemSnapshot
{
    public Guid Id { get; set; }
    public Guid? ProductId { get; set; }
    public string? Sku { get; set; }
    public string? Name { get; set; }
    public string ProductRootName { get; set; } = string.Empty;
    public List<SelectedOptionDto> SelectedOptions { get; set; } = [];
    public int Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal LineTotal { get; set; }
    public string FormattedUnitPrice { get; set; } = string.Empty;
    public string FormattedLineTotal { get; set; } = string.Empty;
    public string? ImageUrl { get; set; }
}
