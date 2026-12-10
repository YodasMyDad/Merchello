namespace Merchello.Core.Tax.Providers.Models;

/// <summary>
/// Line item snapshot passed to external tax providers during transaction lifecycle recording.
/// </summary>
public class TaxTransactionLifecycleLineItem
{
    /// <summary>
    /// Source line item identifier.
    /// </summary>
    public Guid? LineItemId { get; init; }

    /// <summary>
    /// Product or custom line SKU.
    /// </summary>
    public required string Sku { get; init; }

    /// <summary>
    /// Product or line description.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>
    /// Quantity purchased.
    /// </summary>
    public required int Quantity { get; init; }

    /// <summary>
    /// Tax-exclusive unit price amount (before line discount).
    /// </summary>
    public required decimal UnitPrice { get; init; }

    /// <summary>
    /// Total tax-exclusive discount applied to this line item (positive value).
    /// </summary>
    public decimal Discount { get; init; }

    /// <summary>
    /// Tax collected for this line.
    /// </summary>
    public decimal TaxAmount { get; init; }

    /// <summary>
    /// Optional Merchello tax group identifier for provider tax code lookup.
    /// </summary>
    public Guid? TaxGroupId { get; init; }

    /// <summary>
    /// Optional explicit provider tax code.
    /// </summary>
    public string? TaxCode { get; init; }

    /// <summary>
    /// Whether this line is taxable.
    /// </summary>
    public bool IsTaxable { get; init; } = true;
}
