namespace Merchello.Core.Tax.Services.Models;

/// <summary>
/// A taxable line item with pre-calculated discount amounts for tax calculation.
/// </summary>
public class TaxableItemWithDiscounts
{
    /// <summary>
    /// SKU of the line item (used for correlation).
    /// </summary>
    public string? Sku { get; init; }

    /// <summary>
    /// Total amount for this line item (unit price * quantity), already rounded.
    /// </summary>
    public required decimal ItemTotal { get; init; }

    /// <summary>
    /// Tax rate for this item (as percentage, e.g., 8.25 for 8.25%).
    /// </summary>
    public required decimal TaxRate { get; init; }

    /// <summary>
    /// Linked before-tax discount amount for this specific item (already negative).
    /// This is a discount linked directly to this SKU, not a pro-rated order discount.
    /// </summary>
    public decimal LinkedDiscount { get; init; }

    /// <summary>
    /// Whether this item is subject to tax. Non-taxable items still participate in
    /// order-level discount pro-rating so unlinked discounts do not shift 100% onto taxable items.
    /// </summary>
    public bool IsTaxable { get; init; } = true;

    /// <summary>
    /// Pre-tax equivalent of after-tax discounts for this item.
    /// This is the reverse-calculated amount that needs to be excluded from taxable base.
    /// </summary>
    public decimal AfterTaxDiscountContribution { get; init; }

    /// <summary>
    /// Line item quantity (used when OrderRoundingMode.Unit rounds tax per unit before multiplying by quantity).
    /// Defaults to 1 for backward compatibility.
    /// </summary>
    public int Quantity { get; init; } = 1;

    /// <summary>
    /// Optional home-country embedded tax rate percentage for this item (used under gross pricing when stripping VAT for B2B tax-exempt or cross-border dynamic VAT).
    /// </summary>
    public decimal? HomeTaxRate { get; init; }

    /// <summary>
    /// Whether this is a charge the shop adds, such as handling. Order discounts are given on the goods, so it only takes
    /// the part of them that is more than the goods cost.
    /// </summary>
    public bool IsSurcharge { get; init; }

    /// <summary>
    /// Whether this item's amounts include tax. When null, <see cref="OrderTaxInput.PricesIncludeTax"/> applies.
    /// </summary>
    public bool? PricesIncludeTax { get; init; }
}
