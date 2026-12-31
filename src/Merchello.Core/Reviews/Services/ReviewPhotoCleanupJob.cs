using Merchello.Core.Data;
using Merchello.Core.Reviews.Services.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Reviews.Services;

/// <summary>
/// Periodic background job that deletes unreferenced storefront review photo uploads
/// older than 24 hours from <c>App_Data/Merchello/ReviewPhotos</c> to prevent unbounded disk growth. Once, it also takes
/// the hidden data out of photos that an earlier version imported.
/// </summary>
public class ReviewPhotoCleanupJob(
    IServiceScopeFactory serviceScopeFactory,
    IRuntimeState runtimeState,
    IServerRoleAccessor serverRoleAccessor,
    ISeedDataInstallationState seedDataInstallationState,
    ILogger<ReviewPhotoCleanupJob> logger) : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(11);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);
    private static readonly TimeSpan OrphanMinAge = TimeSpan.FromHours(24);
    private const int KeysetBatchSize = 500;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        HostedServiceRuntimeGate.RunIsolatedAsync(ExecuteCoreAsync, stoppingToken);

    private async Task ExecuteCoreAsync(CancellationToken stoppingToken)
    {
        if (!await HostedServiceRuntimeGate.WaitForSchedulingNodeAsync(
                runtimeState,
                serverRoleAccessor,
                logger,
                nameof(ReviewPhotoCleanupJob),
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

        using var timer = new PeriodicTimer(Interval);
        try
        {
            do
            {
                if (seedDataInstallationState.IsInstalling ||
                    !HostedServiceRuntimeGate.ShouldExecuteTick(serverRoleAccessor, logger, nameof(ReviewPhotoCleanupJob)))
                {
                    continue;
                }

                try
                {
                    await RunCleanupCycleAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex) when (IsDatabaseNotReadyException(ex))
                {
                    logger.LogDebug(ex, "Database not ready yet for review photo orphan cleanup; will retry on next tick.");
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Error running review photo orphan cleanup cycle.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal graceful shutdown
        }
    }

    internal async Task<int> RunCleanupCycleAsync(CancellationToken ct, TimeSpan? minAgeOverride = null)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var photoService = scope.ServiceProvider.GetService<IReviewPhotoService>();
        var efScopeProvider = scope.ServiceProvider.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        if (photoService == null || efScopeProvider == null)
        {
            return 0;
        }

        if (scope.ServiceProvider.GetService<IImportedReviewPhotoService>() is { } importedPhotos &&
            await importedPhotos.RemoveHiddenDataOnceAsync(ct) is > 0 and var cleaned)
        {
            logger.LogInformation("ReviewPhotoCleanupJob took the hidden data out of {CleanedCount} imported review photos.", cleaned);
        }

        var minAge = minAgeOverride ?? OrphanMinAge;
        if (!await photoService.HasCandidateOrphanPhotosAsync(minAge, ct))
        {
            return 0;
        }

        var referencedTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lastReviewId = Guid.Empty;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var batch = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(async () =>
            {
                using var dbScope = efScopeProvider.CreateScope();
                var rows = await dbScope.ExecuteWithContextAsync(async db =>
                    await db.ProductReviews
                        .AsNoTracking()
                        .Where(r => r.Id.CompareTo(lastReviewId) > 0 &&
                                    r.PhotosJson != null &&
                                    r.PhotosJson != string.Empty)
                        .OrderBy(r => r.Id)
                        .Select(r => new { r.Id, Json = r.PhotosJson! })
                        .Take(KeysetBatchSize)
                        .ToListAsync(ct));
                dbScope.Complete();
                return rows;
            }, logger, nameof(ReviewPhotoCleanupJob), ct);

            if (batch.Count == 0)
            {
                break;
            }

            foreach (var row in batch)
            {
                foreach (var photo in photoService.ParsePhotosJson(row.Json))
                {
                    if (!string.IsNullOrWhiteSpace(photo.StorageToken) && photoService.IsValidToken(photo.StorageToken))
                    {
                        referencedTokens.Add(photo.StorageToken.Trim());
                    }
                }
            }

            lastReviewId = batch[^1].Id;
            if (batch.Count < KeysetBatchSize)
            {
                break;
            }
        }

        var deleted = await photoService.CleanupOrphanedPhotosAsync(minAge, referencedTokens, ct);
        if (deleted > 0)
        {
            logger.LogInformation("ReviewPhotoCleanupJob deleted {DeletedCount} orphaned review photos.", deleted);
        }

        return deleted;
    }

    private static bool IsDatabaseNotReadyException(Exception ex)
    {
        return ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) ||
               ex.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase) ||
               ex.InnerException?.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) == true ||
               ex.InnerException?.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase) == true;
    }
}
