using Merchello.Core.Data;
using Merchello.Core.Email;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Settings.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Sync;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Webhooks.Services;

/// <summary>
/// Background service that processes pending outbound delivery retries (webhooks and emails)
/// and cleans up old delivery logs.
/// </summary>
public class OutboundDeliveryJob(
    IServiceScopeFactory serviceScopeFactory,
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ISeedDataInstallationState seedDataInstallationState,
    IOptions<WebhookSettings> webhookOptions,
    IOptions<EmailSettings> emailOptions,
    Umbraco.Cms.Core.Services.IRuntimeState runtimeState,
    ILogger<OutboundDeliveryJob> logger,
    IServerRoleAccessor? serverRoleAccessor = null) : BackgroundService
{
    private readonly WebhookSettings _webhookSettings = webhookOptions.Value;
    private readonly EmailSettings _emailSettings = emailOptions.Value;
    private readonly TimeSpan _initialDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromHours(1);
    private DateTime _lastCleanupUtc = DateTime.MinValue;

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => HostedServiceRuntimeGate.RunIsolatedAsync(ExecuteCoreAsync, stoppingToken);

    private async Task ExecuteCoreAsync(CancellationToken stoppingToken)
    {
        if (!await HostedServiceRuntimeGate.WaitForSchedulingNodeAsync(
                runtimeState,
                serverRoleAccessor,
                logger,
                nameof(OutboundDeliveryJob),
                stoppingToken))
        {
            return;
        }

        logger.LogInformation("OutboundDeliveryJob started, waiting for database to be ready...");

        // Wait for migrations to complete before first run
        try
        {
            await Task.Delay(_initialDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        var interval = TimeSpan.FromSeconds(Math.Max(5, _webhookSettings.DeliveryIntervalSeconds));
        using var timer = new PeriodicTimer(interval);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (seedDataInstallationState.IsInstalling)
                {
                    logger.LogDebug("Seed data installation in progress, skipping outbound delivery retry processing");
                }
                else if (HostedServiceRuntimeGate.ShouldExecuteTick(serverRoleAccessor, logger, nameof(OutboundDeliveryJob)))
                {
                    await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                        () => ProcessPendingRetriesAsync(stoppingToken),
                        logger,
                        "outbound delivery retry processing",
                        stoppingToken);

                    if (DateTime.UtcNow - _lastCleanupUtc >= CleanupInterval)
                    {
                        await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                            () => CleanupOldDeliveriesAsync(stoppingToken),
                            logger,
                            "outbound delivery cleanup",
                            stoppingToken);
                        _lastCleanupUtc = DateTime.UtcNow;
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Expected during graceful host shutdown
                break;
            }
            catch (Exception ex) when (IsDatabaseNotReadyException(ex))
            {
                // Database not ready yet (migrations still running), silently skip this cycle
                logger.LogDebug("Database not ready yet, skipping outbound delivery retry processing");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error processing outbound delivery retries");
            }

            try
            {
                await timer.WaitForNextTickAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                // Expected when stoppingToken is cancelled
                break;
            }
        }

        logger.LogInformation("OutboundDeliveryJob stopped");
    }

    private static bool IsDatabaseNotReadyException(Exception ex)
    {
        // Check if this is a "table doesn't exist" error (migrations not yet complete)
        return ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) ||
               ex.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase) ||
               ex.InnerException?.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) == true ||
               ex.InnerException?.Message.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase) == true;
    }

    private async Task ProcessPendingRetriesAsync(CancellationToken stoppingToken)
    {
        await MultiStoreBackgroundJobHelper.ForEachActiveStoreAsync(
            serviceScopeFactory,
            logger,
            nameof(OutboundDeliveryJob),
            async (sp, _, ct) =>
            {
                // Process webhook retries (isolated so webhook errors do not block email retries)
                try
                {
                    var webhookService = sp.GetRequiredService<IWebhookService>();
                    await webhookService.ProcessPendingRetriesAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (HostedServiceRuntimeGate.IsTransientSqliteLockException(ex))
                {
                    throw;
                }
                catch (Exception ex) when (!IsDatabaseNotReadyException(ex))
                {
                    logger.LogError(ex, "Error processing pending webhook delivery retries");
                }

                // Process email retries
                var emailService = sp.GetService<IEmailService>();
                if (emailService != null)
                {
                    try
                    {
                        await emailService.ProcessPendingRetriesAsync(ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex) when (HostedServiceRuntimeGate.IsTransientSqliteLockException(ex))
                    {
                        throw;
                    }
                    catch (Exception ex) when (!IsDatabaseNotReadyException(ex))
                    {
                        logger.LogError(ex, "Error processing pending email delivery retries");
                    }
                }
            },
            stoppingToken);
    }

    private async Task CleanupOldDeliveriesAsync(CancellationToken stoppingToken)
    {
        var activeStatuses = new[]
        {
            OutboundDeliveryStatus.Pending,
            OutboundDeliveryStatus.Retrying,
            OutboundDeliveryStatus.Sending
        };

        var now = DateTime.UtcNow;
        var webhookRetentionDays = Math.Max(1, _webhookSettings.DeliveryLogRetentionDays);
        var emailRetentionDays = Math.Max(1, _emailSettings.DeliveryRetentionDays);
        var webhookCutoff = now.AddDays(-webhookRetentionDays);
        var emailCutoff = now.AddDays(-emailRetentionDays);

        using var scope = efCoreScopeProvider.CreateScope();
        var (deletedWebhookRows, deletedEmailRows) = await scope.ExecuteWithContextAsync(async db =>
        {
            var webhooks = await db.OutboundDeliveries
                .Where(d => d.DeliveryType == OutboundDeliveryType.Webhook &&
                            d.DateCreated < webhookCutoff &&
                            !activeStatuses.Contains(d.Status))
                .ExecuteDeleteAsync(stoppingToken);

            var emails = await db.OutboundDeliveries
                .Where(d => d.DeliveryType == OutboundDeliveryType.Email &&
                            d.DateCreated < emailCutoff &&
                            !activeStatuses.Contains(d.Status))
                .ExecuteDeleteAsync(stoppingToken);

            return (webhooks, emails);
        });
        scope.Complete();

        if (deletedWebhookRows > 0 || deletedEmailRows > 0)
        {
            logger.LogInformation(
                "Cleaned up outbound deliveries: {WebhookCount} webhook rows older than {WebhookRetentionDays}d, {EmailCount} email rows older than {EmailRetentionDays}d",
                deletedWebhookRows,
                webhookRetentionDays,
                deletedEmailRows,
                emailRetentionDays);
        }
    }
}
