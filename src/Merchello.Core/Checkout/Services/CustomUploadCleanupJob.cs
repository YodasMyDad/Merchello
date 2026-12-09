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

    private async Task RunCleanupCycleAsync(CancellationToken ct)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var fileService = scope.ServiceProvider.GetService<ICustomLineItemFileService>();
        var efScopeProvider = scope.ServiceProvider.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        if (fileService == null || efScopeProvider == null)
        {
            return;
        }

        var referencedTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(async () =>
        {
            using var dbScope = efScopeProvider.CreateScope();
            var rawJsonValues = await dbScope.ExecuteWithContextAsync(async db =>
            {
                var lineJson = await db.LineItems
                    .AsNoTracking()
                    .Where(li => li.CustomPropertiesJson != null && li.CustomPropertiesJson != string.Empty)
                    .Select(li => li.CustomPropertiesJson!)
                    .ToListAsync(ct);

                var orderJson = await db.Orders
                    .AsNoTracking()
                    .Where(o => o.CustomPropertiesJson != null && o.CustomPropertiesJson != string.Empty)
                    .Select(o => o.CustomPropertiesJson!)
                    .ToListAsync(ct);

                var baskets = await db.Baskets
                    .AsNoTracking()
                    .Select(b => new { b.CustomPropertiesJson, b.LineItems })
                    .ToListAsync(ct);

                var basketCustomJson = new List<string>();
                foreach (var b in baskets)
                {
                    if (!string.IsNullOrWhiteSpace(b.CustomPropertiesJson))
                    {
                        basketCustomJson.Add(b.CustomPropertiesJson);
                    }

                    foreach (var li in b.LineItems ?? [])
                    {
                        if (!string.IsNullOrWhiteSpace(li.CustomPropertiesJson))
                        {
                            basketCustomJson.Add(li.CustomPropertiesJson);
                        }
                    }
                }

                return (lineJson, orderJson, basketCustomJson);
            });
            dbScope.Complete();

            ExtractReferencedTokens(rawJsonValues.lineJson, fileService, referencedTokens);
            ExtractReferencedTokens(rawJsonValues.orderJson, fileService, referencedTokens);
            ExtractReferencedTokens(rawJsonValues.basketCustomJson, fileService, referencedTokens);
            return true;
        }, logger, nameof(CustomUploadCleanupJob), ct);

        var deleted = await fileService.CleanupOrphanedUploadsAsync(OrphanMinAge, referencedTokens, ct);
        if (deleted > 0)
        {
            logger.LogInformation("CustomUploadCleanupJob deleted {DeletedCount} orphaned personalization uploads.", deleted);
        }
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
