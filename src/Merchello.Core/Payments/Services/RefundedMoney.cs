using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// Which part of the refunds the customer does not owe again. Money given back on an order that asked for nothing is not
/// owed: a goodwill refund, an item that is taken off later. Each refund keeps its part (<see cref="Payment.RefundNotOwed"/>)
/// from the moment it is made, because the total can change afterwards.
/// <para>
/// The parts together never count for more than what is open, so they stay right when the customer pays once more. Only a
/// new total needs them to be written again, see <see cref="KeepAfterEditAsync"/>.
/// </para>
/// </summary>
internal static class RefundedMoney
{
    /// <summary>
    /// The part of the refunds that is not owed again, at this total. Refunds of older versions have no part of their own.
    /// Then the refunds are not owed when the payments together reach the total.
    /// </summary>
    internal static decimal GetNotOwed(IReadOnlyCollection<Payment> payments, decimal totalPaid, decimal netPayment, decimal invoiceTotal)
    {
        var refunds = payments.Where(IsMadeRefund).ToList();
        var notOwed = refunds.Any(r => r.RefundNotOwed == null)
            ? totalPaid >= invoiceTotal ? refunds.Sum(r => Math.Abs(r.Amount)) : 0m
            : refunds.Sum(r => r.RefundNotOwed ?? 0m);
        return Math.Min(notOwed, Math.Max(0m, invoiceTotal - netPayment));
    }

    /// <summary>Call before a new refund is saved, under the lock of its invoice.</summary>
    internal static async Task KeepAsync(MerchelloDbContext db, IPaymentService paymentService, Invoice? invoice, Payment refund, CancellationToken cancellationToken)
    {
        if (invoice == null)
        {
            return;
        }

        var earlier = await db.Payments.Where(p => p.InvoiceId == invoice.Id && p.Id != refund.Id).ToListAsync(cancellationToken);
        var before = Calculate(paymentService, invoice, earlier, invoice.Total);

        // Refunds of an older version get a part of their own, or this one would be judged by the old rule
        var isNotOwed = before.TotalPaid >= invoice.Total;
        foreach (var old in earlier.Where(p => IsMadeRefund(p) && p.RefundNotOwed == null))
        {
            old.RefundNotOwed = isNotOwed ? Math.Abs(old.Amount) : 0m;
        }

        // Unmatched money was never a payment for the order, so the order still has to be paid when it goes back
        if (PaymentAttempts.IsUnmatchedMoney(invoice, refund.ParentPaymentId))
        {
            refund.RefundNotOwed = 0m;
            return;
        }

        if (before.BalanceDue <= 0m)
        {
            refund.RefundNotOwed = Math.Max(0m, invoice.Total - before.NetPayment + Math.Abs(refund.Amount) - before.RefundedNotOwed);
            return;
        }

        // While money is due, a refund is due again as well. But one that failed and is made after all stays what it was.
        var failed = earlier.FirstOrDefault(p =>
            p is { PaymentSuccess: false, PaymentType: PaymentType.Refund or PaymentType.PartialRefund, RefundNotOwed: > 0m } &&
            p.ParentPaymentId == refund.ParentPaymentId &&
            p.Amount == refund.Amount);
        refund.RefundNotOwed = failed?.RefundNotOwed ?? 0m;
        if (failed != null)
        {
            failed.RefundNotOwed = 0m;
        }
    }

    /// <summary>
    /// Call before a new total is saved. What is added to an order is due, also when an item was taken off and refunded
    /// before: so the parts go down with the total, and do not come back when it goes up.
    /// </summary>
    internal static async Task KeepAfterEditAsync(
        MerchelloDbContext db,
        IPaymentService paymentService,
        Invoice invoice,
        IReadOnlyCollection<Payment> payments,
        decimal totalBefore,
        CancellationToken cancellationToken)
    {
        if (!payments.Any(IsMadeRefund))
        {
            return;
        }

        var left = Calculate(paymentService, invoice, payments, invoice.Total, totalBefore).RefundedNotOwed;
        var refunds = await db.Payments
            .Where(p => p.InvoiceId == invoice.Id && p.PaymentSuccess && (p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund))
            .ToListAsync(cancellationToken);

        // What the customer paid once more was for the oldest refunds
        foreach (var refund in refunds.OrderByDescending(r => r.DateCreated))
        {
            refund.RefundNotOwed = Math.Min(left, refund.RefundNotOwed ?? Math.Abs(refund.Amount));
            left -= refund.RefundNotOwed.Value;
        }
    }

    /// <summary>
    /// Call before a part of a refund that failed is taken off it. What still counts as refunded keeps no more than its share.
    /// The failed part keeps its own share, for when it is made after all.
    /// </summary>
    internal static void Divide(Payment refund, Payment failedPart)
    {
        if (refund.RefundNotOwed is not { } notOwed)
        {
            return;
        }

        failedPart.RefundNotOwed = Math.Min(notOwed, Math.Abs(failedPart.Amount));
        refund.RefundNotOwed = notOwed - failedPart.RefundNotOwed;
    }

    /// <summary>A lost dispute can still be won, so it does not count here.</summary>
    private static PaymentStatusDetails Calculate(
        IPaymentService paymentService,
        Invoice invoice,
        IEnumerable<Payment> payments,
        decimal total,
        decimal? totalBefore = null) =>
        paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = payments.Where(p => p.PaymentType != PaymentType.Chargeback),
            InvoiceTotal = total,
            InvoiceTotalBefore = totalBefore,
            CurrencyCode = invoice.CurrencyCode
        });

    private static bool IsMadeRefund(Payment payment) =>
        payment is { PaymentSuccess: true, PaymentType: PaymentType.Refund or PaymentType.PartialRefund };
}
