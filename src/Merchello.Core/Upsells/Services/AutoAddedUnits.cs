using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Upsells.Services;

/// <summary>
/// Reads and changes the unit an auto-add rule put on a basket line. A rule always adds one unit, so a flagged line
/// holds one unit of the rule and any others are the shopper's own.
/// </summary>
internal static class AutoAddedUnits
{
    public const int PerRule = 1;

    public static bool IsAutoAdded(LineItem lineItem) =>
        lineItem.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.AutoAddedByUpsellRule);

    /// <summary>
    /// The rule that added the line, or an empty id.
    /// </summary>
    public static Guid GetRuleId(LineItem lineItem) =>
        ReadId(lineItem, Constants.ExtendedDataKeys.AutoAddedByUpsellRule) ?? Guid.Empty;

    /// <summary>
    /// The product in the basket that made the rule add the line. Null for a rule on the basket's value, and for lines
    /// from before this was stored.
    /// </summary>
    public static Guid? GetTriggerProductId(LineItem lineItem) =>
        ReadId(lineItem, Constants.ExtendedDataKeys.AutoAddedForProduct);

    /// <summary>
    /// The name of the product that made the rule add the line, as long as it is in the basket.
    /// </summary>
    public static string? GetTriggerProductName(IEnumerable<LineItem> basketLines, LineItem lineItem) =>
        IsAutoAdded(lineItem) && GetTriggerProductId(lineItem) is { } triggerProductId
            ? basketLines.FirstOrDefault(li => li.LineItemType == LineItemType.Product && li.ProductId == triggerProductId)
                ?.GetProductRootName()
            : null;

    public static int CountShopperUnits(LineItem lineItem) =>
        IsAutoAdded(lineItem) ? Math.Max(0, lineItem.Quantity - PerRule) : lineItem.Quantity;

    public static void Mark(LineItem lineItem, Guid ruleId, Guid? triggerProductId)
    {
        lineItem.ExtendedData[Constants.ExtendedDataKeys.AutoAddedByUpsellRule] = ruleId.ToString();
        if (triggerProductId is { } id)
        {
            lineItem.ExtendedData[Constants.ExtendedDataKeys.AutoAddedForProduct] = id.ToString();
        }
    }

    /// <summary>
    /// Makes the line an ordinary line of the shopper. Leaves its quantity as it is.
    /// </summary>
    public static void Unmark(LineItem lineItem)
    {
        lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.AutoAddedByUpsellRule);
        lineItem.ExtendedData.Remove(Constants.ExtendedDataKeys.AutoAddedForProduct);
    }

    /// <summary>
    /// Gives the line the units of the same product in another basket. Whatever both hold, a rule's unit counts once.
    /// </summary>
    /// <param name="target">The line that stays.</param>
    /// <param name="source">The line of the other basket.</param>
    /// <param name="keepLarger">Keep the larger number of the shopper's own units instead of adding both up.</param>
    public static void Merge(LineItem target, LineItem source, bool keepLarger)
    {
        var (targetUnits, sourceUnits) = (CountShopperUnits(target), CountShopperUnits(source));
        var shopperUnits = keepLarger ? Math.Max(targetUnits, sourceUnits) : (long)targetUnits + sourceUnits;
        if (!IsAutoAdded(target) && IsAutoAdded(source))
        {
            Mark(target, GetRuleId(source), GetTriggerProductId(source));
        }

        target.Quantity = (int)Math.Clamp(
            shopperUnits + (IsAutoAdded(target) ? PerRule : 0),
            1L,
            Constants.Basket.MaxLineItemQuantity);
    }

    private static Guid? ReadId(LineItem lineItem, string key) =>
        lineItem.ExtendedData.TryGetValue(key, out var value) &&
        Guid.TryParse(value?.UnwrapJsonElement()?.ToString(), out var id)
            ? id
            : null;
}
