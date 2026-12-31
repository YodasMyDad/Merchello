using Merchello.Core.Data;
using Merchello.Core.Products.Models;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Products.Services;

/// <summary>
/// Keeps the stored cost of exploded bundles equal to the sum of their components. Orders and reports copy the stored
/// cost, so every write scope that changes a cost or the components of a bundle calls <see cref="LockAsync"/> before it
/// changes anything, and <see cref="RefreshAsync"/> after saving.
/// </summary>
internal static class BundleCostRollup
{
    private const int RowsPerLockCommand = 500;

    /// <summary>
    /// Locks the product, the <paramref name="components"/> and every bundle whose cost can change with them, until the
    /// scope ends. Without this, two components of one bundle that are saved at once each read the old cost of the other.
    /// SQLite needs nothing: a write scope there already keeps other writers out.
    /// </summary>
    public static async Task LockAsync(MerchelloDbContext db, Guid productId, IEnumerable<Guid> components, CancellationToken ct)
    {
        if (db.Database.ProviderName?.Contains("SqlServer", StringComparison.OrdinalIgnoreCase) != true)
        {
            return;
        }

        var locked = new HashSet<Guid>();
        var rows = await FindBundlesAroundAsync(db, productId, ct);
        rows.Add(productId);
        rows.UnionWith(components);

        // The bundles are found again under the lock: another save may just have put the product in one more bundle.
        while (rows.Count > 0)
        {
            await LockRowsAsync(db, rows, ct);
            locked.UnionWith(rows);
            rows = await FindBundlesAroundAsync(db, productId, ct);
            rows.ExceptWith(locked);
        }
    }

    /// <summary>
    /// Writes the summed component cost to every exploded bundle that contains the product, at any depth, and to the
    /// product itself when it is an exploded bundle. The number of queries depends on the depth of the bundles, not on
    /// how many there are.
    /// </summary>
    public static async Task RefreshAsync(MerchelloDbContext db, Guid productId, CancellationToken ct)
    {
        var affected = await FindBundlesAroundAsync(db, productId, ct);
        if (await db.Products.AnyAsync(
                p => p.Id == productId && p.IsBundle && p.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents,
                ct))
        {
            affected.Add(productId);
        }

        if (affected.Count == 0)
        {
            return;
        }

        // The components of those bundles, and of the exploded bundles inside them.
        var components = new Dictionary<Guid, List<(Guid ProductId, int Quantity, decimal Cost)>>();
        var frontier = affected.ToList();
        while (frontier.Count > 0)
        {
            foreach (var bundleId in frontier)
            {
                components[bundleId] = [];
            }

            var rows = await db.ProductBundleComponents
                .AsNoTracking()
                .Where(c => frontier.Contains(c.BundleProductId) && !c.IsOptional && c.Quantity > 0)
                .Select(c => new
                {
                    c.BundleProductId,
                    c.ComponentProductId,
                    c.Quantity,
                    c.ComponentProduct!.CostOfGoods,
                    IsExploded = c.ComponentProduct.IsBundle && c.ComponentProduct.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents
                })
                .ToListAsync(ct);
            foreach (var row in rows)
            {
                components[row.BundleProductId].Add((row.ComponentProductId, row.Quantity, row.CostOfGoods));
            }

            frontier = rows
                .Where(r => r.IsExploded && !components.ContainsKey(r.ComponentProductId))
                .Select(r => r.ComponentProductId)
                .Distinct()
                .ToList();
        }

        var costs = new Dictionary<Guid, decimal>();
        var visiting = new HashSet<Guid>();

        decimal GetCost(Guid bundleId)
        {
            if (costs.TryGetValue(bundleId, out var known))
            {
                return known;
            }

            if (!visiting.Add(bundleId))
            {
                throw new InvalidOperationException("Circular bundle dependency detected during bundle cost calculation.");
            }

            return costs[bundleId] = components[bundleId].Sum(c =>
                c.Quantity * (components.ContainsKey(c.ProductId) ? GetCost(c.ProductId) : c.Cost));
        }

        var affectedIds = affected.ToList();
        var bundles = await db.Products.Where(p => affectedIds.Contains(p.Id)).ToListAsync(ct);
        foreach (var bundle in bundles)
        {
            if (components[bundle.Id].Count == 0)
            {
                // Without fixed components there is nothing to add up.
                continue;
            }

            var cost = GetCost(bundle.Id);
            if (bundle.CostOfGoods != cost)
            {
                bundle.CostOfGoods = cost;
                bundle.DateUpdated = DateTime.UtcNow;
            }
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The exploded bundles that contain the product as a fixed component, directly or inside another exploded bundle. A
    /// pre-packed bundle has its own cost, so the search stops there.
    /// </summary>
    private static async Task<HashSet<Guid>> FindBundlesAroundAsync(MerchelloDbContext db, Guid productId, CancellationToken ct)
    {
        var bundles = new HashSet<Guid>();
        List<Guid> frontier = [productId];
        while (frontier.Count > 0)
        {
            var containing = await db.ProductBundleComponents
                .AsNoTracking()
                .Where(c => frontier.Contains(c.ComponentProductId) &&
                            !c.IsOptional &&
                            c.Quantity > 0 &&
                            c.BundleProduct!.IsBundle &&
                            c.BundleProduct.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents)
                .Select(c => c.BundleProductId)
                .Distinct()
                .ToListAsync(ct);
            frontier = containing.Where(bundles.Add).ToList();
        }

        return bundles;
    }

    /// <summary>
    /// Locks one row per statement in .NET Guid order, the order in which SaveChanges updates rows. One statement for all
    /// rows would lock them in SQL Server's own order and deadlock with other writers.
    /// </summary>
    private static async Task LockRowsAsync(MerchelloDbContext db, IEnumerable<Guid> productIds, CancellationToken ct)
    {
        // The name of the table comes from the model, never from a request
        var table = db.Model.FindEntityType(typeof(Product))!.GetTableName();
        foreach (var ids in productIds.Order().Chunk(RowsPerLockCommand))
        {
            var statements = Enumerable.Range(0, ids.Length)
                .Select(i => $"SELECT @locked = 1 FROM [{table}] WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {{{i}}};");
            var sql = $"DECLARE @locked int; {string.Concat(statements)}";
            await db.Database.ExecuteSqlRawAsync(sql, ids.Cast<object>(), ct);
        }
    }
}
