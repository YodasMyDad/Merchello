using System.Text.Json;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Data.Interfaces;
using Merchello.Core.Reviews.Factories;
using Merchello.Core.Reviews.Models;
using Merchello.Core.Reviews.Providers.Interfaces;
using Merchello.Core.Reviews.Providers.Models;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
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
    private const int MaxAttempts = 3;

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
                                i.AttemptCount < MaxAttempts)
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
                                    i.TokenExpiresUtc > now)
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

            // Generate a fresh raw CSPRNG token in memory and persist only its SHA-256 TokenHash before dispatch
            var rawToken = ReviewFactory.GenerateRawToken();
            var tokenHash = ReviewFactory.ComputeTokenHash(rawToken);
            var expiresUtc = DateTime.UtcNow.AddDays(60);

            bool updated;
            try
            {
                updated = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(async () =>
                {
                    using var prepScope = efCoreScopeProvider.CreateScope();
                    var didUpdate = await prepScope.ExecuteWriteWithContextAsync(async db =>
                    {
                        var tracked = await db.ReviewInvitations.FirstOrDefaultAsync(i => i.Id == invitation.Id, ct);
                        if (tracked == null)
                        {
                            return false;
                        }

                        if (!isReminder && tracked.Status != ReviewInvitationStatus.Scheduled)
                        {
                            return false;
                        }

                        if (isReminder && (tracked.Status != ReviewInvitationStatus.Sent || tracked.ReminderSentAtUtc.HasValue))
                        {
                            return false;
                        }

                        tracked.TokenHash = tokenHash;
                        tracked.TokenExpiresUtc = expiresUtc;
                        tracked.AttemptCount++;
                        await db.SaveChangesAsync(ct);
                        return true;
                    });
                    prepScope.Complete();
                    return didUpdate;
                }, logger, $"review invitation prep {invitation.Id}", ct);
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

            if (!updated)
            {
                continue;
            }

            var items = ParseItems(invitation.ProductItemsJson);
            var baseUrl = string.IsNullOrWhiteSpace(websiteUrl) ? string.Empty : websiteUrl;
            var submitUrl = $"{baseUrl}/reviews/submit/{Uri.EscapeDataString(rawToken)}";
            var unsubscribeUrl = $"{baseUrl}/reviews/unsubscribe?token={Uri.EscapeDataString(rawToken)}";

            var dispatchRequest = new ReviewInvitationDispatchRequest
            {
                Invitation = invitation,
                InvoiceNumber = invoiceNumber,
                OrderDateUtc = orderDateUtc,
                StoreName = storeName,
                StoreWebsiteUrl = websiteUrl,
                SubmitUrl = submitUrl,
                UnsubscribeUrl = unsubscribeUrl,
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

            // Persist dispatch outcome in a locally SQLite-retried scope; never throw back to MultiStoreBackgroundJobHelper
            // after external SendInvitationAsync has already executed, or the whole batch would replay and overwrite TokenHash.
            var writeCt = ct.IsCancellationRequested ? CancellationToken.None : ct;
            try
            {
                await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(async () =>
                {
                    using var writeScope = efCoreScopeProvider.CreateScope();
                    await writeScope.ExecuteWriteWithContextAsync<bool>(async db =>
                    {
                        var tracked = await db.ReviewInvitations.FirstOrDefaultAsync(i => i.Id == invitation.Id, writeCt);
                        if (tracked == null)
                        {
                            return false;
                        }

                        if (dispatchResult.Success)
                        {
                            if (isReminder)
                            {
                                tracked.ReminderSentAtUtc = DateTime.UtcNow;
                            }
                            else
                            {
                                tracked.Status = ReviewInvitationStatus.Sent;
                                tracked.SentAtUtc = DateTime.UtcNow;
                                tracked.ExternalReferenceId = dispatchResult.ExternalReferenceId;
                            }

                            tracked.LastError = null;
                        }
                        else
                        {
                            tracked.LastError = Truncate(dispatchResult.ErrorMessage, 1000);
                            if (!isReminder && tracked.AttemptCount >= MaxAttempts)
                            {
                                tracked.Status = ReviewInvitationStatus.Failed;
                            }
                        }

                        await db.SaveChangesAsync(writeCt);
                        return true;
                    });
                    writeScope.Complete();
                }, logger, $"review invitation status update {invitation.Id}", writeCt);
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
