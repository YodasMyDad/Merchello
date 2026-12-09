using Merchello.Core.Data;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Products.Services;

public class ProductBundleService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ProductBundleFactory bundleFactory) : IProductBundleService
{
    public async Task<ProductBundleConfigDto?> GetBundleConfigAsync(
        Guid productId,
        Guid? warehouseId = null,
        CancellationToken ct = default)
    {
        if (productId == Guid.Empty) return null;

        Product? product;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            product = await scope.ExecuteWithContextAsync(async db =>
                await db.Products
                    .AsNoTracking()
                    .Include(p => p.BundleComponents)
                        .ThenInclude(c => c.ComponentProduct)
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(p => p.Id == productId, ct));
            scope.Complete();
        }

        if (product == null) return null;

        var components = product.BundleComponents
            .OrderBy(c => c.SortOrder)
            .ThenBy(c => c.ComponentProduct?.Sku)
            .Select(c => new ProductBundleComponentDto
            {
                Id = c.Id,
                BundleProductId = c.BundleProductId,
                ComponentProductId = c.ComponentProductId,
                ComponentName = c.ComponentProduct?.Name ?? string.Empty,
                ComponentSku = c.ComponentProduct?.Sku ?? string.Empty,
                ComponentPrice = c.ComponentProduct?.Price ?? 0m,
                ComponentCostOfGoods = c.ComponentProduct?.CostOfGoods ?? 0m,
                Quantity = c.Quantity,
                IsOptional = c.IsOptional,
                PriceAdjustment = c.PriceAdjustment,
                SortOrder = c.SortOrder
            })
            .ToList();

        var cogs = product.IsBundle && product.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents
            ? await CalculateBundleCogsAsync(productId, ct)
            : components
                .Where(c => !c.IsOptional)
                .Sum(c => c.ComponentCostOfGoods * c.Quantity);

        int? computedStock = null;
        if (product.IsBundle && product.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents && warehouseId.HasValue)
        {
            computedStock = await CalculateBundleAvailableStockAsync(productId, warehouseId.Value, ct);
        }

        return new ProductBundleConfigDto
        {
            ProductId = product.Id,
            IsBundle = product.IsBundle,
            FulfilmentMode = product.BundleFulfilmentMode,
            ComputedComponentCogs = cogs,
            ComputedAvailableStock = computedStock,
            Components = components
        };
    }

    public async Task<CrudResult<ProductBundleConfigDto>> SaveBundleConfigAsync(
        Guid productId,
        SaveProductBundleConfigDto dto,
        CancellationToken ct = default)
    {
        var result = new CrudResult<ProductBundleConfigDto>();
        if (productId == Guid.Empty)
        {
            result.AddErrorMessage("ProductId is required.");
            return result;
        }

        var normalizedInputs = (dto.Components ?? [])
            .Where(c => c.ComponentProductId != Guid.Empty && c.Quantity > 0)
            .GroupBy(c => c.ComponentProductId)
            .Select((g, idx) =>
            {
                var first = g.First();
                return new ProductBundleComponentInputDto
                {
                    ComponentProductId = g.Key,
                    Quantity = g.Sum(x => x.Quantity),
                    IsOptional = first.IsOptional,
                    PriceAdjustment = first.PriceAdjustment,
                    SortOrder = first.SortOrder != 0 ? first.SortOrder : idx
                };
            })
            .ToList();

        if (normalizedInputs.Any(c => c.ComponentProductId == productId))
        {
            result.AddErrorMessage("A bundle cannot contain itself as a component.");
            return result;
        }

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var ok = await scope.ExecuteWithContextAsync(async db =>
            {
                var product = await db.Products
                    .Include(p => p.BundleComponents)
                    .FirstOrDefaultAsync(p => p.Id == productId, ct);
                if (product == null)
                {
                    result.AddErrorMessage("Product not found.");
                    return false;
                }

                if (normalizedInputs.Count > 0)
                {
                    var componentIds = normalizedInputs.Select(c => c.ComponentProductId).ToList();
                    var existingComponents = await db.Products
                        .AsNoTracking()
                        .Where(p => componentIds.Contains(p.Id))
                        .ToListAsync(ct);

                    if (existingComponents.Count != componentIds.Count)
                    {
                        result.AddErrorMessage("One or more bundle component products were not found.");
                        return false;
                    }

                    // Guard against circular bundle graphs (A -> B -> A)
                    if (await WouldCreateCycleAsync(db, productId, componentIds, ct))
                    {
                        result.AddErrorMessage("Circular bundle dependency detected: a component references this bundle.");
                        return false;
                    }
                }

                product.IsBundle = dto.IsBundle;
                product.BundleFulfilmentMode = dto.FulfilmentMode;

                if (product.BundleComponents.Count > 0)
                {
                    db.ProductBundleComponents.RemoveRange(product.BundleComponents);
                }

                foreach (var comp in normalizedInputs)
                {
                    db.ProductBundleComponents.Add(bundleFactory.CreateComponent(
                        productId,
                        comp.ComponentProductId,
                        comp.Quantity,
                        comp.IsOptional,
                        comp.PriceAdjustment,
                        comp.SortOrder));
                }

                product.DateUpdated = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);

                // Roll up recursive leaf component COGS onto bundle when ExplodeComponents is active
                if (dto.IsBundle && dto.FulfilmentMode == BundleFulfilmentMode.ExplodeComponents)
                {
                    var leafQuantities = await ResolveLeafComponentQuantitiesAsync(db, productId, 1, ct);
                    if (leafQuantities.Count > 0)
                    {
                        var leafIds = leafQuantities.Keys.ToList();
                        var costMap = await db.Products
                            .AsNoTracking()
                            .Where(p => leafIds.Contains(p.Id))
                            .ToDictionaryAsync(p => p.Id, p => p.CostOfGoods, ct);
                        product.CostOfGoods = leafQuantities.Sum(kvp => costMap.GetValueOrDefault(kvp.Key, 0m) * kvp.Value);
                    }
                    else
                    {
                        product.CostOfGoods = 0m;
                    }

                    await db.SaveChangesAsync(ct);
                }

                return true;
            });

            if (!ok) return result;
            scope.Complete();
        }

        result.ResultObject = await GetBundleConfigAsync(productId, ct: ct);
        return result;
    }

    public Task<int> CalculateBundleAvailableStockAsync(
        Guid bundleProductId,
        Guid warehouseId,
        CancellationToken ct = default) =>
        CalculateBundleAvailableStockAsync(bundleProductId, warehouseId, alreadyAllocatedComponentStock: null, ct);

    public Task<int> CalculateBundleAvailableStockAsync(
        Guid bundleProductId,
        Guid warehouseId,
        IReadOnlyDictionary<(Guid ProductId, Guid WarehouseId), int>? alreadyAllocatedComponentStock,
        CancellationToken ct = default) =>
        CalculateBundleAvailableStockAsync(
            bundleProductId,
            warehouseId,
            alreadyAllocatedComponentStock,
            releasableComponentReservations: null,
            ct);

    public async Task<int> CalculateBundleAvailableStockAsync(
        Guid bundleProductId,
        Guid warehouseId,
        IReadOnlyDictionary<(Guid ProductId, Guid WarehouseId), int>? alreadyAllocatedComponentStock,
        IReadOnlyDictionary<(Guid ProductId, Guid WarehouseId), int>? releasableComponentReservations,
        CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var available = await scope.ExecuteWithContextAsync(async db =>
        {
            var leafQuantities = await ResolveLeafComponentQuantitiesAsync(db, bundleProductId, 1, ct);
            if (leafQuantities.Count == 0)
            {
                return 0;
            }

            var compIds = leafQuantities.Keys.ToList();
            var stockRows = await db.ProductWarehouses
                .AsNoTracking()
                .Where(pw => pw.WarehouseId == warehouseId && compIds.Contains(pw.ProductId))
                .ToDictionaryAsync(pw => pw.ProductId, ct);

            var floorMin = int.MaxValue;
            foreach (var (compId, requiredPerBundle) in leafQuantities)
            {
                if (!stockRows.TryGetValue(compId, out var pw))
                {
                    return 0;
                }

                if (!pw.TrackStock)
                {
                    continue;
                }

                var releasableOffset = releasableComponentReservations != null &&
                    releasableComponentReservations.TryGetValue((compId, warehouseId), out var rel)
                    ? Math.Max(0, rel)
                    : 0;
                var effectiveReserved = Math.Max(0, pw.ReservedStock - releasableOffset);
                var alreadyAllocated = alreadyAllocatedComponentStock != null &&
                    alreadyAllocatedComponentStock.TryGetValue((compId, warehouseId), out var allocated)
                    ? Math.Max(0, allocated)
                    : 0;
                var compAvail = Math.Max(0, pw.Stock - effectiveReserved - alreadyAllocated);
                var kitsPossible = compAvail / Math.Max(1, requiredPerBundle);
                if (kitsPossible < floorMin)
                {
                    floorMin = kitsPossible;
                }
            }

            return floorMin;
        });
        scope.Complete();
        return available;
    }

    public async Task<decimal> CalculateBundleCogsAsync(Guid bundleProductId, CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var cogs = await scope.ExecuteWithContextAsync(async db =>
        {
            var leafQuantities = await ResolveLeafComponentQuantitiesAsync(db, bundleProductId, 1, ct);
            if (leafQuantities.Count == 0)
            {
                return 0m;
            }

            var ids = leafQuantities.Keys.ToList();
            var costs = await db.Products
                .AsNoTracking()
                .Where(p => ids.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, p => p.CostOfGoods, ct);
            return leafQuantities.Sum(kvp => costs.GetValueOrDefault(kvp.Key, 0m) * kvp.Value);
        });
        scope.Complete();
        return cogs;
    }

    public async Task<List<BundleExplosionLine>> ExplodeBundleAsync(
        Guid bundleProductId,
        int bundleQuantity,
        CancellationToken ct = default)
    {
        if (bundleProductId == Guid.Empty || bundleQuantity <= 0)
        {
            return [];
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var lines = await scope.ExecuteWithContextAsync(async db =>
        {
            var rootProduct = await db.Products
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == bundleProductId, ct);

            if (rootProduct is not { IsBundle: true, BundleFulfilmentMode: BundleFulfilmentMode.ExplodeComponents })
            {
                return [];
            }

            var leafQuantities = await ResolveLeafComponentQuantitiesAsync(db, bundleProductId, 1, ct);
            if (leafQuantities.Count == 0)
            {
                return [];
            }

            var leafIds = leafQuantities.Keys.ToList();
            var leafProducts = await db.Products
                .AsNoTracking()
                .Where(p => leafIds.Contains(p.Id))
                .ToDictionaryAsync(p => p.Id, ct);

            return leafQuantities
                .Where(kvp => leafProducts.ContainsKey(kvp.Key))
                .OrderBy(kvp => leafProducts[kvp.Key].Sku, StringComparer.OrdinalIgnoreCase)
                .Select(kvp =>
                {
                    var prod = leafProducts[kvp.Key];
                    var perBundle = Math.Max(1, kvp.Value);
                    return new BundleExplosionLine(
                        BundleProductId: bundleProductId,
                        ComponentProductId: prod.Id,
                        ComponentSku: prod.Sku ?? string.Empty,
                        ComponentName: prod.Name ?? string.Empty,
                        ComponentQuantityPerBundle: perBundle,
                        TotalQuantity: perBundle * bundleQuantity,
                        UnitCostOfGoods: prod.CostOfGoods);
                })
                .ToList();
        });
        scope.Complete();
        return lines;
    }

    private static async Task<Dictionary<Guid, int>> ResolveLeafComponentQuantitiesAsync(
        MerchelloDbContext db,
        Guid bundleProductId,
        int multiplier,
        CancellationToken ct)
    {
        var leafTotals = new Dictionary<Guid, int>();
        var queue = new Queue<(Guid ProductId, int Multiplier, HashSet<Guid> Path)>();
        queue.Enqueue((bundleProductId, Math.Max(1, multiplier), [bundleProductId]));

        const int maxDepthNodes = 256;
        var expandedCount = 0;

        while (queue.Count > 0 && expandedCount < maxDepthNodes)
        {
            var (currentId, currentMultiplier, path) = queue.Dequeue();
            expandedCount++;

            var comps = await db.ProductBundleComponents
                .AsNoTracking()
                .Include(c => c.ComponentProduct)
                .Where(c => c.BundleProductId == currentId && !c.IsOptional && c.Quantity > 0)
                .OrderBy(c => c.SortOrder)
                .ToListAsync(ct);

            foreach (var comp in comps)
            {
                var nextQty = Math.Max(1, comp.Quantity) * currentMultiplier;
                if (comp.ComponentProduct is { IsBundle: true, BundleFulfilmentMode: BundleFulfilmentMode.ExplodeComponents } &&
                    !path.Contains(comp.ComponentProductId))
                {
                    var nextPath = new HashSet<Guid>(path) { comp.ComponentProductId };
                    queue.Enqueue((comp.ComponentProductId, nextQty, nextPath));
                }
                else
                {
                    leafTotals[comp.ComponentProductId] = leafTotals.GetValueOrDefault(comp.ComponentProductId) + nextQty;
                }
            }
        }

        return leafTotals;
    }

    private static async Task<bool> WouldCreateCycleAsync(
        MerchelloDbContext db,
        Guid targetBundleId,
        List<Guid> initialComponentIds,
        CancellationToken ct)
    {
        var visited = new HashSet<Guid> { targetBundleId };
        var queue = new Queue<Guid>(initialComponentIds);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!visited.Add(current))
            {
                if (current == targetBundleId) return true;
                continue;
            }

            var childIds = await db.ProductBundleComponents
                .AsNoTracking()
                .Where(c => c.BundleProductId == current)
                .Select(c => c.ComponentProductId)
                .ToListAsync(ct);

            foreach (var childId in childIds)
            {
                if (childId == targetBundleId) return true;
                queue.Enqueue(childId);
            }
        }

        return false;
    }
}
