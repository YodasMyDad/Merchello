using System.Globalization;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Data;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.GiftCards.Services;

/// <summary>
/// Decides which gift cards that were bought on an invoice may be issued now, and tells staff why the others are not.
/// A card is money once it is issued, so every reason to wait or to stop is checked here, in one place.
/// </summary>
internal static class PurchasedGiftCards
{
    /// <summary>
    /// Works out what is left to issue. Issues nothing itself.
    /// </summary>
    /// <returns>Null when there is nothing to issue or to explain, for example when the invoice is not paid in full.</returns>
    public static async Task<PurchasedGiftCardPlan?> CreatePlanAsync(
        MerchelloDbContext db,
        Guid invoiceId,
        IPaymentService paymentService,
        ICurrencyService currencyService,
        CancellationToken ct)
    {
        var invoice = await LoadInvoiceAsync(db, invoiceId, ct);
        if (invoice is not { IsCancelled: false, IsDeleted: false })
        {
            return null;
        }

        var bought = (invoice.Orders ?? [])
            .SelectMany(order => (order.LineItems ?? []).Where(IsGiftCard).Select(line => (Order: order, Line: line)))
            .ToList();
        if (bought.Count == 0)
        {
            return null;
        }

        var issued = (await db.GiftCards
                .Where(g => g.SourceInvoiceId == invoiceId && g.SourceLineItemId != null)
                .Select(g => new { LineItemId = g.SourceLineItemId!.Value, g.IssuanceIndex, g.Status })
                .ToListAsync(ct))
            .ToLookup(g => g.LineItemId);
        var missing = bought.Where(x => issued[x.Line.Id].Count() < x.Line.Quantity).ToList();
        var payments = invoice.Payments ?? [];

        // A later refund does not undo that the invoice was paid in full.
        if (GetStatus(invoice, payments.Where(p => p.PaymentType == PaymentType.Payment), paymentService).Status != InvoicePaymentStatus.Paid)
        {
            return null;
        }

        var status = GetStatus(invoice, payments, paymentService);
        List<string> notes = [];
        if (status.TotalRefunded + status.TotalChargedBack > 0m &&
            !payments.Any(p => p.IsDisputed) &&
            PurchasedGiftCardRefunds.GetKeptMoney(invoice, status, currencyService) >= invoice.Total)
        {
            notes.AddRange(bought
                .Where(x => x.Order.Status != OrderStatus.Cancelled)
                .Select(x => (x.Line, Units: issued[x.Line.Id].Count(card => IsTakenBack(card.Status))))
                .Where(x => x.Units > 0)
                .Select(x => $"{Describe(x.Line, x.Units)} was taken back after a refund, but the order is paid in full again. If the customer should get it, activate the card under Gift cards, or issue a new one there if it was cancelled."));
        }

        if (missing.Count == 0)
        {
            return notes.Count == 0 ? null : new PurchasedGiftCardPlan(invoice, [], [], 0m, [], notes);
        }

        var returnedAs = PurchasedGiftCardRefunds.DescribeReturned(status);
        var refund = await PurchasedGiftCardRefunds.GetUnitsAsync(
            db,
            invoice,
            bought
                .Where(x => x.Order.Status != OrderStatus.Cancelled)
                .ToDictionary(x => x.Line, x => Math.Max(0, x.Line.Quantity - issued[x.Line.Id].Count(card => !IsTakenBack(card.Status)))),
            status,
            currencyService,
            ct);

        // Whatever the refund was for, the customer never gets more cards than the store has money for.
        var returned = status.TotalRefunded + status.TotalChargedBack;
        var unclearAmount = refund.UnexplainedAmount > 0m ? refund.UnexplainedAmount : returned;
        var money = PurchasedGiftCardRefunds.GetKeptMoney(invoice, status, currencyService) -
                    bought.Sum(x => GetPrice(x.Line) * issued[x.Line.Id].Count(card => !IsTakenBack(card.Status)));
        List<PurchasedGiftCard> toIssue = [];
        List<PurchasedGiftCard> unclear = [];
        foreach (var (order, line) in missing)
        {
            var used = issued[line.Id].ToList();
            var missingUnits = line.Quantity - used.Count;
            if (order.Status == OrderStatus.Cancelled)
            {
                notes.Add($"{Describe(line, missingUnits)} was not issued, because its order is cancelled. Refund the customer if you have not done that yet.");
                continue;
            }

            // The same rule as for downloads: only the short post-purchase window does not make a paid card wait.
            order.Invoice = invoice;
            if (order.Status == OrderStatus.OnHold &&
                !await OrderHoldState.CanReleaseAsync(db, order, OrderHoldOwner.PostPurchase, ct))
            {
                notes.Add($"{Describe(line, missingUnits)} waits because its order is on hold. It is issued when you release the order.");
                continue;
            }

            if (payments.Any(p => p.IsDisputed))
            {
                notes.Add($"{Describe(line, missingUnits)} waits because a payment is disputed. It is issued when the dispute is won.");
                continue;
            }

            var refunded = refund.Units.GetValueOrDefault(line.Id);
            var gone = Math.Clamp(refunded.Certain - used.Count(card => IsTakenBack(card.Status)), 0, missingUnits);
            var unclearUnits = Math.Clamp(refunded.Possible, gone, missingUnits) - gone;
            var price = GetPrice(line);
            for (var left = missingUnits - gone - unclearUnits; left > 0 && returned > 0m; left--)
            {
                if (price > money)
                {
                    unclearUnits += left;
                    break;
                }

                money -= price;
            }

            if (gone > 0)
            {
                notes.Add($"{Describe(line, gone)} was not issued, because the money for it was refunded. If the customer should still get it, issue a card by hand under Gift cards.");
            }

            if (unclearUnits > 0)
            {
                notes.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{Describe(line, unclearUnits)} was not issued yet, because it is not clear what the {returnedAs} of {unclearAmount:0.00} {invoice.CurrencyCode} was for: the gift card, or something else. If the customer should still get the gift card, press \"Issue gift card\" on this order. If the {returnedAs} was for the gift card, there is nothing to do."));
            }

            var freeSlots = Enumerable.Range(0, line.Quantity + used.Count)
                .Where(slot => used.All(card => card.IssuanceIndex != slot))
                .Take(missingUnits - gone)
                .ToList();
            Add(toIssue, line, freeSlots.SkipLast(unclearUnits));
            Add(unclear, line, freeSlots.TakeLast(unclearUnits));
        }

        return new PurchasedGiftCardPlan(
            invoice,
            toIssue,
            unclear,
            unclearAmount,
            PurchasedGiftCardRefunds.GetRefundIds(payments),
            notes);

        decimal GetPrice(LineItem line) =>
            currencyService.Round(PurchasedGiftCardRefunds.GetLowestPrice(invoice, line), invoice.CurrencyCode);

        static void Add(List<PurchasedGiftCard> cards, LineItem line, IEnumerable<int> slots)
        {
            if (slots.ToList() is { Count: > 0 } lineSlots)
            {
                cards.Add(new PurchasedGiftCard(line, lineSlots));
            }
        }
    }

    /// <summary>
    /// The invoice with everything that says what happens to its gift cards.
    /// </summary>
    public static Task<Invoice?> LoadInvoiceAsync(MerchelloDbContext db, Guid invoiceId, CancellationToken ct) =>
        db.Invoices
            .AsNoTracking()
            .Include(i => i.Payments)
            .Include(i => i.Orders!)
                .ThenInclude(o => o.LineItems)
            .AsSplitQuery()
            .FirstOrDefaultAsync(i => i.Id == invoiceId, ct);

    /// <summary>
    /// What these payments of the invoice add up to.
    /// </summary>
    public static PaymentStatusDetails GetStatus(Invoice invoice, IEnumerable<Payment> payments, IPaymentService paymentService) =>
        paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = payments,
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode,
            StoreCurrencyCode = invoice.StoreCurrencyCode
        });

    /// <summary>
    /// How staff see a card in a note.
    /// </summary>
    public static string Describe(LineItem line, int units) =>
        string.Create(CultureInfo.InvariantCulture, $"Gift card \"{line.Name}\" ({units} x {line.Amount:0.00})");

    public static bool IsGiftCard(LineItem line) =>
        line is { LineItemType: LineItemType.GiftCard, Quantity: > 0, Amount: > 0m };

    // The customer cannot use such a card, so a refund may have been for it.
    private static bool IsTakenBack(GiftCardStatus status) => status is GiftCardStatus.Cancelled or GiftCardStatus.Suspended;
}
