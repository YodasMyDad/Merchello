using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Product;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Products.Services;

public class ProductBundleService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ProductBundleFactory bundleFactory,
    IMerchelloNotificationPublisher? notificationPublisher = null,
    ICacheService? cacheService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    ILogger<ProductBundleService>? logger = null) : IProductBundleService
{
    internal const int MaxBundleNestingDepth = 16;
    private const int MaxGraphNodes = 2048;
    public async Task<ProductBundleConfigDto?> GetBundleConfigAsync(
        Guid productId,
        Guid? warehouseId = null,
        CancellationToken ct = default)
    {
        if (productId == Guid.Empty) return null;

        var configs = await GetBundleConfigsAsync([productId], warehouseId, ct);
        return configs.GetValueOrDefault(productId);
    }

    public async Task<Dictionary<Guid, ProductBundleConfigDto>> GetBundleConfigsAsync(
        IReadOnlyCollection<Guid> productIds,
        Guid? warehouseId = null,
        CancellationToken ct = default)
    {
        var results = new Dictionary<Guid, ProductBundleConfigDto>();
        var distinctIds = productIds.Where(id => id != Guid.Empty).Distinct().ToList();
        if (distinctIds.Count == 0) return results;

        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);
        if (allowedProductRootIds is { Count: 0 }) return results;

        var allowedWarehouseIds = await storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, ct);

        List<Product> products;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            products = await scope.ExecuteWithContextAsync(async db =>
                await db.Products
                    .AsNoTracking()
                    .Include(p => p.BundleComponents)
                        .ThenInclude(c => c.ComponentProduct)
                            .ThenInclude(cp => cp!.ProductRoot)
                    .Include(p => p.BundleComponents)
                        .ThenInclude(c => c.ComponentProduct)
                            .ThenInclude(cp => cp!.ProductWarehouses)
                    .AsSplitQuery()
                    .Where(p => distinctIds.Contains(p.Id))
                    .ToListAsync(ct));
            scope.Complete();
        }

        foreach (var product in products)
        {
            if (allowedProductRootIds != null && !allowedProductRootIds.Contains(product.ProductRootId))
            {
                continue;
            }

            var visibleComponents = allowedProductRootIds == null
                ? product.BundleComponents
                : product.BundleComponents
                    .Where(c => c.ComponentProduct != null && allowedProductRootIds.Contains(c.ComponentProduct.ProductRootId))
                    .ToList();

            var components = visibleComponents
                .OrderBy(c => c.SortOrder)
                .ThenBy(c => c.ComponentProduct?.Sku)
                .Select(c =>
                {
                    var cp = c.ComponentProduct;
                    var cpRoot = cp?.ProductRoot;
                    var isPublished = cpRoot == null || cpRoot.IsCurrentlyPublished();
                    string? componentUrl = null;
                    if (cp != null && cpRoot != null && isPublished && !string.IsNullOrWhiteSpace(cpRoot.RootUrl))
                    {
                        var rootSlug = cpRoot.RootUrl.Trim('/');
                        componentUrl = !string.IsNullOrWhiteSpace(cp.Url) && !cp.Default
                            ? $"/{rootSlug}/{cp.Url.Trim('/')}"
                            : $"/{rootSlug}";
                    }

                    var componentImageUrl = cp?.Images.FirstOrDefault() ?? cpRoot?.RootImages.FirstOrDefault();
                    var componentAvailable = cp != null && cp.AvailableForPurchase && cp.CanPurchase && isPublished;
                    var componentInStock = ComputeComponentInStock(cp, cpRoot, c.Quantity, componentAvailable, allowedWarehouseIds);

                    return new ProductBundleComponentDto
                    {
                        Id = c.Id,
                        BundleProductId = c.BundleProductId,
                        ComponentProductId = c.ComponentProductId,
                        ComponentName = cp?.Name ?? string.Empty,
                        ComponentProductRootName = cpRoot?.RootName,
                        ComponentSku = cp?.Sku ?? string.Empty,
                        ComponentProductUrl = componentUrl,
                        ComponentImageUrl = componentImageUrl,
                        ComponentAvailableForPurchase = componentAvailable,
                        ComponentInStock = componentInStock,
                        ComponentPrice = cp?.GetEffectiveSalePricing().EffectivePrice ?? 0m,
                        ComponentCostOfGoods = cp?.CostOfGoods ?? 0m,
                        Quantity = c.Quantity,
                        IsOptional = c.IsOptional,
                        PriceAdjustment = c.PriceAdjustment,
                        SortOrder = c.SortOrder
                    };
                })
                .ToList();

            var cogs = product.IsBundle && product.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents
                ? await CalculateBundleCogsAsync(product.Id, ct)
                : components
                    .Where(c => !c.IsOptional)
                    .Sum(c => c.ComponentCostOfGoods * c.Quantity);

            int? computedStock = null;
            if (product.IsBundle &&
                product.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents &&
                warehouseId.HasValue &&
                (allowedWarehouseIds == null || allowedWarehouseIds.Contains(warehouseId.Value)))
            {
                computedStock = await CalculateBundleAvailableStockAsync(product.Id, warehouseId.Value, ct);
            }

            results[product.Id] = new ProductBundleConfigDto
            {
                ProductId = product.Id,
                IsBundle = product.IsBundle,
                FulfilmentMode = product.BundleFulfilmentMode,
                ComputedComponentCogs = cogs,
                ComputedAvailableStock = computedStock,
                Components = components,
                HiddenComponentCount = product.BundleComponents.Count - components.Count
            };
        }

        return results;
    }

    private static bool ComputeComponentInStock(
        Product? cp,
        ProductRoot? cpRoot,
        int requiredQuantity,
        bool isAvailable,
        HashSet<Guid>? allowedWarehouseIds)
    {
        if (!isAvailable || cp == null)
        {
            return false;
        }

        if (cpRoot?.IsDigitalProduct == true)
        {
            return true;
        }

        var required = Math.Max(1, requiredQuantity);
        var warehouses = allowedWarehouseIds == null
            ? cp.ProductWarehouses.ToList()
            : cp.ProductWarehouses.Where(pw => allowedWarehouseIds.Contains(pw.WarehouseId)).ToList();

        if (warehouses.Count == 0)
        {
            // Checkout only sells from a warehouse with a stock record.
            return false;
        }

        var tracked = warehouses.Where(pw => pw.TrackStock).ToList();
        if (tracked.Count == 0)
        {
            return true;
        }

        var totalAvailable = tracked.Sum(pw => Math.Max(0, pw.Stock - pw.ReservedStock));
        if (totalAvailable >= required)
        {
            return true;
        }

        return tracked.Any(pw =>
            pw.AllowBackorder &&
            (!pw.BackorderLimit.HasValue || (pw.Stock + pw.BackorderLimit.Value - pw.ReservedStock) >= required));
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

        if (!Enum.IsDefined(dto.FulfilmentMode))
        {
            result.AddErrorMessage("Unsupported bundle fulfilment mode.");
            return result;
        }

        List<ProductBundleComponentInputDto> normalizedInputs;
        try
        {
            normalizedInputs = (dto.Components ?? [])
                .Where(c => c.ComponentProductId != Guid.Empty && c.Quantity > 0)
                .GroupBy(c => c.ComponentProductId)
                .Select((g, idx) =>
                {
                    var first = g.First();
                    var summedQty = 0L;
                    foreach (var item in g)
                    {
                        summedQty = checked(summedQty + item.Quantity);
                    }

                    return new ProductBundleComponentInputDto
                    {
                        ComponentProductId = g.Key,
                        Quantity = checked((int)summedQty),
                        IsOptional = first.IsOptional,
                        PriceAdjustment = first.PriceAdjustment,
                        SortOrder = first.SortOrder != 0 ? first.SortOrder : idx
                    };
                })
                .ToList();
        }
        catch (OverflowException)
        {
            result.AddErrorMessage("Bundle component quantity exceeds the maximum supported integer value.");
            return result;
        }

        if (normalizedInputs.Any(c => c.ComponentProductId == productId))
        {
            result.AddErrorMessage("A bundle cannot contain itself as a component.");
            return result;
        }

        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);
        if (allowedProductRootIds is { Count: 0 })
        {
            result.AddErrorMessage("Product not found.");
            return result;
        }

        ProductRoot? savedProductRoot = null;
        await RetryAsync(SaveOnceAsync, "Saving a bundle");
        if (savedProductRoot == null)
        {
            return result;
        }

        if (cacheService != null)
        {
            await cacheService.RemoveByTagAsync(Constants.CacheTags.Catalog, ct);
            await cacheService.RemoveByTagAsync(Constants.CacheTags.Search, ct);
        }

        if (notificationPublisher != null)
        {
            await notificationPublisher.PublishAsync(new ProductSavedNotification(savedProductRoot), ct);
        }

        // On SQL Server this read can lose to somebody who saves the cost of a component. The bundle is already saved.
        await RetryAsync(async () => result.ResultObject = await GetBundleConfigAsync(productId, ct: ct), "Reading a saved bundle");
        return result;

        Task RetryAsync(Func<Task> operation, string name) => TransientDatabaseRetry.ExecuteAsync(
            operation, logger ?? NullLogger<ProductBundleService>.Instance, name, ct, retriesSqliteLocks: false);

        async Task SaveOnceAsync()
        {
            result.Messages.Clear();
            savedProductRoot = null;
            ProductRoot? productRoot = null;
            using var scope = efCoreScopeProvider.CreateScope();
            var ok = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                await BundleCostRollup.LockAsync(db, productId, normalizedInputs.Select(c => c.ComponentProductId), ct);

                var product = await db.Products
                    .Include(p => p.ProductRoot)
                    .Include(p => p.BundleComponents)
                    .FirstOrDefaultAsync(p => p.Id == productId, ct);
                if (product == null ||
                    (allowedProductRootIds != null && !allowedProductRootIds.Contains(product.ProductRootId)))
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

                    if (existingComponents.Count != componentIds.Count ||
                        (allowedProductRootIds != null && existingComponents.Any(c => !allowedProductRootIds.Contains(c.ProductRootId))))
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

                if (dto is { IsBundle: true, FulfilmentMode: BundleFulfilmentMode.ExplodeComponents } &&
                    product is not { IsBundle: true, BundleFulfilmentMode: BundleFulfilmentMode.ExplodeComponents } &&
                    await FindUseOfOwnStockAsync(db, productId, ct) is { } use)
                {
                    result.AddErrorMessage(
                        $"This product cannot become a bundle with separate parts yet, because {use}. That holds stock of the product itself, " +
                        "which such a bundle does not use. Finish or cancel it first, or make a new product for the bundle.");
                    return false;
                }

                product.IsBundle = dto.IsBundle;
                product.BundleFulfilmentMode = dto.FulfilmentMode;

                // All stores share the bundle. Whoever saves it in this store has not seen the parts it does not list.
                var hiddenIds = await FindPartsOutsideStoreAsync(db, product, allowedProductRootIds, ct);
                db.ProductBundleComponents.RemoveRange(
                    product.BundleComponents.Where(c => !hiddenIds.Contains(c.ComponentProductId)).ToList());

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

                // Validate DAG depth & overflow before committing the transaction
                if (dto.IsBundle && dto.FulfilmentMode == BundleFulfilmentMode.ExplodeComponents)
                {
                    Dictionary<Guid, int> leafQuantities;
                    try
                    {
                        leafQuantities = await ResolveLeafComponentQuantitiesAsync(db, productId, 1, ct);
                    }
                    catch (OverflowException)
                    {
                        result.AddErrorMessage("Nested bundle component quantities overflow the maximum supported quantity.");
                        return false;
                    }
                    catch (InvalidOperationException ex)
                    {
                        result.AddErrorMessage(ex.Message);
                        return false;
                    }

                    if (leafQuantities.Count == 0)
                    {
                        product.CostOfGoods = 0m;
                        await db.SaveChangesAsync(ct);
                    }
                }

                // Sums the component costs for this bundle and for every bundle that contains it.
                await BundleCostRollup.RefreshAsync(db, productId, ct);

                productRoot = product.ProductRoot;
                return true;
            });

            if (ok)
            {
                scope.Complete();
                savedProductRoot = productRoot;
            }
        }
    }

    /// <summary>
    /// What still counts on the stock of the product itself, or null. The orders of an exploded bundle remember its parts,
    /// but an order of any other product does not say that it was no such bundle.
    /// </summary>
    private static async Task<string?> FindUseOfOwnStockAsync(MerchelloDbContext db, Guid productId, CancellationToken ct)
    {
        var openOrders = (await db.Orders
                .AsNoTracking()
                .Where(order => order.Status != OrderStatus.Shipped &&
                                order.Status != OrderStatus.Completed &&
                                order.Status != OrderStatus.Cancelled &&
                                !order.Invoice!.IsDeleted &&
                                order.LineItems!.Any(line =>
                                    line.ProductId == productId &&
                                    line.Quantity > 0 &&
                                    line.LineItemType != LineItemType.Custom &&
                                    line.LineItemType != LineItemType.GiftCard))
                .Select(order => order.ExtendedData)
                .ToListAsync(ct))
            .Count(data => !OrderBundles.Read(data).ContainsKey(productId));
        if (openOrders > 0)
        {
            return openOrders == 1 ? "it is on 1 open order" : $"it is on {openOrders} open orders";
        }

        return await db.ProductWarehouses.AnyAsync(stock => stock.ProductId == productId && stock.ReservedStock > 0, ct)
            ? "some of it is reserved, for example for a draft order"
            : null;
    }

    private static async Task<HashSet<Guid>> FindPartsOutsideStoreAsync(
        MerchelloDbContext db,
        Product bundle,
        HashSet<Guid>? allowedProductRootIds,
        CancellationToken ct)
    {
        if (allowedProductRootIds == null || bundle.BundleComponents.Count == 0)
        {
            return [];
        }

        var partIds = bundle.BundleComponents.Select(c => c.ComponentProductId).ToList();
        var parts = await db.Products
            .Where(p => partIds.Contains(p.Id))
            .Select(p => new { p.Id, p.ProductRootId })
            .ToListAsync(ct);
        return parts.Where(part => !allowedProductRootIds.Contains(part.ProductRootId)).Select(part => part.Id).ToHashSet();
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
        var capacity = await CalculateBundleStockCapacityAsync(
            bundleProductId,
            warehouseId,
            alreadyAllocatedComponentStock,
            releasableComponentReservations,
            ct);
        return capacity.ImmediateAvailable;
    }

    public async Task<BundleStockCapacity> CalculateBundleStockCapacityAsync(
        Guid bundleProductId,
        Guid warehouseId,
        IReadOnlyDictionary<(Guid ProductId, Guid WarehouseId), int>? alreadyAllocatedComponentStock = null,
        IReadOnlyDictionary<(Guid ProductId, Guid WarehouseId), int>? releasableComponentReservations = null,
        CancellationToken ct = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var capacity = await scope.ExecuteWithContextAsync(async db =>
        {
            var leafQuantities = await ResolveLeafComponentQuantitiesAsync(db, bundleProductId, 1, ct);
            if (leafQuantities.Count == 0)
            {
                return new BundleStockCapacity(0, false, 0);
            }

            var digitalParts = await BundlePhysicalParts.LoadDigitalIdsAsync(db, leafQuantities.Keys, ct);
            leafQuantities = BundlePhysicalParts.Of(bundleProductId, leafQuantities, digitalParts);

            var compIds = leafQuantities.Keys.ToList();
            var stockRows = await db.ProductWarehouses
                .AsNoTracking()
                .Where(pw => pw.WarehouseId == warehouseId && compIds.Contains(pw.ProductId))
                .ToDictionaryAsync(pw => pw.ProductId, ct);

            var immediateFloor = int.MaxValue;
            int? maxOrderableFloor = null;
            var anyTrackedAllowsBackorder = false;

            foreach (var (compId, requiredPerBundle) in leafQuantities)
            {
                if (!stockRows.TryGetValue(compId, out var pw))
                {
                    return new BundleStockCapacity(0, false, 0);
                }

                if (!pw.TrackStock)
                {
                    continue;
                }

                var req = Math.Max(1, requiredPerBundle);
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
                var kitsImmediate = compAvail / req;
                if (kitsImmediate < immediateFloor)
                {
                    immediateFloor = kitsImmediate;
                }

                if (!pw.AllowBackorder)
                {
                    maxOrderableFloor = maxOrderableFloor.HasValue
                        ? Math.Min(maxOrderableFloor.Value, kitsImmediate)
                        : kitsImmediate;
                }
                else
                {
                    anyTrackedAllowsBackorder = true;
                    if (pw.BackorderLimit.HasValue)
                    {
                        var reservable = (long)pw.Stock + pw.BackorderLimit.Value - effectiveReserved - alreadyAllocated;
                        var kitsWithBackorder = reservable <= 0
                            ? 0
                            : (int)Math.Min(int.MaxValue, reservable / req);
                        maxOrderableFloor = maxOrderableFloor.HasValue
                            ? Math.Min(maxOrderableFloor.Value, kitsWithBackorder)
                            : kitsWithBackorder;
                    }
                }
            }

            if (immediateFloor == int.MaxValue)
            {
                return new BundleStockCapacity(int.MaxValue, false, null);
            }

            var allowsBackorder = anyTrackedAllowsBackorder &&
                (!maxOrderableFloor.HasValue || maxOrderableFloor.Value > immediateFloor);
            return new BundleStockCapacity(immediateFloor, allowsBackorder, maxOrderableFloor);
        });
        scope.Complete();
        return capacity ?? new BundleStockCapacity(0, false, 0);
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
                    var totalQuantity = checked(perBundle * bundleQuantity);
                    return new BundleExplosionLine(
                        BundleProductId: bundleProductId,
                        ComponentProductId: prod.Id,
                        ComponentSku: prod.Sku ?? string.Empty,
                        ComponentName: prod.Name ?? string.Empty,
                        ComponentQuantityPerBundle: perBundle,
                        TotalQuantity: totalQuantity,
                        UnitCostOfGoods: prod.CostOfGoods);
                })
                .ToList();
        });
        scope.Complete();
        return lines;
    }

    /// <summary>
    /// Memoized DAG leaf resolution: visits each distinct bundle node at most once so diamond DAGs
    /// never suffer exponential path explosion or silent truncation, and uses checked arithmetic
    /// to reject integer overflows explicitly.
    /// </summary>
    internal static async Task<Dictionary<Guid, int>> ResolveLeafComponentQuantitiesAsync(
        MerchelloDbContext db,
        Guid bundleProductId,
        int multiplier,
        CancellationToken ct)
    {
        // Step 1: Discover all reachable ExplodeComponents bundle nodes via BFS (unique nodes only)
        var adjacency = new Dictionary<Guid, List<(Guid ComponentProductId, int Quantity, bool IsExplodedSubBundle)>>();
        var discovered = new HashSet<Guid> { bundleProductId };
        var frontier = new Queue<(Guid NodeId, int Depth)>();
        frontier.Enqueue((bundleProductId, 0));

        while (frontier.Count > 0)
        {
            var (currentId, depth) = frontier.Dequeue();
            if (depth > MaxBundleNestingDepth)
            {
                throw new InvalidOperationException($"Bundle nesting depth exceeds the maximum allowed depth of {MaxBundleNestingDepth}.");
            }

            if (adjacency.Count >= MaxGraphNodes)
            {
                throw new InvalidOperationException($"Bundle graph exceeds the maximum supported size of {MaxGraphNodes} unique nodes.");
            }

            var comps = await db.ProductBundleComponents
                .AsNoTracking()
                .Include(c => c.ComponentProduct)
                .Where(c => c.BundleProductId == currentId && !c.IsOptional && c.Quantity > 0)
                .OrderBy(c => c.SortOrder)
                .ToListAsync(ct);

            var edges = new List<(Guid ComponentProductId, int Quantity, bool IsExplodedSubBundle)>(comps.Count);
            foreach (var comp in comps)
            {
                var isExplodedSubBundle = comp.ComponentProduct is
                {
                    IsBundle: true,
                    BundleFulfilmentMode: BundleFulfilmentMode.ExplodeComponents
                };

                edges.Add((comp.ComponentProductId, Math.Max(1, comp.Quantity), isExplodedSubBundle));
                if (isExplodedSubBundle && discovered.Add(comp.ComponentProductId))
                {
                    frontier.Enqueue((comp.ComponentProductId, depth + 1));
                }
            }

            adjacency[currentId] = edges;
        }

        return AddUpLeafQuantities(bundleProductId, adjacency, multiplier);
    }

    /// <summary>
    /// Step 2: Memoized DFS aggregation with cycle protection and checked arithmetic
    /// </summary>
    internal static Dictionary<Guid, int> AddUpLeafQuantities(
        Guid bundleProductId,
        IReadOnlyDictionary<Guid, List<(Guid ComponentProductId, int Quantity, bool IsExplodedSubBundle)>> adjacency,
        int multiplier)
    {
        var memo = new Dictionary<Guid, Dictionary<Guid, long>>();
        var visiting = new HashSet<Guid>();

        Dictionary<Guid, long> ComputeLeaves(Guid nodeId)
        {
            if (memo.TryGetValue(nodeId, out var cached))
            {
                return cached;
            }

            if (!visiting.Add(nodeId))
            {
                throw new InvalidOperationException("Circular bundle dependency detected during bundle expansion.");
            }

            var leaves = new Dictionary<Guid, long>();
            if (adjacency.TryGetValue(nodeId, out var edges))
            {
                foreach (var (compId, qty, isExplodedSubBundle) in edges)
                {
                    if (isExplodedSubBundle)
                    {
                        var childLeaves = ComputeLeaves(compId);
                        foreach (var (leafId, leafQty) in childLeaves)
                        {
                            var added = checked(leafQty * qty);
                            leaves[leafId] = checked(leaves.GetValueOrDefault(leafId) + added);
                        }
                    }
                    else
                    {
                        leaves[compId] = checked(leaves.GetValueOrDefault(compId) + qty);
                    }
                }
            }

            visiting.Remove(nodeId);
            memo[nodeId] = leaves;
            return leaves;
        }

        var rawLeaves = ComputeLeaves(bundleProductId);
        var scale = Math.Max(1, multiplier);
        var result = new Dictionary<Guid, int>(rawLeaves.Count);
        foreach (var (leafId, qty) in rawLeaves)
        {
            var scaled = checked(qty * scale);
            result[leafId] = checked((int)scaled);
        }

        return result;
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
