using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Finds out whether a change to an order made it fully paid, and then starts what a payment would have started.
/// Everything that changes the total of an existing invoice uses this.
/// </summary>
internal static class PaidByEdit
{
    /// <summary>
    /// Call before saving, with the new total on the invoice. An invoice that was paid and no longer is, is marked. So is one
    /// that is paid now, in case the site stops before its orders are sent to their fulfilment provider.
    /// </summary>
    /// <returns>Whether the change can have made the invoice paid. Pass it on after the commit.</returns>
    public static async Task<bool> CheckAsync(
        MerchelloDbContext db,
        Invoice invoice,
        decimal totalBefore,
        IPaymentService? paymentService,
        CancellationToken cancellationToken)
    {
        if (paymentService == null || invoice.Total == totalBefore)
        {
            return false;
        }

        var payments = await db.Payments.AsNoTracking().Where(p => p.InvoiceId == invoice.Id).ToListAsync(cancellationToken);
        var wasPaid = IsPaid(invoice, payments, totalBefore, paymentService);
        var isPaid = IsPaid(invoice, payments, invoice.Total, paymentService);
        await RefundedMoney.KeepAfterEditAsync(db, paymentService, invoice, payments, totalBefore, cancellationToken);
        if (wasPaid && !isPaid)
        {
            invoice.ExtendedData[Constants.ExtendedDataKeys.PaidBeforeEdit] = true;
        }
        else if (!wasPaid && isPaid && FindPayment(payments) is { } settledPayment)
        {
            await PaidOrderSubmission.StartAsync(db, [invoice.Id], cancellationToken);
            await PaymentFollowUp.StartAsync(
                db,
                [(invoice.Id, PaymentFollowUp.PaidByEditEntry(settledPayment.Id))],
                cancellationToken);
        }

        return !wasPaid && invoice.Total < totalBefore;
    }

    /// <summary>
    /// Call after the commit and outside every lock. Reads the payments again, so one that came in meanwhile counts too.
    /// </summary>
    public static async Task PublishIfPaidAsync(
        IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
        IPaymentService? paymentService,
        IMerchelloNotificationPublisher? notificationPublisher,
        Guid invoiceId,
        ILogger logger)
    {
        if (paymentService == null || notificationPublisher == null)
        {
            return;
        }

        try
        {
            Invoice? invoice;
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                invoice = await scope.ExecuteWithContextAsync(async db => await db.Invoices
                    .AsNoTracking()
                    .Include(i => i.Payments)
                    .FirstOrDefaultAsync(i => i.Id == invoiceId && !i.IsDeleted && !i.IsCancelled));
                scope.Complete();
            }

            var payments = invoice?.Payments?.ToList() ?? [];
            if (invoice == null || !IsPaid(invoice, payments, invoice.Total, paymentService))
            {
                return;
            }

            var payment = FindPayment(payments);
            if (payment != null)
            {
                payment.Invoice = invoice;
            }

            await notificationPublisher.PublishAsync(
                new InvoicePaidByEditNotification(invoice, payment)
                {
                    WasPaidBefore = invoice.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.PaidBeforeEdit)
                },
                CancellationToken.None);
            await PaymentFollowUp.FinishAfterPublishAsync(
                efCoreScopeProvider,
                invoice.Id,
                PaymentFollowUp.PaidByEditEntry(payment?.Id),
                logger);
        }
        catch (Exception ex)
        {
            // The change itself was saved
            logger.LogError(ex, "Could not start what waits for the payment of invoice {InvoiceId}, which a change made fully paid.", invoiceId);
        }
    }

    /// <summary>The payment that the handlers of a payment get: the last one that was captured.</summary>
    private static Payment? FindPayment(List<Payment> payments) => payments
        .Where(p => p is { PaymentSuccess: true, PaymentType: PaymentType.Payment, CaptureStatus: PaymentCaptureStatus.Captured })
        .OrderByDescending(p => p.DateCreated)
        .FirstOrDefault();

    private static bool IsPaid(Invoice invoice, List<Payment> payments, decimal total, IPaymentService paymentService) =>
        paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = payments,
            InvoiceTotal = total,
            CurrencyCode = invoice.CurrencyCode
        })?.Status == InvoicePaymentStatus.Paid;
}
