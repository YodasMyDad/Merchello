using Merchello.Core.Data;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Handlers;
using Merchello.Core.Tax.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Tax.Services;

/// <summary>
/// Sends sales, changes, refunds and cancellations again that the tax provider did not record when they happened, and
/// sales that it was never told about.
/// </summary>
public class TaxTransactionRetryJob(
    IServiceScopeFactory serviceScopeFactory,
    ISeedDataInstallationState seedDataInstallationState,
    IRuntimeState runtimeState,
    ILogger<TaxTransactionRetryJob> logger,
    IServerRoleAccessor? serverRoleAccessor = null) : BackgroundService
{
    private const int MaxInvoicesPerRun = 50;
    private const string ManualProviderKey = "manual";

    /// <summary>
    /// Every failed attempt updates the invoice, and attempts are at most a day apart. The rest is for a site that was off.
    /// </summary>
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(60);

    /// <summary>
    /// No index helps to find the marks, so not every run looks at all invoices. Those of the last days are found by the date
    /// they were created. That is longer than the attempts for a sale go on.
    /// </summary>
    private static readonly TimeSpan NewInvoiceAge = TimeSpan.FromDays(10);
    private static readonly TimeSpan AllInvoicesInterval = TimeSpan.FromHours(1);

    /// <summary>Without a tax provider only an earlier one can have left a mark.</summary>
    private static readonly TimeSpan AllInvoicesIntervalWithoutProvider = TimeSpan.FromDays(1);

    private static readonly MissedTaxPaymentCheck.InvoiceRange[] PaymentChecks =
        [MissedTaxPaymentCheck.NewInvoices, MissedTaxPaymentCheck.AllInvoices];

    private readonly TimeSpan _checkInterval = TimeSpan.FromMinutes(5);
    private readonly TimeSpan _initialDelay = TimeSpan.FromMinutes(3);
    private DateTime _lookedAtAllInvoicesUtc;
    private bool _isAnythingWaiting;

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => HostedServiceRuntimeGate.RunIsolatedAsync(ExecuteCoreAsync, stoppingToken);

    private async Task ExecuteCoreAsync(CancellationToken stoppingToken)
    {
        if (!await HostedServiceRuntimeGate.WaitForSchedulingNodeAsync(
                runtimeState,
                serverRoleAccessor,
                logger,
                nameof(TaxTransactionRetryJob),
                stoppingToken))
        {
            return;
        }

        try
        {
            // Before the delay, because payments from here on are looked at
            await StartPaymentCheckAsync(stoppingToken);
            await Task.Delay(_initialDelay, stoppingToken);
            var paymentsCheckedAtUtc = new DateTime[PaymentChecks.Length];
            using var timer = new PeriodicTimer(_checkInterval);
            do
            {
                try
                {
                    if (!seedDataInstallationState.IsInstalling &&
                        HostedServiceRuntimeGate.ShouldExecuteTick(serverRoleAccessor, logger, nameof(TaxTransactionRetryJob)))
                    {
                        await RetryDueInvoicesAsync(stoppingToken);
                        for (var i = 0; i < PaymentChecks.Length; i++)
                        {
                            var nowUtc = DateTime.UtcNow;
                            if (nowUtc - paymentsCheckedAtUtc[i] >= PaymentChecks[i].Interval)
                            {
                                paymentsCheckedAtUtc[i] = nowUtc;
                                if (!await CheckPaymentsAsync(PaymentChecks[i], nowUtc, stoppingToken))
                                {
                                    // Go on at the next tick
                                    paymentsCheckedAtUtc[i] = DateTime.MinValue;
                                }
                            }
                        }
                    }
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Error retrying tax provider transactions.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The site is stopping
        }
    }

    internal Task RetryDueInvoicesAsync(CancellationToken cancellationToken) =>
        RetryDueInvoicesAsync(DateTime.UtcNow, cancellationToken);

    internal async Task RetryDueInvoicesAsync(DateTime nowUtc, CancellationToken cancellationToken)
    {
        var due = await HostedServiceRuntimeGate.ExecuteWithSqliteLockRetryAsync(
            () => GetDueInvoicesAsync(nowUtc, cancellationToken),
            logger,
            "load invoices with tax provider transactions to retry",
            cancellationToken);

        foreach (var (invoiceId, storeId) in due)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await HandleInStoreScopeAsync(
                    storeId,
                    async handler =>
                    {
                        if (await handler.RetryAsync(invoiceId, cancellationToken))
                        {
                            logger.LogInformation("The tax provider's records of invoice {InvoiceId} are up to date again.", invoiceId);
                        }
                    },
                    cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Error retrying the tax provider transaction of invoice {InvoiceId}.", invoiceId);
            }
        }
    }

    /// <summary>
    /// Tells the provider about payments that were saved while it was never told. A failure sets a mark for the retries.
    /// </summary>
    /// <returns>False when there is more to look at.</returns>
    internal Task<bool> CheckPaymentsAsync(
        MissedTaxPaymentCheck.InvoiceRange range,
        DateTime nowUtc,
        CancellationToken cancellationToken) =>
        new MissedTaxPaymentCheck(range, serviceScopeFactory, logger).RunAsync(
            nowUtc,
            async (payment, storeId) =>
            {
                var hasAskedProvider = false;
                try
                {
                    await HandleInStoreScopeAsync(
                        storeId,
                        async handler =>
                        {
                            await handler.HandleAsync(new PaymentCreatedNotification(payment), cancellationToken);
                            hasAskedProvider = handler.HasAskedProvider;
                        },
                        cancellationToken);
                    if (hasAskedProvider)
                    {
                        logger.LogWarning(
                            "The tax provider had not been told about payment {PaymentId} of invoice {InvoiceId}. It was told now.",
                            payment.Id,
                            payment.InvoiceId);
                    }
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Error telling the tax provider about payment {PaymentId}.", payment.Id);
                }

                return hasAskedProvider;
            },
            cancellationToken);

    private async Task StartPaymentCheckAsync(CancellationToken cancellationToken)
    {
        try
        {
            foreach (var range in PaymentChecks)
            {
                await new MissedTaxPaymentCheck(range, serviceScopeFactory, logger).StartAsync(DateTime.UtcNow, cancellationToken);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // The first check tries again
            logger.LogError(ex, "Could not store from when payments are checked for the tax provider.");
        }
    }

    private async Task HandleInStoreScopeAsync(
        Guid? storeId,
        Func<TaxTransactionLifecycleHandler, Task> handle,
        CancellationToken cancellationToken)
    {
        using var scope = serviceScopeFactory.CreateScope();
        var storeContext = scope.ServiceProvider.GetService<IStoreContext>();
        var storeScopeTarget = await storeContext.ResolveStoreScopeTargetAsync(
            storeId,
            scope.ServiceProvider.GetService<IMerchelloMultiStoreService>(),
            cancellationToken);
        using var storeScope = storeContext.BeginResolvedStoreScope(storeScopeTarget);
        await handle(ActivatorUtilities.CreateInstance<TaxTransactionLifecycleHandler>(scope.ServiceProvider));
    }

    [CrossStoreQuery("One job retries the invoices of all stores, each inside the scope of its own store.")]
    private async Task<List<(Guid InvoiceId, Guid? StoreId)>> GetDueInvoicesAsync(DateTime nowUtc, CancellationToken cancellationToken)
    {
        using var serviceScope = serviceScopeFactory.CreateScope();
        var scopeProvider = serviceScope.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var updatedSince = nowUtc - MaxAge;

        using var scope = scopeProvider.CreateScope();
        var (candidates, isForAllInvoices) = await scope.ExecuteWithContextAsync(async db =>
        {
            var isActive = _isAnythingWaiting || await db.ProviderConfigurations
                .OfType<TaxProviderSetting>()
                .AnyAsync(s => s.ProviderKey != ManualProviderKey, cancellationToken);
            var isForAll = nowUtc - _lookedAtAllInvoicesUtc >= (isActive ? AllInvoicesInterval : AllInvoicesIntervalWithoutProvider);
            if (!isActive && !isForAll)
            {
                return ([], false);
            }

            var createdSince = isForAll ? DateTime.MinValue : nowUtc - NewInvoiceAge;
            var marked = await db.Invoices
                .FromSqlRaw(
                    "SELECT * FROM merchelloInvoices WHERE ExtendedData LIKE {0}",
                    $"%\"{TaxLifecycleExtendedDataKeys.RetryAtUtc}\"%")
                .AsNoTracking()
                .Where(i => i.DateCreated >= createdSince && i.DateUpdated >= updatedSince)
                .Select(i => new { i.Id, i.StoreId, i.ExtendedData })
                .ToListAsync(cancellationToken);
            return (marked.Select(i => (i.Id, i.StoreId, RetryAtUtc: TaxTransactionRetrySchedule.GetRetryAtUtc(i.ExtendedData))).ToList(), isForAll);
        });
        scope.Complete();

        var due = candidates
            .Where(i => i.RetryAtUtc <= nowUtc)
            .OrderBy(i => i.RetryAtUtc)
            .Select(i => (i.Id, i.StoreId))
            .ToList();
        if (isForAllInvoices)
        {
            // With more than one run can handle, the next run looks at all of them again
            _lookedAtAllInvoicesUtc = due.Count > MaxInvoicesPerRun ? DateTime.MinValue : nowUtc;
            _isAnythingWaiting = candidates.Count > 0;
        }

        return due.Take(MaxInvoicesPerRun).ToList();
    }
}
