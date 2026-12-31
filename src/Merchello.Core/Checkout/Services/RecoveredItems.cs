using System.Text.Json;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Upsells.Services;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// Remembers on a basket that a recovery link was used for it, and which units are copies of a customer's basket. The
/// customer can still pay for their own basket. Then the copies leave this one, so nobody orders them twice.
/// </summary>
internal static class RecoveredItems
{
    /// <summary>
    /// Whether the shopper came to this basket with a recovery link. Merging it into another basket keeps the larger
    /// quantity of an item, because both can hold the same units.
    /// </summary>
    public static bool IsFromLink(Basket basket) =>
        basket.GetProtectedExtendedData().ContainsKey(Constants.ExtendedDataKeys.RecoveredItems);

    public static void MarkAsFromLink(Basket basket)
    {
        if (!IsFromLink(basket))
        {
            Write(basket, []);
        }
    }

    /// <summary>
    /// Records that everything in the basket is a copy of another one.
    /// </summary>
    public static void MarkAsCopyOf(Basket copy, Guid sourceBasketId) =>
        Write(copy, copy.LineItems
            .Where(IsCounted)
            .Select(li => new CopiedUnits(sourceBasketId, li.Id, li.Quantity, AutoAddedUnits.IsAutoAdded(li)))
            .ToList());

    /// <summary>
    /// The baskets that this one holds copies of.
    /// </summary>
    public static HashSet<Guid> GetSourceBasketIds(Basket basket) => Read(basket).Select(c => c.SourceBasketId).ToHashSet();

    /// <summary>
    /// Whether the basket holds nothing that is not a copy of the other one.
    /// </summary>
    public static bool HoldsOnlyCopiesOf(Basket basket, Guid sourceBasketId)
    {
        var copies = Read(basket).Where(c => c.SourceBasketId == sourceBasketId).ToDictionary(c => c.LineItemId, c => c.Units);
        return basket.LineItems.Where(IsCounted).All(li => li.Quantity <= copies.GetValueOrDefault(li.Id));
    }

    /// <summary>
    /// The lines as they are before a merge, for <see cref="CarryOver"/>.
    /// </summary>
    public static Dictionary<Guid, (int Quantity, bool IsAutoAdded)> TakeSnapshot(Basket basket) =>
        basket.LineItems.Where(IsCounted).ToDictionary(li => li.Id, li => (li.Quantity, AutoAddedUnits.IsAutoAdded(li)));

    /// <summary>
    /// Takes over what the merged basket knew about copies, for the units that really came along.
    /// </summary>
    /// <param name="target">The basket that stays, after the merge.</param>
    /// <param name="source">The basket whose items it got.</param>
    /// <param name="before">The lines of the target before the merge.</param>
    /// <param name="mergedLines">The target line of each source line that joined an existing line.</param>
    public static void CarryOver(
        Basket target,
        Basket source,
        IReadOnlyDictionary<Guid, (int Quantity, bool IsAutoAdded)> before,
        IReadOnlyDictionary<Guid, LineItem> mergedLines)
    {
        var copies = Read(target);
        var hasNew = false;
        foreach (var copy in Read(source).Where(c => c.SourceBasketId != target.Id))
        {
            var line = mergedLines.GetValueOrDefault(copy.LineItemId) ?? target.LineItems.FirstOrDefault(li => li.Id == copy.LineItemId);
            if (line == null)
            {
                continue;
            }

            var (quantityBefore, wasAutoAdded) = before.GetValueOrDefault(line.Id);
            var units = Math.Min(copy.Units, line.Quantity - quantityBefore);
            if (units <= 0)
            {
                continue;
            }

            var known = copies.FirstOrDefault(c => c.SourceBasketId == copy.SourceBasketId && c.LineItemId == line.Id);
            if (known != null)
            {
                copies.Remove(known);
            }

            copies.Add(new CopiedUnits(
                copy.SourceBasketId,
                line.Id,
                units + (known?.Units ?? 0),
                known?.HasRuleUnit ?? (!wasAutoAdded && AutoAddedUnits.IsAutoAdded(line))));
            hasNew = true;
        }

        if (hasNew)
        {
            Write(target, copies);
        }
    }

    /// <summary>
    /// Takes out the copies of baskets that were paid for.
    /// </summary>
    public static void RemoveCopiesOf(Basket basket, IReadOnlySet<Guid> paidBasketIds)
    {
        var copies = Read(basket);
        foreach (var copy in copies.Where(c => paidBasketIds.Contains(c.SourceBasketId)))
        {
            if (basket.LineItems.FirstOrDefault(li => li.Id == copy.LineItemId) is not { } line)
            {
                continue;
            }

            var addons = basket.LineItems.Where(li => li.IsAddonLinkedToParent(line)).ToList();
            if (line.Quantity <= copy.Units)
            {
                basket.LineItems.RemoveAll(li =>
                    li.Id == line.Id || addons.Contains(li) || (li.LineItemType == LineItemType.Discount && li.GetParentLineItemId() == line.Id));
                continue;
            }

            line.Quantity -= copy.Units;
            if (copy.HasRuleUnit)
            {
                AutoAddedUnits.Unmark(line);
            }

            foreach (var addon in addons)
            {
                addon.Quantity = Math.Min(addon.Quantity, line.Quantity);
            }
        }

        Write(basket, copies.Where(c => !paidBasketIds.Contains(c.SourceBasketId)).ToList());
    }

    private static bool IsCounted(LineItem lineItem) => lineItem.LineItemType is LineItemType.Product or LineItemType.Custom;

    private static List<CopiedUnits> Read(Basket basket)
    {
        if (!basket.GetProtectedExtendedData().TryGetValue(Constants.ExtendedDataKeys.RecoveredItems, out var json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<CopiedUnits>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static void Write(Basket basket, List<CopiedUnits> copies)
    {
        var protectedExtendedData = basket.GetProtectedExtendedData();
        protectedExtendedData[Constants.ExtendedDataKeys.RecoveredItems] = JsonSerializer.Serialize(copies);
        basket.SetProtectedExtendedData(protectedExtendedData);
    }

    private sealed record CopiedUnits(Guid SourceBasketId, Guid LineItemId, int Units, bool HasRuleUnit);
}
