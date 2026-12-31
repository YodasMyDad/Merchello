using Merchello.Core.Locality.Dtos;

namespace Merchello.Core.DraftOrders.Dtos;

public class CreateDraftOrderDto
{
    public Guid? CustomerId { get; set; }
    public string? CustomerEmail { get; set; }
    public AddressDto? BillingAddress { get; set; }
    public AddressDto? ShippingAddress { get; set; }
    public bool ShippingSameAsBilling { get; set; } = true;
    public string? CurrencyCode { get; set; }
    public bool TaxExempt { get; set; }
    public Guid? SelectedShippingOptionId { get; set; }
    public string? ShippingName { get; set; }
    public decimal ShippingAmount { get; set; }

    /// <summary>
    /// Whether <see cref="ShippingAmount"/> includes tax. Null leaves a saved delivery charge as it is, and gives a new one,
    /// or one for another delivery option, the setting of the store.
    /// </summary>
    public bool? ShippingPricesIncludeTax { get; set; }

    public decimal DiscountAmount { get; set; }
    public string? DiscountDescription { get; set; }
    public bool ReserveInventory { get; set; }

    /// <summary>
    /// How long the stock is held from now on. Null keeps the end of a hold the draft order already has, and is one day for a
    /// new one.
    /// </summary>
    public int? ReserveInventoryMinutes { get; set; }

    public string? PurchaseOrder { get; set; }
    public string? Notes { get; set; }
    public List<CreateDraftOrderLineItemDto> LineItems { get; set; } = [];
}
