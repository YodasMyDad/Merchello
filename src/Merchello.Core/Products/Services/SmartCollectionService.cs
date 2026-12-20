using System.Collections.Concurrent;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Search.Providers.BuiltIn;
using Merchello.Core.Search.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Products.Services;

/// <summary>
/// Materializes automated (Smart) collection memberships into <c>merchelloProductRootCollections</c>,
/// supports live pre-save rule preview, incremental product/stock refresh, and periodic full reconciliation.
/// </summary>
public class SmartCollectionService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ProductCollectionFactory productCollectionFactory,
    ILogger<SmartCollectionService> logger,
    ICacheService? cacheService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    ICurrencyService? currencyService = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IProductBundleService? productBundleService = null,
    IProductSearchService? productSearchService = null) : ISmartCollectionService
{
    private const int MaxSearchIndividualReindexCount = 200;
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> CollectionLocks = new();

    public CollectionRuleValidationResult ValidateRules(IReadOnlyCollection<CollectionRule>? rules) =>
        CollectionRuleEvaluator.ValidateRules(rules);

    public async Task<SmartCollectionPreviewResultDto> PreviewRulesAsync(
        CollectionRuleMatchMode matchMode,
        IReadOnlyCollection<CollectionRule> rules,
        int maxSampleItems = 20,
        CancellationToken cancellationToken = default)
    {
        var validation = CollectionRuleEvaluator.ValidateRules(rules);
        if (!validation.IsValid)
        {
            return new SmartCollectionPreviewResultDto
            {
                MatchingCount = 0,
                SampleProducts = [],
                ValidationErrors = validation.Errors
            };
        }

        var clampedLimit = Math.Clamp(maxSampleItems, 1, 100);
        var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(
            multiStoreService,
            cancellationToken);
        if (allowedProductRootIds is { Count: 0 })
        {
            return new SmartCollectionPreviewResultDto
            {
                MatchingCount = 0,
                SampleProducts = [],
                ValidationErrors = []
            };
        }

        // Align warehouse inventory evaluation with RefreshCollectionAsync / ReconcileAllAutomatedCollectionsAsync
        // (which materialize memberships catalog-wide across all warehouses) while preserving allowedProductRootIds
        // so preview results strictly match what gets persisted for products visible in the active store.
        var snapshots = await LoadProductSnapshotsAsync(
            productRootIds: null,
            allowedProductRootIds: allowedProductRootIds,
            allowedWarehouseIds: null,
            cancellationToken: cancellationToken);

        var utcNow = DateTime.UtcNow;
        var matched = snapshots
            .Where(s => CollectionRuleEvaluator.Evaluate(s, matchMode, rules, utcNow))
            .OrderBy(s => s.RootName ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.ProductRootId)
            .ToList();

        var (currencySymbol, decimalPlaces) = await ResolveCurrencyFormattingAsync(cancellationToken);

        var sample = matched
            .Take(clampedLimit)
            .Select((s, index) => MapSnapshotToCollectionProductItem(s, sortOrder: index, isAutomatic: true, currencySymbol, decimalPlaces, currencyService))
            .ToList();

        return new SmartCollectionPreviewResultDto
        {
            MatchingCount = matched.Count,
            SampleProducts = sample,
            ValidationErrors = []
        };
    }

    public async Task<CrudResult<SmartCollectionRefreshResultDto>> RefreshCollectionAsync(
        Guid collectionId,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<SmartCollectionRefreshResultDto>();
        if (collectionId == Guid.Empty)
        {
            result.AddErrorMessage("Collection ID is required.");
            return result;
        }

        var collectionLock = CollectionLocks.GetOrAdd(collectionId, _ => new SemaphoreSlim(1, 1));
        await collectionLock.WaitAsync(cancellationToken);
        try
        {
            ProductCollection? collection;
            using (var readScope = efCoreScopeProvider.CreateScope())
            {
                collection = await readScope.ExecuteWithContextAsync(async db =>
                    await db.ProductCollections
                        .AsNoTracking()
                        .FirstOrDefaultAsync(c => c.Id == collectionId, cancellationToken));
                readScope.Complete();
            }

            if (collection == null)
            {
                result.AddErrorMessage("Collection not found.");
                return result;
            }

            if (collection.CollectionType != CollectionType.Automated)
            {
                result.AddErrorMessage("Only automated collections can be refreshed.");
                return result;
            }

            var snapshots = await LoadProductSnapshotsAsync(
                productRootIds: null,
                allowedProductRootIds: null,
                allowedWarehouseIds: null,
                cancellationToken: cancellationToken);

            var utcNow = DateTime.UtcNow;
            var matchedRootIds = snapshots
                .Where(s => CollectionRuleEvaluator.Evaluate(s, collection.RuleMatchMode, collection.Rules, utcNow))
                .Select(s => s.ProductRootId)
                .ToHashSet();

            var (addedIds, removedIds, totalCount) = await ApplyCollectionMembershipDiffAsync(
                collectionId,
                matchedRootIds,
                utcNow,
                cancellationToken);

            var changedRootIds = addedIds.Concat(removedIds).Distinct().ToList();
            if (changedRootIds.Count > 0)
            {
                await SyncSearchIndexAsync(changedRootIds, cancellationToken);
                await InvalidateCatalogCacheAsync(cancellationToken, includeSearchTag: true);
            }

            // Scope reported counts to the caller's active store when catalog-restricted
            var allowedProductRootIds = await storeContext.ResolveEffectiveAllowedProductRootIdsAsync(
                multiStoreService,
                cancellationToken);
            var reportedAdded = allowedProductRootIds == null
                ? addedIds.Count
                : addedIds.Count(allowedProductRootIds.Contains);
            var reportedRemoved = allowedProductRootIds == null
                ? removedIds.Count
                : removedIds.Count(allowedProductRootIds.Contains);
            var reportedTotal = allowedProductRootIds == null
                ? totalCount
                : matchedRootIds.Count(allowedProductRootIds.Contains);

            result.ResultObject = new SmartCollectionRefreshResultDto
            {
                CollectionId = collectionId,
                AddedCount = reportedAdded,
                RemovedCount = reportedRemoved,
                TotalProductCount = reportedTotal,
                EvaluatedAtUtc = utcNow
            };
            return result;
        }
        finally
        {
            collectionLock.Release();
        }
    }

    public Task<int> RefreshAutomatedCollectionsForProductAsync(
        Guid productRootId,
        CancellationToken cancellationToken = default)
    {
        if (productRootId == Guid.Empty)
        {
            return Task.FromResult(0);
        }

        return RefreshAutomatedCollectionsForProductsAsync([productRootId], cancellationToken);
    }

    public async Task<int> RefreshAutomatedCollectionsForProductsAsync(
        IEnumerable<Guid> productRootIds,
        CancellationToken cancellationToken = default)
    {
        var distinctRootIds = productRootIds.Where(id => id != Guid.Empty).Distinct().ToList();
        if (distinctRootIds.Count == 0)
        {
            return 0;
        }

        List<Guid> automatedCollectionIds;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            automatedCollectionIds = await readScope.ExecuteWithContextAsync(async db =>
                await db.ProductCollections
                    .AsNoTracking()
                    .Where(c => c.CollectionType == CollectionType.Automated)
                    .Select(c => c.Id)
                    .ToListAsync(cancellationToken));
            readScope.Complete();
        }

        if (automatedCollectionIds.Count == 0)
        {
            return 0;
        }

        var snapshots = await LoadProductSnapshotsAsync(
            productRootIds: distinctRootIds,
            allowedProductRootIds: null,
            allowedWarehouseIds: null,
            cancellationToken: cancellationToken);
        var snapshotById = snapshots.ToDictionary(s => s.ProductRootId);

        var utcNow = DateTime.UtcNow;
        var totalChanges = 0;
        var changedRootIds = new HashSet<Guid>();

        foreach (var collectionId in automatedCollectionIds)
        {
            var collectionLock = CollectionLocks.GetOrAdd(collectionId, _ => new SemaphoreSlim(1, 1));
            await collectionLock.WaitAsync(cancellationToken);
            try
            {
                // Re-read current collection state inside the lock so concurrent rule edits or
                // Automated -> Manual conversions/deletions are never overwritten by stale snapshots.
                ProductCollection? currentCollection;
                using (var refreshReadScope = efCoreScopeProvider.CreateScope())
                {
                    currentCollection = await refreshReadScope.ExecuteWithContextAsync(async db =>
                        await db.ProductCollections
                            .AsNoTracking()
                            .FirstOrDefaultAsync(c => c.Id == collectionId, cancellationToken));
                    refreshReadScope.Complete();
                }

                if (currentCollection == null || currentCollection.CollectionType != CollectionType.Automated)
                {
                    continue;
                }

                var shouldBeMemberIds = new HashSet<Guid>();
                foreach (var rootId in distinctRootIds)
                {
                    if (snapshotById.TryGetValue(rootId, out var snapshot) &&
                        CollectionRuleEvaluator.Evaluate(snapshot, currentCollection.RuleMatchMode, currentCollection.Rules, utcNow))
                    {
                        shouldBeMemberIds.Add(rootId);
                    }
                }

                int changed;
                List<Guid> mutatedIds;
                using (var writeScope = efCoreScopeProvider.CreateScope())
                {
                    (changed, mutatedIds) = await writeScope.ExecuteWriteWithContextAsync(async db =>
                    {
                        var trackedCollection = await db.ProductCollections
                            .FirstOrDefaultAsync(c => c.Id == collectionId, cancellationToken);
                        if (trackedCollection == null || trackedCollection.CollectionType != CollectionType.Automated)
                        {
                            return (0, new List<Guid>());
                        }

                        var existingRows = await db.ProductRootCollections
                            .Where(prc => prc.CollectionId == collectionId &&
                                          distinctRootIds.Contains(prc.ProductRootId))
                            .ToListAsync(cancellationToken);

                        var existingByRoot = existingRows.ToDictionary(r => r.ProductRootId);
                        var delta = 0;
                        var touched = new List<Guid>();

                        // Remove rows that no longer match
                        foreach (var row in existingRows)
                        {
                            if (!shouldBeMemberIds.Contains(row.ProductRootId))
                            {
                                db.ProductRootCollections.Remove(row);
                                touched.Add(row.ProductRootId);
                                delta++;
                            }
                            else if (!row.IsAutomatic)
                            {
                                row.IsAutomatic = true;
                                delta++;
                            }
                        }

                        // Append newly matching rows after existing max sort order
                        var toAdd = shouldBeMemberIds.Where(id => !existingByRoot.ContainsKey(id)).ToList();
                        if (toAdd.Count > 0)
                        {
                            var existingSortOrders = await db.ProductRootCollections
                                .AsNoTracking()
                                .Where(prc => prc.CollectionId == collectionId)
                                .Select(prc => prc.SortOrder)
                                .ToListAsync(cancellationToken);
                            var nextSort = existingSortOrders.Count > 0 ? existingSortOrders.Max() + 1 : 0;

                            foreach (var rootId in toAdd)
                            {
                                db.ProductRootCollections.Add(productCollectionFactory.CreateMembership(
                                    collectionId,
                                    rootId,
                                    sortOrder: nextSort++,
                                    isAutomatic: true));
                                touched.Add(rootId);
                                delta++;
                            }
                        }

                        if (delta > 0)
                        {
                            trackedCollection.LastEvaluatedAtUtc = utcNow;
                            await db.SaveChangesAsync(cancellationToken);
                        }

                        return (delta, touched);
                    }, cancellationToken);
                    writeScope.Complete();
                }

                totalChanges += changed;
                foreach (var id in mutatedIds)
                {
                    changedRootIds.Add(id);
                }
            }
            finally
            {
                collectionLock.Release();
            }
        }

        if (totalChanges > 0)
        {
            await SyncSearchIndexAsync(changedRootIds, cancellationToken);
            await InvalidateCatalogCacheAsync(cancellationToken, includeSearchTag: true);
        }

        return totalChanges;
    }

    public async Task<int> ReconcileAllAutomatedCollectionsAsync(CancellationToken cancellationToken = default)
    {
        List<Guid> automatedCollectionIds;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            automatedCollectionIds = await readScope.ExecuteWithContextAsync(async db =>
                await db.ProductCollections
                    .AsNoTracking()
                    .Where(c => c.CollectionType == CollectionType.Automated)
                    .Select(c => c.Id)
                    .ToListAsync(cancellationToken));
            readScope.Complete();
        }

        if (automatedCollectionIds.Count == 0)
        {
            return 0;
        }

        var snapshots = await LoadProductSnapshotsAsync(
            productRootIds: null,
            allowedProductRootIds: null,
            allowedWarehouseIds: null,
            cancellationToken: cancellationToken);

        var utcNow = DateTime.UtcNow;
        var totalChanges = 0;
        var changedRootIds = new HashSet<Guid>();

        foreach (var collectionId in automatedCollectionIds)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var collectionLock = CollectionLocks.GetOrAdd(collectionId, _ => new SemaphoreSlim(1, 1));
            await collectionLock.WaitAsync(cancellationToken);
            try
            {
                ProductCollection? currentCollection;
                using (var refreshReadScope = efCoreScopeProvider.CreateScope())
                {
                    currentCollection = await refreshReadScope.ExecuteWithContextAsync(async db =>
                        await db.ProductCollections
                            .AsNoTracking()
                            .FirstOrDefaultAsync(c => c.Id == collectionId, cancellationToken));
                    refreshReadScope.Complete();
                }

                if (currentCollection == null || currentCollection.CollectionType != CollectionType.Automated)
                {
                    continue;
                }

                var matchedRootIds = snapshots
                    .Where(s => CollectionRuleEvaluator.Evaluate(s, currentCollection.RuleMatchMode, currentCollection.Rules, utcNow))
                    .Select(s => s.ProductRootId)
                    .ToHashSet();

                var (addedIds, removedIds, _) = await ApplyCollectionMembershipDiffAsync(
                    collectionId,
                    matchedRootIds,
                    utcNow,
                    cancellationToken);

                totalChanges += addedIds.Count + removedIds.Count;
                foreach (var id in addedIds)
                {
                    changedRootIds.Add(id);
                }

                foreach (var id in removedIds)
                {
                    changedRootIds.Add(id);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(
                    ex,
                    "Error reconciling automated collection {CollectionId}.",
                    collectionId);
            }
            finally
            {
                collectionLock.Release();
            }
        }

        if (totalChanges > 0)
        {
            await SyncSearchIndexAsync(changedRootIds, cancellationToken);
            await InvalidateCatalogCacheAsync(cancellationToken, includeSearchTag: true);
        }

        return totalChanges;
    }

    private async Task<(List<Guid> AddedIds, List<Guid> RemovedIds, int TotalCount)> ApplyCollectionMembershipDiffAsync(
        Guid collectionId,
        HashSet<Guid> matchedRootIds,
        DateTime utcNow,
        CancellationToken cancellationToken)
    {
        using var writeScope = efCoreScopeProvider.CreateScope();
        var counts = await writeScope.ExecuteWriteWithContextAsync(async db =>
        {
            var trackedCollection = await db.ProductCollections
                .FirstOrDefaultAsync(c => c.Id == collectionId, cancellationToken);
            if (trackedCollection == null || trackedCollection.CollectionType != CollectionType.Automated)
            {
                return (new List<Guid>(), new List<Guid>(), 0);
            }

            var existingRows = await db.ProductRootCollections
                .Where(prc => prc.CollectionId == collectionId)
                .ToListAsync(cancellationToken);

            var existingByRoot = existingRows.ToDictionary(r => r.ProductRootId);
            var addedIds = new List<Guid>();
            var removedIds = new List<Guid>();

            foreach (var row in existingRows)
            {
                if (!matchedRootIds.Contains(row.ProductRootId))
                {
                    db.ProductRootCollections.Remove(row);
                    removedIds.Add(row.ProductRootId);
                }
                else if (!row.IsAutomatic)
                {
                    row.IsAutomatic = true;
                }
            }

            var survivingMaxSort = existingRows
                .Where(r => matchedRootIds.Contains(r.ProductRootId))
                .Select(r => r.SortOrder)
                .DefaultIfEmpty(-1)
                .Max();
            var nextSort = survivingMaxSort + 1;

            foreach (var rootId in matchedRootIds.OrderBy(id => id))
            {
                if (!existingByRoot.ContainsKey(rootId))
                {
                    db.ProductRootCollections.Add(productCollectionFactory.CreateMembership(
                        collectionId,
                        rootId,
                        sortOrder: nextSort++,
                        isAutomatic: true));
                    addedIds.Add(rootId);
                }
            }

            trackedCollection.LastEvaluatedAtUtc = utcNow;
            await db.SaveChangesAsync(cancellationToken);

            return (addedIds, removedIds, matchedRootIds.Count);
        }, cancellationToken);
        writeScope.Complete();

        return counts;
    }

    private async Task<List<SmartCollectionProductSnapshot>> LoadProductSnapshotsAsync(
        List<Guid>? productRootIds,
        HashSet<Guid>? allowedProductRootIds,
        HashSet<Guid>? allowedWarehouseIds,
        CancellationToken cancellationToken)
    {
        _ = productBundleService; // Preserved in constructor signature for non-breaking DI compatibility

        using var readScope = efCoreScopeProvider.CreateScope();
        var snapshots = await readScope.ExecuteWithContextAsync(async db =>
        {
            IQueryable<ProductRoot> rootQuery = db.RootProducts.AsNoTracking();
            if (productRootIds is { Count: > 0 })
            {
                rootQuery = rootQuery.Where(pr => productRootIds.Contains(pr.Id));
            }

            if (allowedProductRootIds != null)
            {
                var allowedList = allowedProductRootIds.ToList();
                rootQuery = rootQuery.Where(pr => allowedList.Contains(pr.Id));
            }

            var roots = await rootQuery
                .Select(pr => new
                {
                    pr.Id,
                    pr.RootName,
                    pr.RootUrl,
                    pr.Vendor,
                    pr.Status,
                    pr.IsDigitalProduct,
                    pr.ProductTypeId,
                    ProductTypeName = pr.ProductType != null ? pr.ProductType.Name : null,
                    ProductTypeAlias = pr.ProductType != null ? pr.ProductType.Alias : null,
                    pr.RootImages
                })
                .ToListAsync(cancellationToken);

            if (roots.Count == 0)
            {
                return new List<SmartCollectionProductSnapshot>();
            }

            var loadedRootIds = roots.Select(r => r.Id).ToList();

            var tagRows = await QueryInChunksAsync(
                loadedRootIds,
                chunk => db.ProductRootTags
                    .AsNoTracking()
                    .Where(prt => chunk.Contains(prt.ProductRootId) && prt.ProductTag != null)
                    .Select(prt => new { prt.ProductRootId, TagName = prt.ProductTag.Name })
                    .ToListAsync(cancellationToken));

            var tagsByRoot = tagRows
                .GroupBy(t => t.ProductRootId)
                .ToDictionary(g => g.Key, g => g.Select(x => x.TagName).Distinct(StringComparer.OrdinalIgnoreCase).ToList());

            var rootWarehouseRows = await QueryInChunksAsync(
                loadedRootIds,
                chunk => db.ProductRootWarehouses
                    .AsNoTracking()
                    .Where(prw => chunk.Contains(prw.ProductRootId))
                    .Select(prw => new { prw.ProductRootId, prw.WarehouseId })
                    .ToListAsync(cancellationToken));
            var rootWarehousesByRoot = rootWarehouseRows
                .GroupBy(x => x.ProductRootId)
                .ToDictionary(g => g.Key, g => g.Select(x => x.WarehouseId).Distinct().ToList());

            var variantRows = await QueryInChunksAsync(
                loadedRootIds,
                chunk => db.Products
                    .AsNoTracking()
                    .Where(p => chunk.Contains(p.ProductRootId))
                    .Select(p => new
                    {
                        p.Id,
                        p.ProductRootId,
                        p.Sku,
                        p.Default,
                        p.Price,
                        p.PreviousPrice,
                        p.OnSale,
                        p.SaleStartUtc,
                        p.SaleEndUtc,
                        p.AvailableForPurchase,
                        p.CanPurchase,
                        p.DateCreated,
                        p.IsBundle,
                        p.BundleFulfilmentMode,
                        p.Images
                    })
                    .ToListAsync(cancellationToken));

            var variantIds = variantRows.Select(v => v.Id).Distinct().ToList();
            var variantWarehouseRows = await QueryInChunksAsync(
                variantIds,
                chunk => db.ProductWarehouses
                    .AsNoTracking()
                    .Where(pw => chunk.Contains(pw.ProductId))
                    .Select(pw => new { pw.ProductId, pw.WarehouseId, pw.TrackStock, pw.Stock, pw.ReservedStock })
                    .ToListAsync(cancellationToken));
            var warehousesByVariant = variantWarehouseRows
                .GroupBy(x => x.ProductId)
                .ToDictionary(
                    g => g.Key,
                    g => (IReadOnlyList<SearchBundleAvailabilityHelper.ProjectedVariantWarehouse>)g
                        .Select(x => new SearchBundleAvailabilityHelper.ProjectedVariantWarehouse(
                            x.WarehouseId,
                            x.TrackStock,
                            x.Stock,
                            x.ReservedStock))
                        .ToList());

            var explodeVariantIds = variantRows
                .Where(v => v.IsBundle && v.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents)
                .Select(v => v.Id)
                .Distinct()
                .ToList();
            var explodedBundleInStockWarehouses = explodeVariantIds.Count > 0
                ? await SearchBundleAvailabilityHelper.ComputeExplodedBundleInStockWarehousesAsync(
                    db,
                    explodeVariantIds,
                    cancellationToken)
                : new Dictionary<Guid, HashSet<Guid>>();

            var variantsByRoot = variantRows
                .GroupBy(v => v.ProductRootId)
                .ToDictionary(g => g.Key, g => g.ToList());

            return roots.Select(r =>
            {
                var rawVariants = variantsByRoot.GetValueOrDefault(r.Id) ?? [];
                var rootWarehouses = rootWarehousesByRoot.GetValueOrDefault(r.Id) ?? [];
                var projectedVariants = rawVariants
                    .Select(v => new SearchBundleAvailabilityHelper.ProjectedVariantAvailability(
                        v.Id,
                        v.AvailableForPurchase,
                        v.CanPurchase,
                        v.IsBundle,
                        v.BundleFulfilmentMode,
                        warehousesByVariant.GetValueOrDefault(v.Id) ?? []))
                    .ToList();

                var isInStock = SearchBundleAvailabilityHelper.IsProjectedRootInStock(
                    r.IsDigitalProduct,
                    rootWarehouses,
                    projectedVariants,
                    allowedWarehouseIds,
                    explodedBundleInStockWarehouses);

                var variantSnapshots = rawVariants
                    .Select(v =>
                    {
                        var whs = warehousesByVariant.GetValueOrDefault(v.Id) ?? [];
                        var hasRegularStock = SearchBundleAvailabilityHelper.IsProjectedRootInStock(
                            r.IsDigitalProduct,
                            rootWarehouses,
                            [new SearchBundleAvailabilityHelper.ProjectedVariantAvailability(
                                v.Id,
                                true,
                                true,
                                v.IsBundle,
                                v.BundleFulfilmentMode,
                                whs)],
                            allowedWarehouseIds,
                            explodedBundleInStockWarehouses);

                        var effectiveSale = ProductSalePricingExtensions.GetEffectiveSalePricing(
                            v.Price, v.OnSale, v.PreviousPrice, v.SaleStartUtc, v.SaleEndUtc, DateTime.UtcNow);
                        return new SmartCollectionVariantSnapshot
                        {
                            VariantId = v.Id,
                            Sku = v.Sku,
                            IsDefault = v.Default,
                            Price = effectiveSale.EffectivePrice,
                            PreviousPrice = effectiveSale.CompareAtPrice,
                            OnSale = effectiveSale.IsOnSale,
                            AvailableForPurchase = v.AvailableForPurchase,
                            CanPurchase = v.CanPurchase,
                            DateCreated = v.DateCreated,
                            IsBundle = v.IsBundle,
                            BundleFulfilmentMode = v.BundleFulfilmentMode,
                            HasRegularStock = hasRegularStock,
                            PrimaryImage = v.Images.FirstOrDefault()
                        };
                    })
                    .ToList();

                return new SmartCollectionProductSnapshot
                {
                    ProductRootId = r.Id,
                    RootName = r.RootName,
                    RootUrl = r.RootUrl,
                    Vendor = r.Vendor,
                    Status = r.Status,
                    IsDigitalProduct = r.IsDigitalProduct,
                    ProductTypeId = r.ProductTypeId,
                    ProductTypeName = r.ProductTypeName,
                    ProductTypeAlias = r.ProductTypeAlias,
                    PrimaryRootImage = r.RootImages.FirstOrDefault(),
                    Tags = tagsByRoot.GetValueOrDefault(r.Id) ?? [],
                    Variants = variantSnapshots,
                    IsInStock = isInStock
                };
            }).ToList();
        });
        readScope.Complete();

        return snapshots;
    }

    private async Task<(string Symbol, int DecimalPlaces)> ResolveCurrencyFormattingAsync(CancellationToken ct)
    {
        var currencyCode = "USD";
        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
            if (!string.IsNullOrWhiteSpace(runtime.Merchello.StoreCurrencyCode))
            {
                currencyCode = runtime.Merchello.StoreCurrencyCode;
            }
        }

        if (currencyService != null)
        {
            var info = currencyService.GetCurrency(currencyCode);
            return (info.Symbol, info.DecimalPlaces);
        }

        return ("$", 2);
    }

    internal static CollectionProductItemDto MapSnapshotToCollectionProductItem(
        SmartCollectionProductSnapshot snapshot,
        int sortOrder,
        bool isAutomatic,
        string currencySymbol,
        int decimalPlaces,
        ICurrencyService? formatter = null)
    {
        var defaultVariant = snapshot.Variants.FirstOrDefault(v => v.IsDefault) ?? snapshot.Variants.FirstOrDefault();
        var minPrice = snapshot.Variants.Count > 0 ? snapshot.Variants.Min(v => v.Price) : 0m;
        var maxPrice = snapshot.Variants.Count > 0 ? snapshot.Variants.Max(v => v.Price) : 0m;
        var onSale = snapshot.Variants.Any(v => v.OnSale);
        var imageUrl = snapshot.PrimaryRootImage ?? defaultVariant?.PrimaryImage;

        string FormatPrice(decimal amount) => formatter != null
            ? formatter.FormatWithSymbol(amount, currencySymbol, decimalPlaces)
            : $"{currencySymbol}{amount.ToString($"F{decimalPlaces}", System.Globalization.CultureInfo.InvariantCulture)}";

        var formattedRange = minPrice == maxPrice
            ? FormatPrice(minPrice)
            : $"{FormatPrice(minPrice)} – {FormatPrice(maxPrice)}";

        var (statusLabel, statusCssClass) = snapshot.Status switch
        {
            ProductStatus.Draft => ("Draft", "draft"),
            ProductStatus.Archived => ("Archived", "archived"),
            _ => ("Active", "active")
        };

        return new CollectionProductItemDto
        {
            ProductRootId = snapshot.ProductRootId,
            RootName = snapshot.RootName ?? string.Empty,
            RootUrl = snapshot.RootUrl,
            Sku = defaultVariant?.Sku,
            ImageUrl = imageUrl,
            MinPrice = minPrice,
            MaxPrice = maxPrice,
            FormattedPriceRange = formattedRange,
            Status = snapshot.Status,
            StatusLabel = statusLabel,
            StatusCssClass = statusCssClass,
            Vendor = snapshot.Vendor,
            ProductTypeName = snapshot.ProductTypeName,
            VariantCount = snapshot.Variants.Count,
            InStock = snapshot.IsInStock,
            OnSale = onSale,
            SortOrder = sortOrder,
            IsAutomatic = isAutomatic
        };
    }

    private async Task SyncSearchIndexAsync(
        IReadOnlyCollection<Guid> productRootIds,
        CancellationToken cancellationToken)
    {
        if (productSearchService == null || productRootIds.Count == 0)
        {
            return;
        }

        try
        {
            var distinctIds = productRootIds.Where(id => id != Guid.Empty).Distinct().ToList();
            if (distinctIds.Count == 0)
            {
                return;
            }

            if (distinctIds.Count > MaxSearchIndividualReindexCount)
            {
                await productSearchService.RebuildIndexAsync(cancellationToken);
                return;
            }

            foreach (var rootId in distinctIds)
            {
                await productSearchService.IndexProductAsync(rootId, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to synchronize search index after smart collection refresh.");
        }
    }

    private async Task InvalidateCatalogCacheAsync(
        CancellationToken cancellationToken,
        bool includeSearchTag = false)
    {
        if (cacheService == null)
        {
            return;
        }

        try
        {
            await cacheService.RemoveByTagAsync(Constants.CacheTags.Catalog, cancellationToken);
            if (includeSearchTag)
            {
                await cacheService.RemoveByTagAsync(Constants.CacheTags.Search, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to invalidate catalog cache after smart collection update.");
        }
    }

    private static async Task<List<TResult>> QueryInChunksAsync<TResult>(
        List<Guid> ids,
        Func<List<Guid>, Task<List<TResult>>> queryChunk)
    {
        if (ids.Count <= 500)
        {
            return await queryChunk(ids);
        }

        var results = new List<TResult>();
        foreach (var chunk in ids.Chunk(500))
        {
            results.AddRange(await queryChunk([.. chunk]));
        }

        return results;
    }
}
