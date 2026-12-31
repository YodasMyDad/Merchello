using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Protocols.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Protocols.UCP.Services;

/// <summary>
/// Finds agent checkouts that were paid without anybody finishing them: staff recorded the payment, or the process stopped
/// after the payment was saved. Their orders are announced and their sessions completed. Run by the delivery job.
/// </summary>
internal sealed class UcpLatePaidOrders(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IProtocolSessionStore sessionStore,
    IInvoiceService invoiceService,
    IPaymentService paymentService,
    IMerchelloNotificationPublisher notificationPublisher,
    ILogger<UcpLatePaidOrders> logger,
    ICurrencyService? currencyService = null,
    IStoreContext? storeContext = null)
{
    private const int MaxPerRun = 100;

    public async Task FinishAsync(CancellationToken ct)
    {
        foreach (var sessionId in await FindAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (await sessionStore.GetByIdAsync(sessionId, ct) is { } session &&
                    await UcpCompletedCheckout.FindPlacedOrderAsync(invoiceService, paymentService, session, ct) is { } invoice)
                {
                    // Announcing the order completes the session too. This is for a process that stopped between the two.
                    await UcpCompletedCheckout.CompleteAsync(
                        sessionStore, notificationPublisher, currencyService, session, invoice, agent: null, ct);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Failed to finish the paid UCP session {SessionId}. It is tried again.", sessionId);
            }
        }
    }

    private async Task<IEnumerable<Guid>> FindAsync(CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var ids = await scope.ExecuteWithContextAsync(async db =>
            await db.ProtocolSessions
                .AsNoTracking()
                .ApplyStoreScope(storeContext, s => s.StoreId)
                .Where(s => (s.Status == ProtocolSessionStatuses.CompleteInProgress || s.Status == ProtocolSessionStatuses.BuyerIsPaying) &&
                            db.Invoices.Any(i => i.BasketId == s.Id &&
                                                 !i.IsDeleted &&
                                                 !i.IsCancelled &&
                                                 (i.PurchaseOrder != null || i.Payments!.Any(p => p.PaymentSuccess))))
                .Select(s => s.Id)
                .ToArrayAsync(ct));
        scope.Complete();

        // Some wait long, such as an order that is paid in part. In a random order they never keep the others from their turn.
        Random.Shared.Shuffle(ids);
        return ids.Take(MaxPerRun);
    }
}
