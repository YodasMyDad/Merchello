using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.GiftCards.Services;
using Merchello.Core.Payments.Services;
using Merchello.Core.Protocols.UCP.Services;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Subscriptions.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Finishes the work after a payment when the site stopped in the middle of it: the emails, webhooks and other announcements
/// of a new order, sending its orders to fulfilment, and the stock, delivery and announcements of a subscription renewal.
/// It also looks at bought gift cards when that did not happen after a refund, a dispute or a cancellation.
/// </summary>
public class UnfinishedOrderJob(
    IServiceScopeFactory serviceScopeFactory,
    ISeedDataInstallationState seedDataInstallationState,
    IRuntimeState runtimeState,
    ILogger<UnfinishedOrderJob> logger,
    IServerRoleAccessor? serverRoleAccessor = null) : BackgroundService
{
    private const int MaxInvoicesPerRun = 50;
    private const string NotAnnouncedNote =
        "The site stopped while Merchello sent the e-mails and webhooks of this new order, so some of them may be missing.";

    /// <summary>For a site that was off. An order that is older is not announced any more.</summary>
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(30);

    private readonly TimeSpan _checkInterval = TimeSpan.FromMinutes(5);
    private readonly TimeSpan _initialDelay = TimeSpan.FromMinutes(2);

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => HostedServiceRuntimeGate.RunIsolatedAsync(ExecuteCoreAsync, stoppingToken);

    private async Task ExecuteCoreAsync(CancellationToken stoppingToken)
    {
        if (!await HostedServiceRuntimeGate.WaitForSchedulingNodeAsync(
                runtimeState,
                serverRoleAccessor,
                logger,
                nameof(UnfinishedOrderJob),
                stoppingToken))
        {
            return;
        }

        try
        {
            await Task.Delay(_initialDelay, stoppingToken);
            using var timer = new PeriodicTimer(_checkInterval);
            do
            {
                try
                {
                    if (!seedDataInstallationState.IsInstalling &&
                        HostedServiceRuntimeGate.ShouldExecuteTick(serverRoleAccessor, logger, nameof(UnfinishedOrderJob)))
                    {
                        await FinishInterruptedWorkAsync(stoppingToken);
                    }
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Error looking for orders whose work after payment was interrupted.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The site is stopping
        }
    }

    internal async Task FinishInterruptedWorkAsync(CancellationToken cancellationToken)
    {
        var interrupted = await TransientDatabaseRetry.ExecuteAsync(
            () => FindInterruptedAsync(DateTime.UtcNow, cancellationToken),
            logger,
            "load orders with interrupted work after payment",
            cancellationToken);

        foreach (var (invoiceId, storeId, key, work) in interrupted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var scope = serviceScopeFactory.CreateScope();
                var storeContext = scope.ServiceProvider.GetService<IStoreContext>();
                var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(
                    storeId,
                    scope.ServiceProvider.GetService<IMerchelloMultiStoreService>(),
                    cancellationToken);
                using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);
                if (key == UnfinishedWork.RenewalKey)
                {
                    await ActivatorUtilities
                        .CreateInstance<SubscriptionRenewalFollowUp>(scope.ServiceProvider, logger)
                        .RepeatAsync(invoiceId, work, cancellationToken);
                }
                else if (key == UnfinishedWork.PaymentKey)
                {
                    await ActivatorUtilities
                        .CreateInstance<PaymentFollowUp>(scope.ServiceProvider, logger)
                        .RepeatAsync(invoiceId, work, cancellationToken);
                }
                else if (key == UnfinishedWork.SubmissionKey)
                {
                    await ActivatorUtilities
                        .CreateInstance<PaidOrderSubmission>(scope.ServiceProvider, logger)
                        .RepeatAsync(invoiceId, work, cancellationToken);
                }
                else if (key == UnfinishedWork.UcpOrderEventKey)
                {
                    await ActivatorUtilities
                        .CreateInstance<UcpOrderEventFollowUp>(scope.ServiceProvider, logger)
                        .RepeatAsync(invoiceId, work, cancellationToken);
                }
                else if (key == UnfinishedWork.GiftCardsKey)
                {
                    await ActivatorUtilities
                        .CreateInstance<GiftCardFollowUp>(scope.ServiceProvider, logger)
                        .RepeatAsync(invoiceId, work, cancellationToken);
                }
                else
                {
                    await AnnounceAsync(scope.ServiceProvider, invoiceId, work, cancellationToken);
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Error finishing the interrupted work after the payment of invoice {InvoiceId}.", invoiceId);
            }
        }
    }

    private async Task AnnounceAsync(IServiceProvider services, Guid invoiceId, UnfinishedWork work, CancellationToken cancellationToken)
    {
        var scopes = services.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>();
        bool isLeftAlone;
        using (var scope = scopes.CreateScope())
        {
            isLeftAlone = await scope.ExecuteWithContextAsync(async db =>
                await db.Invoices.AsNoTracking().FirstOrDefaultAsync(i => i.Id == invoiceId, cancellationToken) is not { } invoice ||
                await UnfinishedWorkStore.IsLeftAloneAsync(db, invoice, work.StartedAtUtc, cancellationToken));
            scope.Complete();
        }

        var staffNote = isLeftAlone
            ? $"{NotAnnouncedNote} They were not repeated, because the order was cancelled, refunded or changed after that."
            : work.IsGivenUp
                ? $"{NotAnnouncedNote} It tried several times. Look at the deliveries of the e-mails and webhooks."
                : null;
        if (staffNote != null)
        {
            if (await UnfinishedWorkStore.StopAsync(scopes, invoiceId, UnfinishedWork.AnnouncementsKey, work, staffNote, cancellationToken))
            {
                logger.LogWarning("The interrupted announcements of invoice {InvoiceId} were not finished: {Reason}", invoiceId, staffNote);
            }

            return;
        }

        // It takes over the mark first, so that of two servers one does it
        await services.GetRequiredService<IInvoiceService>().PublishDeferredInvoiceNotificationsAsync(invoiceId, cancellationToken);
    }

    [CrossStoreQuery("One job finishes the orders of all stores, each inside the scope of its own store.")]
    private async Task<List<(Guid InvoiceId, Guid? StoreId, string Key, UnfinishedWork Work)>> FindInterruptedAsync(
        DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        using var serviceScope = serviceScopeFactory.CreateScope();
        var scopeProvider = serviceScope.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var updatedSince = nowUtc - MaxAge;

        using var scope = scopeProvider.CreateScope();
        var candidates = await scope.ExecuteWithContextAsync(async db =>
            await db.Invoices
                .FromSqlRaw(
                    "SELECT * FROM merchelloInvoices WHERE ExtendedData LIKE {0}",
                    $"%\"{UnfinishedWork.KeyPrefix}%")
                .AsNoTracking()
                .Where(i => i.DateUpdated >= updatedSince)
                .Select(i => new { i.Id, i.StoreId, i.ExtendedData })
                .ToListAsync(cancellationToken));
        scope.Complete();

        return candidates
            .SelectMany(i => UnfinishedWork.Keys
                .Select(key => (i.Id, i.StoreId, Key: key, Work: UnfinishedWork.Get(i.ExtendedData, key))))
            .Where(i => i.Work?.IsInterrupted(nowUtc) == true)
            .OrderBy(i => i.Work!.LastTryAtUtc)
            .ThenBy(i => GetKeyOrder(i.Key))
            .Take(MaxInvoicesPerRun)
            .Select(i => (i.Id, i.StoreId, i.Key, i.Work!))
            .ToList();
    }

    private static int GetKeyOrder(string key) => key switch
    {
        UnfinishedWork.AnnouncementsKey => 0,
        UnfinishedWork.PaymentKey => 1,
        UnfinishedWork.SubmissionKey => 2,
        UnfinishedWork.RenewalKey => 3,
        UnfinishedWork.UcpOrderEventKey => 4,
        UnfinishedWork.GiftCardsKey => 5,
        _ => 6
    };
}
