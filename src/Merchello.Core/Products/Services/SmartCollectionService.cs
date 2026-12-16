using System.Collections.Concurrent;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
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
    IProductBundleService? productBundleService = null) : ISmartCollectionService
{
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

        var snapshots = await LoadProductSnapshotsAsync(
            productRootIds: null,
            allowedProductRootIds: allowedProductRootIds,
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
                cancellationToken: cancellationToken);

            var utcNow = DateTime.UtcNow;
            var matchedRootIds = snapshots
                .Where(s => CollectionRuleEvaluator.Evaluate(s, collection.RuleMatchMode, collection.Rules, utcNow))
                .Select(s => s.ProductRootId)
                .ToHashSet();

            var (added, removed, totalCount) = await ApplyCollectionMembershipDiffAsync(
                collectionId,
                matchedRootIds,
                utcNow,
                cancellationToken);

            if (added > 0 || removed > 0)
            {
                await InvalidateCatalogCacheAsync(cancellationToken);
            }

            result.ResultObject = new SmartCollectionRefreshResultDto
            {
                CollectionId = collectionId,
                AddedCount = added,
                RemovedCount = removed,
                TotalProductCount = totalCount,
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

        List<ProductCollection> automatedCollections;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            automatedCollections = await readScope.ExecuteWithContextAsync(async db =>
                await db.ProductCollections
                    .AsNoTracking()
                    .Where(c => c.CollectionType == CollectionType.Automated)
                    .ToListAsync(cancellationToken));
            readScope.Complete();
        }

        if (automatedCollections.Count == 0)
        {
            return 0;
        }

        var snapshots = await LoadProductSnapshotsAsync(
            productRootIds: distinctRootIds,
            allowedProductRootIds: null,
            cancellationToken: cancellationToken);
        var snapshotById = snapshots.ToDictionary(s => s.ProductRootId);

        var utcNow = DateTime.UtcNow;
        var totalChanges = 0;

        foreach (var collection in automatedCollections)
        {
            var collectionLock = CollectionLocks.GetOrAdd(collection.Id, _ => new SemaphoreSlim(1, 1));
            await collectionLock.WaitAsync(cancellationToken);
            try
            {
                var shouldBeMemberIds = new HashSet<Guid>();
                foreach (var rootId in distinctRootIds)
                {
                    if (snapshotById.TryGetValue(rootId, out var snapshot) &&
                        CollectionRuleEvaluator.Evaluate(snapshot, collection.RuleMatchMode, collection.Rules, utcNow))
                    {
                        shouldBeMemberIds.Add(rootId);
                    }
                }

                var changed = 0;
                using (var writeScope = efCoreScopeProvider.CreateScope())
                {
                    changed = await writeScope.ExecuteWriteWithContextAsync(async db =>
                    {
                        var existingRows = await db.ProductRootCollections
                            .Where(prc => prc.CollectionId == collection.Id &&
                                          distinctRootIds.Contains(prc.ProductRootId))
                            .ToListAsync(cancellationToken);

                        var existingByRoot = existingRows.ToDictionary(r => r.ProductRootId);
                        var delta = 0;

                        // Remove rows that no longer match
                        foreach (var row in existingRows)
                        {
                            if (!shouldBeMemberIds.Contains(row.ProductRootId))
                            {
                                db.ProductRootCollections.Remove(row);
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
                                .Where(prc => prc.CollectionId == collection.Id)
                                .Select(prc => prc.SortOrder)
                                .ToListAsync(cancellationToken);
                            var nextSort = existingSortOrders.Count > 0 ? existingSortOrders.Max() + 1 : 0;

                            foreach (var rootId in toAdd)
                            {
                                db.ProductRootCollections.Add(productCollectionFactory.CreateMembership(
                                    collection.Id,
                                    rootId,
                                    sortOrder: nextSort++,
                                    isAutomatic: true));
                                delta++;
                            }
                        }

                        if (delta > 0)
                        {
                            var trackedCollection = await db.ProductCollections
                                .FirstOrDefaultAsync(c => c.Id == collection.Id, cancellationToken);
                            if (trackedCollection != null)
                            {
                                trackedCollection.LastEvaluatedAtUtc = utcNow;
                            }

                            await db.SaveChangesAsync(cancellationToken);
                        }

                        return delta;
                    }, cancellationToken);
                    writeScope.Complete();
                }

                totalChanges += changed;
            }
            finally
            {
                collectionLock.Release();
            }
        }

        if (totalChanges > 0)
        {
            await InvalidateCatalogCacheAsync(cancellationToken);
        }

        return totalChanges;
    }

    public async Task<int> ReconcileAllAutomatedCollectionsAsync(CancellationToken cancellationToken = default)
    {
        List<ProductCollection> automatedCollections;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            automatedCollections = await readScope.ExecuteWithContextAsync(async db =>
                await db.ProductCollections
                    .AsNoTracking()
                    .Where(c => c.CollectionType == CollectionType.Automated)
                    .ToListAsync(cancellationToken));
            readScope.Complete();
        }

        if (automatedCollections.Count == 0)
        {
            return 0;
        }

        var snapshots = await LoadProductSnapshotsAsync(
            productRootIds: null,
            allowedProductRootIds: null,
            cancellationToken: cancellationToken);

        var utcNow = DateTime.UtcNow;
        var totalChanges = 0;

        foreach (var collection in automatedCollections)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var collectionLock = CollectionLocks.GetOrAdd(collection.Id, _ => new SemaphoreSlim(1, 1));
            await collectionLock.WaitAsync(cancellationToken);
            try
            {
                var matchedRootIds = snapshots
                    .Where(s => CollectionRuleEvaluator.Evaluate(s, collection.RuleMatchMode, collection.Rules, utcNow))
                    .Select(s => s.ProductRootId)
                    .ToHashSet();

                var (added, removed, _) = await ApplyCollectionMembershipDiffAsync(
                    collection.Id,
                    matchedRootIds,
                    utcNow,
                    cancellationToken);

                totalChanges += added + removed;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(
                    ex,
                    "Error reconciling automated collection {CollectionId} ({CollectionName}).",
                    collection.Id,
                    collection.Name);
            }
            finally
            {
                collectionLock.Release();
            }
        }

        if (totalChanges > 0)
        {
            await InvalidateCatalogCacheAsync(cancellationToken);
        }

        return totalChanges;
    }

    private async Task<(int Added, int Removed, int TotalCount)> ApplyCollectionMembershipDiffAsync(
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
                return (0, 0, 0);
            }

            var existingRows = await db.ProductRootCollections
                .Where(prc => prc.CollectionId == collectionId)
                .ToListAsync(cancellationToken);

            var existingByRoot = existingRows.ToDictionary(r => r.ProductRootId);
            var added = 0;
            var removed = 0;

            foreach (var row in existingRows)
            {
                if (!matchedRootIds.Contains(row.ProductRootId))
                {
                    db.ProductRootCollections.Remove(row);
                    removed++;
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
                    added++;
                }
            }

            trackedCollection.LastEvaluatedAtUtc = utcNow;
            await db.SaveChangesAsync(cancellationToken);

            return (added, removed, matchedRootIds.Count);
        }, cancellationToken);
        writeScope.Complete();

        return counts;
    }

    private async Task<List<SmartCollectionProductSnapshot>> LoadProductSnapshotsAsync(
        List<Guid>? productRootIds,
        HashSet<Guid>? allowedProductRootIds,
        CancellationToken cancellationToken)
    {
        List<SmartCollectionProductSnapshot> snapshots;
        Dictionary<Guid, List<Guid>> bundleWarehousesByRoot = [];
        Dictionary<Guid, List<Guid>> bundleWarehousesByVariant = [];
        var hasExplodeBundles = false;

        // Phase 1: Short read scope with minimal scalar projections (no SQLite Min/Max in EF projections)
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            (snapshots, hasExplodeBundles, bundleWarehousesByRoot, bundleWarehousesByVariant) =
                await readScope.ExecuteWithContextAsync(async db =>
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
                        return (
                            new List<SmartCollectionProductSnapshot>(),
                            false,
                            new Dictionary<Guid, List<Guid>>(),
                            new Dictionary<Guid, List<Guid>>());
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
                                p.AvailableForPurchase,
                                p.CanPurchase,
                                p.DateCreated,
                                p.IsBundle,
                                p.BundleFulfilmentMode,
                                p.Images,
                                HasRegularStock = !p.ProductWarehouses.Any(pw => pw.TrackStock) ||
                                                  p.ProductWarehouses.Any(pw => pw.TrackStock && pw.Stock > pw.ReservedStock)
                            })
                            .ToListAsync(cancellationToken));

                    var variantsByRoot = variantRows
                        .GroupBy(v => v.ProductRootId)
                        .ToDictionary(
                            g => g.Key,
                            g => g.Select(v => new SmartCollectionVariantSnapshot
                            {
                                VariantId = v.Id,
                                Sku = v.Sku,
                                IsDefault = v.Default,
                                Price = v.Price,
                                PreviousPrice = v.PreviousPrice,
                                OnSale = v.OnSale,
                                AvailableForPurchase = v.AvailableForPurchase,
                                CanPurchase = v.CanPurchase,
                                DateCreated = v.DateCreated,
                                IsBundle = v.IsBundle,
                                BundleFulfilmentMode = v.BundleFulfilmentMode,
                                HasRegularStock = v.HasRegularStock,
                                PrimaryImage = v.Images.FirstOrDefault()
                            }).ToList());

                    var explodeVariants = variantRows
                        .Where(v => v.IsBundle && v.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents)
                        .ToList();
                    var anyExplode = productBundleService != null && explodeVariants.Count > 0;

                    var rootWhMap = new Dictionary<Guid, List<Guid>>();
                    var varWhMap = new Dictionary<Guid, List<Guid>>();
                    if (anyExplode)
                    {
                        var explodeRootIds = explodeVariants.Select(v => v.ProductRootId).Distinct().ToList();
                        var explodeVariantIds = explodeVariants.Select(v => v.Id).Distinct().ToList();

                        var rootWhRows = await QueryInChunksAsync(
                            explodeRootIds,
                            chunk => db.ProductRootWarehouses
                                .AsNoTracking()
                                .Where(prw => chunk.Contains(prw.ProductRootId))
                                .Select(prw => new { prw.ProductRootId, prw.WarehouseId })
                                .ToListAsync(cancellationToken));
                        foreach (var grp in rootWhRows.GroupBy(x => x.ProductRootId))
                        {
                            rootWhMap[grp.Key] = grp.Select(x => x.WarehouseId).Distinct().ToList();
                        }

                        var varWhRows = await QueryInChunksAsync(
                            explodeVariantIds,
                            chunk => db.ProductWarehouses
                                .AsNoTracking()
                                .Where(pw => chunk.Contains(pw.ProductId))
                                .Select(pw => new { pw.ProductId, pw.WarehouseId })
                                .ToListAsync(cancellationToken));
                        foreach (var grp in varWhRows.GroupBy(x => x.ProductId))
                        {
                            varWhMap[grp.Key] = grp.Select(x => x.WarehouseId).Distinct().ToList();
                        }
                    }

                    var built = roots.Select(r =>
                    {
                        var rootVariants = variantsByRoot.GetValueOrDefault(r.Id) ?? [];
                        var regularInStock = r.IsDigitalProduct ||
                            rootVariants.Any(v => v.AvailableForPurchase && v.CanPurchase && v.HasRegularStock &&
                                                  !(v.IsBundle && v.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents));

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
                            Variants = rootVariants,
                            IsInStock = regularInStock
                        };
                    }).ToList();

                    return (built, anyExplode, rootWhMap, varWhMap);
                });
            readScope.Complete();
        }

        // Phase 2: Outside any EFCoreScope, evaluate explode-component bundle stock if needed
        if (hasExplodeBundles && productBundleService != null)
        {
            foreach (var snapshot in snapshots)
            {
                if (snapshot.IsInStock)
                {
                    continue;
                }

                foreach (var variant in snapshot.Variants)
                {
                    if (!variant.AvailableForPurchase ||
                        !variant.CanPurchase ||
                        !variant.IsBundle ||
                        variant.BundleFulfilmentMode != BundleFulfilmentMode.ExplodeComponents)
                    {
                        continue;
                    }

                    var warehouseIds = new HashSet<Guid>();
                    if (bundleWarehousesByRoot.TryGetValue(snapshot.ProductRootId, out var rWh))
                    {
                        warehouseIds.UnionWith(rWh);
                    }
                    if (bundleWarehousesByVariant.TryGetValue(variant.VariantId, out var vWh))
                    {
                        warehouseIds.UnionWith(vWh);
                    }

                    foreach (var whId in warehouseIds)
                    {
                        var available = await productBundleService.CalculateBundleAvailableStockAsync(
                            variant.VariantId,
                            whId,
                            cancellationToken);
                        if (available > 0)
                        {
                            snapshot.IsInStock = true;
                            break;
                        }
                    }

                    if (snapshot.IsInStock)
                    {
                        break;
                    }
                }
            }
        }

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
        var onSale = snapshot.Variants.Any(v => v.OnSale || (v.PreviousPrice.HasValue && v.PreviousPrice.Value > v.Price));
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

    private async Task InvalidateCatalogCacheAsync(CancellationToken cancellationToken)
    {
        if (cacheService == null)
        {
            return;
        }

        try
        {
            await cacheService.RemoveByTagAsync(Constants.CacheTags.Catalog, cancellationToken);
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
