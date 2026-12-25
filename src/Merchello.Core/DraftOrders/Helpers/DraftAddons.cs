using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.DraftOrders.Models;

namespace Merchello.Core.DraftOrders.Helpers;

/// <summary>
/// Which item of a draft order an add-on belongs to: the item above it, as staff entered them. Orders remove an add-on
/// without an item and give it the quantity of its item, so one that does not fit is an item of its own.
/// </summary>
internal static class DraftAddons
{
    /// <summary>Finds the item of every add-on that has one, by the ID of the add-on.</summary>
    public static Dictionary<Guid, DraftOrderLineItem> GetParents(DraftOrder draft)
    {
        Dictionary<Guid, DraftOrderLineItem> parents = [];
        DraftOrderLineItem? parent = null;
        foreach (var line in draft.LineItems.OrderBy(line => line.SortOrder))
        {
            if (line.LineItemType != LineItemType.Addon)
            {
                parent = line;
            }
            else if (parent != null && parent.Quantity == line.Quantity && line.ProductId == null &&
                     (line.WarehouseId == null || line.WarehouseId == parent.WarehouseId))
            {
                parents[line.Id] = parent;
            }
        }

        return parents;
    }

    /// <summary>
    /// Links the add-ons among the lines that were made from a draft order, and makes an item without a product a custom one.
    /// Staff add such items in the Backoffice without a type, and checkout would ask for a delivery option that a product
    /// without an ID never has.
    /// </summary>
    /// <param name="draft">The draft order.</param>
    /// <param name="lines">What was made from each of its lines, by the ID of the line in the draft order.</param>
    public static void Link(DraftOrder draft, IReadOnlyDictionary<Guid, LineItem> lines)
    {
        foreach (var line in lines.Values.Where(made => made is { LineItemType: LineItemType.Product, ProductId: null }))
        {
            line.LineItemType = LineItemType.Custom;
        }

        var parents = GetParents(draft);
        foreach (var (id, line) in lines.Where(made => made.Value.LineItemType == LineItemType.Addon))
        {
            if (parents.TryGetValue(id, out var parent) && lines.TryGetValue(parent.Id, out var item))
            {
                line.DependantLineItemSku = item.Sku;
                line.SetParentLineItemId(item.Id);
            }
            else
            {
                line.LineItemType = line.ProductId.HasValue ? LineItemType.Product : LineItemType.Custom;
            }
        }
    }
}
