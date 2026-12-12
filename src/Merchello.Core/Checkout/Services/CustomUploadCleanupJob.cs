using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Checkout.Services;

/// <summary>
/// Periodic background job that deletes unreferenced customer personalization uploads
/// older than 24 hours from <c>App_Data/Merchello/CustomUploads</c> to prevent unbounded disk growth.
/// </summary>
public class CustomUploadCleanupJob(
    IServiceScopeFactory serviceScopeFactory,
    IRuntimeState runtimeState,
    IServerRoleAccessor serverRoleAccessor,
    ISeedDataInstallationState seedDataInstallationState,
    ILogger<CustomUploadCleanupJob> logger) : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(10);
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
                nameof(CustomUploadCleanupJob),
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
                    !HostedServiceRuntimeGate.ShouldExecuteTick(serverRoleAccessor, logger, nameof(CustomUploadCleanupJob)))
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
                    logger.LogDebug(ex, "Database not ready yet for custom upload orphan cleanup; will retry on next tick.");
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Error running custom upload orphan cleanup cycle.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal graceful shutdown
        }
    }

    internal async Task RunCleanupCycleAsync(CancellationToken ct)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var fileService = scope.ServiceProvider.GetService<ICustomLineItemFileService>();
        var efScopeProvider = scope.ServiceProvider.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        if (fileService == null || efScopeProvider == null)
        {
            return;
        }

        // Fast-path: skip database scans entirely when no uploaded files on disk exceed OrphanMinAge.
        var hasCandidatesTask = fileService.HasCandidateOrphanFilesAsync(OrphanMinAge, ct);
        if (hasCandidatesTask != null && !await hasCandidatesTask)
        {
            return;
        }

        var referencedTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Keyset-paginated scan of LineItems with non-empty CustomPropertiesJson
        var lastLineItemId = Guid.Empty;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var batch = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(async () =>
            {
                using var dbScope = efScopeProvider.CreateScope();
                var rows = await dbScope.ExecuteWithContextAsync(async db =>
                    await db.LineItems
                        .AsNoTracking()
                        .Where(li => li.Id.CompareTo(lastLineItemId) > 0 &&
                                     li.CustomPropertiesJson != null &&
                                     li.CustomPropertiesJson != string.Empty)
                        .OrderBy(li => li.Id)
                        .Select(li => new { li.Id, Json = li.CustomPropertiesJson! })
                        .Take(KeysetBatchSize)
                        .ToListAsync(ct));
                dbScope.Complete();
                return rows;
            }, logger, nameof(CustomUploadCleanupJob), ct);

            if (batch.Count == 0) break;
            ExtractReferencedTokens(batch.Select(r => r.Json), fileService, referencedTokens);
            lastLineItemId = batch[^1].Id;
            if (batch.Count < KeysetBatchSize) break;
        }

        // 2. Keyset-paginated scan of Orders with non-empty CustomPropertiesJson
        var lastOrderId = Guid.Empty;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var batch = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(async () =>
            {
                using var dbScope = efScopeProvider.CreateScope();
                var rows = await dbScope.ExecuteWithContextAsync(async db =>
                    await db.Orders
                        .AsNoTracking()
                        .Where(o => o.Id.CompareTo(lastOrderId) > 0 &&
                                    o.CustomPropertiesJson != null &&
                                    o.CustomPropertiesJson != string.Empty)
                        .OrderBy(o => o.Id)
                        .Select(o => new { o.Id, Json = o.CustomPropertiesJson! })
                        .Take(KeysetBatchSize)
                        .ToListAsync(ct));
                dbScope.Complete();
                return rows;
            }, logger, nameof(CustomUploadCleanupJob), ct);

            if (batch.Count == 0) break;
            ExtractReferencedTokens(batch.Select(r => r.Json), fileService, referencedTokens);
            lastOrderId = batch[^1].Id;
            if (batch.Count < KeysetBatchSize) break;
        }

        // 3. Keyset-paginated scan of Baskets (bounded batches in short read scopes to avoid OOM & SQLite contention)
        var lastBasketId = Guid.Empty;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var batch = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(async () =>
            {
                using var dbScope = efScopeProvider.CreateScope();
                var rows = await dbScope.ExecuteWithContextAsync(async db =>
                    await db.Baskets
                        .AsNoTracking()
                        .Where(b => b.Id.CompareTo(lastBasketId) > 0)
                        .OrderBy(b => b.Id)
                        .Select(b => new { b.Id, b.CustomPropertiesJson, b.LineItems })
                        .Take(KeysetBatchSize)
                        .ToListAsync(ct));
                dbScope.Complete();
                return rows;
            }, logger, nameof(CustomUploadCleanupJob), ct);

            if (batch.Count == 0) break;
            foreach (var b in batch)
            {
                if (!string.IsNullOrWhiteSpace(b.CustomPropertiesJson))
                {
                    ExtractReferencedTokens([b.CustomPropertiesJson], fileService, referencedTokens);
                }

                foreach (var li in b.LineItems ?? [])
                {
                    if (!string.IsNullOrWhiteSpace(li.CustomPropertiesJson))
                    {
                        ExtractReferencedTokens([li.CustomPropertiesJson], fileService, referencedTokens);
                    }
                }
            }

            lastBasketId = batch[^1].Id;
            if (batch.Count < KeysetBatchSize) break;
        }

        var deleted = await fileService.CleanupOrphanedUploadsAsync(OrphanMinAge, referencedTokens, ct);
        if (deleted > 0)
        {
            logger.LogInformation("CustomUploadCleanupJob deleted {DeletedCount} orphaned personalization uploads.", deleted);
        }
    }

    private static bool IsDatabaseNotReadyException(Exception ex)
    {
        return ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) ||
               ex.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase) ||
               ex.InnerException?.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) == true ||
               ex.InnerException?.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase) == true;
    }

    private static void ExtractReferencedTokens(
        IEnumerable<string> jsonBlobs,
        ICustomLineItemFileService fileService,
        HashSet<string> tokens)
    {
        foreach (var json in jsonBlobs)
        {
            var dict = CustomAndProtectedPropertiesExtensions.DeserializeStringDictionary(json);
            foreach (var val in dict.Values)
            {
                if (fileService.IsValidToken(val))
                {
                    tokens.Add(val.Trim());
                }
            }
        }
    }
}
