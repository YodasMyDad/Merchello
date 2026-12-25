namespace Merchello.Core.Protocols.Models;

/// <summary>
/// Protocol-agnostic representation of checkout totals.
/// All amounts in minor units (cents).
/// </summary>
public class CheckoutTotalsState
{
    public required long Subtotal { get; init; }
    public long ItemsDiscount { get; init; }
    public long Discount { get; init; }
    public long Fulfillment { get; init; }
    public long Fee { get; init; }
    public long Tax { get; init; }

    /// <summary>What the shop changed on the total after tax. Below zero when it was taken off.</summary>
    public long Adjustment { get; init; }

    public required long Total { get; init; }
    public required string Currency { get; init; }

    public IReadOnlyList<CheckoutTotalBreakdown>? Breakdown { get; init; }
}
