using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.GiftCards.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.GiftCards.Services;

/// <summary>
/// Decides what happens to the issued gift cards of an invoice after money went back. <see cref="PurchasedGiftCards"/>
/// decides about the cards that are not issued yet, with the same reading of the money.
/// </summary>
/// <remarks>
/// <para>
/// The rule: a customer can use a bought card only while the store has the money for it. The money the store has is what
/// was captured, minus refunds, minus lost disputes. An unknown payment is not money. How it went back makes no difference.
/// </para>
/// <list type="number">
/// <item>Nothing is left: every card was refunded.</item>
/// <item>
/// Something is left: first a record says what money went back for. A return is never for a card. A cancelled order whose
/// value went back was refunded with all its cards. If less went back than a card cost, it was not for that card.
/// </item>
/// <item>
/// The rest can be for a card or for something else. For a card the customer could not use, because its order is
/// cancelled or its payment was disputed, <see cref="PurchasedGiftCardRefunds"/> says whether it was refunded, was not, or
/// that nobody can tell. A card that the customer could use was not refunded, as long as the other items cost that much.
/// If they did not, nobody can tell which card it was. Only money that goes back can take a card from a customer: not a
/// cancelled order or invoice, and not a dispute that the store has won.
/// </item>
/// <item>
/// A refunded card is cancelled. Spent money cannot be taken back, so a spent card is suspended with its rest, and staff
/// read how much is gone. When nobody can tell, the card is suspended and staff decide. If they let the customer use it,
/// only money that goes back later can change that (<see cref="GiftCardRefundDecision"/>).
/// </item>
/// <item>While a payment is disputed the money is not certain: its cards are suspended, and decided when the dispute ends.</item>
/// </list>
/// </remarks>
internal static class PurchasedGiftCardReview
{
    /// <summary>
    /// Works out what to do. Changes nothing itself.
    /// </summary>
    /// <param name="db">The database.</param>
    /// <param name="invoiceId">The invoice.</param>
    /// <param name="trigger">What happened.</param>
    /// <param name="endedDisputePaymentId">The payment of the dispute that has ended.</param>
    /// <param name="paymentService">Adds up the payments.</param>
    /// <param name="currencyService">Rounds amounts.</param>
    /// <param name="ct">Cancels the work.</param>
    /// <returns>Null when there is nothing to decide.</returns>
    public static async Task<PurchasedGiftCardReviewResult?> DecideAsync(
        MerchelloDbContext db,
        Guid invoiceId,
        PurchasedGiftCardReviewTrigger trigger,
        Guid? endedDisputePaymentId,
        IPaymentService paymentService,
        ICurrencyService currencyService,
        CancellationToken ct)
    {
        // Store credit, for example for a return, was not bought here.
        var cards = await db.GiftCards
            .AsNoTracking()
            .Where(g => g.SourceInvoiceId == invoiceId && g.CardType != GiftCardType.StoreCredit)
            .OrderBy(g => g.DateCreated)
            .ThenBy(g => g.Id)
            .ToListAsync(ct);
        if (cards.Count == 0 || await PurchasedGiftCards.LoadInvoiceAsync(db, invoiceId, ct) is not { } invoice)
        {
            return null;
        }

        // A payment can have another dispute that is still open. The end of that one decides about the cards.
        if ((invoice.Payments ?? []).Any(p => p.Id == endedDisputePaymentId && p.IsDisputed))
        {
            return null;
        }

        var status = PurchasedGiftCards.GetStatus(invoice, invoice.Payments ?? [], paymentService);
        var returned = status.TotalRefunded + status.TotalChargedBack;
        var refundIds = PurchasedGiftCardRefunds.GetRefundIds(invoice.Payments ?? []);
        var lines = (invoice.Orders ?? [])
            .SelectMany(order => (order.LineItems ?? []).Where(PurchasedGiftCards.IsGiftCard).Select(line => (Order: order, Line: line)))
            .ToDictionary(x => x.Line.Id);
        var open = cards.Where(c => c.Status is not (GiftCardStatus.Cancelled or GiftCardStatus.Expired)).ToList();
        var verdicts = open.ToDictionary(c => c.Id, _ => PurchasedGiftCardVerdict.Keep);
        var ofCancelledOrder = open.Where(c => GetOrder(c)?.Status == OrderStatus.Cancelled).Select(c => c.Id).ToHashSet();

        HashSet<Guid> samePrice = [];

        // The end of the dispute decides about these cards. The bank may report a lost dispute that nobody saw open.
        var waiting = open.Where(IsWaitingForThisDispute).ToList();
        var isWaiting = waiting.Select(c => c.Id).ToHashSet();
        if (trigger == PurchasedGiftCardReviewTrigger.PaymentDenied)
        {
            // The money was never there, so nobody could decide about it before. It can still come in, so nothing is final.
            var usable = open.Where(IsUsable).ToList();
            if (usable.Sum(GetLowestPrice) > PurchasedGiftCardRefunds.GetKeptMoney(invoice, status, currencyService))
            {
                foreach (var card in usable)
                {
                    verdicts[card.Id] = PurchasedGiftCardVerdict.Unclear;
                }
            }

            return GetResult(0m);
        }

        if (status.NetPayment <= 0m && (returned > 0m || trigger == PurchasedGiftCardReviewTrigger.InvoiceCancelled))
        {
            foreach (var card in open.Where(c => !IsDecided(c)))
            {
                verdicts[card.Id] = PurchasedGiftCardVerdict.Refunded;
            }

            Release(waiting.Where(c => verdicts[c.Id] == PurchasedGiftCardVerdict.Keep));
            return GetResult(returned);
        }

        // The bank gave the money back, so the cards are what they were before. Staff have seen every refund already when
        // they let the customer use a card.
        var isUnchanged = trigger == PurchasedGiftCardReviewTrigger.DisputeWon &&
            cards.Any(c => IsDecided(c) && (IsUsable(c) || GiftCardDisputeSuspension.IsSuspendedByDispute(c)));
        if (returned <= 0m || isUnchanged)
        {
            Release(waiting);
            return GetResult(0m);
        }

        var refund = await PurchasedGiftCardRefunds.GetUnitsAsync(
            db,
            invoice,
            lines.Values
                .Where(x => x.Order.Status != OrderStatus.Cancelled)
                .ToDictionary(
                    x => x.Line,
                    x => Math.Max(0, x.Line.Quantity - cards.Count(c => c.SourceLineItemId == x.Line.Id && IsInUse(c)))),
            status,
            currencyService,
            ct);
        var takesMoney = trigger is PurchasedGiftCardReviewTrigger.Refund or PurchasedGiftCardReviewTrigger.DisputeLost;
        var rounding = PurchasedGiftCardRefunds.GetGatewayRounding(invoice.Payments ?? [], invoice.CurrencyCode, currencyService);
        foreach (var card in open.Where(c => ofCancelledOrder.Contains(c.Id) && !IsDecided(c)))
        {
            var orderId = GetOrder(card)!.Id;
            if (refund.RefundedOrders.Contains(orderId))
            {
                verdicts[card.Id] = PurchasedGiftCardVerdict.Refunded;
            }
            else if ((refund.UnclearOrders.Contains(orderId) || CanBeFor(card)) && (isWaiting.Contains(card.Id) || IsUsable(card)))
            {
                verdicts[card.Id] = PurchasedGiftCardVerdict.Unclear;
            }
        }

        // A lost dispute is not for an item, so it only takes the cards that the store has no money for
        var isCoveredChargeback = trigger is PurchasedGiftCardReviewTrigger.DisputeLost or PurchasedGiftCardReviewTrigger.DisputeWon &&
            status.TotalRefunded <= 0m &&
            IsCovered(cards.Where(IsInUse).Concat(waiting));
        foreach (var ofLine in waiting
                     .Where(c => !isCoveredChargeback && !ofCancelledOrder.Contains(c.Id) && !IsDecided(c))
                     .ToLookup(c => c.SourceLineItemId))
        {
            // The cards that were taken back before are the first ones the money went back for.
            var takenBack = cards.Count(c => c.SourceLineItemId == ofLine.Key && !IsInUse(c) && !isWaiting.Contains(c.Id));
            var units = ofLine.Key is { } lineId ? refund.Units.GetValueOrDefault(lineId) : default;
            var refunded = Math.Max(0, units.Certain - takenBack);
            var unclear = Math.Max(0, units.Possible - takenBack);

            // Which one of equal cards was refunded makes no difference to the customer, but only an unspent card can
            // be taken back whole.
            foreach (var (card, index) in ofLine.OrderByDescending(c => c.CurrentBalance).ThenBy(c => c.Id).Select((c, i) => (c, i)))
            {
                verdicts[card.Id] = index < refunded
                    ? PurchasedGiftCardVerdict.Refunded
                    : index < unclear ? PurchasedGiftCardVerdict.Unclear : PurchasedGiftCardVerdict.Keep;
            }
        }

        // Whatever the reading, the customer cannot use more than the store has money for.
        var released = waiting.Where(c => verdicts[c.Id] == PurchasedGiftCardVerdict.Keep).ToList();
        var inUse = cards.Where(c => IsInUse(c) && (!verdicts.TryGetValue(c.Id, out var verdict) || verdict == PurchasedGiftCardVerdict.Keep)).ToList();
        if (!IsCovered(inUse.Concat(released)))
        {
            MarkUnclear(released);
            if (takesMoney && !IsCovered(inUse))
            {
                MarkUnclear(inUse.Where(IsUsable));
            }
        }

        // More money went back while staff still decide: they must know the new amount.
        if (takesMoney && refund.UnexplainedAmount > 0m)
        {
            MarkUnclear(open.Where(c => c.Status == GiftCardStatus.Suspended &&
                                        !isWaiting.Contains(c.Id) &&
                                        !GiftCardDisputeSuspension.IsSuspendedByDispute(c) &&
                                        GiftCardRefundDecision.Exists(c) &&
                                        verdicts[c.Id] == PurchasedGiftCardVerdict.Keep));
        }

        Release(released.Where(c => verdicts[c.Id] == PurchasedGiftCardVerdict.Keep));
        if (trigger == PurchasedGiftCardReviewTrigger.Refund && refund.UnexplainedAmount > 0m)
        {
            var amounts = (invoice.Payments ?? [])
                .Where(p => refundIds.Contains(p.Id))
                .Select(p => Math.Abs(p.Amount))
                .Append(refund.UnexplainedAmount)
                .ToList();
            samePrice.UnionWith(inUse
                .Where(c => IsUsable(c) &&
                            !IsDecided(c) &&
                            !ofCancelledOrder.Contains(c.Id) &&
                            verdicts[c.Id] == PurchasedGiftCardVerdict.Keep &&
                            amounts.Any(a => a >= GetLowestPrice(c) - rounding && a <= c.InitialBalance + rounding))
                .Select(c => c.Id));
        }

        return GetResult(refund.UnexplainedAmount > 0m ? refund.UnexplainedAmount : returned);

        Order? GetOrder(GiftCard card) =>
            card.SourceLineItemId is { } lineId && lines.TryGetValue(lineId, out var bought) ? bought.Order : null;

        bool IsWaitingForThisDispute(GiftCard card)
        {
            if (trigger is not (PurchasedGiftCardReviewTrigger.DisputeWon or PurchasedGiftCardReviewTrigger.DisputeLost))
            {
                return false;
            }

            var disputes = GiftCardDisputeSuspension.Read(card);
            return card.Status == GiftCardStatus.Suspended
                ? disputes.Count == 1 && disputes[0] == endedDisputePaymentId
                : trigger == PurchasedGiftCardReviewTrigger.DisputeLost;
        }

        bool IsInUse(GiftCard card) =>
            card.Status is not (GiftCardStatus.Cancelled or GiftCardStatus.Suspended) && !isWaiting.Contains(card.Id);

        bool IsDecided(GiftCard card) => GiftCardRefundDecision.Covers(card, refundIds);

        // Less than the price of the card was for something else, because the store kept the money for the card.
        bool CanBeFor(GiftCard card) =>
            refund.UnexplainedAmount > 0m && refund.UnexplainedAmount + rounding >= GetLowestPrice(card);

        bool IsCovered(IEnumerable<GiftCard> used) =>
            used.Sum(GetPrice) <= PurchasedGiftCardRefunds.GetKeptMoney(invoice, status, currencyService);

        // A card counts in full, unless records explain all the money that went back: then its share of a discount counts.
        decimal GetPrice(GiftCard card) =>
            refund.UnexplainedAmount <= 0m ? GetLowestPrice(card) : card.InitialBalance;

        decimal GetLowestPrice(GiftCard card) =>
            card.SourceLineItemId is { } lineId && lines.TryGetValue(lineId, out var bought)
                ? currencyService.Round(PurchasedGiftCardRefunds.GetLowestPrice(invoice, bought.Line), invoice.CurrencyCode)
                : card.InitialBalance;

        void MarkUnclear(IEnumerable<GiftCard> found)
        {
            foreach (var card in found.Where(c => !IsDecided(c)))
            {
                verdicts[card.Id] = PurchasedGiftCardVerdict.Unclear;
            }
        }

        void Release(IEnumerable<GiftCard> found)
        {
            foreach (var card in found.Where(c => c.Status == GiftCardStatus.Suspended))
            {
                verdicts[card.Id] = PurchasedGiftCardVerdict.Release;
            }
        }

        PurchasedGiftCardReviewResult GetResult(decimal unexplained) =>
            new(
                invoice,
                [.. open.Select(c => (c, verdicts[c.Id]))],
                ofCancelledOrder,
                samePrice,
                refundIds,
                unexplained,
                PurchasedGiftCardRefunds.DescribeReturned(status));
    }

    private static bool IsUsable(GiftCard card) =>
        card.Status is not (GiftCardStatus.Cancelled or GiftCardStatus.Suspended or GiftCardStatus.Expired);
}
