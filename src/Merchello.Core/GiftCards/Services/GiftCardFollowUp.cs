using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.GiftCards.Handlers;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.Payments.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.GiftCards.Services;

/// <summary>
/// Remembers, together with a refund, dispute, denied payment or cancellation, that the gift cards bought on the invoice
/// still have to be looked at. <see cref="GiftCardRefundClawbackHandler"/> normally does that at once and removes the
/// entry. When the site stops before that, or a card cannot be changed, <see cref="UnfinishedOrderJob"/> does it again.
/// </summary>
internal sealed class GiftCardFollowUp(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IServiceProvider serviceProvider,
    ILogger logger)
{
    // Above this only the first ones are kept. Each look at the cards sees everything that happened to the invoice.
    private const int MaxEntries = 20;

    private const string GivenUpNote =
        "Money for this order went back, or the order or its payment changed, and Merchello could not update the gift cards that were bought on it. It tried several times. Check them under Gift cards.";

    // What happened. The ID after it says to which refund, payment or order, so that each keeps its own entry.
    public const string Refunded = "Refunded";
    public const string RefundFailed = "RefundFailed";
    public const string PaymentDenied = "PaymentDenied";
    public const string DisputeOpened = "DisputeOpened";
    public const string DisputeEnded = "DisputeEnded";
    public const string OrderCancelled = "OrderCancelled";
    public const string InvoiceCancelled = "InvoiceCancelled";

    public static string Entry(string change, Guid id) => $"{change}:{id:N}";

    public static (string Change, Guid Id) Read(string entry)
    {
        var parts = entry.Split(':');
        return (parts[0], parts.Length == 2 && Guid.TryParseExact(parts[1], "N", out var id) ? id : Guid.Empty);
    }

    /// <summary>
    /// Looks for such a change in what is about to be saved, and sets the mark in the same transaction. Only invoices with a
    /// gift card that was issued or paid for get one. Other saves run no query.
    /// </summary>
    public static async Task MarkTrackedChangesAsync(MerchelloDbContext db, CancellationToken ct)
    {
        List<(Guid InvoiceId, string Entry)> changes = [];
        foreach (var entry in db.ChangeTracker.Entries<Payment>())
        {
            if (entry.State is EntityState.Added or EntityState.Modified && GetEntry(entry) is { } found)
            {
                changes.Add((entry.Entity.InvoiceId, found));
            }
        }

        foreach (var entry in db.ChangeTracker.Entries<Order>())
        {
            var status = entry.State == EntityState.Modified ? entry.Property(o => o.Status) : null;
            if (status is { CurrentValue: OrderStatus.Cancelled } && status.OriginalValue != OrderStatus.Cancelled)
            {
                changes.Add((entry.Entity.InvoiceId, Entry(OrderCancelled, entry.Entity.Id)));
            }
        }

        foreach (var entry in db.ChangeTracker.Entries<Invoice>())
        {
            var isCancelled = entry.State == EntityState.Modified ? entry.Property(i => i.IsCancelled) : null;
            if (isCancelled is { CurrentValue: true, OriginalValue: false })
            {
                changes.Add((entry.Entity.Id, Entry(InvoiceCancelled, entry.Entity.Id)));
            }
        }

        // An invoice that is new was imported with its history, and one that is deleted has no work left
        var tracked = changes.Count == 0 ? [] : db.ChangeTracker.Entries<Invoice>().ToDictionary(e => e.Entity.Id);
        var invoiceIds = changes
            .Select(c => c.InvoiceId)
            .Where(id => !tracked.TryGetValue(id, out var invoice) || invoice.State is not (EntityState.Added or EntityState.Deleted))
            .Distinct()
            .ToList();
        if (invoiceIds.Count == 0)
        {
            return;
        }

        var withCards = await db.Invoices
            .AsNoTracking()
            .Where(i => invoiceIds.Contains(i.Id) && !i.IsDeleted &&
                        (db.GiftCards.Any(g => g.SourceInvoiceId == i.Id) ||
                         (i.Orders!.Any(o => o.LineItems!.Any(l => l.LineItemType == LineItemType.GiftCard)) &&
                          i.Payments!.Any(p => p.PaymentType == PaymentType.Payment && p.PaymentSuccess))))
            .Select(i => i.Id)
            .ToListAsync(ct);
        foreach (var invoiceId in withCards.Order())
        {
            var invoice = tracked.TryGetValue(invoiceId, out var known)
                ? known.Entity
                : await db.Invoices.FirstAsync(i => i.Id == invoiceId, ct);
            Start(invoice, changes.Where(c => c.InvoiceId == invoiceId).Select(c => c.Entry));
        }
    }

    /// <summary>Looks at the gift cards again, once for each change that was not finished.</summary>
    public async Task RepeatAsync(Guid invoiceId, UnfinishedWork seen, CancellationToken ct)
    {
        if (await UnfinishedWorkStore.TryTakeOverAsync(
                efCoreScopeProvider, invoiceId, UnfinishedWork.GiftCardsKey, seen, ct) is not { } mine)
        {
            return;
        }

        if (seen.IsGivenUp)
        {
            if (await UnfinishedWorkStore.StopAsync(
                    efCoreScopeProvider, invoiceId, UnfinishedWork.GiftCardsKey, mine, GivenUpNote, CancellationToken.None))
            {
                logger.LogWarning("The gift cards of invoice {InvoiceId} could not be updated after several tries. Staff have a note.", invoiceId);
            }

            return;
        }

        // From here on a request to stop is no reason to leave it half done again
        var handler = ActivatorUtilities.CreateInstance<GiftCardRefundClawbackHandler>(serviceProvider);
        var isDone = true;
        foreach (var entry in mine.GetEntries())
        {
            if (await handler.RepeatAsync(invoiceId, entry, CancellationToken.None))
            {
                await UnfinishedWorkStore.FinishEntryAsync(efCoreScopeProvider, invoiceId, UnfinishedWork.GiftCardsKey, entry, logger);
            }
            else
            {
                isDone = false;
            }
        }

        if (isDone)
        {
            logger.LogWarning(
                "The gift cards of invoice {InvoiceId} were not updated when its money or status changed. That is done now.", invoiceId);
        }
    }

    private static string? GetEntry(EntityEntry<Payment> entry)
    {
        var payment = entry.Entity;
        var wasSuccessful = entry.State == EntityState.Modified && entry.Property(p => p.PaymentSuccess).OriginalValue;
        if (payment.PaymentType is PaymentType.Refund or PaymentType.PartialRefund)
        {
            return (wasSuccessful, payment.PaymentSuccess) switch
            {
                (false, true) => Entry(Refunded, payment.Id),
                (true, false) => Entry(RefundFailed, payment.Id),
                _ => null
            };
        }

        // A second dispute can end like the first one, and then only the chargeback is new
        if (payment is { PaymentType: PaymentType.Chargeback, ParentPaymentId: { } disputedId } && entry.State == EntityState.Added)
        {
            return Entry(DisputeEnded, disputedId);
        }

        if (payment.PaymentType != PaymentType.Payment || entry.State != EntityState.Modified)
        {
            return null;
        }

        if (payment.IsDisputed && !entry.Property(p => p.IsDisputed).OriginalValue)
        {
            return Entry(DisputeOpened, payment.Id);
        }

        if (!payment.IsDisputed && !string.IsNullOrEmpty(payment.DisputeStatus) &&
            payment.DisputeStatus != entry.Property(p => p.DisputeStatus).OriginalValue)
        {
            return Entry(DisputeEnded, payment.Id);
        }

        return wasSuccessful && !payment.PaymentSuccess &&
               entry.Property(p => p.CaptureStatus).OriginalValue == PaymentCaptureStatus.Captured
            ? Entry(PaymentDenied, payment.Id)
            : null;
    }

    private static void Start(Invoice invoice, IEnumerable<string> entries)
    {
        var now = DateTime.UtcNow;
        var data = new Dictionary<string, object>(invoice.ExtendedData);
        var existing = UnfinishedWork.Get(data, UnfinishedWork.GiftCardsKey);
        var detail = string.Join(',', (existing?.GetEntries() ?? []).Concat(entries).Distinct().Take(MaxEntries));
        (existing != null
                ? existing with { LastTryAtUtc = now, Detail = detail }
                : UnfinishedWork.Start(now, detail))
            .Set(data, UnfinishedWork.GiftCardsKey);
        invoice.ExtendedData = data;
        invoice.DateUpdated = now;
    }
}
