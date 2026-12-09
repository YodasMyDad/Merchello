namespace Merchello.Core.Accounting.Services.Parameters;

/// <summary>
/// Result of line item calculations
/// </summary>
public record CalculateLineItemsResult
{
    /// <summary>
    /// Sum of product/custom line items before discounts
    /// </summary>
    public required decimal SubTotal { get; init; }

    /// <summary>
    /// Total discount amount (absolute value)
    /// </summary>
    public required decimal Discount { get; init; }

    /// <summary>
    /// Subtotal after discounts applied
    /// </summary>
    public required decimal AdjustedSubTotal { get; init; }

    /// <summary>
    /// Calculated tax amount
    /// </summary>
    public required decimal Tax { get; init; }

    /// <summary>
    /// Final total including tax and shipping
    /// </summary>
    public required decimal Total { get; init; }

    /// <summary>
    /// Gross shipping amount (echoed back for convenience)
    /// </summary>
    public required decimal Shipping { get; init; }

    /// <summary>
    /// Portion of Discount that applies to shipping (FreeShipping discounts).
    /// </summary>
    public decimal ShippingDiscount { get; init; }

    /// <summary>
    /// Net shipping amount charged after shipping discounts (Shipping - ShippingDiscount).
    /// </summary>
    public decimal NetShipping => Math.Max(0m, Shipping - ShippingDiscount);

    /// <summary>
    /// Effective shipping tax rate percentage used for proportional calculation.
    /// This is the weighted average of line item tax rates.
    /// Null when shipping is not taxable or a specific rate was configured.
    /// </summary>
    public decimal? EffectiveShippingTaxRate { get; init; }

    /// <summary>
    /// Total payment method fee / surcharge included in Total (0 when none applies).
    /// </summary>
    public decimal PaymentFee { get; init; }

    /// <summary>
    /// Portion of Discount that applies to the payment fee (PaymentFeeReward discounts).
    /// </summary>
    public decimal PaymentFeeDiscount { get; init; }
}
