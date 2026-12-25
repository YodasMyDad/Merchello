using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;

namespace Merchello.Core.Tax.Services;

/// <summary>
/// Something that gives back a part of a sale: a refund payment, or a return that was settled with store credit.
/// </summary>
/// <param name="Id">The refund payment, or the return.</param>
/// <param name="Amount">What was given back, as a positive amount in the currency of the invoice.</param>
/// <param name="DateUtc">When it was given back.</param>
/// <param name="IsMade">False for a refund that failed after all.</param>
/// <param name="Reason">For the tax provider.</param>
internal sealed record TaxRefund(Guid Id, decimal Amount, DateTime DateUtc, bool IsMade, string? Reason)
{
    /// <summary>What the return at the tax provider is remembered by.</summary>
    public string Key => Id.ToString("N");

    public static TaxRefund? FromPayment(Payment payment) =>
        payment.PaymentType is PaymentType.Refund or PaymentType.PartialRefund
            ? new(payment.Id, Math.Abs(payment.Amount), payment.DateCreated, payment.PaymentSuccess, payment.RefundReason)
            : null;
}
