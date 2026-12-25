using System.Text.Json;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Data.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Reviews.Factories;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Providers.Interfaces;
using Merchello.Core.Reviews.Providers.Models;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;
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
/// Background job that dispatches due post-purchase review invitations and single follow-up reminders
/// across all active stores via the active <see cref="IReviewProvider"/>.
/// </summary>
public class ReviewInvitationJob(
    IServiceScopeFactory serviceScopeFactory,
    IRuntimeState runtimeState,
    IServerRoleAccessor serverRoleAccessor,
    ILogger<ReviewInvitationJob> logger,
    ISeedDataInstallationState? seedDataInstallationState = null) : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(10);
    private const int BatchSize = 50;

    // As written by EmailNotificationHandler
    private const string EmailEntityType = "ReviewInvitation";

    private const int MaxAttempts = 3;

    // AttemptCount goes on after the first e-mail, which took one to three of these
    private const int MaxReminderAttempts = 6;

    private static readonly TimeSpan TokenLifetime = TimeSpan.FromDays(60);
    private static readonly TimeSpan ReminderCatchUpTime = TimeSpan.FromDays(7);
    private static readonly TimeSpan OnHoldWait = TimeSpan.FromDays(1);

    // A server that stopped while sending leaves the invitation claimed for this long
    private static readonly TimeSpan SendLease = TimeSpan.FromMinutes(30);

    private static readonly TimeSpan[] ReminderRetryWaits = [TimeSpan.FromHours(1), TimeSpan.FromHours(6), TimeSpan.FromHours(24)];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        HostedServiceRuntimeGate.RunIsolatedAsync(ExecuteCoreAsync, stoppingToken);

    private async Task ExecuteCoreAsync(CancellationToken stoppingToken)
    {
        if (!await HostedServiceRuntimeGate.WaitForSchedulingNodeAsync(
                runtimeState,
                serverRoleAccessor,
                logger,
                nameof(ReviewInvitationJob),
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

        using var timer = new PeriodicTimer(CheckInterval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (HostedServiceRuntimeGate.ShouldExecuteTick(serverRoleAccessor, logger, nameof(ReviewInvitationJob)) &&
                    seedDataInstallationState?.IsInstalling != true)
                {
                    await MultiStoreBackgroundJobHelper.ForEachActiveStoreAsync(
                        serviceScopeFactory,
                        logger,
                        nameof(ReviewInvitationJob),
                        ProcessStoreInvitationsAsync,
                        stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (IsDatabaseNotReadyException(ex))
            {
                logger.LogDebug("Review invitation tables not yet migrated; skipping cycle.");
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Unhandled error in {JobName} cycle.", nameof(ReviewInvitationJob));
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

    internal async Task ProcessStoreInvitationsAsync(IServiceProvider sp, MerchelloStore? store, CancellationToken ct)
    {
        var efCoreScopeProvider = sp.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var storeSettingsService = sp.GetRequiredService<IMerchelloStoreSettingsService>();
        var reviewProviderManager = sp.GetRequiredService<IReviewProviderManager>();
        var storeContext = sp.GetService<IStoreContext>();

        var runtimeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var reviewSettings = runtimeSettings.Reviews;
        if (!reviewSettings.Enabled || !reviewSettings.EnableReviewInvitations)
        {
            return;
        }

        var activeProvider = await reviewProviderManager.GetActiveProviderAsync(ct);
        if (activeProvider == null || !activeProvider.Metadata.SupportsInvitations)
        {
            return;
        }

        var now = DateTime.UtcNow;
        var reminderCutoff = now.AddDays(-Math.Clamp(reviewSettings.ReminderDelayDays, 1, 90));
        // The link of the first e-mail can expire before a reminder with a long delay is due. Older invitations get none, so that
        // switching reminders on does not send one for every old order.
        var reminderCatchUp = reminderCutoff.Subtract(ReminderCatchUpTime);
        var storeName = !string.IsNullOrWhiteSpace(runtimeSettings.Merchello.Store?.Name)
            ? runtimeSettings.Merchello.Store.Name
            : "Store";
        var websiteUrl = runtimeSettings.Merchello.Store?.WebsiteUrl?.TrimEnd('/');

        // 1. Read due invitations + due reminders in a short read scope (no HTTP/SMTP I/O inside scope)
        var dueWork = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(async () =>
        {
            using var readScope = efCoreScopeProvider.CreateScope();
            var itemsDue = await readScope.ExecuteWithContextAsync(async db =>
            {
                var dueInitial = await db.ReviewInvitations
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Where(i => i.Status == ReviewInvitationStatus.Scheduled &&
                                i.ScheduledForUtc <= now &&
                                i.AttemptCount <= MaxAttempts)
                    .OrderBy(i => i.ScheduledForUtc)
                    .Take(BatchSize)
                    .Select(i => new
                    {
                        Invitation = i,
                        InvoiceNumber = i.Invoice != null ? i.Invoice.InvoiceNumber : string.Empty,
                        OrderDateUtc = i.Invoice != null ? i.Invoice.DateCreated : i.DateCreatedUtc
                    })
                    .ToListAsync(ct);

                var results = dueInitial
                    .Select(x => (x.Invitation, x.InvoiceNumber ?? string.Empty, x.OrderDateUtc, IsReminder: false))
                    .ToList();

                if (reviewSettings.SendReminderEmail && activeProvider.Metadata.SupportsNativeReviews)
                {
                    var dueReminders = await db.ReviewInvitations
                        .AsNoTracking()
                        .ApplyStoreScope(storeContext, i => i.StoreId)
                        .Where(i => i.Status == ReviewInvitationStatus.Sent &&
                                    i.ReminderSentAtUtc == null &&
                                    i.SentAtUtc.HasValue &&
                                    i.SentAtUtc.Value <= reminderCutoff &&
                                    i.ScheduledForUtc <= now &&
                                    i.AttemptCount < MaxReminderAttempts &&
                                    (i.TokenExpiresUtc > now || i.SentAtUtc.Value > reminderCatchUp))
                        .OrderBy(i => i.SentAtUtc)
                        .Take(BatchSize)
                        .Select(i => new
                        {
                            Invitation = i,
                            InvoiceNumber = i.Invoice != null ? i.Invoice.InvoiceNumber : string.Empty,
                            OrderDateUtc = i.Invoice != null ? i.Invoice.DateCreated : i.DateCreatedUtc
                        })
                        .ToListAsync(ct);

                    results.AddRange(dueReminders.Select(x => (x.Invitation, x.InvoiceNumber ?? string.Empty, x.OrderDateUtc, IsReminder: true)));
                }

                return results;
            });
            readScope.Complete();
            return itemsDue;
        }, logger, "review invitation discovery", ct);

        foreach (var (invitation, invoiceNumber, orderDateUtc, isReminder) in dueWork)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }

            var rawToken = ReviewFactory.GenerateRawToken();
            bool claimed;
            try
            {
                claimed = await PrepareSendAsync(
                    sp,
                    efCoreScopeProvider,
                    invitation,
                    isReminder,
                    reviewSettings.RequireMarketingConsent,
                    ReviewFactory.ComputeTokenHash(rawToken),
                    ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Isolate per-item prep failures so earlier sent invitations are never replayed by whole-store retry
                logger.LogWarning(ex, "Failed to prepare review invitation {InvitationId} for dispatch; will retry on next cycle.", invitation.Id);
                continue;
            }

            if (!claimed)
            {
                continue;
            }

            var items = ParseItems(invitation.ProductItemsJson);
            var baseUrl = string.IsNullOrWhiteSpace(websiteUrl) ? string.Empty : websiteUrl;
            var dispatchRequest = new ReviewInvitationDispatchRequest
            {
                Invitation = invitation,
                InvoiceNumber = invoiceNumber,
                OrderDateUtc = orderDateUtc,
                StoreName = storeName,
                StoreWebsiteUrl = websiteUrl,
                SubmitUrl = $"{baseUrl}/reviews/submit/{Uri.EscapeDataString(rawToken)}",
                UnsubscribeUrl = $"{baseUrl}/reviews/unsubscribe?token={Uri.EscapeDataString(rawToken)}",
                IsReminder = isReminder,
                FeedbackDelayDays = reviewSettings.InvitationDelayDays,
                Items = items
            };

            ReviewInvitationDispatchResult dispatchResult;
            try
            {
                dispatchResult = await activeProvider.Provider.SendInvitationAsync(dispatchRequest, ct);
            }
            catch (Exception ex)
            {
                dispatchResult = ReviewInvitationDispatchResult.Failed(ex.Message);
            }

            // Never throw back to MultiStoreBackgroundJobHelper after SendInvitationAsync has run,
            // or the whole batch would be sent again.
            try
            {
                await UpdateAsync(
                    efCoreScopeProvider,
                    invitation.Id,
                    tracked => ApplyResult(tracked, invitation.ScheduledForUtc, isReminder, dispatchResult),
                    ct.IsCancellationRequested ? CancellationToken.None : ct);
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Failed to persist dispatch outcome for review invitation {InvitationId} (Success={Success}, IsReminder={IsReminder}) after retries.",
                    invitation.Id,
                    dispatchResult.Success,
                    isReminder);
            }
        }
    }

    /// <summary>
    /// Checks the order and claims the e-mail for this server.
    /// </summary>
    /// <returns><c>false</c> when nothing is to be sent now.</returns>
    private async Task<bool> PrepareSendAsync(
        IServiceProvider sp,
        IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
        ReviewInvitation invitation,
        bool isReminder,
        bool requireMarketingConsent,
        string tokenHash,
        CancellationToken ct)
    {
        // An earlier try may have queued the e-mail and stopped before it could say so
        var wasTriedBefore = isReminder ? invitation.ReminderTokenHash != null : invitation.AttemptCount > 0;
        if (wasTriedBefore && await HasQueuedEmailAsync(efCoreScopeProvider, invitation.Id, isReminder, ct))
        {
            await UpdateAsync(
                efCoreScopeProvider,
                invitation.Id,
                tracked => IsUnchanged(tracked, invitation, isReminder) &&
                           ApplyResult(
                               tracked,
                               invitation.ScheduledForUtc,
                               isReminder,
                               ReviewInvitationDispatchResult.Ok(tracked.ExternalReferenceId ?? invitation.Id.ToString("N"))),
                ct);
            return false;
        }

        if (!isReminder && invitation.AttemptCount >= MaxAttempts)
        {
            await UpdateAsync(
                efCoreScopeProvider,
                invitation.Id,
                tracked =>
                {
                    if (!IsUnchanged(tracked, invitation, isReminder))
                    {
                        return false;
                    }

                    tracked.Status = ReviewInvitationStatus.Failed;
                    tracked.LastError ??= "The site stopped while the e-mail was being sent.";
                    return true;
                },
                ct);
            return false;
        }

        var check = await ReviewInvitationSendCheck.CheckAsync(
            efCoreScopeProvider,
            sp.GetService<IPaymentService>(),
            invitation,
            requireMarketingConsent,
            ct);

        var isUpdated = await UpdateAsync(
            efCoreScopeProvider,
            invitation.Id,
            tracked =>
            {
                if (!IsUnchanged(tracked, invitation, isReminder))
                {
                    return false;
                }

                switch (check.Decision)
                {
                    case ReviewInvitationSendDecision.Postpone:
                        tracked.ScheduledForUtc = DateTime.UtcNow.Add(OnHoldWait);
                        tracked.LastError = check.Reason;
                        break;
                    case ReviewInvitationSendDecision.Stop when isReminder:
                        // The first e-mail went out, so its link goes on working
                        tracked.AttemptCount = MaxReminderAttempts;
                        tracked.LastError = check.Reason;
                        break;
                    case ReviewInvitationSendDecision.Stop:
                        tracked.Status = ReviewInvitationStatus.Cancelled;
                        tracked.LastError = check.Reason;
                        break;
                    default:
                        Claim(tracked, isReminder, tokenHash);
                        break;
                }

                return true;
            },
            ct);

        return isUpdated && check.Decision == ReviewInvitationSendDecision.Send;
    }

    /// <summary>
    /// Another server, or the customer, may have changed the invitation since it was read.
    /// </summary>
    private static bool IsUnchanged(ReviewInvitation tracked, ReviewInvitation seen, bool isReminder) =>
        tracked.AttemptCount == seen.AttemptCount &&
        tracked.ScheduledForUtc == seen.ScheduledForUtc &&
        tracked.Status == (isReminder ? ReviewInvitationStatus.Sent : ReviewInvitationStatus.Scheduled) &&
        !(isReminder && tracked.ReminderSentAtUtc.HasValue);

    private static void Claim(ReviewInvitation tracked, bool isReminder, string tokenHash)
    {
        var now = DateTime.UtcNow;
        if (isReminder)
        {
            // TokenHash stays: the customer may still open the first e-mail
            tracked.ReminderTokenHash = tokenHash;
            tracked.ScheduledForUtc = now.Add(ReminderRetryWaits[Math.Clamp(tracked.AttemptCount - 1, 0, ReminderRetryWaits.Length - 1)]);
        }
        else
        {
            tracked.TokenHash = tokenHash;
            tracked.TokenExpiresUtc = now.Add(TokenLifetime);
            tracked.ScheduledForUtc = now.Add(SendLease);
        }

        tracked.AttemptCount++;
    }

    private static bool ApplyResult(
        ReviewInvitation tracked,
        DateTime scheduledForUtc,
        bool isReminder,
        ReviewInvitationDispatchResult result)
    {
        var now = DateTime.UtcNow;
        tracked.LastError = result.Success ? null : Truncate(result.ErrorMessage, 1000);

        if (isReminder)
        {
            if (result.Success)
            {
                tracked.ReminderSentAtUtc = now;
                if (tracked.TokenExpiresUtc < now.Add(TokenLifetime))
                {
                    tracked.TokenExpiresUtc = now.Add(TokenLifetime);
                }
            }
            else if (!result.ShouldRetry)
            {
                tracked.AttemptCount = MaxReminderAttempts;
            }

            return true;
        }

        if (result.Success)
        {
            tracked.SentAtUtc = now;
            tracked.ExternalReferenceId = result.ExternalReferenceId;
        }

        // The customer may have opted out while the e-mail was on its way
        if (tracked.Status != ReviewInvitationStatus.Scheduled)
        {
            return true;
        }

        tracked.ScheduledForUtc = scheduledForUtc;
        if (result.Success)
        {
            tracked.Status = ReviewInvitationStatus.Sent;
        }
        else if (!result.ShouldRetry || tracked.AttemptCount >= MaxAttempts)
        {
            tracked.Status = ReviewInvitationStatus.Failed;
        }

        return true;
    }

    private Task<bool> UpdateAsync(
        IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
        Guid invitationId,
        Func<ReviewInvitation, bool> update,
        CancellationToken ct) =>
        HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var isUpdated = await scope.ExecuteWriteWithContextAsync(async db =>
            {
                await SqlServerRowLock.AcquireAsync<ReviewInvitation>(db, invitationId, ct);
                var tracked = await db.ReviewInvitations.FirstOrDefaultAsync(i => i.Id == invitationId, ct);
                if (tracked == null || !update(tracked))
                {
                    return false;
                }

                await db.SaveChangesAsync(ct);
                return true;
            });
            scope.Complete();
            return isUpdated;
        }, logger, $"review invitation update {invitationId}", ct);

    private Task<bool> HasQueuedEmailAsync(
        IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
        Guid invitationId,
        bool isReminder,
        CancellationToken ct)
    {
        var topic = isReminder ? Constants.EmailTopics.ReviewReminder : Constants.EmailTopics.ReviewRequest;
        return HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var isQueued = await scope.ExecuteWithContextAsync(db => db.OutboundDeliveries
                .AsNoTracking()
                .AnyAsync(
                    d => d.EntityType == EmailEntityType &&
                         d.EntityId == invitationId &&
                         d.DeliveryType == OutboundDeliveryType.Email &&
                         d.Topic == topic,
                    ct));
            scope.Complete();
            return isQueued;
        }, logger, $"review invitation e-mail lookup {invitationId}", ct);
    }

    private static List<ReviewInvitationProductItem> ParseItems(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<ReviewInvitationProductItem>>(json, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static bool IsDatabaseNotReadyException(Exception ex)
    {
        var msg = ex.ToString();
        return msg.Contains("no such table", StringComparison.OrdinalIgnoreCase) ||
               msg.Contains("Invalid object name", StringComparison.OrdinalIgnoreCase);
    }

    private static string? Truncate(string? value, int max) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Length <= max ? value : value[..max];
}
