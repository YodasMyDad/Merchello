using Merchello.Core.Locality.Models;

namespace Merchello.Core.Discounts.Models;

/// <summary>
/// Context for discount calculation containing all relevant order information.
/// </summary>
public class DiscountContext
{
    /// <summary>
    /// The customer ID if authenticated.
    /// </summary>
    public Guid? CustomerId { get; set; }

    /// <summary>
    /// Optional customer email address (used for guest per-customer usage limit checks).
    /// </summary>
    public string? CustomerEmail { get; set; }

    /// <summary>
    /// The line items in the order.
    /// </summary>
    public List<DiscountContextLineItem> LineItems { get; set; } = [];

    /// <summary>
    /// The subtotal of the order before discounts.
    /// </summary>
    public decimal SubTotal { get; set; }

    /// <summary>
    /// The shipping total before discounts.
    /// </summary>
    public decimal ShippingTotal { get; set; }

    /// <summary>
    /// The currency code for the order.
    /// </summary>
    public string CurrencyCode { get; set; } = string.Empty;

    /// <summary>
    /// The shipping address for the order.
    /// </summary>
    public Address? ShippingAddress { get; set; }

    /// <summary>
    /// The selected shipping option ID.
    /// </summary>
    public Guid? SelectedShippingOptionId { get; set; }

    /// <summary>
    /// Selected shipping option IDs across all shipping groups.
    /// </summary>
    public List<Guid> SelectedShippingOptionIds { get; set; } = [];

    /// <summary>
    /// The customer's segment IDs for eligibility checking.
    /// </summary>
    public List<Guid>? CustomerSegmentIds { get; set; }

    /// <summary>
    /// Optional basket ID when evaluating checkout discounts (used to exclude
    /// prior unpaid checkout invoices for the same basket during payment retries).
    /// </summary>
    public Guid? BasketId { get; set; }

    /// <summary>
    /// Optional invoice ID currently being edited or evaluated (excluded from first-order prior-order checks).
    /// </summary>
    public Guid? ExcludeInvoiceId { get; set; }

    /// <summary>
    /// IDs of discounts already applied to the order.
    /// </summary>
    public List<Guid>? AppliedDiscountIds { get; set; }

    /// <summary>
    /// Optional billing address for billing-country discount rules.
    /// </summary>
    public Address? BillingAddress { get; set; }

    /// <summary>
    /// Currently selected payment provider alias (for payment-method discount rules).
    /// </summary>
    public string? SelectedPaymentProviderAlias { get; set; }

    /// <summary>
    /// Currently selected payment method alias (for payment-method discount rules).
    /// </summary>
    public string? SelectedPaymentMethodAlias { get; set; }

    /// <summary>
    /// Current payment method fee amount in store currency (for PaymentFeeReward discounts).
    /// </summary>
    public decimal PaymentFeeTotal { get; set; }

    /// <summary>
    /// Optional order/basket extended data for order-property discount rules.
    /// </summary>
    public Dictionary<string, object>? OrderExtendedData { get; set; }

    /// <summary>
    /// When true, line item unit prices already include tax (gross pricing, P4.1),
    /// so ApplyAfterTax discounts apply directly to line amounts without re-multiplying/dividing by tax.
    /// </summary>
    public bool PricesIncludeTax { get; set; }

    /// <summary>
    /// When true, the buyer is tax-exempt (B2B VAT/sales-tax exemption), so ApplyAfterTax discounts
    /// under net pricing must NOT divide by (1 + taxRate) (H26).
    /// </summary>
    public bool IsTaxExempt { get; set; }

    /// <summary>
    /// Optional shopper presentment currency code (e.g., "EUR" on a "USD" store) for resolving
    /// per-currency fixed amount overrides (<see cref="Discount.CurrencyValues"/>).
    /// </summary>
    public string? PresentmentCurrencyCode { get; set; }

    /// <summary>
    /// Presentment-to-store exchange rate (1 presentment unit = Rate store units) used to convert
    /// matched <see cref="Discount.CurrencyValues"/> back into store currency during basket evaluation.
    /// When <c>null</c> (or &lt;= 0) and <see cref="PresentmentCurrencyCode"/> differs from <see cref="CurrencyCode"/>,
    /// per-currency presentment overrides fail closed and fall back to store-currency base values.
    /// </summary>
    public decimal? PresentmentToStoreRate { get; set; }

    /// <summary>
    /// Optional sales channel identifier (from <see cref="Constants.InvoiceSources"/>, e.g. "web", "ucp", "draft").
    /// Evaluated against <see cref="Discount.AllowedChannels"/> when configured.
    /// </summary>
    public string? Channel { get; set; }

    /// <summary>
    /// Optional resolved Market identifier for this checkout/basket.
    /// Evaluated against <see cref="Discount.AllowedMarketIds"/> when configured.
    /// </summary>
    public Guid? MarketId { get; set; }

    /// <summary>
    /// Store-level arbitration strategy for resolving conflicting (non-combinable) discounts.
    /// Defaults to <see cref="DiscountSelectionMode.Priority"/> for backward compatibility.
    /// </summary>
    public DiscountSelectionMode SelectionMode { get; set; } = DiscountSelectionMode.Priority;

    /// <summary>
    /// Optional per-group shipping selections and costs (populated by checkout for multi-warehouse shipping discounts).
    /// When empty, legacy aggregate <see cref="ShippingTotal"/> / <see cref="SelectedShippingOptionIds"/> evaluation applies.
    /// </summary>
    public List<DiscountContextShippingOption> ShippingOptions { get; set; } = [];
}
