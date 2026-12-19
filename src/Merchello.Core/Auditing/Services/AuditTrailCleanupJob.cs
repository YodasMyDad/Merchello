using Merchello.Core.Auditing.Models;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Auditing.Services;

/// <summary>
/// Daily scheduled background worker that purges <see cref="AuditTrailEntry"/> records older than
/// <see cref="AuditTrailOptions.RetentionDays"/> (disabled when <c>&lt;= 0</c>).
/// Runs only on scheduling nodes (<c>Single</c> / <c>SchedulingPublisher</c>), skips during seed installation,
/// and retries transient SQLite locks cleanly.
/// </summary>
public class AuditTrailCleanupJob(
    IServiceScopeFactory serviceScopeFactory,
    IOptionsMonitor<AuditTrailOptions> optionsMonitor,
    IRuntimeState runtimeState,
    IServerRoleAccessor serverRoleAccessor,
    ILogger<AuditTrailCleanupJob> logger,
    ISeedDataInstallationState? seedDataInstallationState = null) : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromHours(24);
    private const int BatchSize = 1000;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        HostedServiceRuntimeGate.RunIsolatedAsync(ExecuteCoreAsync, stoppingToken);

    private async Task ExecuteCoreAsync(CancellationToken stoppingToken)
    {
        if (!await HostedServiceRuntimeGate.WaitForSchedulingNodeAsync(
                runtimeState,
                serverRoleAccessor,
                logger,
                nameof(AuditTrailCleanupJob),
                stoppingToken))
        {
            return;
        }

        try
        {
            await Task.Delay(InitialDelay, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        using var timer = new PeriodicTimer(CleanupInterval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (HostedServiceRuntimeGate.ShouldExecuteTick(serverRoleAccessor, logger, nameof(AuditTrailCleanupJob)) &&
                    seedDataInstallationState?.IsInstalling != true)
                {
                    await PurgeExpiredEntriesAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (IsDatabaseNotReadyException(ex))
            {
                logger.LogDebug("AuditTrailCleanupJob skipped because database tables are not ready yet.");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error occurred during AuditTrailCleanupJob execution.");
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken))
                {
                    break;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    internal async Task<int> PurgeExpiredEntriesAsync(CancellationToken ct = default)
    {
        var retentionDays = optionsMonitor.CurrentValue.RetentionDays;
        if (retentionDays <= 0)
        {
            return 0;
        }

        var cutoffUtc = DateTime.UtcNow.AddDays(-retentionDays);
        var totalDeleted = 0;

        while (!ct.IsCancellationRequested)
        {
            var deletedBatch = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(async () =>
            {
                using var diScope = serviceScopeFactory.CreateScope();
                var efCoreScopeProvider = diScope.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>();

                using var scope = efCoreScopeProvider.CreateScope();
                var deleted = await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    var idsToDelete = await db.AuditTrailEntries
                        .AsNoTracking()
                        .Where(e => e.DateCreated < cutoffUtc)
                        .OrderBy(e => e.DateCreated)
                        .Select(e => e.Id)
                        .Take(BatchSize)
                        .ToListAsync(ct);

                    if (idsToDelete.Count == 0)
                    {
                        return 0;
                    }

                    return await db.AuditTrailEntries
                        .Where(e => idsToDelete.Contains(e.Id))
                        .ExecuteDeleteAsync(ct);
                });
                scope.Complete();
                return deleted;
            }, logger, "AuditTrailCleanupJob purge batch", ct);

            totalDeleted += deletedBatch;
            if (deletedBatch < BatchSize)
            {
                break;
            }
        }

        if (totalDeleted > 0)
        {
            logger.LogInformation(
                "AuditTrailCleanupJob purged {DeletedCount} audit trail entries older than {RetentionDays} days (cutoff {CutoffUtc:O}).",
                totalDeleted,
                retentionDays,
                cutoffUtc);
        }

        return totalDeleted;
    }

    private static bool IsDatabaseNotReadyException(Exception ex)
    {
        for (var current = ex; current != null; current = current.InnerException)
        {
            if (current.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) ||
                current.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
