using System.Text.Json.Nodes;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;

namespace Merchello.Core.Mcp.Proposals.Handlers;

/// <summary>
/// Works out whether variant changes make another variant the default. The services do that by themselves when the
/// default can no longer be bought, so the reviewer has to be told.
/// </summary>
internal static class McpDefaultVariantForecast
{
    /// <param name="variants">All variants of one product.</param>
    /// <param name="warehouseIds">The warehouses the product has after the proposal.</param>
    /// <param name="variantChanges">The changes, in the order in which they are applied.</param>
    public static IEnumerable<McpProposalChangeItem> Effects(
        IReadOnlyCollection<Product> variants,
        IReadOnlySet<Guid> warehouseIds,
        IEnumerable<JsonObject> variantChanges)
    {
        var now = DateTime.UtcNow;
        var byId = variants.ToDictionary(v => v.Id);
        var candidates = variants.Select(v => DefaultVariantCandidate.From(v, now)).ToDictionary(c => c.Id);
        var oldDefault = variants.FirstOrDefault(v => v.Default);
        if (candidates.Count < 2 || oldDefault == null)
        {
            return [];
        }

        // One by one and in order, because the services check the default after each of them
        foreach (var change in variantChanges)
        {
            if (!Guid.TryParse(change["variantId"]?.ToString(), out var id) || !byId.TryGetValue(id, out var variant))
            {
                continue;
            }

            var (updated, mayMove) = ApplyUpdate(candidates[id], variant, change, now);
            candidates[id] = updated;
            MoveDefault(candidates, warehouseIds, mayMove);

            (updated, mayMove) = ApplyStockDelta(candidates[id], change["stockChange"] as JsonObject);
            candidates[id] = updated;
            MoveDefault(candidates, warehouseIds, mayMove);
        }

        var newDefault = byId[candidates.Values.First(c => c.IsDefault).Id];
        return newDefault.Id == oldDefault.Id
            ? []
            :
            [
                Effect(oldDefault, true, "This variant can no longer be bought, so another one becomes the default."),
                Effect(newDefault, false, "The cheapest variant that can be bought becomes the default.")
            ];
    }

    /// <summary>
    /// The variant after the update of the product service, and whether that service checks the default afterwards.
    /// </summary>
    private static (DefaultVariantCandidate Updated, bool MayMove) ApplyUpdate(
        DefaultVariantCandidate candidate,
        Product variant,
        JsonObject change,
        DateTime now)
    {
        var update = McpVariantChanges.ToUpdate(change, null);
        var isAvailable = update.AvailableForPurchase ?? variant.AvailableForPurchase;
        var canPurchase = update.CanPurchase ?? variant.CanPurchase;
        var stock = candidate.Stock.ToList();
        foreach (var requested in update.WarehouseStock ?? [])
        {
            var index = stock.FindIndex(s => s.WarehouseId == requested.WarehouseId);
            var row = index >= 0
                ? stock[index]
                : new VariantStockFigures(requested.WarehouseId, 0, 0, TrackStock: true, AllowBackorder: false, BackorderLimit: null);
            row = row with { Stock = requested.Stock ?? row.Stock, TrackStock = requested.TrackStock ?? row.TrackStock };
            if (index >= 0)
            {
                stock[index] = row;
            }
            else
            {
                stock.Add(row);
            }
        }

        var price = ProductSalePricingExtensions.GetEffectiveSalePricing(
            update.Price ?? variant.Price,
            update.OnSale ?? variant.OnSale,
            update.ClearPreviousPrice ? null : update.PreviousPrice ?? variant.PreviousPrice,
            variant.SaleStartUtc,
            variant.SaleEndUtc,
            now).EffectivePrice;
        return (
            candidate with { IsForSale = isAvailable && canPurchase, Price = price, Stock = stock },
            isAvailable != variant.AvailableForPurchase || canPurchase != variant.CanPurchase || update.WarehouseStock is { Count: > 0 });
    }

    /// <summary>
    /// The variant after the stock adjustment of the warehouse service, and whether that service checks the default afterwards.
    /// </summary>
    private static (DefaultVariantCandidate Updated, bool MayMove) ApplyStockDelta(DefaultVariantCandidate candidate, JsonObject? change)
    {
        var row = candidate.Stock.FirstOrDefault(s => s.WarehouseId.ToString("D") == change?["warehouseId"]?.ToString());
        if (row == null)
        {
            return (candidate, false);
        }

        var before = row.Stock - row.ReservedStock;
        var after = before + change!["stockAdded"]!.GetValue<int>();
        var updated = candidate with
        {
            Stock = candidate.Stock.Select(s => s == row ? s with { Stock = after + s.ReservedStock } : s).ToList()
        };
        return (updated, row.TrackStock && (candidate.IsDefault ? after <= 0 : before <= 0 && after > 0));
    }

    private static void MoveDefault(
        Dictionary<Guid, DefaultVariantCandidate> candidates,
        IReadOnlySet<Guid> warehouseIds,
        bool mayMove)
    {
        if (!mayMove || DefaultVariantCandidate.FindReplacement(candidates.Values, warehouseIds) is not { } replacement)
        {
            return;
        }

        var current = candidates.Values.First(c => c.IsDefault);
        candidates[current.Id] = current with { IsDefault = false };
        candidates[replacement.Id] = replacement with { IsDefault = true };
    }

    private static McpProposalChangeItem Effect(Product variant, bool wasDefault, string note) => new()
    {
        Entity = McpVariantChanges.Label(variant),
        Field = "Default",
        OldValue = wasDefault ? "true" : "false",
        NewValue = wasDefault ? "false" : "true",
        Note = note
    };
}
