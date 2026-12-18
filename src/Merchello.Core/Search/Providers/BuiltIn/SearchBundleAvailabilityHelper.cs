using Merchello.Core.Data;
using Merchello.Core.Products.Models;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Search.Providers.BuiltIn;

/// <summary>
/// Shared internal availability calculator for built-in search providers, ensuring
/// consistent store warehouse allow-list scoping and <see cref="BundleFulfilmentMode.ExplodeComponents"/>
/// leaf component stock resolution across <see cref="DatabaseSearchProvider"/> and <see cref="LuceneSearchProvider"/>.
/// </summary>
internal static class SearchBundleAvailabilityHelper
{
    private const int MaxBundleNestingDepth = 16;

    /// <summary>
    /// Sentinel warehouse ID placed in an exploded bundle's warehouse set when all resolved leaf
    /// components are digital products (no physical leaves), marking it unconditionally in stock.
    /// </summary>
    internal static readonly Guid DigitalOnlyBundleSentinel = Guid.Empty;

    internal static async Task<Dictionary<Guid, HashSet<Guid>>> ComputeExplodedBundleInStockWarehousesAsync(
        MerchelloDbContext db,
        IReadOnlyCollection<Guid>? targetBundleProductIds,
        CancellationToken ct)
    {
        var result = new Dictionary<Guid, HashSet<Guid>>();

        IQueryable<Product> bundleQuery = db.Products
            .AsNoTracking()
            .Where(p => p.IsBundle && p.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents);

        if (targetBundleProductIds != null)
        {
            if (targetBundleProductIds.Count == 0)
            {
                return result;
            }

            var targetList = targetBundleProductIds.ToList();
            bundleQuery = bundleQuery.Where(p => targetList.Contains(p.Id));
        }

        var bundles = await bundleQuery
            .Select(p => new { p.Id, p.ProductRootId })
            .ToListAsync(ct);

        if (bundles.Count == 0)
        {
            return result;
        }

        var allComponents = await db.ProductBundleComponents
            .AsNoTracking()
            .Include(c => c.ComponentProduct!)
                .ThenInclude(p => p.ProductRoot)
            .Where(c => !c.IsOptional && c.Quantity > 0)
            .OrderBy(c => c.SortOrder)
            .ToListAsync(ct);

        var componentsByBundle = allComponents
            .GroupBy(c => c.BundleProductId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var digitalLeafIds = allComponents
            .Where(c => c.ComponentProduct?.ProductRoot?.IsDigitalProduct == true)
            .Select(c => c.ComponentProductId)
            .ToHashSet();

        var bundleRootIds = bundles.Select(b => b.ProductRootId).Distinct().ToList();
        var rootWarehouses = await db.ProductRootWarehouses
            .AsNoTracking()
            .Where(prw => bundleRootIds.Contains(prw.ProductRootId))
            .Select(prw => new { prw.ProductRootId, prw.WarehouseId })
            .ToListAsync(ct);

        var warehousesByRoot = rootWarehouses
            .GroupBy(x => x.ProductRootId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.WarehouseId).Distinct().ToList());

        var memo = new Dictionary<Guid, Dictionary<Guid, long>>();
        var leavesByBundle = new Dictionary<Guid, Dictionary<Guid, long>>(bundles.Count);
        var allPhysicalLeafIds = new HashSet<Guid>();

        foreach (var bundle in bundles)
        {
            var visiting = new HashSet<Guid>();
            var leaves = ExpandBundleLeavesMemoized(bundle.Id, componentsByBundle, memo, visiting, depth: 0);
            leavesByBundle[bundle.Id] = leaves;
            foreach (var leafId in leaves.Keys)
            {
                if (!digitalLeafIds.Contains(leafId))
                {
                    allPhysicalLeafIds.Add(leafId);
                }
            }
        }

        var stockLookup = new Dictionary<(Guid ProductId, Guid WarehouseId), (int Stock, int Reserved, bool TrackStock)>();
        var leafWarehousesByProduct = new Dictionary<Guid, HashSet<Guid>>();
        if (allPhysicalLeafIds.Count > 0)
        {
            foreach (var chunk in allPhysicalLeafIds.Chunk(500))
            {
                var chunkIds = chunk.ToList();
                var rows = await db.ProductWarehouses
                    .AsNoTracking()
                    .Where(pw => chunkIds.Contains(pw.ProductId))
                    .Select(pw => new { pw.ProductId, pw.WarehouseId, pw.Stock, pw.ReservedStock, pw.TrackStock })
                    .ToListAsync(ct);

                foreach (var row in rows)
                {
                    stockLookup[(row.ProductId, row.WarehouseId)] = (row.Stock, row.ReservedStock, row.TrackStock);
                    if (!leafWarehousesByProduct.TryGetValue(row.ProductId, out var whSet))
                    {
                        whSet = [];
                        leafWarehousesByProduct[row.ProductId] = whSet;
                    }

                    whSet.Add(row.WarehouseId);
                }
            }
        }

        foreach (var bundle in bundles)
        {
            var inStockWarehouses = new HashSet<Guid>();
            result[bundle.Id] = inStockWarehouses;

            var leaves = leavesByBundle[bundle.Id];
            if (leaves.Count == 0)
            {
                continue;
            }

            var physicalLeaves = leaves
                .Where(kvp => !digitalLeafIds.Contains(kvp.Key))
                .ToList();

            if (physicalLeaves.Count == 0)
            {
                // Digital-only ExplodeComponents bundle (all leaves are digital): unconditionally in stock
                // regardless of whether root warehouses or store warehouse allow-lists are configured.
                inStockWarehouses.Add(DigitalOnlyBundleSentinel);
                continue;
            }

            var candidateWarehouses = warehousesByRoot.TryGetValue(bundle.ProductRootId, out var rootWhIds) && rootWhIds.Count > 0
                ? rootWhIds
                : physicalLeaves
                    .SelectMany(kvp => leafWarehousesByProduct.TryGetValue(kvp.Key, out var set) ? set : Enumerable.Empty<Guid>())
                    .Distinct()
                    .ToList();

            foreach (var warehouseId in candidateWarehouses)
            {
                var allSatisfied = true;
                foreach (var (leafId, requiredQty) in physicalLeaves)
                {
                    if (!stockLookup.TryGetValue((leafId, warehouseId), out var pw))
                    {
                        allSatisfied = false;
                        break;
                    }

                    if (!pw.TrackStock)
                    {
                        continue;
                    }

                    var available = Math.Max(0, pw.Stock - pw.Reserved);
                    if (available < requiredQty)
                    {
                        allSatisfied = false;
                        break;
                    }
                }

                if (allSatisfied)
                {
                    inStockWarehouses.Add(warehouseId);
                }
            }
        }

        return result;
    }

    internal static void CollectRootAvailability(
        ProductRoot root,
        IReadOnlyDictionary<Guid, HashSet<Guid>> explodedBundleInStockWarehouses,
        out bool hasNoWarehousesUnrestrictedInStock,
        out HashSet<Guid> inStockWarehouseIds)
    {
        hasNoWarehousesUnrestrictedInStock = false;
        inStockWarehouseIds = [];

        if (root.IsDigitalProduct)
        {
            return;
        }

        var rootWarehouseIds = root.ProductRootWarehouses
            .Select(prw => prw.WarehouseId)
            .Distinct()
            .ToList();

        foreach (var variant in root.Products)
        {
            if (!variant.AvailableForPurchase || !variant.CanPurchase)
            {
                continue;
            }

            if (variant.IsBundle && variant.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents)
            {
                if (explodedBundleInStockWarehouses.TryGetValue(variant.Id, out var bundleWhIds))
                {
                    if (bundleWhIds.Contains(DigitalOnlyBundleSentinel))
                    {
                        hasNoWarehousesUnrestrictedInStock = true;
                    }

                    inStockWarehouseIds.UnionWith(bundleWhIds);
                }

                continue;
            }

            if (variant.ProductWarehouses.Count == 0 && rootWarehouseIds.Count == 0)
            {
                hasNoWarehousesUnrestrictedInStock = true;
                continue;
            }

            var seenWarehouseIds = new HashSet<Guid>();
            foreach (var pw in variant.ProductWarehouses)
            {
                seenWarehouseIds.Add(pw.WarehouseId);
                if (!pw.TrackStock || pw.Stock - pw.ReservedStock > 0)
                {
                    inStockWarehouseIds.Add(pw.WarehouseId);
                }
            }

            foreach (var rootWarehouseId in rootWarehouseIds)
            {
                if (!seenWarehouseIds.Contains(rootWarehouseId))
                {
                    inStockWarehouseIds.Add(rootWarehouseId);
                }
            }
        }
    }

    internal static bool EvaluateInStock(
        bool isDigitalProduct,
        bool hasNoWarehousesUnrestrictedInStock,
        HashSet<Guid> inStockWarehouseIds,
        HashSet<Guid>? allowedWarehouseIds)
    {
        if (isDigitalProduct || inStockWarehouseIds.Contains(DigitalOnlyBundleSentinel))
        {
            return true;
        }

        if (allowedWarehouseIds == null)
        {
            return hasNoWarehousesUnrestrictedInStock || inStockWarehouseIds.Count > 0;
        }

        return allowedWarehouseIds.Count > 0 && inStockWarehouseIds.Overlaps(allowedWarehouseIds);
    }

    internal static bool IsRootInStock(
        ProductRoot root,
        HashSet<Guid>? allowedWarehouseIds,
        IReadOnlyDictionary<Guid, HashSet<Guid>> explodedBundleInStockWarehouses)
    {
        CollectRootAvailability(root, explodedBundleInStockWarehouses, out var hasNoWarehouses, out var inStockWarehouseIds);
        return EvaluateInStock(root.IsDigitalProduct, hasNoWarehouses, inStockWarehouseIds, allowedWarehouseIds);
    }

    internal readonly record struct ProjectedVariantWarehouse(Guid WarehouseId, bool TrackStock, int Stock, int ReservedStock);

    internal readonly record struct ProjectedVariantAvailability(
        Guid VariantId,
        bool AvailableForPurchase,
        bool CanPurchase,
        bool IsBundle,
        BundleFulfilmentMode BundleFulfilmentMode,
        IReadOnlyList<ProjectedVariantWarehouse> Warehouses);

    internal static bool IsProjectedRootInStock(
        bool isDigitalProduct,
        IReadOnlyCollection<Guid> rootWarehouseIds,
        IReadOnlyCollection<ProjectedVariantAvailability> variants,
        HashSet<Guid>? allowedWarehouseIds,
        IReadOnlyDictionary<Guid, HashSet<Guid>> explodedBundleInStockWarehouses)
    {
        if (isDigitalProduct)
        {
            return true;
        }

        var hasNoWarehousesUnrestrictedInStock = false;
        var inStockWarehouseIds = new HashSet<Guid>();

        foreach (var variant in variants)
        {
            if (!variant.AvailableForPurchase || !variant.CanPurchase)
            {
                continue;
            }

            if (variant.IsBundle && variant.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents)
            {
                if (explodedBundleInStockWarehouses.TryGetValue(variant.VariantId, out var bundleWhIds))
                {
                    if (bundleWhIds.Contains(DigitalOnlyBundleSentinel))
                    {
                        hasNoWarehousesUnrestrictedInStock = true;
                    }

                    inStockWarehouseIds.UnionWith(bundleWhIds);
                }

                continue;
            }

            if (variant.Warehouses.Count == 0 && rootWarehouseIds.Count == 0)
            {
                hasNoWarehousesUnrestrictedInStock = true;
                continue;
            }

            var seenWarehouseIds = new HashSet<Guid>();
            foreach (var pw in variant.Warehouses)
            {
                seenWarehouseIds.Add(pw.WarehouseId);
                if (!pw.TrackStock || pw.Stock - pw.ReservedStock > 0)
                {
                    inStockWarehouseIds.Add(pw.WarehouseId);
                }
            }

            foreach (var rootWarehouseId in rootWarehouseIds)
            {
                if (!seenWarehouseIds.Contains(rootWarehouseId))
                {
                    inStockWarehouseIds.Add(rootWarehouseId);
                }
            }
        }

        return EvaluateInStock(isDigitalProduct, hasNoWarehousesUnrestrictedInStock, inStockWarehouseIds, allowedWarehouseIds);
    }

    private static Dictionary<Guid, long> ExpandBundleLeavesMemoized(
        Guid currentId,
        Dictionary<Guid, List<ProductBundleComponent>> componentsByBundle,
        Dictionary<Guid, Dictionary<Guid, long>> memo,
        HashSet<Guid> visiting,
        int depth)
    {
        if (memo.TryGetValue(currentId, out var cached))
        {
            return cached;
        }

        var result = new Dictionary<Guid, long>();
        if (depth >= MaxBundleNestingDepth || !visiting.Add(currentId))
        {
            return result;
        }

        try
        {
            if (!componentsByBundle.TryGetValue(currentId, out var comps))
            {
                return result;
            }

            foreach (var comp in comps)
            {
                long edgeQty = Math.Max(1, comp.Quantity);
                if (comp.ComponentProduct is { IsBundle: true, BundleFulfilmentMode: BundleFulfilmentMode.ExplodeComponents } &&
                    !visiting.Contains(comp.ComponentProductId))
                {
                    var childLeaves = ExpandBundleLeavesMemoized(comp.ComponentProductId, componentsByBundle, memo, visiting, depth + 1);
                    foreach (var (leafId, leafQty) in childLeaves)
                    {
                        var scaled = MultiplySaturating(edgeQty, leafQty);
                        result[leafId] = AddSaturating(result.GetValueOrDefault(leafId), scaled);
                    }
                }
                else
                {
                    result[comp.ComponentProductId] = AddSaturating(result.GetValueOrDefault(comp.ComponentProductId), edgeQty);
                }
            }
        }
        finally
        {
            visiting.Remove(currentId);
        }

        memo[currentId] = result;
        return result;
    }

    private static long MultiplySaturating(long a, long b)
    {
        if (a <= 0 || b <= 0) return 0;
        return a > int.MaxValue / b ? int.MaxValue : a * b;
    }

    private static long AddSaturating(long a, long b)
    {
        var sum = a + b;
        return sum > int.MaxValue || sum < 0 ? int.MaxValue : sum;
    }
}
