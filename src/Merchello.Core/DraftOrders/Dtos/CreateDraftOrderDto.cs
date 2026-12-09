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
    public decimal DiscountAmount { get; set; }
    public string? DiscountDescription { get; set; }
    public bool ReserveInventory { get; set; }
    public int? ReserveInventoryMinutes { get; set; }
    public string? PurchaseOrder { get; set; }
    public string? Notes { get; set; }
    public List<CreateDraftOrderLineItemDto> LineItems { get; set; } = [];
}
