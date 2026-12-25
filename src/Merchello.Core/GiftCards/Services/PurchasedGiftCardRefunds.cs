using System.Linq.Expressions;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Returns.Models;
using Merchello.Core.Returns.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.GiftCards.Services;

/// <summary>
/// Works out which bought gift cards a refund was for. A refund is an amount, not a list of items, so this only claims
/// what the amounts and the records prove. The rest is for staff to decide.
/// </summary>
internal static class PurchasedGiftCardRefunds
{
    /// <summary>
    /// Gives the refunded cards for each line of <paramref name="giftLines"/>, and the refunded cancelled orders.
    /// </summary>
    /// <param name="db">The database.</param>
    /// <param name="invoice">The invoice, with its orders, lines and payments.</param>
    /// <param name="giftLines">
    /// The gift card lines of orders that are not cancelled, and how many cards of each could have been refunded. A card
    /// that the customer has and can use was not refunded.
    /// </param>
    /// <param name="status">The payment status of the invoice.</param>
    /// <param name="currencyService">Rounds amounts.</param>
    /// <param name="ct">Cancels the work.</param>
    public static async Task<PurchasedGiftCardRefund> GetUnitsAsync(
        MerchelloDbContext db,
        Invoice invoice,
        IReadOnlyDictionary<LineItem, int> giftLines,
        PaymentStatusDetails status,
        ICurrencyService currencyService,
        CancellationToken ct)
    {
        // Some gateways cannot charge the last digits of a currency. PaymentService accepts that difference, and so
        // nobody refunded it.
        var rounding = GetGatewayRounding(invoice.Payments ?? [], invoice.CurrencyCode, currencyService);
        var giftCardLines = giftLines
            .Select(x => (Line: x.Key, Refundable: x.Value, Price: x.Key.Amount, LowestPrice: GetLowestPrice(invoice, x.Key)))
            .ToList();

        // Lower than the refunds when something was paid twice, or when the order was edited after it was paid.
        var shortfall = Round(Math.Min(invoice.Total, status.TotalPaid) - status.NetPayment);
        if (status.TotalRefunded + status.TotalChargedBack > 0m && status.NetPayment <= 0m)
        {
            return new PurchasedGiftCardRefund(shortfall, GetAll(), GetCancelledOrderIds(), new HashSet<Guid>());
        }

        var (explained, refundedOrders, unclearOrders) = await GetExplainedRefundsAsync(db, invoice, status, rounding, Round, ct);
        var refunded = Math.Max(0m, shortfall - explained);
        if (refunded <= rounding)
        {
            return new PurchasedGiftCardRefund(0m, new Dictionary<Guid, RefundedGiftCardUnits>(), refundedOrders, unclearOrders);
        }

        // A card that the customer has and can use was not refunded, but a part of its price can have been.
        var canBePartOfAnIssuedCard = giftCardLines.Any(x =>
            x.Line.Quantity > x.Refundable && Round(x.LowestPrice) > refunded + rounding);
        var refundable = Round(invoice.Total - explained - giftCardLines.Sum(x => x.LowestPrice * (x.Line.Quantity - x.Refundable)));
        if (!canBePartOfAnIssuedCard && Math.Abs(refunded - refundable) <= rounding)
        {
            return new PurchasedGiftCardRefund(refunded, GetAll(), refundedOrders, unclearOrders);
        }

        var wholeCards = giftCardLines.ToDictionary(
            x => x.Line.Id,
            x => Enumerable.Range(1, x.Refundable).TakeWhile(units => Round(x.LowestPrice * units) <= refunded + rounding).Count());
        var otherItems = Round(refundable - giftCardLines.Sum(x => x.LowestPrice * x.Refundable));
        var isPartOfACard = refunded - otherItems - giftCardLines.Sum(x => x.Price * wholeCards[x.Line.Id]) > rounding;
        var units = giftCardLines.ToDictionary(
            x => x.Line.Id,
            x =>
            {
                // Whether the customer keeps a card of which a part was refunded is up to staff.
                var possible = isPartOfACard && x.LowestPrice > 0m
                    ? (int)Math.Min(x.Refundable, Math.Ceiling(refunded / x.LowestPrice))
                    : wholeCards[x.Line.Id];

                // Everything else on the invoice can be in the refund first. Only when the rest is the price of whole
                // cards of this line, there is no other reading.
                var onlyForThisLine = Round(refunded - (refundable - (x.LowestPrice * x.Refundable)));
                var certain = Enumerable.Range(1, possible).FirstOrDefault(units =>
                    !canBePartOfAnIssuedCard &&
                    onlyForThisLine > rounding &&
                    onlyForThisLine >= Round(x.LowestPrice * units) - rounding &&
                    onlyForThisLine <= Round(x.Price * units) + rounding);
                return new RefundedGiftCardUnits(certain, possible);
            });
        return new PurchasedGiftCardRefund(refunded, units, refundedOrders, unclearOrders);

        Dictionary<Guid, RefundedGiftCardUnits> GetAll() =>
            giftCardLines.ToDictionary(x => x.Line.Id, x => new RefundedGiftCardUnits(x.Refundable, x.Refundable));

        HashSet<Guid> GetCancelledOrderIds() =>
            (invoice.Orders ?? []).Where(o => o.Status == OrderStatus.Cancelled).Select(o => o.Id).ToHashSet();

        decimal Round(decimal amount) => currencyService.Round(amount, invoice.CurrencyCode);
    }

    /// <summary>
    /// What the store has of the payments, after refunds and lost disputes. A gateway can have rounded each payment down.
    /// </summary>
    public static decimal GetKeptMoney(Invoice invoice, PaymentStatusDetails status, ICurrencyService currencyService) =>
        status.NetPayment + GetGatewayRounding(
            (invoice.Payments ?? []).Where(p => p.PaymentType == PaymentType.Payment), invoice.CurrencyCode, currencyService);

    /// <summary>
    /// Finds the refunds and lost disputes that count.
    /// </summary>
    public static readonly Expression<Func<Payment, bool>> IsReturnedMoney = p =>
        p.PaymentSuccess &&
        (p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund || p.PaymentType == PaymentType.Chargeback);

    public static IReadOnlyCollection<Guid> GetRefundIds(IEnumerable<Payment> payments) =>
        payments.AsQueryable().Where(IsReturnedMoney).Select(p => p.Id).ToList();

    /// <summary>
    /// How a text for staff calls the money that went back.
    /// </summary>
    public static string DescribeReturned(PaymentStatusDetails status) =>
        (status.TotalRefunded > 0m, status.TotalChargedBack > 0m) switch
        {
            (true, true) => "refund and chargeback",
            (false, true) => "chargeback",
            _ => "refund"
        };

    /// <summary>
    /// The most that these payments and refunds can differ from the amounts of the invoice, because the gateway rounds them.
    /// </summary>
    public static decimal GetGatewayRounding(IEnumerable<Payment> payments, string currencyCode, ICurrencyService currencyService)
    {
        var counted = payments.Where(p => p.PaymentSuccess).ToList();
        return counted.Count * PaymentService.GetProviderCurrencyRoundingTolerance(counted, currencyCode, currencyService);
    }

    /// <summary>
    /// The money that went back and that a record explains: a return, or a cancelled order. Gift cards cannot be
    /// returned. A refund of one cancelled order that could also have been for another one leaves both unclear.
    /// </summary>
    private static async Task<(decimal Explained, HashSet<Guid> RefundedOrders, HashSet<Guid> UnclearOrders)> GetExplainedRefundsAsync(
        MerchelloDbContext db,
        Invoice invoice,
        PaymentStatusDetails status,
        decimal rounding,
        Func<decimal, decimal> round,
        CancellationToken ct)
    {
        var payments = (invoice.Payments ?? []).ToList();
        var refunds = payments
            .AsQueryable()
            .Where(IsReturnedMoney)
            .AsEnumerable()
            .Select(p => (p.Id, Amount: round(Math.Abs(p.Amount))))
            .ToList();

        // Money that was paid twice is not for an item, and is not part of the shortfall either.
        var paidTooMuch = round(status.TotalPaid - invoice.Total);
        TakeFirst(r => paidTooMuch > rounding && IsSame(r.Amount, paidTooMuch));

        var explained = 0m;
        var returns = await db.Returns
            .AsNoTracking()
            .Where(r => r.InvoiceId == invoice.Id)
            .ToListAsync(ct);

        // One return can be refunded over several payments.
        var elsewhere = ReturnRefundPlans.GetRefundsElsewhere(DateTime.MinValue, payments, returns).Select(p => p.Id).ToHashSet();
        foreach (var refund in payments.Where(p =>
                     p.PaymentType is PaymentType.Refund or PaymentType.PartialRefund && !elsewhere.Contains(p.Id)))
        {
            explained += TakeFirst(r => r.Id == refund.Id);
        }

        // Staff can also accept a return and refund it from the payment.
        foreach (var open in returns.Where(r => r is
                 {
                     RefundPaymentId: null,
                     GiftCardId: null,
                     Status: ReturnStatus.Approved or ReturnStatus.InTransit or ReturnStatus.Received or ReturnStatus.Processing or ReturnStatus.Completed
                 } && ReturnRefundPlans.Load(r, payments, returns.Where(other => other.Id != r.Id))?.Refunded.Any() != true))
        {
            explained += TakeFirst(r => IsSame(r.Amount, round(open.RefundAmount)));
        }

        var cancelledOrders = (invoice.Orders ?? [])
            .Where(o => o.Status == OrderStatus.Cancelled)
            .Select(o => (o.Id, Value: GetOrderValue(invoice, o, round)))
            .ToList();
        var matched = new Dictionary<Guid, decimal>();
        foreach (var order in cancelledOrders.ToList())
        {
            var amount = TakeFirst(r => IsValueOf(r.Amount, order.Value));
            if (amount > 0m)
            {
                explained += amount;
                matched[order.Id] = amount;
                cancelledOrders.Remove(order);
            }
        }

        // One refund for several orders, or several refunds for one.
        var rest = refunds.Sum(r => r.Amount);
        if (rest > 0m &&
            cancelledOrders.Count > 0 &&
            IsValueOf(rest, (cancelledOrders.Sum(o => o.Value.Lowest), cancelledOrders.Sum(o => o.Value.Highest))))
        {
            explained += rest;
            foreach (var order in cancelledOrders)
            {
                matched[order.Id] = rest;
            }

            cancelledOrders.Clear();
        }

        var unclear = cancelledOrders.Where(o => matched.Values.Any(amount => IsValueOf(amount, o.Value))).Select(o => o.Id).ToHashSet();
        if (unclear.Count > 0)
        {
            unclear.UnionWith(matched.Where(m => cancelledOrders.Any(o => IsValueOf(m.Value, o.Value))).Select(m => m.Key));
        }

        return (explained, matched.Keys.Except(unclear).ToHashSet(), unclear);

        bool IsValueOf(decimal amount, (decimal Lowest, decimal Highest) value) =>
            amount >= value.Lowest - rounding && amount <= value.Highest + rounding;

        bool IsSame(decimal amount, decimal expected) => Math.Abs(amount - expected) <= rounding;

        decimal TakeFirst(Func<(Guid Id, decimal Amount), bool> isMatch)
        {
            var index = refunds.FindIndex(r => r.Amount > 0m && isMatch(r));
            if (index < 0)
            {
                return 0m;
            }

            var amount = refunds[index].Amount;
            refunds.RemoveAt(index);
            return amount;
        }
    }

    /// <summary>
    /// What the customer paid for an order: at least its items, at most also its shipping with tax. The invoice does not
    /// store the tax of one order, so rounding may differ by a cent for each line.
    /// </summary>
    private static (decimal Lowest, decimal Highest) GetOrderValue(Invoice invoice, Order order, Func<decimal, decimal> round)
    {
        var isTaxExempt = InvoiceTaxShippingHelper.IsInvoiceTaxExempt(invoice);
        var lines = (order.LineItems ?? [])
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon or LineItemType.GiftCard)
            .ToList();
        var lowest = 0m;
        var highest = 0m;
        foreach (var line in lines)
        {
            var taxFactor = line.IsTaxable && line.LineItemType != LineItemType.GiftCard ? 1m + (Math.Max(0m, line.TaxRate) / 100m) : 1m;
            var isWithTax = line.GetPricesIncludeTax(invoice.PricesIncludeTax);
            var factor = (isWithTax, isTaxExempt) switch
            {
                (true, true) => 1m / taxFactor,
                (false, false) => taxFactor,
                _ => 1m
            };
            lowest += round(GetLowestPrice(invoice, line) * line.Quantity * factor) - 0.01m;
            highest += round(line.Amount * line.Quantity * factor) + 0.01m;
        }

        var highestTaxRate = lines.Select(li => Math.Max(0m, li.TaxRate)).DefaultIfEmpty(0m).Max();
        return (Math.Max(0.01m, lowest), highest + round(order.ShippingCost * (1m + (highestTaxRate / 100m))));
    }

    /// <summary>
    /// The least the customer can have paid for one unit of a line. An order discount can count for all its lines, or
    /// staff can see it as a discount on the other items only.
    /// </summary>
    public static decimal GetLowestPrice(Invoice invoice, LineItem line)
    {
        var discounts = (invoice.Orders ?? [])
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => li.LineItemType == LineItemType.Discount && !li.IsShippingDiscount() && !li.IsPaymentFeeDiscount())
            .ToList();
        var linked = discounts.Where(d => d.GetParentLineItemId().HasValue || !string.IsNullOrEmpty(d.DependantLineItemSku)).ToList();
        var onThisLine = linked
            .Where(d => d.GetParentLineItemId() == line.Id || (!string.IsNullOrEmpty(line.Sku) && d.DependantLineItemSku == line.Sku))
            .Sum(GetAmount);
        var onTheOrder = Math.Max(0m, invoice.SubTotal - invoice.AdjustedSubTotal - linked.Sum(GetAmount));
        var share = invoice.SubTotal > 0m ? Math.Min(1m, onTheOrder / invoice.SubTotal) : 0m;
        return Math.Max(0m, (line.Amount * (1m - share)) - (onThisLine / Math.Max(1, line.Quantity)));

        static decimal GetAmount(LineItem discount) => Math.Abs(discount.Amount * Math.Max(1, discount.Quantity));
    }
}
