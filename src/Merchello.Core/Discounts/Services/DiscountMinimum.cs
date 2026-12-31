using Merchello.Core.Discounts.Models;

namespace Merchello.Core.Discounts.Services;

/// <summary>
/// The minimum spend or quantity of a discount. <see cref="DiscountEngine"/> checks it among other rules. An invoice edit
/// checks only this: whether the discount is still active or used up says nothing about an order that already earned it.
/// </summary>
internal static class DiscountMinimum
{
    /// <summary>
    /// Returns true when the lines reach the discount's minimum, or it has none.
    /// </summary>
    public static bool IsMet(Discount discount, DiscountContext context)
    {
        var rules = discount.TargetRules.ToList();
        return discount.RequirementType switch
        {
            DiscountRequirementType.MinimumPurchaseAmount =>
                DiscountTargetMatcher.GetMatchingLineItems(context.LineItems, rules).Sum(li => li.LineTotal) >= (discount.RequirementValue ?? 0m),
            DiscountRequirementType.MinimumQuantity =>
                DiscountTargetMatcher.GetMatchingLineItems(context.LineItems, rules).Where(li => !li.IsAddon).Sum(li => li.Quantity) >= (discount.RequirementValue ?? 0m),
            _ => true
        };
    }
}
