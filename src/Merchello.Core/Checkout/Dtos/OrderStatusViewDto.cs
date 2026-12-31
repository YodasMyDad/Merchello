using Merchello.Core.Locality.Dtos;

namespace Merchello.Core.Checkout.Dtos;

/// <summary>
/// Customer-safe live order status and tracking snapshot for the persistent signed order status URL
/// and Guest Order Lookup page. Never includes internal staff notes or server-only protected metadata.
/// </summary>
public class OrderStatusViewDto
{
    public Guid InvoiceId { get; set; }
    public string InvoiceNumber { get; set; } = string.Empty;
    public DateTime OrderDate { get; set; }
    public string CustomerEmail { get; set; } = string.Empty;
    public string PaymentStatus { get; set; } = string.Empty;
    public string PaymentStatusCssClass { get; set; } = string.Empty;
    public string FulfillmentStatus { get; set; } = string.Empty;
    public string FulfillmentStatusCssClass { get; set; } = string.Empty;
    public bool IsCancelled { get; set; }
    public string? CancellationReason { get; set; }
    public bool IsRefunded { get; set; }
    public bool IsLocalPickup { get; set; }
    public bool HasLocalPickup { get; set; }
    public bool HasDigitalProducts { get; set; }
    public string? PaymentMethod { get; set; }
    public AddressDto BillingAddress { get; set; } = new();
    public AddressDto ShippingAddress { get; set; } = new();
    public List<CheckoutLineItemDto> LineItems { get; set; } = [];
    public List<ShipmentSummaryDto> DeliveryMethods { get; set; } = [];
    public List<OrderStatusShipmentDto> Shipments { get; set; } = [];
    public decimal SubTotal { get; set; }
    public string FormattedSubTotal { get; set; } = string.Empty;
    public decimal Discount { get; set; }
    public string FormattedDiscount { get; set; } = string.Empty;
    public decimal Shipping { get; set; }
    public string FormattedShipping { get; set; } = string.Empty;
    public decimal Tax { get; set; }
    public string FormattedTax { get; set; } = string.Empty;
    public decimal PaymentFee { get; set; }
    public string FormattedPaymentFee { get; set; } = string.Empty;
    /// <summary>
    /// What was added to the total after tax, such as an amount rounded up for charity. Below zero when it was taken off.
    /// </summary>
    public decimal AdjustmentsAfterTax { get; set; }
    public string FormattedAdjustmentsAfterTax { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public string FormattedTotal { get; set; } = string.Empty;
    public string CurrencyCode { get; set; } = string.Empty;
    public string CurrencySymbol { get; set; } = string.Empty;
    public bool PricesIncludeTax { get; set; }
    public string? CustomerNote { get; set; }
    public string? DeliveryInstructions { get; set; }
    public bool IsGift { get; set; }
    public string? GiftMessage { get; set; }
    public string? OrderStatusUrl { get; set; }

    /// <summary>
    /// The successful payments of this order, oldest first.
    /// </summary>
    public List<ShownPaymentDto> Payments { get; set; } = [];

    /// <summary>
    /// What the customer got back of <see cref="Payments"/>.
    /// </summary>
    public decimal RefundedAmount { get; set; }

    public string FormattedRefundedAmount { get; set; } = string.Empty;

    /// <summary>
    /// What the customer still has to pay after <see cref="Payments"/>. Zero when nothing is asked for any more.
    /// </summary>
    public decimal AmountDue { get; set; }

    public string FormattedAmountDue { get; set; } = string.Empty;

    /// <summary>
    /// The customer's purchase order number, when the order was placed with one.
    /// </summary>
    public string? PurchaseOrder { get; set; }
}
