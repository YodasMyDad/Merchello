namespace Merchello.Core.Tax.Services.Models;

/// <summary>
/// Result of complete order tax calculation including line items (products) AND shipping.
/// </summary>
public class OrderTaxResult
{
    /// <summary>
    /// Total tax amount (line items + shipping).
    /// </summary>
    public decimal TotalTax { get; init; }

    /// <summary>
    /// Tax on line items only (excluding shipping).
    /// </summary>
    public decimal LineItemTax { get; init; }

    /// <summary>
    /// Tax on shipping only.
    /// </summary>
    public decimal ShippingTax { get; init; }

    /// <summary>
    /// Tax on payment method fees only (when applicable).
    /// </summary>
    public decimal PaymentFeeTax { get; init; }

    /// <summary>
    /// Signed adjustment to gross subtotal when stripping embedded home VAT (B2B tax-exempt or cross-border dynamic VAT).
    /// Zero for standard NET pricing and standard domestic gross pricing.
    /// </summary>
    public decimal GrossSubtotalAdjustment { get; init; }

    /// <summary>
    /// Signed adjustment to gross shipping when stripping embedded home VAT on shipping (e.g., B2B tax-exempt with ShippingPricesIncludeTax).
    /// </summary>
    public decimal GrossShippingAdjustment { get; init; }

    /// <summary>
    /// Indicates whether the calculation ran in tax-inclusive (gross) mode.
    /// </summary>
    public bool PricesIncludedTax { get; init; }

    /// <summary>
    /// Tax on items whose own prices do not include it, in an order that counts as tax inclusive.
    /// Part of <see cref="LineItemTax"/>. Zero when every item is priced the same way.
    /// </summary>
    public decimal AddedLineItemTax { get; init; }
}
