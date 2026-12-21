using System.ComponentModel.DataAnnotations;
using Merchello.Core.Accounting.Dtos;

namespace Merchello.Core.Upsells.Dtos;

/// <summary>
/// API request to preview a post-purchase upsell addition.
/// </summary>
public class PreviewPostPurchaseDto
{
    public Guid ProductId { get; set; }
    [Range(1, Constants.Basket.MaxLineItemQuantity)]
    public int Quantity { get; set; } = 1;
    public List<OrderAddonDto>? Addons { get; set; }
}
