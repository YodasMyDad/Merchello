using System.Globalization;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Service that handles invoice reminder processing.
/// </summary>
public class InvoiceReminderService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IPaymentService paymentService,
    IMerchelloNotificationPublisher notificationPublisher,
    ILogger<InvoiceReminderService> logger,
    IStoreContext? storeContext = null) : IInvoiceReminderService
{
    // ExtendedData keys for tracking sent reminders
    private const string LastReminderSentKey = "InvoiceReminder:LastSent";
    private const string OverdueReminderCountKey = "InvoiceReminder:OverdueCount";
    private const string LastOverdueReminderSentKey = "InvoiceReminder:LastOverdueSent";

    private const int HydrationBatchSize = 200;

    public async Task<InvoiceReminderResult> ProcessRemindersAsync(
        InvoiceReminderSettings settings,
        CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var reminderCutoff = now.AddDays(settings.ReminderDaysBeforeDue);

        // Phase 1 (read scope): Push unsettled-invoice filtering into SQL so historical fully paid and refunded
        // invoices are never hydrated with Payments/Orders/LineItems into memory.
        var candidates = await TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var rows = await scope.ExecuteWithContextAsync(async db =>
            {
                const double eps = 0.00001;
                var paymentTotalsByInvoice = db.Payments
                    .AsNoTracking()
                    .Where(p => p.PaymentSuccess &&
                                ((p.PaymentType == PaymentType.Payment && p.CaptureStatus == PaymentCaptureStatus.Captured) ||
                                 p.PaymentType == PaymentType.Refund ||
                                 p.PaymentType == PaymentType.PartialRefund ||
                                 p.PaymentType == PaymentType.Chargeback))
                    .Select(p => new
                    {
                        p.InvoiceId,
                        PaidAmount = p.PaymentType == PaymentType.Payment ? (double)p.Amount : 0.0,
                        RefundAmount = p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund
                            ? Math.Abs((double)p.Amount)
                            : 0.0,
                        ChargebackAmount = p.PaymentType == PaymentType.Chargeback
                            ? Math.Abs((double)p.Amount)
                            : 0.0,
                        RefundNotOwed = p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund
                            ? (double?)p.AuthorizedAmount ?? 0.0
                            : 0.0,
                        OlderRefunds = (p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund) && p.AuthorizedAmount == null
                            ? 1
                            : 0
                    })
                    .GroupBy(p => p.InvoiceId)
                    .Select(g => new
                    {
                        InvoiceId = g.Key,
                        TotalPaid = g.Sum(x => x.PaidAmount),
                        TotalRefunded = g.Sum(x => x.RefundAmount),
                        TotalChargedBack = g.Sum(x => x.ChargebackAmount),
                        RefundsNotOwed = g.Sum(x => x.RefundNotOwed),
                        OlderRefunds = g.Sum(x => x.OlderRefunds)
                    });

                var scopedInvoices = db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Where(i => !i.IsDeleted && !i.IsCancelled && i.DueDate != null && i.DueDate <= reminderCutoff);

                return await (
                    from i in scopedInvoices
                    join pt in paymentTotalsByInvoice on i.Id equals pt.InvoiceId into ptJoin
                    from pt in ptJoin.DefaultIfEmpty()
                    let totalPaid = (double?)pt.TotalPaid ?? 0.0
                    let totalRefunded = (double?)pt.TotalRefunded ?? 0.0
                    let totalChargedBack = (double?)pt.TotalChargedBack ?? 0.0
                    let netPaid = totalPaid - totalRefunded - totalChargedBack
                    let refundsNotOwed = (double?)pt.RefundsNotOwed ?? 0.0
                    let hasOlderRefunds = ((int?)pt.OlderRefunds ?? 0) > 0
                    where (double)i.Total > eps &&
                          totalChargedBack <= eps &&
                          (hasOlderRefunds ? totalPaid : netPaid + refundsNotOwed) < (double)i.Total - eps &&
                          !(totalRefunded > eps && netPaid <= eps)
                    orderby i.DueDate, i.Id
                    select new { i.Id, i.CustomerId, i.ExtendedData }).ToListAsync(cancellationToken);
            });
            scope.Complete();
            return rows.ConvertAll(i => (
                InvoiceId: i.Id,
                i.CustomerId,
                SentCount: GetOverdueReminderCount(i.ExtendedData),
                LastSentUtc: GetUtcDateTime(i.ExtendedData, LastOverdueReminderSentKey)));
        }, logger, "invoice reminder candidate discovery", cancellationToken);

        if (candidates.Count == 0)
        {
            return new InvoiceReminderResult(0, 0);
        }

        var remindersSent = 0;
        var overdueRemindersSent = 0;
        var lateReminders = new LateReminderLimit(candidates, settings, now);

        // Phase 2: Hydrate and process candidate unpaid invoices in bounded batches outside write/notification scopes.
        // The late ones come last, so that they see which customers already got a reminder in this run.
        foreach (var chunk in candidates.Select(c => c.InvoiceId).OrderBy(lateReminders.IsLate).Chunk(HydrationBatchSize))
        {
            var chunkIds = chunk.ToList();
            List<Invoice> batchInvoices;
            try
            {
                batchInvoices = await TransientDatabaseRetry.ExecuteAsync(async () =>
                {
                    using var batchScope = efCoreScopeProvider.CreateScope();
                    var rows = await batchScope.ExecuteWithContextAsync(async db =>
                        await db.Invoices
                            .AsNoTracking()
                            .Include(i => i.Payments)
                            .Include(i => i.Orders!)
                                .ThenInclude(o => o.LineItems)
                            .AsSplitQuery()
                            .Where(i => chunkIds.Contains(i.Id))
                            .ToListAsync(cancellationToken));
                    batchScope.Complete();
                    return rows;
                }, logger, "invoice reminder batch hydration", cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to hydrate invoice reminder batch ({Count} invoice(s)); skipping chunk.", chunkIds.Count);
                continue;
            }

            var invoiceLookup = batchInvoices.ToDictionary(i => i.Id);
            foreach (var invoiceId in chunkIds)
            {
                if (!invoiceLookup.TryGetValue(invoiceId, out var invoice))
                {
                    continue;
                }

                // Compute payment status synchronously from already-loaded payments (no N+1 query / nested scope)
                var paymentStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
                {
                    Payments = invoice.Payments ?? [],
                    InvoiceTotal = invoice.Total,
                    CurrencyCode = invoice.CurrencyCode
                });

                // Skip paid, refunded, charged-back (full or partial), and settled partially-refunded invoices
                if (InvoiceBalanceRule.IsSettled(paymentStatus))
                {
                    continue;
                }

                var dueDate = invoice.DueDate!.Value;
                var isOverdue = dueDate < now;

                try
                {
                    if (isOverdue)
                    {
                        if (lateReminders.Allows(invoice) &&
                            await TrySendOverdueReminderAsync(invoice, dueDate, now, settings, lateReminders, cancellationToken))
                        {
                            overdueRemindersSent++;
                        }
                    }
                    else
                    {
                        var sent = await TrySendDueSoonReminderAsync(invoice, dueDate, now, cancellationToken);
                        if (sent) remindersSent++;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Isolate per-invoice failures so earlier reminders are never replayed by whole-store retry
                    logger.LogError(ex, "Failed processing reminder for invoice {InvoiceId}", invoice.Id);
                }
            }
        }

        if (lateReminders.HeldBack > 0)
        {
            logger.LogInformation(
                "{Count} overdue invoice reminder(s) are late and wait for a later check, so that they do not all go out at once.",
                lateReminders.HeldBack);
        }

        return new InvoiceReminderResult(remindersSent, overdueRemindersSent);
    }

    private async Task<bool> TrySendDueSoonReminderAsync(
        Invoice invoice,
        DateTime dueDate,
        DateTime now,
        CancellationToken cancellationToken)
    {
        // Check if we already sent a reminder for this invoice
        if (GetUtcDateTime(invoice.ExtendedData, LastReminderSentKey) != null)
        {
            // Don't send another reminder if we already sent one
            return false;
        }

        var daysUntilDue = (int)Math.Ceiling((dueDate - now).TotalDays);
        var sentTimestamp = now.ToString("O", CultureInfo.InvariantCulture);

        // Persist reminder tracking BEFORE publishing external notification so SQLite retries never duplicate emails/webhooks
        var claimed = await TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            using var writeScope = efCoreScopeProvider.CreateScope();
            var didClaim = await writeScope.ExecuteWriteWithContextAsync(async db =>
            {
                // Another server can be about to send the same reminder
                await OrderRowLock.AcquireInvoiceAsync(db, invoice.Id, cancellationToken);
                var trackedInvoice = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoice.Id, cancellationToken);
                if (trackedInvoice == null)
                {
                    return false;
                }

                if (GetUtcDateTime(trackedInvoice.ExtendedData, LastReminderSentKey) != null)
                {
                    return false;
                }

                trackedInvoice.ExtendedData[LastReminderSentKey] = sentTimestamp;
                await db.SaveChangesAsync(cancellationToken);
                return true;
            });
            writeScope.Complete();
            return didClaim;
        }, logger, $"persist due-soon reminder for invoice {invoice.Id}", cancellationToken);

        if (!claimed)
        {
            return false;
        }

        invoice.ExtendedData[LastReminderSentKey] = sentTimestamp;

        // Publish notification outside DB scope after idempotency state is durably committed
        await notificationPublisher.PublishAsync(
            new InvoiceReminderNotification(invoice, daysUntilDue),
            CancellationToken.None);

        logger.LogDebug("Sent due-soon reminder for invoice {InvoiceNumber} (due in {Days} days)",
            invoice.InvoiceNumber, daysUntilDue);

        return true;
    }

    private async Task<bool> TrySendOverdueReminderAsync(
        Invoice invoice,
        DateTime dueDate,
        DateTime now,
        InvoiceReminderSettings settings,
        LateReminderLimit lateReminders,
        CancellationToken cancellationToken)
    {
        if (!IsOverdueReminderDue(invoice, now, settings))
        {
            return false;
        }

        var daysOverdue = (int)Math.Floor((now - dueDate).TotalDays);
        var sentTimestamp = now.ToString("O", CultureInfo.InvariantCulture);

        // Persist overdue reminder tracking BEFORE publishing external notification so SQLite retries never duplicate emails/webhooks
        var claimedReminderNumber = await TransientDatabaseRetry.ExecuteAsync(async () =>
        {
            using var writeScope = efCoreScopeProvider.CreateScope();
            var nextNumber = await writeScope.ExecuteWriteWithContextAsync(async db =>
            {
                // Another server can be about to send the same reminder
                await OrderRowLock.AcquireInvoiceAsync(db, invoice.Id, cancellationToken);
                var trackedInvoice = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoice.Id, cancellationToken);
                if (trackedInvoice == null || !IsOverdueReminderDue(trackedInvoice, now, settings))
                {
                    return 0;
                }

                var nextReminderNumber = GetOverdueReminderCount(trackedInvoice.ExtendedData) + 1;
                trackedInvoice.ExtendedData[OverdueReminderCountKey] = nextReminderNumber.ToString(CultureInfo.InvariantCulture);
                trackedInvoice.ExtendedData[LastOverdueReminderSentKey] = sentTimestamp;
                await db.SaveChangesAsync(cancellationToken);
                return nextReminderNumber;
            });
            writeScope.Complete();
            return nextNumber;
        }, logger, $"persist overdue reminder for invoice {invoice.Id}", cancellationToken);

        if (claimedReminderNumber <= 0)
        {
            return false;
        }

        invoice.ExtendedData[OverdueReminderCountKey] = claimedReminderNumber.ToString(CultureInfo.InvariantCulture);
        invoice.ExtendedData[LastOverdueReminderSentKey] = sentTimestamp;
        lateReminders.RecordSent(invoice);

        // Publish notification outside DB scope after idempotency state is durably committed
        await notificationPublisher.PublishAsync(
            new InvoiceOverdueNotification(invoice, daysOverdue, claimedReminderNumber),
            CancellationToken.None);

        logger.LogDebug("Sent overdue reminder #{ReminderNumber} for invoice {InvoiceNumber} ({Days} days overdue)",
            claimedReminderNumber, invoice.InvoiceNumber, daysOverdue);

        return true;
    }

    /// <summary>
    /// One reminder per interval, counted from the last one that was sent, up to the maximum.
    /// </summary>
    private static bool IsOverdueReminderDue(Invoice invoice, DateTime now, InvoiceReminderSettings settings) =>
        GetOverdueReminderCount(invoice.ExtendedData) < settings.MaxOverdueReminders &&
        !(GetUtcDateTime(invoice.ExtendedData, LastOverdueReminderSentKey) is { } lastSent &&
          (now - lastSent).TotalDays < settings.OverdueReminderIntervalDays);

    private static int GetOverdueReminderCount(Dictionary<string, object> extendedData) =>
        extendedData.TryGetValue(OverdueReminderCountKey, out var value) &&
        int.TryParse(value.UnwrapJsonElement()?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var count)
            ? count
            : 0;

    // RoundtripKind would throw together with AdjustToUniversal
    private static DateTime? GetUtcDateTime(Dictionary<string, object> extendedData, string key) =>
        extendedData.TryGetValue(key, out var value) &&
        DateTime.TryParse(
            value.UnwrapJsonElement()?.ToString(),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var utcDateTime)
            ? utcDateTime
            : null;
}
