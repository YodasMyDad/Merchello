using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// Closes the payment links of an invoice at their gateway. A link is only forgotten once the gateway has closed it.
/// </summary>
internal sealed class PaymentLinkCloser(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IPaymentProviderManager? providerManager,
    ILogger logger,
    IStoreContext? storeContext,
    IMerchelloMultiStoreService? multiStoreService)
{
    /// <summary>How long one gateway may take while someone waits for something else.</summary>
    internal static readonly TimeSpan ShortLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Closes every link of an invoice that the customer may still pay with, also when the invoice is deleted.
    /// </summary>
    /// <param name="invoiceId">The invoice.</param>
    /// <param name="closedNote">A note for staff when a link was closed, or null.</param>
    /// <param name="limit">How long one gateway may take, or null for the usual time.</param>
    /// <returns>The links that are still live, and how many were closed.</returns>
    internal async Task<(List<PaymentLinkReference> StillLive, int ClosedCount)> CloseAllAsync(Guid invoiceId, string? closedNote = null, TimeSpan? limit = null)
    {
        List<PaymentLinkReference> stillLive = [];
        List<PaymentLinkReference> closed = [];
        await InvoicePaymentLocks.ExecuteLockedAsync(invoiceId, async () =>
        {
            Invoice? invoice;
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                invoice = await scope.ExecuteWithContextAsync(async db => await db.Invoices.AsNoTracking().FirstOrDefaultAsync(i => i.Id == invoiceId));
                scope.Complete();
            }

            if (invoice == null)
            {
                return;
            }

            foreach (var link in PaymentLinks.GetOpen(invoice))
            {
                (await CloseAtGatewayAsync(invoice, link, limit) ? closed : stillLive).Add(link);
            }

            await SaveAsync(invoiceId, closed, stillLive, closedNote);
        });
        return (stillLive, closed.Count);
    }

    /// <summary>
    /// Closes one link at its gateway, and saves nothing.
    /// </summary>
    /// <param name="invoice">The invoice of the link.</param>
    /// <param name="link">The link.</param>
    /// <param name="limit">How long the gateway may take, or null for the usual time.</param>
    /// <param name="provider">The provider that has just made the link, or null to look it up.</param>
    /// <returns>True when the customer can no longer pay with it.</returns>
    internal async Task<bool> CloseAtGatewayAsync(
        Invoice invoice,
        PaymentLinkReference link,
        TimeSpan? limit = null,
        RegisteredPaymentProvider? provider = null)
    {
        if (string.IsNullOrWhiteSpace(link.ProviderAlias) || providerManager == null)
        {
            return false;
        }

        var target = await storeContext.ResolveStoreScopeTargetAsync(invoice.StoreId, multiStoreService, CancellationToken.None);
        using var invoiceStoreScope = storeContext.BeginResolvedStoreScope(target);
        provider ??= await providerManager.GetProviderAsync(link.ProviderAlias, requireEnabled: false, CancellationToken.None);
        var isClosed = provider != null && await GatewayCallBudget.RunAsync(
            token => provider.Provider.DeactivatePaymentLinkAsync(link.LinkId, token),
            _ => false,
            logger,
            $"Closing payment link {link.LinkId} of invoice {invoice.Id}",
            limit);
        if (!isClosed)
        {
            logger.LogWarning(
                "Payment link {LinkId} of invoice {InvoiceId} could not be closed at {Provider}. The customer can still pay with it.",
                link.LinkId,
                invoice.Id,
                link.ProviderAlias);
        }

        return isClosed;
    }

    /// <summary>
    /// Forgets the links that were closed, and remembers the ones that are still live.
    /// </summary>
    internal async Task SaveAsync(
        Guid invoiceId,
        IReadOnlyCollection<PaymentLinkReference> closed,
        IReadOnlyCollection<PaymentLinkReference> stillLive,
        string? closedNote = null)
    {
        if (closed.Count + stillLive.Count == 0)
        {
            return;
        }

        await TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                await OrderRowLock.AcquireInvoiceAsync(db, invoiceId, CancellationToken.None);
                if (await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId) is not { } invoice)
                {
                    return false;
                }

                var nowUtc = DateTime.UtcNow;
                foreach (var link in closed)
                {
                    PaymentLinks.Remove(invoice, link.LinkId);
                }

                foreach (var link in stillLive.Where(link => PaymentLinks.AddStillLive(invoice, link, nowUtc)))
                {
                    AddNote(
                        invoice,
                        $"The payment link {link.LinkId} could not be closed at {link.ProviderDisplayName ?? link.ProviderAlias}, so the customer can still pay with it. Close it there.",
                        nowUtc);
                }

                if (closed.Count > 0 && closedNote != null)
                {
                    AddNote(invoice, closedNote, nowUtc);
                }

                invoice.DateUpdated = nowUtc;
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }, logger, $"Saving the payment links of invoice {invoiceId}", CancellationToken.None);
    }

    private static void AddNote(Invoice invoice, string description, DateTime nowUtc) =>
        invoice.Notes.Add(new InvoiceNote
        {
            DateCreated = nowUtc,
            Author = "System",
            VisibleToCustomer = false,
            Description = description
        });
}
