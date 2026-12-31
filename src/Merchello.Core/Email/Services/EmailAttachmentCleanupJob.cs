using Merchello.Core.Data;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;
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

namespace Merchello.Core.Email.Services;

/// <summary>
/// Background service that cleans up orphaned email attachment temp files.
/// Files are deleted when they exceed the retention period.
/// </summary>
public class EmailAttachmentCleanupJob(
    IServiceScopeFactory serviceScopeFactory,
    ISeedDataInstallationState seedDataInstallationState,
    IOptions<EmailSettings> settings,
    IRuntimeState runtimeState,
    ILogger<EmailAttachmentCleanupJob> logger,
    IServerRoleAccessor? serverRoleAccessor = null) : BackgroundService
{
    private readonly EmailSettings _settings = settings.Value;
    private readonly TimeSpan _cleanupInterval = TimeSpan.FromHours(6);
    private readonly TimeSpan _initialDelay = TimeSpan.FromMinutes(15);

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => HostedServiceRuntimeGate.RunIsolatedAsync(ExecuteCoreAsync, stoppingToken);

    private async Task ExecuteCoreAsync(CancellationToken stoppingToken)
    {
        if (!await HostedServiceRuntimeGate.WaitForSchedulingNodeAsync(
                runtimeState,
                serverRoleAccessor,
                logger,
                nameof(EmailAttachmentCleanupJob),
                stoppingToken))
        {
            return;
        }

        logger.LogInformation(
            "EmailAttachmentCleanupJob started with {Interval} hour cleanup interval, {Retention} hour retention",
            _cleanupInterval.TotalHours, _settings.AttachmentRetentionHours);

        // Wait for application to fully start
        try
        {
            await Task.Delay(_initialDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        using var timer = new PeriodicTimer(_cleanupInterval);

        // Run cleanup immediately on first iteration
        var firstRun = true;

        while (!stoppingToken.IsCancellationRequested)
        {
            if (!firstRun)
            {
                try
                {
                    await timer.WaitForNextTickAsync(stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            firstRun = false;

            try
            {
                if (!seedDataInstallationState.IsInstalling &&
                    HostedServiceRuntimeGate.ShouldExecuteTick(serverRoleAccessor, logger, nameof(EmailAttachmentCleanupJob)))
                {
                    await CleanupOrphanedAttachmentsAsync(stoppingToken);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error during email attachment cleanup");
            }
        }

        logger.LogInformation("EmailAttachmentCleanupJob stopped");
    }

    internal async Task CleanupOrphanedAttachmentsAsync(CancellationToken stoppingToken)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var storageService = scope.ServiceProvider.GetRequiredService<IEmailAttachmentStorageService>();

        var expiredFolders = storageService.GetExpiredDeliveryFolders(_settings.AttachmentRetentionHours).ToList();

        if (expiredFolders.Count == 0)
        {
            return;
        }

        var waitingDeliveryIds = await GetWaitingDeliveryIdsAsync(scope.ServiceProvider, expiredFolders, stoppingToken);

        var deletedCount = 0;
        foreach (var folderName in expiredFolders)
        {
            if (stoppingToken.IsCancellationRequested)
                break;

            if (Guid.TryParse(folderName, out var deliveryId) && !waitingDeliveryIds.Contains(deliveryId))
            {
                storageService.DeleteDeliveryAttachments(deliveryId);
                deletedCount++;
            }
        }

        if (deletedCount > 0)
        {
            logger.LogInformation(
                "Cleaned up {Count} orphaned email attachment folders older than {Hours} hours",
                deletedCount, _settings.AttachmentRetentionHours);
        }
    }

    /// <summary>
    /// An email that is still waiting to be sent needs its files, however old they are.
    /// </summary>
    private static async Task<HashSet<Guid>> GetWaitingDeliveryIdsAsync(
        IServiceProvider services,
        List<string> folderNames,
        CancellationToken ct)
    {
        var folderIds = folderNames.Select(name => Guid.TryParse(name, out var id) ? id : Guid.Empty).ToList();

        using var dbScope = services.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>().CreateScope();
        var waiting = await dbScope.ExecuteWithContextAsync(async db =>
        {
            HashSet<Guid> found = [];
            foreach (var chunk in folderIds.Chunk(500))
            {
                var ids = chunk.ToList();
                found.UnionWith(await db.OutboundDeliveries
                    .Where(d => ids.Contains(d.Id) &&
                                (d.Status == OutboundDeliveryStatus.Pending ||
                                 d.Status == OutboundDeliveryStatus.Retrying ||
                                 d.Status == OutboundDeliveryStatus.Sending))
                    .Select(d => d.Id)
                    .ToListAsync(ct));
            }

            return found;
        });
        dbScope.Complete();
        return waiting;
    }
}
