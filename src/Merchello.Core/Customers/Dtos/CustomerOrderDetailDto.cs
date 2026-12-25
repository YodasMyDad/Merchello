using Merchello.Core.Locality.Dtos;

namespace Merchello.Core.Customers.Dtos;

public class CustomerOrderDetailDto
{
    public Guid Id { get; set; }
    public string InvoiceNumber { get; set; } = string.Empty;
    public DateTime DateCreated { get; set; }
    public AddressDto? BillingAddress { get; set; }
    public AddressDto? ShippingAddress { get; set; }
    public List<CustomerOrderLineItemDto> LineItems { get; set; } = [];
    public decimal SubTotal { get; set; }
    public decimal Discount { get; set; }
    public decimal Shipping { get; set; }
    public decimal PaymentFee { get; set; }
    public decimal Tax { get; set; }
    /// <summary>
    /// True when the tax is already part of the prices, so it does not come on top of the subtotal.
    /// </summary>
    public bool PricesIncludeTax { get; set; }
    /// <summary>
    /// What was added to the total after tax, such as an amount rounded up for charity. Below zero when it was taken off.
    /// </summary>
    public decimal AdjustmentsAfterTax { get; set; }
    public decimal Total { get; set; }
    public string CurrencyCode { get; set; } = string.Empty;
    public string CurrencySymbol { get; set; } = string.Empty;
    public string FormattedSubTotal { get; set; } = string.Empty;
    public string FormattedDiscount { get; set; } = string.Empty;
    public string FormattedShipping { get; set; } = string.Empty;
    public string FormattedPaymentFee { get; set; } = string.Empty;
    public string FormattedTax { get; set; } = string.Empty;
    public string FormattedAdjustmentsAfterTax { get; set; } = string.Empty;
    public string FormattedTotal { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string FulfillmentStatus { get; set; } = string.Empty;
    public bool IsCancelled { get; set; }
    public bool SelfServiceReturnsEnabled { get; set; }
    public bool CanRequestReturn { get; set; }
    public List<CustomerShipmentDto> Shipments { get; set; } = [];
}
