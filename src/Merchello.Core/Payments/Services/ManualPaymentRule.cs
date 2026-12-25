using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// The only place that decides whether staff can record a payment for an order: the service that records it, and the
/// screens that offer it.
/// </summary>
internal static class ManualPaymentRule
{
    /// <summary>
    /// Whether to offer it: a payment can be recorded and money is missing. That can be a refund that nobody asks for, when
    /// the customer pays it all the same.
    /// </summary>
    internal static bool IsOffered(Invoice invoice, IReadOnlyCollection<Payment> payments, IPaymentService paymentService) =>
        Check(invoice, payments, paymentService) is { Refusal: null, Missing: > 0m };

    /// <returns>Why no payment can be recorded, in words for staff, or null. And what is missing from the total, refunds included.</returns>
    internal static (string? Refusal, decimal Missing) Check(Invoice invoice, IReadOnlyCollection<Payment> payments, IPaymentService paymentService)
    {
        if (invoice.IsDeleted || invoice.IsCancelled)
        {
            return ("Cannot record payment for a cancelled or deleted invoice.", 0m);
        }

        var status = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = PaymentAttempts.WithoutReturnedUnmatched(invoice, payments),
            InvoiceTotal = invoice.Total,
            CurrencyCode = invoice.CurrencyCode
        });
        var missing = status.BalanceDue + status.RefundedNotOwed;
        return status.Status switch
        {
            InvoicePaymentStatus.ChargedBack => ("Cannot record payment for a charged-back invoice.", missing),
            InvoicePaymentStatus.Refunded => ("Cannot record payment for a refunded invoice.", missing),
            _ => (null, missing)
        };
    }
}
