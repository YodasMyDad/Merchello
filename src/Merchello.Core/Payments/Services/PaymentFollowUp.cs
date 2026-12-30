using System.Globalization;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Shared.Locking;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// Remembers alongside a committed payment, capture, or paid-by-edit change that its post-payment handlers
/// (payment emails/webhooks, digital downloads, purchased gift cards, subscriptions, and related follow-up)
/// still need to finish. If the site stops before those handlers complete, <see cref="UnfinishedOrderJob"/>
/// replays the payment notification once under <see cref="RepeatedNotifications"/> deduplication.
/// </summary>
internal sealed class PaymentFollowUp(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IInvoiceService invoiceService,
    IMerchelloNotificationPublisher notificationPublisher,
    ILogger logger)
{
    private const int MaxEntries = 20;

    private const string LeftAloneNote =
        "The site stopped while Merchello processed a payment of this order. What comes after a payment was not repeated, because the order was refunded, changed or cancelled in part after that. Check whether the customer got what belongs to it: the payment e-mail, downloads, gift cards, or the start of a subscription.";

    private const string GivenUpNote =
        "The site stopped while Merchello processed the follow-up work for this payment (emails, downloads, gift cards, or subscriptions). It tried several times; check deliveries and fulfilment.";

    public static string CreatedEntry(Guid paymentId) => $"C:{paymentId:N}";

    public static string CapturedEntry(Guid paymentId, decimal capturedAmount) =>
        FormattableString.Invariant($"K:{paymentId:N}:{capturedAmount:G}");

    public static string PaidByEditEntry(Guid? paymentId) =>
        paymentId is { } id ? $"E:{id:N}" : "E";

    /// <summary>
    /// Stamps the unfinished payment follow-up mark on each affected invoice inside the same write transaction
    /// as the payment/capture/edit commit.
    /// </summary>
    public static async Task StartAsync(
        MerchelloDbContext db,
        IEnumerable<(Guid InvoiceId, string Entry)> items,
        CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        foreach (var group in items.GroupBy(x => x.InvoiceId))
        {
            if (await db.Invoices.FindAsync([group.Key], ct) is not { } invoice)
            {
                continue;
            }

            var data = new Dictionary<string, object>(invoice.ExtendedData);
            var existing = UnfinishedWork.Get(data, UnfinishedWork.PaymentKey);
            var entries = existing?.GetEntries() ?? [];
            foreach (var item in group)
            {
                if (!string.IsNullOrWhiteSpace(item.Entry) &&
                    !entries.Contains(item.Entry, StringComparer.Ordinal) &&
                    entries.Count < MaxEntries)
                {
                    entries.Add(item.Entry);
                }
            }

            if (entries.Count == 0)
            {
                continue;
            }

            var detail = string.Join(',', entries);
            var next = existing != null
                ? existing with { LastTryAtUtc = now, Detail = detail }
                : UnfinishedWork.Start(now, detail);
            next.Set(data, UnfinishedWork.PaymentKey);
            invoice.ExtendedData = data;

            // The job only looks at invoices that changed lately, and this one can have waited for its payment for months
            invoice.DateUpdated = now;
        }
    }

    /// <summary>
    /// Removes the completed payment entry after its notification handlers finish. When the publish was held back
    /// until an outer lock releases, schedules the removal right behind it in the same held-back queue.
    /// </summary>
    public static Task FinishAfterPublishAsync(
        IEFCoreScopeProvider<MerchelloDbContext> scopes,
        Guid invoiceId,
        string entry,
        ILogger logger)
    {
        if (HeldLock.TryHoldBack(() =>
                UnfinishedWorkStore.FinishEntryAsync(scopes, invoiceId, UnfinishedWork.PaymentKey, entry, logger)))
        {
            return Task.CompletedTask;
        }

        return UnfinishedWorkStore.FinishEntryAsync(scopes, invoiceId, UnfinishedWork.PaymentKey, entry, logger);
    }

    /// <summary>
    /// Replays interrupted post-payment notifications under <see cref="RepeatedNotifications"/> deduplication.
    /// </summary>
    public async Task RepeatAsync(Guid invoiceId, UnfinishedWork seen, CancellationToken ct)
    {
        if (await UnfinishedWorkStore.TryTakeOverAsync(efCoreScopeProvider, invoiceId, UnfinishedWork.PaymentKey, seen, ct) is not { } mine)
        {
            return;
        }

        bool isCancelled;
        bool isLeftAlone;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (isCancelled, isLeftAlone) = await scope.ExecuteWithContextAsync(async db =>
                await db.Invoices.AsNoTracking().FirstOrDefaultAsync(i => i.Id == invoiceId, CancellationToken.None)
                    is { IsCancelled: false, IsDeleted: false } inv
                    ? (false, await UnfinishedWorkStore.IsLeftAloneAsync(
                        db, inv, mine.StartedAtUtc, CancellationToken.None, ignoresEarlierRefunds: true))
                    : (true, true));
            scope.Complete();
        }

        if (isLeftAlone)
        {
            // The customer gets nothing any more for an order that was cancelled as a whole, so staff have nothing to check
            await (isCancelled
                ? UnfinishedWorkStore.FinishAsync(efCoreScopeProvider, invoiceId, UnfinishedWork.PaymentKey, logger, mine)
                : UnfinishedWorkStore.StopAsync(
                    efCoreScopeProvider, invoiceId, UnfinishedWork.PaymentKey, mine, LeftAloneNote, CancellationToken.None));
            logger.LogWarning(
                "Skipped repeating interrupted payment follow-up for invoice {InvoiceId} because the invoice was cancelled, refunded, or edited afterwards.",
                invoiceId);
            return;
        }

        if (seen.IsGivenUp)
        {
            if (await UnfinishedWorkStore.StopAsync(
                    efCoreScopeProvider, invoiceId, UnfinishedWork.PaymentKey, mine, GivenUpNote, CancellationToken.None))
            {
                logger.LogWarning("The interrupted payment follow-up of invoice {InvoiceId} was given up after repeated attempts.", invoiceId);
            }

            return;
        }

        var entries = mine.GetEntries();
        if (entries.Count == 0)
        {
            await UnfinishedWorkStore.FinishAsync(efCoreScopeProvider, invoiceId, UnfinishedWork.PaymentKey, logger, mine);
            return;
        }

        var invoice = await invoiceService.GetInvoiceAsync(invoiceId, CancellationToken.None);
        if (invoice == null || invoice.IsDeleted || invoice.IsCancelled)
        {
            await UnfinishedWorkStore.FinishAsync(efCoreScopeProvider, invoiceId, UnfinishedWork.PaymentKey, logger, mine);
            return;
        }

        var paymentsById = (invoice.Payments ?? []).ToDictionary(p => p.Id);
        using (var repeated = (await RepeatedNotifications.LoadAsync(efCoreScopeProvider, invoiceId, mine.StartedAtUtc)).Begin())
        {
            foreach (var entry in entries)
            {
                await PublishEntryAsync(invoice, paymentsById, entry);
            }
        }

        await UnfinishedWorkStore.FinishAsync(efCoreScopeProvider, invoiceId, UnfinishedWork.PaymentKey, logger, mine);
        logger.LogWarning(
            "The site stopped after a payment of invoice {InvoiceId}. Its payment follow-up notifications were replayed now.",
            invoiceId);
    }

    private async Task PublishEntryAsync(
        Invoice invoice,
        IReadOnlyDictionary<Guid, Payment> paymentsById,
        string entry)
    {
        if (entry.StartsWith("C:", StringComparison.Ordinal) &&
            Guid.TryParseExact(entry.AsSpan(2), "N", out var createdPaymentId) &&
            paymentsById.TryGetValue(createdPaymentId, out var createdPayment) &&
            createdPayment.PaymentSuccess &&
            createdPayment.PaymentType == PaymentType.Payment)
        {
            createdPayment.Invoice = invoice;
            await notificationPublisher.PublishAsync(new PaymentCreatedNotification(createdPayment), CancellationToken.None);
            return;
        }

        if (entry.StartsWith("K:", StringComparison.Ordinal))
        {
            var parts = entry.Split(':');
            if (parts.Length == 3 &&
                Guid.TryParseExact(parts[1], "N", out var capturedPaymentId) &&
                decimal.TryParse(parts[2], NumberStyles.Number, CultureInfo.InvariantCulture, out var capturedAmount) &&
                paymentsById.TryGetValue(capturedPaymentId, out var capturedPayment))
            {
                capturedPayment.Invoice = invoice;
                await notificationPublisher.PublishAsync(
                    new PaymentCapturedNotification(capturedPayment, capturedAmount),
                    CancellationToken.None);
            }

            return;
        }

        if (entry == "E" || entry.StartsWith("E:", StringComparison.Ordinal))
        {
            Payment? payment = null;
            if (entry.Length > 2 &&
                Guid.TryParseExact(entry.AsSpan(2), "N", out var editPaymentId) &&
                paymentsById.TryGetValue(editPaymentId, out var foundPayment))
            {
                foundPayment.Invoice = invoice;
                payment = foundPayment;
            }

            await notificationPublisher.PublishAsync(
                new InvoicePaidByEditNotification(invoice, payment)
                {
                    WasPaidBefore = invoice.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.PaidBeforeEdit)
                },
                CancellationToken.None);
        }
    }
}
