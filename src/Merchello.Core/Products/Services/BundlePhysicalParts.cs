using Merchello.Core.Data;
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
