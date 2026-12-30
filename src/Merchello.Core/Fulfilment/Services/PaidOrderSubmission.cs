using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Fulfilment.Services;

/// <summary>
/// Remembers with a payment, an edit that made the order fully paid, or the end of a hold or a wait for stock, that the
/// orders still have to go to their fulfilment provider, and sends them later when the site stopped before that.
/// <see cref="Handlers.FulfilmentOrderSubmissionHandler"/> and <see cref="Handlers.FulfilmentHoldReleaseHandler"/> normally
/// send them and remove the mark.
/// </summary>
internal sealed class PaidOrderSubmission(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IFulfilmentService fulfilmentService,
    IFulfilmentSubmissionService fulfilmentSubmissionService,
    IPaymentService paymentService,
    ILogger logger)
{
    private const string NotSentNote =
        "The site stopped before Merchello could send this paid order to its fulfilment provider.";

    private const string RefundedNote =
        "It was not sent later, because the order was refunded in full. You can still send it with Retry Fulfilment.";

    private const string HowToSend = "If the provider still has to deliver it, put the order on hold and end the hold. A fully paid order is then sent.";

    /// <summary>
    /// Sets the mark on the invoices of payments, or of an edit, that are about to be saved. Shops without a fulfilment provider do not need it.
    /// </summary>
    public static async Task StartAsync(MerchelloDbContext db, IEnumerable<Guid> invoiceIds, CancellationToken ct)
    {
        if (!await db.ProviderConfigurations.OfType<FulfilmentProviderConfiguration>().AnyAsync(p => p.IsEnabled, ct))
        {
            return;
        }

        var now = DateTime.UtcNow;
        var work = UnfinishedWork.Start(now);
        foreach (var invoiceId in invoiceIds)
        {
            // Mostly loaded already, and then this is no query
            if (await db.Invoices.FindAsync([invoiceId], ct) is { } invoice)
            {
                var data = new Dictionary<string, object>(invoice.ExtendedData);
                work.Set(data, UnfinishedWork.SubmissionKey);
                invoice.ExtendedData = data;

                // The job only looks at invoices that changed lately, and this one can have waited for its payment for months
                invoice.DateUpdated = now;
            }
        }
    }

    /// <summary>Whether this change ends the wait of an order, which is sent then if it is paid.</summary>
    public static bool IsEndOfWait(OrderStatus before, OrderStatus after) =>
        before is OrderStatus.OnHold or OrderStatus.AwaitingStock && after == OrderStatus.ReadyToFulfill;

    /// <summary>
    /// Sets the mark when an order that has a payment does not have to wait any longer. The payment itself removed its own
    /// mark, because whoever ends the wait sends the order.
    /// </summary>
    public static async Task StartAfterWaitAsync(MerchelloDbContext db, Order order, OrderStatus before, CancellationToken ct)
    {
        if (IsEndOfWait(before, order.Status) &&
            string.IsNullOrWhiteSpace(order.FulfilmentProviderReference) &&
            await db.Payments.AnyAsync(
                p => p.InvoiceId == order.InvoiceId && p.PaymentType == PaymentType.Payment && p.PaymentSuccess, ct))
        {
            await StartAsync(db, [order.InvoiceId], ct);
        }
    }

    /// <summary>Sends the orders of an interrupted payment that were never sent and wait for nothing.</summary>
    public async Task RepeatAsync(Guid invoiceId, UnfinishedWork seen, CancellationToken ct)
    {
        if (await UnfinishedWorkStore.TryTakeOverAsync(efCoreScopeProvider, invoiceId, UnfinishedWork.SubmissionKey, seen, ct) is not { } mine)
        {
            return;
        }

        // From here on a request to stop is no reason to leave it half done again
        var (orders, isLeftAlone) = await LoadDueOrdersAsync(invoiceId, mine.StartedAtUtc);
        if (orders.Count == 0)
        {
            await UnfinishedWorkStore.FinishAsync(efCoreScopeProvider, invoiceId, UnfinishedWork.SubmissionKey, logger, mine);
            return;
        }

        if (isLeftAlone || seen.IsGivenUp)
        {
            var reason = isLeftAlone
                ? "It was not sent later, because the order was refunded or changed after that."
                : "It tried several times to send it later.";
            if (await UnfinishedWorkStore.StopAsync(
                    efCoreScopeProvider, invoiceId, UnfinishedWork.SubmissionKey, mine, $"{NotSentNote} {reason} {HowToSend}", CancellationToken.None))
            {
                logger.LogWarning("The orders of paid invoice {InvoiceId} were not sent to fulfilment: {Reason}", invoiceId, reason);
            }

            return;
        }

        var isDone = true;
        var isRefunded = false;
        foreach (var order in orders)
        {
            try
            {
                // It checks every rule again, and never sends an order twice
                var result = await fulfilmentSubmissionService.SubmitOrderAsync(
                    new SubmitFulfilmentOrderParameters
                    {
                        OrderId = order.Id,
                        Source = FulfilmentSubmissionSource.PaymentCreated,
                        RequirePaidInvoice = true,
                        IsAutomatic = true
                    },
                    CancellationToken.None);
                isRefunded |= result.ResultObject is { } after && UnsentOrder.IsStoppedByRefund(after);
            }
            catch (Exception ex)
            {
                isDone = false;
                logger.LogError(ex, "Could not send order {OrderId} to fulfilment after its payment was interrupted.", order.Id);
            }
        }

        if (isDone && isRefunded)
        {
            await UnfinishedWorkStore.StopAsync(
                efCoreScopeProvider, invoiceId, UnfinishedWork.SubmissionKey, mine, $"{NotSentNote} {RefundedNote}", CancellationToken.None);
        }
        else if (isDone)
        {
            await UnfinishedWorkStore.FinishAsync(efCoreScopeProvider, invoiceId, UnfinishedWork.SubmissionKey, logger, mine);
            logger.LogWarning("The site stopped after a payment of invoice {InvoiceId}. Its orders are handed to fulfilment now.", invoiceId);
        }
    }

    private async Task<(List<Order> Orders, bool IsLeftAlone)> LoadDueOrdersAsync(Guid invoiceId, DateTime sinceUtc)
    {
        List<Order> candidates = [];
        var isLeftAlone = false;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync<bool>(async db =>
            {
                if (await db.Invoices.AsNoTracking().FirstOrDefaultAsync(i => i.Id == invoiceId) is not { IsCancelled: false, IsDeleted: false } invoice)
                {
                    return false;
                }

                isLeftAlone = await UnfinishedWorkStore.IsLeftAloneAsync(
                    db, invoice, sinceUtc, CancellationToken.None, ignoresRefunds: true);
                candidates = await db.Orders
                    .AsNoTracking()
                    .Include(o => o.LineItems)
                    .Include(o => o.Shipments)
                    .AsSplitQuery()
                    .Where(o => o.InvoiceId == invoiceId)
                    .ToListAsync();
                return true;
            });
            scope.Complete();
        }

        // Money that was paid back since can be for an item that is missing, so staff decide, also when nothing is due. A full
        // refund has its own record on the order, see UnsentOrder.
        isLeftAlone |= await paymentService.GetInvoicePaymentStatusDetailsAsync(invoiceId, CancellationToken.None)
            is { Status: InvoicePaymentStatus.PartiallyRefunded } status && status.BalanceDue + status.RefundedNotOwed > 0m;

        List<Order> due = [];
        foreach (var order in candidates.Where(IsDue))
        {
            if (await fulfilmentService.ResolveProviderForWarehouseAsync(order.WarehouseId, CancellationToken.None) != null)
            {
                due.Add(order);
            }
        }

        return (due, isLeftAlone);
    }

    // An attempt that was started or that failed has its own record, which the retry job of fulfilment looks at
    private static bool IsDue(Order order) =>
        order.Status is OrderStatus.Pending or OrderStatus.ReadyToFulfill &&
        order.FulfillmentType != ShipmentType.LocalPickup &&
        order.FulfilmentProviderConfigurationId == null &&
        string.IsNullOrWhiteSpace(order.FulfilmentProviderReference) &&
        string.IsNullOrWhiteSpace(order.FulfilmentErrorMessage) &&
        order.Shipments?.Any(s => s.Status != ShipmentStatus.Cancelled) != true &&
        order.LineItems?.Any(FulfilmentService.IsShippableLineItem) == true;
}
