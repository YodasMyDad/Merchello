using Merchello.Core.Locality.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Shipping.Dtos;

namespace Merchello.Core.Accounting.Dtos;

/// <summary>
/// Full order detail for the order detail view
/// </summary>
public class OrderDetailDto
{
    public Guid Id { get; set; }
    public Guid CustomerId { get; set; }
    public string InvoiceNumber { get; set; } = string.Empty;
    public DateTime DateCreated { get; set; }
    public string Channel { get; set; } = string.Empty;
    public string? PurchaseOrder { get; set; }

    /// <summary>
    /// Source tracking information for analytics and auditing.
    /// </summary>
    public InvoiceSourceDto? Source { get; set; }

    public string CurrencyCode { get; set; } = string.Empty;
    public string CurrencySymbol { get; set; } = string.Empty;
    public string StoreCurrencyCode { get; set; } = string.Empty;
    public string StoreCurrencySymbol { get; set; } = string.Empty;

    public decimal? PricingExchangeRate { get; set; }
    public string? PricingExchangeRateSource { get; set; }
    public DateTime? PricingExchangeRateTimestampUtc { get; set; }

    // Financial
    public decimal SubTotal { get; set; }
    /// <summary>
    /// Total discount amount (always positive)
    /// </summary>
    public decimal DiscountTotal { get; set; }
    /// <summary>
    /// Individual discount line items for display
    /// </summary>
    public List<DiscountLineItemDto> Discounts { get; set; } = [];
    public decimal ShippingCost { get; set; }
    public decimal? PaymentFee { get; set; }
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

    public decimal? SubTotalInStoreCurrency { get; set; }
    public decimal? DiscountTotalInStoreCurrency { get; set; }
    public decimal? ShippingCostInStoreCurrency { get; set; }
    public decimal? PaymentFeeInStoreCurrency { get; set; }
    public decimal? TaxInStoreCurrency { get; set; }
    public decimal? AdjustmentsAfterTaxInStoreCurrency { get; set; }
    public decimal? TotalInStoreCurrency { get; set; }

    public decimal AmountPaid { get; set; }
    public decimal TotalRefunded { get; set; }
    public decimal TotalChargedBack { get; set; }
    public decimal? TotalChargedBackInStoreCurrency { get; set; }
    public bool HasActiveDispute { get; set; }
    public decimal BalanceDue { get; set; }
    public decimal? AmountPaidInStoreCurrency { get; set; }
    public decimal? BalanceDueInStoreCurrency { get; set; }

    /// <summary>
    /// Amount overpaid beyond the invoice total (always >= 0).
    /// When > 0, indicates funds that should be refunded to the customer.
    /// </summary>
    public decimal CreditDue { get; set; }

    /// <summary>
    /// Amount overpaid in store currency.
    /// </summary>
    public decimal? CreditDueInStoreCurrency { get; set; }

    /// <summary>
    /// Balance status classification: "Balanced", "Underpaid", "Overpaid". "Balanced" also when a paid
    /// invoice was refunded: that money is not asked for again and is not in <see cref="BalanceDue"/>.
    /// Calculated by backend to avoid frontend logic duplication from comparing balanceDue values.
    /// </summary>
    public string BalanceStatus { get; set; } = "Balanced";

    /// <summary>
    /// CSS class for balance status styling (e.g., "balanced", "underpaid", "overpaid").
    /// Calculated by backend to avoid frontend logic duplication.
    /// </summary>
    public string BalanceStatusCssClass { get; set; } = "balanced";

    /// <summary>
    /// Display label for balance due row (e.g., "Balance Due", "Credit Due").
    /// Calculated by backend to avoid frontend logic duplication.
    /// </summary>
    public string BalanceStatusLabel { get; set; } = string.Empty;

    public InvoicePaymentStatus PaymentStatus { get; set; }
    public string PaymentStatusDisplay { get; set; } = string.Empty;
    public string PaymentStatusCssClass { get; set; } = "unpaid";

    /// <summary>
    /// Whether staff can record a payment for the order now, and it still owes money.
    /// </summary>
    public bool CanRecordPayment { get; set; }

    public string FulfillmentStatus { get; set; } = string.Empty;

    /// <summary>
    /// CSS class for fulfillment status styling (e.g., "unfulfilled", "partial", "fulfilled").
    /// Calculated by backend to avoid frontend logic duplication.
    /// </summary>
    public string FulfillmentStatusCssClass { get; set; } = "unfulfilled";

    /// <summary>
    /// Maximum fraud/risk score across all payments (0-100 scale).
    /// </summary>
    public decimal? MaxRiskScore { get; set; }

    /// <summary>
    /// Source of the maximum risk score.
    /// </summary>
    public string? MaxRiskScoreSource { get; set; }

    /// <summary>
    /// Risk level classification ("high", "medium", "low", "minimal") calculated by backend.
    /// </summary>
    public string? RiskLevel { get; set; }

    /// <summary>
    /// The gateway's references of successful payments that were taken while the gateway was in test mode, so staff can
    /// check for real money before they ship.
    /// </summary>
    public List<string> TestModePaymentReferences { get; set; } = [];

    /// <summary>
    /// Whether the invoice has been cancelled
    /// </summary>
    public bool IsCancelled { get; set; }

    /// <summary>
    /// When the invoice was cancelled (UTC).
    /// </summary>
    public DateTime? DateCancelled { get; set; }

    /// <summary>
    /// Name of the user or system that cancelled the invoice.
    /// </summary>
    public string? CancelledBy { get; set; }

    /// <summary>
    /// Reason recorded when the invoice was cancelled.
    /// </summary>
    public string? CancellationReason { get; set; }

    // Addresses
    public AddressDto? BillingAddress { get; set; }
    public AddressDto? ShippingAddress { get; set; }

    // Orders (fulfillment units)
    public List<FulfillmentOrderDto> Orders { get; set; } = [];

    // Timeline/Notes
    public List<InvoiceNoteDto> Notes { get; set; } = [];

    /// <summary>
    /// Total number of items in the order (sum of line item quantities).
    /// Calculated by backend to avoid frontend logic duplication.
    /// </summary>
    public int ItemCount { get; set; }

    /// <summary>
    /// Count of orders with the same billing email (for customer order history)
    /// </summary>
    public int CustomerOrderCount { get; set; }

    /// <summary>
    /// Whether the invoice can be fulfilled (has unfulfilled items and is not cancelled).
    /// Calculated by backend to avoid frontend logic duplication.
    /// </summary>
    public bool CanFulfill { get; set; }

    /// <summary>
    /// Whether the customer has exceeded their credit limit.
    /// Computed dynamically from customer's outstanding balance vs credit limit.
    /// </summary>
    public bool CreditLimitExceeded { get; set; }

    /// <summary>
    /// Whether the customer has B2B account payment terms enabled.
    /// </summary>
    public bool HasAccountTerms { get; set; }

    /// <summary>
    /// Payment due date for account customers with payment terms.
    /// Null means payment is due immediately.
    /// </summary>
    public DateTime? DueDate { get; set; }

    /// <summary>
    /// Whether the invoice is overdue (DueDate has passed and money is still asked for).
    /// Computed at mapping time.
    /// </summary>
    public bool IsOverdue { get; set; }

    /// <summary>
    /// Days until due date (negative if overdue).
    /// Computed at mapping time.
    /// </summary>
    public int? DaysUntilDue { get; set; }

    /// <summary>
    /// General-purpose extended data properties bound to Backoffice order property extensions.
    /// </summary>
    public Dictionary<string, object> ExtendedData { get; set; } = [];

    /// <summary>
    /// Server-only protected extended data keys rendered read-only in Backoffice (never exposed on storefront DTOs).
    /// </summary>
    public Dictionary<string, string> ProtectedExtendedData { get; set; } = [];

    /// <summary>
    /// Merchant tags assigned to this order/invoice.
    /// </summary>
    public List<string> Tags { get; set; } = [];

    /// <summary>
    /// Whether this order/invoice has been archived.
    /// </summary>
    public bool IsArchived { get; set; }

    /// <summary>
    /// UTC timestamp when this order/invoice was archived.
    /// </summary>
    public DateTime? ArchivedAtUtc { get; set; }

    /// <summary>
    /// Optional customer-provided order note captured at checkout.
    /// </summary>
    public string? CustomerNote { get; set; }

    /// <summary>
    /// Optional delivery instructions captured at checkout.
    /// </summary>
    public string? DeliveryInstructions { get; set; }

    /// <summary>
    /// Whether the customer marked this order as a gift.
    /// </summary>
    public bool IsGift { get; set; }

    /// <summary>
    /// Optional gift message captured at checkout.
    /// </summary>
    public string? GiftMessage { get; set; }

    /// <summary>
    /// Whether this invoice currently has editable unfulfilled orders/line items (backend source of truth).
    /// </summary>
    public bool CanEdit { get; set; }

    /// <summary>
    /// Outbound email delivery log entries associated with this invoice, displayed inline in the timeline.
    /// </summary>
    public List<OrderEmailDeliveryDto> EmailDeliveries { get; set; } = [];

    /// <summary>
    /// Marketing attribution UTM source (e.g., "google", "meta").
    /// </summary>
    public string? UtmSource { get; set; }

    /// <summary>
    /// Marketing attribution UTM medium (e.g., "cpc", "paid_social").
    /// </summary>
    public string? UtmMedium { get; set; }

    /// <summary>
    /// Marketing attribution UTM campaign name.
    /// </summary>
    public string? UtmCampaign { get; set; }

    /// <summary>
    /// Marketing attribution UTM term / keyword.
    /// </summary>
    public string? UtmTerm { get; set; }

    /// <summary>
    /// Marketing attribution UTM content variant.
    /// </summary>
    public string? UtmContent { get; set; }

    /// <summary>
    /// Ad-platform click identifier (e.g., gclid, fbclid, ttclid, epik).
    /// </summary>
    public string? ClickId { get; set; }

    /// <summary>
    /// External referring site URL captured when the shopper arrived on the storefront.
    /// </summary>
    public string? ReferringSite { get; set; }

    /// <summary>
    /// Storefront landing page path where the shopper first arrived.
    /// </summary>
    public string? LandingPage { get; set; }
}
