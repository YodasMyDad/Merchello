using System.Collections.Concurrent;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Product;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Search.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Products.Services;

/// <summary>
/// Cluster-safe background job that automatically transitions scheduled products:
/// Draft -> Active when <see cref="ProductRoot.PublishAtUtc"/> arrives, Active -> Archived when <see cref="ProductRoot.UnpublishAtUtc"/> passes,
/// and indexes future-scheduled Active products when their <see cref="ProductRoot.PublishAtUtc"/> passes (P5.3).
/// </summary>
public class ProductPublishingScheduleJob(
    IServiceScopeFactory serviceScopeFactory,
    IRuntimeState runtimeState,
    IServerRoleAccessor serverRoleAccessor,
    ISeedDataInstallationState seedDataInstallationState,
    ILogger<ProductPublishingScheduleJob> logger) : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(1);
    private readonly ConcurrentDictionary<Guid, DateTime> _indexedScheduledActiveRoots = new();
    private readonly ConcurrentDictionary<Guid, ProductSaleScheduleStatus> _observedSaleStatuses = new();

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        HostedServiceRuntimeGate.RunIsolatedAsync(ExecuteCoreAsync, stoppingToken);

    private async Task ExecuteCoreAsync(CancellationToken stoppingToken)
    {
        if (!await HostedServiceRuntimeGate.WaitForSchedulingNodeAsync(
                runtimeState,
                serverRoleAccessor,
                logger,
                nameof(ProductPublishingScheduleJob),
                stoppingToken))
        {
            return;
        }

        try
        {
            await Task.Delay(InitialDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        using var timer = new PeriodicTimer(PollInterval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!seedDataInstallationState.IsInstalling &&
                    HostedServiceRuntimeGate.ShouldExecuteTick(serverRoleAccessor, logger, nameof(ProductPublishingScheduleJob)))
                {
                    await ProcessScheduledTransitionsAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (IsDatabaseNotReadyException(ex))
            {
                logger.LogDebug(ex, "Database not ready yet, skipping scheduled product publishing check.");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error while running ProductPublishingScheduleJob.");
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken))
                {
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    internal static bool IsDatabaseNotReadyException(Exception ex)
    {
        var msg = ex.ToString();
        return msg.Contains("no such table", StringComparison.OrdinalIgnoreCase) ||
               msg.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Executes one pass of scheduled product publish/unpublish transitions. Exposed for direct deterministic testing.
    /// </summary>
    public async Task<int> ProcessScheduledTransitionsAsync(CancellationToken ct = default)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var efCoreScopeProvider = scope.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var cacheService = scope.ServiceProvider.GetService<ICacheService>();
        var notificationPublisher = scope.ServiceProvider.GetService<IMerchelloNotificationPublisher>();
        var storeContext = scope.ServiceProvider.GetService<IStoreContext>();

        var nowUtc = DateTime.UtcNow;

        var (publishedRoots, archivedRoots) =
            await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(async () =>
            {
                List<ProductRoot> published = [];
                List<ProductRoot> archived = [];

                // Step 1: Lightweight read-only check so idle ticks never acquire a SQLite write lock.
                bool hasPendingTransitions;
                using (var checkScope = efCoreScopeProvider.CreateScope())
                {
                    hasPendingTransitions = await checkScope.ExecuteWithContextAsync(async db =>
                        await db.RootProducts
                            .AsNoTracking()
                            .AnyAsync(p =>
                                (p.Status == ProductStatus.Draft &&
                                 p.PublishAtUtc.HasValue &&
                                 p.PublishAtUtc.Value <= nowUtc &&
                                 (!p.UnpublishAtUtc.HasValue || p.UnpublishAtUtc.Value > nowUtc)) ||
                                (p.Status == ProductStatus.Active &&
                                 p.UnpublishAtUtc.HasValue &&
                                 p.UnpublishAtUtc.Value <= nowUtc),
                                ct));
                    checkScope.Complete();
                }

                // Step 2: Open a write scope ONLY when scheduled publish/archive transitions are actually due.
                if (hasPendingTransitions)
                {
                    using var writeScope = efCoreScopeProvider.CreateScope();
                    await writeScope.ExecuteWriteWithContextAsync(async db =>
                    {
                        var toPublish = await db.RootProducts
                            .Where(p => p.Status == ProductStatus.Draft &&
                                        p.PublishAtUtc.HasValue &&
                                        p.PublishAtUtc.Value <= nowUtc &&
                                        (!p.UnpublishAtUtc.HasValue || p.UnpublishAtUtc.Value > nowUtc))
                            .ToListAsync(ct);

                        foreach (var p in toPublish)
                        {
                            p.Status = ProductStatus.Active;
                            published.Add(p);
                        }

                        var toArchive = await db.RootProducts
                            .Where(p => p.Status == ProductStatus.Active &&
                                        p.UnpublishAtUtc.HasValue &&
                                        p.UnpublishAtUtc.Value <= nowUtc)
                            .ToListAsync(ct);

                        foreach (var p in toArchive)
                        {
                            p.Status = ProductStatus.Archived;
                            archived.Add(p);
                        }

                        if (published.Count + archived.Count > 0)
                        {
                            await db.SaveChangesAsync(ct);
                        }

                        return true;
                    });
                    writeScope.Complete();
                }

                return (published, archived);
            }, logger, "product publishing schedule write", ct);

        // Step 3: Separate SQLite-retried read-only scan using the already-committed published/archived roots
        // so a transient Step 3 lock error can NEVER discard committed transitions or drop notifications/search updates (S01-04).
        var publishedIds = publishedRoots.Select(p => p.Id).ToHashSet();
        var transitionedIds = publishedRoots.Concat(archivedRoots).Select(p => p.Id).Distinct().ToList();
        var (newlyDueActiveRoots, saleTransitionedRootIds, pendingObservedSaleStatuses, activeScheduledVariantIds, activeStores, assignmentsByProduct) =
            await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(async () =>
            {
                List<(Guid Id, DateTime PublishAtUtc)> dueActive = [];
                HashSet<Guid> saleTransitionedRoots = [];
                Dictionary<Guid, ProductSaleScheduleStatus> observedSaleSnapshots = [];
                HashSet<Guid> scheduledVariantIdSet = [];
                List<MerchelloStore> stores = [];
                Dictionary<Guid, HashSet<Guid>> storeIdsByProduct = [];

                var isStartupSaleReconciliation = _observedSaleStatuses.IsEmpty;
                using (var readScope = efCoreScopeProvider.CreateScope())
                {
                    await readScope.ExecuteWithContextAsync(async db =>
                    {
                        // Detect Active products whose future PublishAtUtc has now arrived so incremental search indexes pick them up (S09-07)
                        var activeScheduledCandidates = await db.RootProducts
                            .AsNoTracking()
                            .Where(p => !p.NoIndex &&
                                        p.Status == ProductStatus.Active &&
                                        p.PublishAtUtc.HasValue &&
                                        p.PublishAtUtc.Value <= nowUtc &&
                                        (!p.UnpublishAtUtc.HasValue || p.UnpublishAtUtc.Value > nowUtc))
                            .Select(p => new { p.Id, PublishAtUtc = p.PublishAtUtc!.Value })
                            .ToListAsync(ct);

                        foreach (var candidate in activeScheduledCandidates)
                        {
                            if (publishedIds.Contains(candidate.Id))
                            {
                                continue;
                            }

                            if (!_indexedScheduledActiveRoots.TryGetValue(candidate.Id, out var indexedAt) ||
                                indexedAt != candidate.PublishAtUtc)
                            {
                                dueActive.Add((candidate.Id, candidate.PublishAtUtc));
                            }
                        }

                        // Detect scheduled price sales crossing SaleStartUtc or SaleEndUtc so Search, Smart Collections & Caches stay fresh.
                        // On the first tick after startup (_observedSaleStatuses is empty), reconcile all active products whose
                        // sale boundary already passed (SaleStartUtc <= nowUtc or SaleEndUtc <= nowUtc) so outages > 60m never leave stale search prices.
                        var scheduledSaleVariants = await db.Products
                            .AsNoTracking()
                            .Where(p => p.OnSale && (p.SaleStartUtc != null || p.SaleEndUtc != null))
                            .Select(p => new
                            {
                                p.Id,
                                p.ProductRootId,
                                p.Price,
                                p.OnSale,
                                p.PreviousPrice,
                                p.SaleStartUtc,
                                p.SaleEndUtc,
                                IsActive = p.ProductRoot.Status == ProductStatus.Active
                            })
                            .ToListAsync(ct);

                        var recentBoundaryCutoff = nowUtc.AddMinutes(-60);
                        foreach (var sv in scheduledSaleVariants)
                        {
                            scheduledVariantIdSet.Add(sv.Id);
                            var currentStatus = ProductSalePricingExtensions.GetEffectiveSalePricing(
                                sv.Price, sv.OnSale, sv.PreviousPrice, sv.SaleStartUtc, sv.SaleEndUtc, nowUtc).Status;

                            if (_observedSaleStatuses.TryGetValue(sv.Id, out var previousStatus))
                            {
                                if (previousStatus != currentStatus)
                                {
                                    saleTransitionedRoots.Add(sv.ProductRootId);
                                }
                            }
                            else if (isStartupSaleReconciliation)
                            {
                                var hasPastBoundary =
                                    (sv.SaleStartUtc.HasValue && sv.SaleStartUtc.Value <= nowUtc) ||
                                    (sv.SaleEndUtc.HasValue && sv.SaleEndUtc.Value <= nowUtc);
                                if (sv.IsActive && hasPastBoundary)
                                {
                                    saleTransitionedRoots.Add(sv.ProductRootId);
                                }
                            }
                            else
                            {
                                var crossedRecently =
                                    (sv.SaleStartUtc.HasValue && sv.SaleStartUtc.Value <= nowUtc && sv.SaleStartUtc.Value >= recentBoundaryCutoff) ||
                                    (sv.SaleEndUtc.HasValue && sv.SaleEndUtc.Value <= nowUtc && sv.SaleEndUtc.Value >= recentBoundaryCutoff);
                                if (crossedRecently)
                                {
                                    saleTransitionedRoots.Add(sv.ProductRootId);
                                }
                            }

                            observedSaleSnapshots[sv.Id] = currentStatus;
                        }

                        if (transitionedIds.Count > 0)
                        {
                            stores = await db.MerchelloStores
                                .AsNoTracking()
                                .Where(s => s.IsActive)
                                .OrderByDescending(s => s.IsDefault)
                                .ThenBy(s => s.SortOrder)
                                .ToListAsync(ct);

                            if (stores.Any(s => s.RestrictCatalogToAssignedProducts))
                            {
                                var assignments = await db.MerchelloStoreProducts
                                    .AsNoTracking()
                                    .Where(sp => transitionedIds.Contains(sp.ProductRootId))
                                    .Select(sp => new { sp.ProductRootId, sp.StoreId })
                                    .ToListAsync(ct);

                                foreach (var a in assignments)
                                {
                                    if (!storeIdsByProduct.TryGetValue(a.ProductRootId, out var set))
                                    {
                                        set = [];
                                        storeIdsByProduct[a.ProductRootId] = set;
                                    }

                                    set.Add(a.StoreId);
                                }
                            }
                        }

                        return true;
                    });
                    readScope.Complete();
                }

                return (dueActive, saleTransitionedRoots.ToList(), observedSaleSnapshots, scheduledVariantIdSet, stores, storeIdsByProduct);
            }, logger, "product publishing schedule read", ct);

        var changedCount = publishedRoots.Count + archivedRoots.Count;
        var isMultiStoreActive = activeStores.Count > 1;
        var searchService = scope.ServiceProvider.GetService<IProductSearchService>();

        if (changedCount > 0)
        {
            // Publish ProductSavedNotification per owning store outside DB transaction / retry loop so webhooks,
            // Automate triggers, and SearchIndexNotificationHandler react accurately across all stores.
            if (notificationPublisher != null)
            {
                foreach (var productRoot in publishedRoots.Concat(archivedRoots))
                {
                    var owningStores = ResolveOwningStores(productRoot.Id, activeStores, assignmentsByProduct);
                    if (owningStores.Count > 0 && storeContext != null)
                    {
                        foreach (var store in owningStores)
                        {
                            try
                            {
                                using var storeScope = storeContext.BeginScope(
                                    store.Id,
                                    store.StoreKey,
                                    store.IsDefault,
                                    isMultiStoreActive);
                                await notificationPublisher.PublishAsync(
                                    new ProductSavedNotification(productRoot),
                                    CancellationToken.None);
                            }
                            catch (Exception ex)
                            {
                                logger.LogWarning(
                                    ex,
                                    "Failed to publish ProductSavedNotification for scheduled product {ProductRootId} in store {StoreKey}",
                                    productRoot.Id,
                                    store.StoreKey);
                            }
                        }
                    }
                    else
                    {
                        try
                        {
                            await notificationPublisher.PublishAsync(
                                new ProductSavedNotification(productRoot),
                                CancellationToken.None);
                        }
                        catch (Exception ex)
                        {
                            logger.LogWarning(
                                ex,
                                "Failed to publish ProductSavedNotification for scheduled product {ProductRootId}",
                                productRoot.Id);
                        }
                    }
                }
            }
            if (searchService != null)
            {
                foreach (var productRoot in publishedRoots)
                {
                    try
                    {
                        await searchService.IndexProductAsync(productRoot.Id, ct);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Failed to index newly published product {ProductRootId}", productRoot.Id);
                    }
                }

                foreach (var productRoot in archivedRoots)
                {
                    try
                    {
                        await searchService.RemoveProductAsync(productRoot.Id, ct);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Failed to remove newly archived product {ProductRootId} from search index", productRoot.Id);
                    }
                }
            }
            foreach (var productRoot in publishedRoots)
            {
                if (productRoot.PublishAtUtc.HasValue)
                {
                    _indexedScheduledActiveRoots[productRoot.Id] = productRoot.PublishAtUtc.Value;
                }
            }

            foreach (var productRoot in archivedRoots)
            {
                _indexedScheduledActiveRoots.TryRemove(productRoot.Id, out _);
            }
        }

        // Index already-Active products whose future PublishAtUtc has now passed (S09-07)
        if (newlyDueActiveRoots.Count > 0)
        {
            if (searchService != null)
            {
                foreach (var (productRootId, publishAtUtc) in newlyDueActiveRoots)
                {
                    try
                    {
                        await searchService.IndexProductAsync(productRootId, ct);
                        _indexedScheduledActiveRoots[productRootId] = publishAtUtc;
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Failed to index scheduled active product {ProductRootId}", productRootId);
                    }
                }
            }
            else
            {
                foreach (var (productRootId, publishAtUtc) in newlyDueActiveRoots)
                {
                    _indexedScheduledActiveRoots[productRootId] = publishAtUtc;
                }
            }
        }

        // Reindex & sync smart collections for products whose scheduled sale window just started or ended
        var saleRefreshSucceeded = true;
        if (saleTransitionedRootIds.Count > 0)
        {
            if (searchService != null)
            {
                foreach (var productRootId in saleTransitionedRootIds)
                {
                    try
                    {
                        await searchService.IndexProductAsync(productRootId, ct);
                    }
                    catch (Exception ex)
                    {
                        saleRefreshSucceeded = false;
                        logger.LogWarning(ex, "Failed to reindex product {ProductRootId} after scheduled sale transition", productRootId);
                    }
                }
            }

            var smartCollectionService = scope.ServiceProvider.GetService<ISmartCollectionService>();
            if (smartCollectionService != null)
            {
                try
                {
                    await smartCollectionService.RefreshAutomatedCollectionsForProductsAsync(saleTransitionedRootIds, ct);
                }
                catch (Exception ex)
                {
                    saleRefreshSucceeded = false;
                    logger.LogWarning(ex, "Failed to sync smart collections after scheduled sale transitions");
                }
            }
        }

        // Commit observed sale statuses ONLY after search & smart collection refresh succeed so transient errors retry next tick
        if (saleRefreshSucceeded)
        {
            foreach (var (variantId, status) in pendingObservedSaleStatuses)
            {
                _observedSaleStatuses[variantId] = status;
            }

            foreach (var trackedId in _observedSaleStatuses.Keys)
            {
                if (!activeScheduledVariantIds.Contains(trackedId))
                {
                    _observedSaleStatuses.TryRemove(trackedId, out _);
                }
            }
        }

        if (changedCount > 0 || newlyDueActiveRoots.Count > 0 || saleTransitionedRootIds.Count > 0)
        {
            if (cacheService != null)
            {
                await cacheService.RemoveByTagAsync(Constants.CacheTags.Catalog, ct);
                await cacheService.RemoveByTagAsync(Constants.CacheTags.Search, ct);
                await cacheService.RemoveByTagAsync(Constants.CacheTags.Sitemap, ct);
            }

            if (changedCount > 0)
            {
                logger.LogInformation("ProductPublishingScheduleJob transitioned {Count} scheduled product(s).", changedCount);
            }
        }

        return changedCount;
    }

    private static List<MerchelloStore> ResolveOwningStores(
        Guid productRootId,
        List<MerchelloStore> activeStores,
        Dictionary<Guid, HashSet<Guid>> assignmentsByProduct)
    {
        if (activeStores.Count == 0)
        {
            return [];
        }

        assignmentsByProduct.TryGetValue(productRootId, out var assignedStoreIds);
        return activeStores
            .Where(s => !s.RestrictCatalogToAssignedProducts ||
                        (assignedStoreIds != null && assignedStoreIds.Contains(s.Id)))
            .ToList();
    }
}
