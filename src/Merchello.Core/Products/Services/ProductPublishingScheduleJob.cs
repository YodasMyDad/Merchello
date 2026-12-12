using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Product;
using Merchello.Core.Products.Models;
using Merchello.Core.Search.Services.Interfaces;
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
/// Draft -> Active when <see cref="ProductRoot.PublishAtUtc"/> arrives, and Active -> Archived when <see cref="ProductRoot.UnpublishAtUtc"/> passes (P5.3).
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

    /// <summary>
    /// Executes one pass of scheduled product publish/unpublish transitions. Exposed internally for direct deterministic testing.
    /// </summary>
    public async Task<int> ProcessScheduledTransitionsAsync(CancellationToken ct = default)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var efCoreScopeProvider = scope.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var cacheService = scope.ServiceProvider.GetService<ICacheService>();
        var notificationPublisher = scope.ServiceProvider.GetService<IMerchelloNotificationPublisher>();

        var nowUtc = DateTime.UtcNow;

        var (publishedRoots, archivedRoots) = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(async () =>
        {
            List<ProductRoot> published = [];
            List<ProductRoot> archived = [];

            using (var efScope = efCoreScopeProvider.CreateScope())
            {
                await efScope.ExecuteWithContextAsync(async db =>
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
                efScope.Complete();
            }

            return (published, archived);
        }, logger, "product publishing schedule check", ct);

        var changedCount = publishedRoots.Count + archivedRoots.Count;
        if (changedCount > 0)
        {
            // Publish ProductSavedNotification outside DB transaction / retry loop so webhooks, Automate triggers,
            // and custom integrators react to scheduled launches and sunsets without duplicate delivery.
            if (notificationPublisher != null)
            {
                foreach (var productRoot in publishedRoots.Concat(archivedRoots))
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

            // Keep incremental search indexes (e.g. Lucene) in sync when products publish or expire
            var searchService = scope.ServiceProvider.GetService<IProductSearchService>();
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

            if (cacheService != null)
            {
                await cacheService.RemoveByTagAsync(Constants.CacheTags.Catalog, ct);
                await cacheService.RemoveByTagAsync(Constants.CacheTags.Search, ct);
            }

            logger.LogInformation("ProductPublishingScheduleJob transitioned {Count} scheduled product(s).", changedCount);
        }

        return changedCount;
    }
}
