using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Email;
using Merchello.Core.Email.Services;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Protocols.UCP.Handlers;
using Merchello.Core.Protocols.UCP.Services;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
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
/// Background service that processes pending outbound delivery retries (webhooks, emails and UCP order events)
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

    /// <summary>
    /// How long one kind of delivery may take per run, so that slow webhooks cannot hold up emails or the other way round.
    /// </summary>
    internal static readonly TimeSpan MaxPassDuration = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan CleanupInterval = TimeSpan.FromHours(1);
    private const int MaxSubjectsPerRun = 500;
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
                    // Never wrap external email/webhook network delivery batches in a whole-job SQLite retry;
                    // individual DB claim and persistence steps inside EmailService/WebhookService handle SQLite retries locally.
                    await ProcessPendingRetriesAsync(stoppingToken);

                    if (DateTime.UtcNow - _lastCleanupUtc >= CleanupInterval)
                    {
                        await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                            () => CleanupOldDeliveriesAsync(stoppingToken),
                            logger,
                            "outbound delivery cleanup",
                            stoppingToken);
                        await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
                            () => HideStoredEmailSecretsAsync(stoppingToken),
                            logger,
                            "stored email secret removal",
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

    internal async Task ProcessPendingRetriesAsync(CancellationToken stoppingToken)
    {
        await MultiStoreBackgroundJobHelper.ForEachActiveStoreAsync(
            serviceScopeFactory,
            logger,
            nameof(OutboundDeliveryJob),
            async (sp, _, ct) =>
            {
                // Each kind is separate, so that an error in one does not stop the others.
                await RunPassAsync("email", () => sp.GetService<IEmailService>()?.ProcessPendingRetriesAsync(ct), ct);
                await RunPassAsync("webhook", () => sp.GetRequiredService<IWebhookService>().ProcessPendingRetriesAsync(ct), ct);
                if (UcpOrderWebhookHandler.HasUnstoredEvents)
                {
                    await RunPassAsync(
                        "unstored UCP webhook",
                        () => ActivatorUtilities.CreateInstance<UcpOrderWebhookHandler>(sp).StoreUnstoredEventsAsync(MaxPassDuration, ct),
                        ct);
                }

                await RunPassAsync(
                    "kept UCP webhook",
                    () => ActivatorUtilities.CreateInstance<UcpOrderWebhookHandler>(sp).CompleteKeptEventsAsync(MaxPassDuration, ct),
                    ct);
                await RunPassAsync("paid UCP order", () => ActivatorUtilities.CreateInstance<UcpLatePaidOrders>(sp).FinishAsync(ct), ct);
                await RunPassAsync("UCP webhook", () => sp.GetService<IUcpWebhookDeliveryService>()?.ProcessPendingAsync(ct), ct);
            },
            stoppingToken);
    }

    private async Task RunPassAsync(string kind, Func<Task?> pass, CancellationToken ct)
    {
        try
        {
            await (pass() ?? Task.CompletedTask);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (!IsDatabaseNotReadyException(ex))
        {
            logger.LogError(ex, "Error processing pending {DeliveryKind} deliveries", kind);
        }
    }

    /// <summary>
    /// Emails stored by an earlier version can still show a gift card code or a link that works. Removes the body of
    /// finished emails that carry a secret, and hides gift card codes and links in their subject. An email whose subject
    /// is hidden loses its body too, so that it cannot be sent again with a wrong subject. Emails that are still waiting
    /// are left alone until they are finished. Does nothing once that is done.
    /// </summary>
    internal async Task HideStoredEmailSecretsAsync(CancellationToken stoppingToken)
    {
        var sensitiveTopics = EmailService.SensitiveTopics.ToList();

        int bodies, subjects;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (bodies, subjects) = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var finished = FinishedEmails(db);

                var removedBodies = await finished
                    .Where(d => sensitiveTopics.Contains(d.Topic) &&
                                d.EmailBody != null &&
                                d.EmailBody != EmailService.RedactedBodyPlaceholder)
                    .ExecuteUpdateAsync(s => s.SetProperty(d => d.EmailBody, EmailService.RedactedBodyPlaceholder), stoppingToken);

                var cardSubjects = await finished
                    .Where(d => d.EntityType == "GiftCard" && d.EmailSubject != null)
                    .Join(db.GiftCards, d => d.EntityId, g => g.Id, (d, g) => new { Delivery = d, g.Code })
                    .Where(x => x.Delivery.EmailSubject!.Contains(x.Code))
                    .OrderBy(x => x.Delivery.Id)
                    .Take(MaxSubjectsPerRun)
                    .ToListAsync(stoppingToken);
                var returnSubjects = await finished
                    .Where(d => d.EntityType == "Return" && d.EmailSubject != null)
                    .Join(db.Returns, d => d.EntityId, r => r.Id, (d, r) => new { Delivery = d, r.GiftCardId })
                    .Join(db.GiftCards, x => x.GiftCardId, g => g.Id, (x, g) => new { x.Delivery, g.Code })
                    .Where(x => x.Delivery.EmailSubject!.Contains(x.Code))
                    .OrderBy(x => x.Delivery.Id)
                    .Take(MaxSubjectsPerRun)
                    .ToListAsync(stoppingToken);

                foreach (var row in cardSubjects.Concat(returnSubjects))
                {
                    row.Delivery.EmailSubject = row.Delivery.EmailSubject!.Replace(
                        row.Code, EmailSecretTokens.HiddenValue, StringComparison.OrdinalIgnoreCase);
                    row.Delivery.EmailBody = EmailService.RedactedBodyPlaceholder;
                }

                await db.SaveChangesAsync(stoppingToken);
                return (removedBodies, cardSubjects.Count + returnSubjects.Count);
            });
            scope.Complete();
        }

        var links = await HideLinksInStoredSubjectsAsync(sensitiveTopics, stoppingToken);

        if (bodies > 0 || subjects > 0 || links > 0)
        {
            logger.LogInformation(
                "Removed {BodyCount} stored email bodies and hid {SubjectCount} gift card codes and {LinkCount} links in stored email subjects",
                bodies, subjects, links);
        }
    }

    /// <summary>
    /// The body of these emails is removed already, so they cannot be sent again with a hidden link.
    /// </summary>
    private async Task<int> HideLinksInStoredSubjectsAsync(List<string> sensitiveTopics, CancellationToken stoppingToken)
    {
        var hidden = 0;
        var unchanged = 0;
        int read;
        do
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var skip = unchanged;
            (read, var changed) = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var rows = await FinishedEmails(db)
                    .Where(d => sensitiveTopics.Contains(d.Topic) && d.EmailSubject != null && d.EmailSubject.Contains("://"))
                    .OrderBy(d => d.Id)
                    .Skip(skip)
                    .Take(MaxSubjectsPerRun)
                    .ToListAsync(stoppingToken);
                var changes = 0;
                foreach (var row in rows)
                {
                    var subject = EmailSecretTokens.HideLinks(row.EmailSubject!);
                    changes += subject == row.EmailSubject ? 0 : 1;
                    row.EmailSubject = subject;
                }

                await db.SaveChangesAsync(stoppingToken);
                return (rows.Count, changes);
            });
            scope.Complete();
            hidden += changed;
            unchanged += read - changed;
        } while (read == MaxSubjectsPerRun);

        return hidden;
    }

    private static IQueryable<OutboundDelivery> FinishedEmails(MerchelloDbContext db) =>
        db.OutboundDeliveries.Where(d =>
            d.DeliveryType == OutboundDeliveryType.Email &&
            (d.Status == OutboundDeliveryStatus.Succeeded ||
             d.Status == OutboundDeliveryStatus.Failed ||
             d.Status == OutboundDeliveryStatus.Abandoned));

    internal async Task CleanupOldDeliveriesAsync(CancellationToken stoppingToken)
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
        var (deletedWebhookRows, deletedEmailRows) = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var webhooks = await db.OutboundDeliveries
                .Where(d => (d.DeliveryType == OutboundDeliveryType.Webhook ||
                             d.DeliveryType == OutboundDeliveryType.UcpWebhook) &&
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
