namespace Merchello.Core.Accounting.Providers.Models;

/// <summary>
/// Audit-tracked price or tender adjustment produced by an IPriceAdjuster or IAmountAdjuster.
/// Negative amounts reduce totals (discounts/credits); positive amounts add surcharges/fees.
/// </summary>
public class PriceAdjustment
{
    public required string AdjusterAlias { get; init; }
    public required string Name { get; init; }
    public decimal Amount { get; init; }
    public Guid? LineItemId { get; init; }
    public bool IsTaxable { get; init; }
    /// <summary>
    /// Indicates whether this adjustment was applied post-tax by an <c>IAmountAdjuster</c>
    /// (distinct from pre-tax <c>IPriceAdjuster</c> entries with <see cref="IsTaxable"/> == false).
    /// </summary>
    public bool IsPostTax { get; init; }
    public Dictionary<string, string> Metadata { get; init; } = [];
}
