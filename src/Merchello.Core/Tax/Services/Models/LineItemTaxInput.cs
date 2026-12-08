using Merchello.Core.Settings.Models;

namespace Merchello.Core.Tax.Services.Models;

/// <summary>
/// Input for calculating tax on line items only (products).
/// Does NOT include shipping - use <see cref="OrderTaxInput"/> for complete order tax.
/// </summary>
public class LineItemTaxInput
{
    /// <summary>
    /// Line items to calculate tax for.
    /// </summary>
    public required IReadOnlyList<TaxableLineItemInput> LineItems { get; init; }

    /// <summary>
    /// Total order-level discount to be pro-rated across taxable items.
    /// </summary>
    public decimal OrderDiscountTotal { get; init; }

    /// <summary>
    /// Whether tax should be removed entirely (tax-exempt order).
    /// </summary>
    public bool IsTaxExempt { get; init; }

    /// <summary>
    /// Rounding mode controlling unit, line, or total tax rounding.
    /// </summary>
    public OrderRoundingMode RoundingMode { get; init; } = OrderRoundingMode.Default;

    /// <summary>
    /// When true, line item prices already include tax (gross pricing, P4.1) and tax is backed out.
    /// </summary>
    public bool PricesIncludeTax { get; init; }

    /// <summary>
    /// Optional home-country embedded tax rate percentage fallback for B2B tax-exempt VAT stripping.
    /// </summary>
    public decimal? HomeTaxRate { get; init; }
}
