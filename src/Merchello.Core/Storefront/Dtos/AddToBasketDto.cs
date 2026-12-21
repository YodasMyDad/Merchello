using System.ComponentModel.DataAnnotations;

namespace Merchello.Core.Storefront.Dtos;

/// <summary>
/// Request to add item to basket
/// </summary>
public class AddToBasketDto
{
    /// <summary>
    /// The product variant ID to add to the basket
    /// </summary>
    public Guid ProductId { get; set; }

    /// <summary>
    /// Quantity to add (defaults to 1)
    /// </summary>
    [Range(1, Constants.Basket.MaxLineItemQuantity)]
    public int Quantity { get; set; } = 1;

    /// <summary>
    /// Selected add-on options (non-variant options with price adjustments)
    /// </summary>
    public List<Merchello.Core.Shared.Dtos.AddonSelectionDto> Addons { get; set; } = [];

    /// <summary>
    /// Optional customer-supplied custom personalization properties (engraving, custom dates, upload tokens) (P5.3).
    /// </summary>
    public Dictionary<string, string>? CustomProperties { get; set; }

    /// <summary>
    /// Optional Subscribe &amp; Save selling plan ID selected by the shopper. Omit for a one-time purchase.
    /// </summary>
    public Guid? SellingPlanId { get; set; }
}
