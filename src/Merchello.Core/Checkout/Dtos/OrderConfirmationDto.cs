namespace Merchello.Core.Checkout.Dtos;

using Merchello.Core.DigitalProducts.Dtos;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Upsells.Dtos;

/// <summary>
/// DTO containing all data needed for the order confirmation page.
/// </summary>
public class OrderConfirmationDto
{
    /// <summary>
    /// The invoice ID.
    /// </summary>
    public Guid InvoiceId { get; set; }

    /// <summary>
    /// Human-readable invoice number (e.g., "INV-0001").
    /// </summary>
    public string InvoiceNumber { get; set; } = "";

    /// <summary>
    /// Date the order was placed.
    /// </summary>
    public DateTime OrderDate { get; set; }

    /// <summary>
    /// Customer's email address.
    /// </summary>
    public string CustomerEmail { get; set; } = "";

    /// <summary>
    /// Billing address.
    /// </summary>
    public AddressDto BillingAddress { get; set; } = new();

    /// <summary>
    /// Shipping address.
    /// </summary>
    public AddressDto ShippingAddress { get; set; } = new();

    /// <summary>
    /// All line items from the order (products only).
    /// </summary>
    public List<CheckoutLineItemDto> LineItems { get; set; } = [];

    /// <summary>
    /// Subtotal before discounts.
    /// </summary>
    public decimal SubTotal { get; set; }

    /// <summary>
    /// Formatted subtotal.
    /// </summary>
    public string FormattedSubTotal { get; set; } = "";

    /// <summary>
    /// Total discount amount.
    /// </summary>
    public decimal Discount { get; set; }

    /// <summary>
    /// Formatted discount.
    /// </summary>
    public string FormattedDiscount { get; set; } = "";

    /// <summary>
    /// Total shipping cost.
    /// </summary>
    public decimal Shipping { get; set; }

    /// <summary>
    /// Formatted shipping cost.
    /// </summary>
    public string FormattedShipping { get; set; } = "";

    /// <summary>
    /// Whether tax was estimated during checkout preview.
    /// </summary>
    public bool IsTaxEstimated { get; set; }

    /// <summary>
    /// Reason tax was estimated, when applicable.
    /// </summary>
    public string? TaxEstimationReason { get; set; }

    /// <summary>
    /// Total tax amount.
    /// </summary>
    public decimal Tax { get; set; }

    /// <summary>
    /// Formatted tax.
    /// </summary>
    public string FormattedTax { get; set; } = "";

    /// <summary>
    /// Payment method fee / surcharge included in Total (0 when none applies).
    /// </summary>
    public decimal PaymentFee { get; set; }

    /// <summary>
    /// Tax rate (percentage) of the payment method fee, or null when it has no tax.
    /// </summary>
    public decimal? PaymentFeeTaxRate { get; set; }

    /// <summary>
    /// Formatted payment method fee.
    /// </summary>
    public string FormattedPaymentFee { get; set; } = "";

    /// <summary>
    /// What was added to the total after tax, such as an amount rounded up for charity. Below zero when it was taken off.
    /// </summary>
    public decimal AdjustmentsAfterTax { get; set; }

    /// <summary>
    /// Formatted adjustments after tax.
    /// </summary>
    public string FormattedAdjustmentsAfterTax { get; set; } = "";

    /// <summary>
    /// Order total.
    /// </summary>
    public decimal Total { get; set; }

    /// <summary>
    /// Formatted order total.
    /// </summary>
    public string FormattedTotal { get; set; } = "";

    /// <summary>
    /// Currency symbol (e.g., "$", "£").
    /// </summary>
    public string CurrencySymbol { get; set; } = "";

    // Display currency fields (customer's selected currency)

    /// <summary>
    /// Display currency code (e.g., "GBP", "EUR").
    /// </summary>
    public string DisplayCurrencyCode { get; set; } = "";

    /// <summary>
    /// Display currency symbol (e.g., "£", "€").
    /// </summary>
    public string DisplayCurrencySymbol { get; set; } = "";

    /// <summary>
    /// Exchange rate from store currency to display currency.
    /// </summary>
    public decimal ExchangeRate { get; set; } = 1m;

    /// <summary>
    /// Subtotal in display currency.
    /// </summary>
    public decimal DisplaySubTotal { get; set; }

    /// <summary>
    /// Formatted subtotal in display currency.
    /// </summary>
    public string FormattedDisplaySubTotal { get; set; } = "";

    /// <summary>
    /// Discount in display currency.
    /// </summary>
    public decimal DisplayDiscount { get; set; }

    /// <summary>
    /// Formatted discount in display currency.
    /// </summary>
    public string FormattedDisplayDiscount { get; set; } = "";

    /// <summary>
    /// Shipping cost in display currency.
    /// </summary>
    public decimal DisplayShipping { get; set; }

    /// <summary>
    /// Formatted shipping cost in display currency.
    /// </summary>
    public string FormattedDisplayShipping { get; set; } = "";

    /// <summary>
    /// Tax in display currency.
    /// </summary>
    public decimal DisplayTax { get; set; }

    /// <summary>
    /// Formatted tax in display currency.
    /// </summary>
    public string FormattedDisplayTax { get; set; } = "";

    /// <summary>
    /// Payment fee in display currency.
    /// </summary>
    public decimal DisplayPaymentFee { get; set; }

    /// <summary>
    /// Formatted payment fee in display currency.
    /// </summary>
    public string FormattedDisplayPaymentFee { get; set; } = "";

    /// <summary>
    /// Adjustments after tax in display currency.
    /// </summary>
    public decimal DisplayAdjustmentsAfterTax { get; set; }

    /// <summary>
    /// Formatted adjustments after tax in display currency.
    /// </summary>
    public string FormattedDisplayAdjustmentsAfterTax { get; set; } = "";

    /// <summary>
    /// Whether this invoice was tax-exempt (B2B tax exemption).
    /// </summary>
    public bool IsTaxExempt { get; set; }

    /// <summary>
    /// Total in display currency.
    /// </summary>
    public decimal DisplayTotal { get; set; }

    /// <summary>
    /// Formatted total in display currency.
    /// </summary>
    public string FormattedDisplayTotal { get; set; } = "";

    // Tax-inclusive display (when DisplayPricesIncTax setting is enabled)

    /// <summary>
    /// Whether prices are displayed including tax.
    /// </summary>
    public bool DisplayPricesIncTax { get; set; }

    /// <summary>
    /// Whether catalog prices on this invoice already included tax (gross pricing).
    /// </summary>
    public bool PricesIncludeTax { get; set; }

    /// <summary>
    /// Whether shipping prices on this invoice already included tax.
    /// </summary>
    public bool ShippingPricesIncludeTax { get; set; }

    /// <summary>
    /// Shipping including its tax, when this is known from the amounts of the invoice. Null when shipping has no tax or
    /// was priced without tax; <see cref="EffectiveShippingTaxRate"/> then gives the rate, if any.
    /// </summary>
    public decimal? ShippingIncludingTax { get; set; }

    /// <summary>
    /// Subtotal including tax in display currency (for tax-inclusive display).
    /// </summary>
    public decimal TaxInclusiveDisplaySubTotal { get; set; }

    /// <summary>
    /// Formatted subtotal including tax in display currency.
    /// </summary>
    public string FormattedTaxInclusiveDisplaySubTotal { get; set; } = "";

    /// <summary>
    /// Discount including tax in display currency (for tax-inclusive display).
    /// </summary>
    public decimal TaxInclusiveDisplayDiscount { get; set; }

    /// <summary>
    /// Formatted discount including tax in display currency.
    /// </summary>
    public string FormattedTaxInclusiveDisplayDiscount { get; set; } = "";

    /// <summary>
    /// Tax included message (e.g., "Including £10.17 in taxes").
    /// </summary>
    public string? TaxIncludedMessage { get; set; }

    /// <summary>
    /// The effective shipping tax rate calculated for this invoice (for proportional/weighted mode).
    /// Used to display tax-inclusive shipping when no specific rate is configured.
    /// Null if shipping is not taxable or a specific rate was used from the tax provider.
    /// </summary>
    public decimal? EffectiveShippingTaxRate { get; set; }

    /// <summary>
    /// Shipping method information per order/shipment group.
    /// </summary>
    public List<ShipmentSummaryDto> Shipments { get; set; } = [];

    /// <summary>
    /// Payment method used (e.g., "Visa ending in 4242").
    /// </summary>
    public string? PaymentMethod { get; set; }

    /// <summary>
    /// Whether the order contains digital products.
    /// </summary>
    public bool HasDigitalProducts { get; set; }

    /// <summary>
    /// Instant download links for digital products on paid, active orders.
    /// </summary>
    public List<DownloadLinkDto> DownloadLinks { get; set; } = [];

    /// <summary>
    /// Whether the order has been cancelled.
    /// </summary>
    public bool IsCancelled { get; set; }

    /// <summary>
    /// Reason for cancellation if cancelled.
    /// </summary>
    public string? CancellationReason { get; set; }

    /// <summary>
    /// Whether the order has been fully refunded.
    /// </summary>
    public bool IsRefunded { get; set; }

    /// <summary>
    /// Discount codes applied to this order (used for analytics purchase events).
    /// </summary>
    public List<string> AppliedDiscountCodes { get; set; } = [];

    /// <summary>
    /// Decimal places for the order's locked display currency.
    /// </summary>
    public int CurrencyDecimalPlaces { get; set; } = 2;

    /// <summary>
    /// Confirmation-location upsell suggestions for the completed order.
    /// </summary>
    public List<UpsellSuggestionDto> ConfirmationUpsells { get; set; } = [];

    /// <summary>
    /// Recurring subscriptions provisioned from this order (including any pending provider approval URLs such as PayPal).
    /// </summary>
    public List<SubscriptionListItemDto> Subscriptions { get; set; } = [];

    /// <summary>
    /// Whether the customer's marketing opt-in is currently pending email double-opt-in confirmation.
    /// </summary>
    public bool MarketingConfirmationPending { get; set; }

    /// <summary>
    /// Optional customer-provided order note captured during checkout.
    /// </summary>
    public string? CustomerNote { get; set; }

    /// <summary>
    /// Optional delivery instructions captured during checkout.
    /// </summary>
    public string? DeliveryInstructions { get; set; }

    /// <summary>
    /// Whether the customer marked this order as a gift.
    /// </summary>
    public bool IsGift { get; set; }

    /// <summary>
    /// Optional gift message captured during checkout.
    /// </summary>
    public string? GiftMessage { get; set; }

    /// <summary>
    /// Persistent HMAC-signed order status &amp; tracking URL that remains valid after the 24-hour confirmation cookie expires.
    /// </summary>
    public string? OrderStatusUrl { get; set; }

    /// <summary>
    /// True when any order on this invoice is Click &amp; Collect local pickup.
    /// </summary>
    public bool IsLocalPickup { get; set; }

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

