using Merchello.Core.Protocols.Models;

namespace Merchello.Core.Protocols.UCP;

/// <summary>
/// What the shop changed on the total after tax, for example a rounding for charity or a credit. An agent sees it in a row
/// of its own. It belongs to none of the other rows, and the rows must add up to the total.
/// </summary>
internal static class AdjustmentAfterTax
{
    /// <summary>
    /// Takes the adjustment off the total, so that the other rows can be worked out as if there were none.
    /// </summary>
    /// <param name="adjustment">What was added to the total. Below zero when it was taken off.</param>
    /// <param name="total">What the shopper pays.</param>
    /// <param name="totalOfRows">What the other rows cost together.</param>
    public static (long Adjustment, long TotalBefore) TakeOff(long adjustment, long total, long totalOfRows)
    {
        // A credit takes off no more than the order costs
        var applied = total == 0 && adjustment < 0 ? -Math.Min(-adjustment, Math.Max(0, totalOfRows)) : adjustment;
        return (applied, total - applied);
    }

    public static void AddRow(List<CheckoutTotalBreakdown> breakdown, long adjustment)
    {
        if (adjustment != 0)
        {
            breakdown.Add(new CheckoutTotalBreakdown { Type = "adjustment", Label = "Adjustment", Amount = adjustment });
        }
    }
}
