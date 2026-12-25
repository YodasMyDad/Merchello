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
    /// Whether to offer it: a payment can be recorded and the order still owes money.
    /// </summary>
    internal static bool IsOffered(Invoice invoice, IReadOnlyCollection<Payment> payments, IPaymentService paymentService) =>
        Check(invoice, payments, paymentService) is { Refusal: null, BalanceDue: > 0m };

    /// <returns>Why no payment can be recorded, in words for staff, or null. And what the order still owes.</returns>
    internal static (string? Refusal, decimal BalanceDue) Check(Invoice invoice, IReadOnlyCollection<Payment> payments, IPaymentService paymentService)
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
        return status.Status switch
        {
            InvoicePaymentStatus.ChargedBack => ("Cannot record payment for a charged-back invoice.", status.BalanceDue),
            InvoicePaymentStatus.Refunded => ("Cannot record payment for a refunded invoice.", status.BalanceDue),
            _ => (null, status.BalanceDue)
        };
    }
}
