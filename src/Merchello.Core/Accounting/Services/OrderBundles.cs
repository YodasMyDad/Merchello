using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Shared.Extensions;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// What the bundles of an order, or of a draft order that holds stock, consist of. It is written down when their stock is
/// reserved. These goods are sent, given back and restocked, whatever staff change about the bundle later. An order
/// without this record, from before orders had it, follows the catalogue until its fulfilment provider gets it.
/// </summary>
internal static class OrderBundles
{
    private const string Key = "Fulfilment:BundleContents";

    /// <summary>
    /// The remembered contents by product. A product without parts is not a bundle. An unreadable record is empty.
    /// </summary>
    public static Dictionary<Guid, List<BundlePart>> Read(IReadOnlyDictionary<string, object> extendedData)
    {
        if (!extendedData.TryGetValue(Key, out var raw) || raw.UnwrapJsonElement()?.ToString() is not { Length: > 0 } json)
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<Guid, List<BundlePart>>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static void Save(Dictionary<string, object> extendedData, Dictionary<Guid, List<BundlePart>> bundles)
    {
        if (bundles.Count > 0)
        {
            extendedData[Key] = JsonSerializer.Serialize(bundles);
        }
        else
        {
            extendedData.Remove(Key);
        }
    }

    public static bool Has(IReadOnlyDictionary<string, object> extendedData) => Read(extendedData).Values.Any(parts => parts.Count > 0);

    /// <summary>
    /// What one unit of this product takes from stock: its remembered parts, or the product itself.
    /// </summary>
    public static IReadOnlyList<(Guid ProductId, int PerUnit)> GetParts(
        IReadOnlyDictionary<Guid, List<BundlePart>> bundles,
        Guid productId) =>
        bundles.TryGetValue(productId, out var parts) && parts.Count > 0
            ? parts.Select(part => (part.ProductId, part.Quantity)).ToList()
            : [(productId, 1)];

    /// <summary>
    /// Writes down what is in the bundles of these new orders. Call it in the write that saves them, with their lines.
    /// </summary>
    public static async Task RememberAsync(MerchelloDbContext db, IReadOnlyCollection<Order> orders, CancellationToken ct)
    {
        var productIds = orders.SelectMany(GetProductIds).ToHashSet();
        var current = await LoadCurrentAsync(db, productIds, ct);
        foreach (var order in orders)
        {
            Add(order, current);
        }
    }

    /// <summary>
    /// Writes down what is in the bundles of this order that it does not know yet.
    /// </summary>
    public static void Add(Order order, IReadOnlyDictionary<Guid, List<BundlePart>> contents)
    {
        var known = Read(order.ExtendedData);
        var isChanged = false;
        foreach (var productId in GetProductIds(order))
        {
            if (contents.TryGetValue(productId, out var parts))
            {
                isChanged |= known.TryAdd(productId, parts);
            }
        }

        if (isChanged)
        {
            Save(order.ExtendedData, known);
        }
    }

    /// <summary>
    /// Forgets the bundles that are only on these lines, which leave the order. When staff add such a bundle again, the
    /// order gets what is in it now.
    /// </summary>
    public static void Forget(Order order, IReadOnlySet<Guid> removedLineIds)
    {
        var known = Read(order.ExtendedData);
        var kept = (order.LineItems ?? []).Where(line => !removedLineIds.Contains(line.Id)).Select(line => line.ProductId).ToHashSet();
        var removed = (order.LineItems ?? [])
            .Where(line => removedLineIds.Contains(line.Id) && line.ProductId.HasValue && !kept.Contains(line.ProductId))
            .Select(line => line.ProductId!.Value)
            .ToList();
        if (removed.Count(known.Remove) > 0)
        {
            Save(order.ExtendedData, known);
        }
    }

    /// <summary>
    /// What is in these bundles now. Only bundles that are sent as separate parts are in the result, without their digital
    /// parts.
    /// </summary>
    public static async Task<Dictionary<Guid, List<BundlePart>>> LoadCurrentAsync(
        MerchelloDbContext db,
        IReadOnlyCollection<Guid> productIds,
        CancellationToken ct)
    {
        Dictionary<Guid, List<ProductBundleComponent>> bundles = [];
        foreach (var batch in productIds.Chunk(500))
        {
            var bundleIds = await db.Products
                .Where(p => batch.Contains(p.Id) && p.IsBundle && p.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents)
                .Select(p => p.Id)
                .ToListAsync(ct);
            foreach (var bundleId in bundleIds)
            {
                bundles[bundleId] = await InventoryService.ResolveExplodedBundleComponentsInDbAsync(db, bundleId, ct);
            }
        }

        var partIds = bundles.Values.SelectMany(parts => parts).Select(part => part.ComponentProductId).Distinct().ToList();
        Dictionary<Guid, string?> skus = [];
        foreach (var batch in partIds.Chunk(500))
        {
            foreach (var part in await db.Products.Where(p => batch.Contains(p.Id)).Select(p => new { p.Id, p.Sku }).ToListAsync(ct))
            {
                skus[part.Id] = part.Sku;
            }
        }

        return bundles.ToDictionary(
            bundle => bundle.Key,
            bundle => bundle.Value
                .Select(part => new BundlePart(
                    part.ComponentProductId, skus.GetValueOrDefault(part.ComponentProductId)?.Trim() ?? string.Empty, part.Quantity))
                .ToList());
    }

    private static IEnumerable<Guid> GetProductIds(Order order) =>
        (order.LineItems ?? []).Where(OrderGoods.HasGoods).Select(line => line.ProductId!.Value).Distinct();
}
