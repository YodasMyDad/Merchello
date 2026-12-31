using Merchello.Core.Data;
using Merchello.Core.Products.Models;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Products.Services;

/// <summary>
/// The parts of a bundle that somebody has to pick. A digital part needs no stock and no warehouse.
/// </summary>
internal static class BundlePhysicalParts
{
    /// <summary>
    /// How many of each physical part one bundle holds.
    /// </summary>
    public static async Task<Dictionary<Guid, int>> LoadAsync(MerchelloDbContext db, Guid bundleProductId, CancellationToken ct)
    {
        var parts = await ProductBundleService.ResolveLeafComponentQuantitiesAsync(db, bundleProductId, multiplier: 1, ct);
        foreach (var digitalId in await LoadDigitalIdsAsync(db, parts.Keys, ct))
        {
            parts.Remove(digitalId);
        }

        return parts;
    }

    /// <summary>
    /// Whose stock decides how many of a bundle can be sold: its physical parts, or the bundle itself, like any other
    /// product, when it has only digital parts.
    /// </summary>
    public static Dictionary<Guid, int> Of(Guid bundleProductId, Dictionary<Guid, int> parts, IReadOnlySet<Guid> digitalIds)
    {
        var physical = parts.Where(part => !digitalIds.Contains(part.Key)).ToDictionary();
        return physical.Count > 0 || parts.Count == 0 ? physical : new Dictionary<Guid, int> { [bundleProductId] = 1 };
    }

    /// <summary>
    /// The result of <see cref="Of"/> for every bundle that is sent as separate components, read with one query. A
    /// bundle without parts, or one that checkout cannot take apart, is not in it.
    /// </summary>
    public static async Task<Dictionary<Guid, Dictionary<Guid, int>>> LoadAllAsync(MerchelloDbContext db, CancellationToken ct)
    {
        var parts = await db.ProductBundleComponents
            .AsNoTracking()
            .Where(c =>
                c.BundleProduct!.IsBundle &&
                c.BundleProduct.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents &&
                !c.IsOptional &&
                c.Quantity > 0)
            .Select(c => new
            {
                c.BundleProductId,
                c.ComponentProductId,
                c.Quantity,
                IsExplodedBundle = c.ComponentProduct!.IsBundle &&
                    c.ComponentProduct.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents,
                c.ComponentProduct.ProductRoot.IsDigitalProduct
            })
            .ToListAsync(ct);
        var digitalIds = parts.Where(p => p.IsDigitalProduct).Select(p => p.ComponentProductId).ToHashSet();
        var partsByBundle = parts
            .GroupBy(p => p.BundleProductId)
            .ToDictionary(g => g.Key, g => g.Select(p => (p.ComponentProductId, p.Quantity, p.IsExplodedBundle)).ToList());

        Dictionary<Guid, Dictionary<Guid, int>> result = [];
        foreach (var bundleId in partsByBundle.Keys)
        {
            try
            {
                var leaves = ProductBundleService.AddUpLeafQuantities(bundleId, partsByBundle, multiplier: 1);
                if (leaves.Count > 0)
                {
                    result[bundleId] = Of(bundleId, leaves, digitalIds);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or OverflowException)
            {
                // A bundle inside itself, or too many parts. Checkout refuses it as well.
            }
        }

        return result;
    }

    /// <summary>
    /// Which of these products are digital.
    /// </summary>
    public static async Task<HashSet<Guid>> LoadDigitalIdsAsync(
        MerchelloDbContext db,
        IReadOnlyCollection<Guid> productIds,
        CancellationToken ct) =>
        productIds.Count == 0
            ? []
            : await db.Products
                .Where(product => productIds.Contains(product.Id) && product.ProductRoot.IsDigitalProduct)
                .Select(product => product.Id)
                .ToHashSetAsync(ct);
}
