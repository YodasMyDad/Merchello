using System.Globalization;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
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

    public async Task<InvoiceReminderResult> ProcessRemindersAsync(
        InvoiceReminderSettings settings,
        CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var reminderCutoff = now.AddDays(settings.ReminderDaysBeforeDue);

        // Phase 1 (read scope): Load active unpaid candidate invoices outside notification publishing
        List<Invoice> invoicesNeedingAttention;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            invoicesNeedingAttention = await scope.ExecuteWithContextAsync(async db =>
                await db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Include(i => i.Payments)
                    .Include(i => i.Orders!)
                        .ThenInclude(o => o.LineItems)
                    .AsSplitQuery()
                    .Where(i => !i.IsDeleted && !i.IsCancelled && i.DueDate != null && i.DueDate <= reminderCutoff)
                    .ToListAsync(cancellationToken));
            scope.Complete();
        }

        var remindersSent = 0;
        var overdueRemindersSent = 0;

        foreach (var invoice in invoicesNeedingAttention)
        {
            // Compute payment status synchronously from already-loaded payments (no N+1 query / nested scope)
            var paymentStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = invoice.Payments ?? [],
                InvoiceTotal = invoice.Total,
                CurrencyCode = invoice.CurrencyCode
            });

            // Skip paid, refunded, and settled partially-refunded invoices
            if (paymentStatus.Status is InvoicePaymentStatus.Paid or InvoicePaymentStatus.Refunded ||
                (paymentStatus.Status == InvoicePaymentStatus.PartiallyRefunded && paymentStatus.TotalPaid >= invoice.Total) ||
                paymentStatus.BalanceDue <= 0m)
            {
                continue;
            }

            var dueDate = invoice.DueDate!.Value;
            var isOverdue = dueDate < now;

            if (isOverdue)
            {
                var sent = await TrySendOverdueReminderAsync(invoice, dueDate, now, settings, cancellationToken);
                if (sent) overdueRemindersSent++;
            }
            else
            {
                var sent = await TrySendDueSoonReminderAsync(invoice, dueDate, now, cancellationToken);
                if (sent) remindersSent++;
            }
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
        if (invoice.ExtendedData.TryGetValue(LastReminderSentKey, out var lastSentValue) &&
            TryParseUtcDateTime(lastSentValue, out _))
        {
            // Don't send another reminder if we already sent one
            return false;
        }

        var daysUntilDue = (int)Math.Ceiling((dueDate - now).TotalDays);

        // Publish notification outside DB scope
        await notificationPublisher.PublishAsync(
            new InvoiceReminderNotification(invoice, daysUntilDue),
            cancellationToken);

        // Persist reminder tracking in a short write scope
        var sentTimestamp = now.ToString("O", CultureInfo.InvariantCulture);
        invoice.ExtendedData[LastReminderSentKey] = sentTimestamp;

        using (var writeScope = efCoreScopeProvider.CreateScope())
        {
            await writeScope.ExecuteWithContextAsync<bool>(async db =>
            {
                var trackedInvoice = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoice.Id, cancellationToken);
                if (trackedInvoice == null)
                {
                    return false;
                }

                trackedInvoice.ExtendedData[LastReminderSentKey] = sentTimestamp;
                await db.SaveChangesAsync(cancellationToken);
                return true;
            });
            writeScope.Complete();
        }

        logger.LogDebug("Sent due-soon reminder for invoice {InvoiceNumber} (due in {Days} days)",
            invoice.InvoiceNumber, daysUntilDue);

        return true;
    }

    private async Task<bool> TrySendOverdueReminderAsync(
        Invoice invoice,
        DateTime dueDate,
        DateTime now,
        InvoiceReminderSettings settings,
        CancellationToken cancellationToken)
    {
        // Get current overdue reminder count
        var overdueCount = 0;
        if (invoice.ExtendedData.TryGetValue(OverdueReminderCountKey, out var countValue) &&
            int.TryParse(countValue.UnwrapJsonElement()?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCount))
        {
            overdueCount = parsedCount;
        }

        // Check if we've hit max reminders
        if (overdueCount >= settings.MaxOverdueReminders)
        {
            return false;
        }

        // Check if enough time has passed since last overdue reminder (parse ISO-8601 UTC safely)
        if (invoice.ExtendedData.TryGetValue(LastOverdueReminderSentKey, out var lastOverdueValue) &&
            TryParseUtcDateTime(lastOverdueValue, out var lastOverdueSent))
        {
            var daysSinceLastReminder = (now - lastOverdueSent).TotalDays;
            if (daysSinceLastReminder < settings.OverdueReminderIntervalDays)
            {
                return false; // Not enough time has passed
            }
        }

        var daysOverdue = (int)Math.Floor((now - dueDate).TotalDays);
        var reminderNumber = overdueCount + 1;

        // Publish notification outside DB scope
        await notificationPublisher.PublishAsync(
            new InvoiceOverdueNotification(invoice, daysOverdue, reminderNumber),
            cancellationToken);

        // Persist overdue reminder tracking in a short write scope
        var reminderNumberStr = reminderNumber.ToString(CultureInfo.InvariantCulture);
        var sentTimestamp = now.ToString("O", CultureInfo.InvariantCulture);
        invoice.ExtendedData[OverdueReminderCountKey] = reminderNumberStr;
        invoice.ExtendedData[LastOverdueReminderSentKey] = sentTimestamp;

        using (var writeScope = efCoreScopeProvider.CreateScope())
        {
            await writeScope.ExecuteWithContextAsync<bool>(async db =>
            {
                var trackedInvoice = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoice.Id, cancellationToken);
                if (trackedInvoice == null)
                {
                    return false;
                }

                trackedInvoice.ExtendedData[OverdueReminderCountKey] = reminderNumberStr;
                trackedInvoice.ExtendedData[LastOverdueReminderSentKey] = sentTimestamp;
                await db.SaveChangesAsync(cancellationToken);
                return true;
            });
            writeScope.Complete();
        }

        logger.LogDebug("Sent overdue reminder #{ReminderNumber} for invoice {InvoiceNumber} ({Days} days overdue)",
            reminderNumber, invoice.InvoiceNumber, daysOverdue);

        return true;
    }

    private static bool TryParseUtcDateTime(object? value, out DateTime utcDateTime)
    {
        var raw = value.UnwrapJsonElement()?.ToString();
        if (string.IsNullOrWhiteSpace(raw))
        {
            utcDateTime = default;
            return false;
        }

        return DateTime.TryParse(
            raw,
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind | DateTimeStyles.AdjustToUniversal,
            out utcDateTime);
    }
}
