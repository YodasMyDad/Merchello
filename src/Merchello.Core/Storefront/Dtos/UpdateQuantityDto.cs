using System.ComponentModel.DataAnnotations;

namespace Merchello.Core.Storefront.Dtos;

/// <summary>
/// Request to update line item quantity
/// </summary>
public class UpdateQuantityDto
{
    public Guid LineItemId { get; set; }

    [Range(0, Constants.Basket.MaxLineItemQuantity)]
    public int Quantity { get; set; }
}
