using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;

namespace Merchello.Core.Accounting.Extensions;

/// <summary>
/// Extension methods for Payment calculations.
/// </summary>
public static class PaymentExtensions
{
    /// <summary>
    /// Gets the refundable amount for a payment.
    /// Only payments (not refunds) have a refundable amount, calculated as the original
    /// amount minus the sum of all existing refund amounts.
    /// </summary>
    public static decimal GetRefundableAmount(this Payment payment)
    {
        if (payment.PaymentType != PaymentType.Payment ||
            !payment.PaymentSuccess ||
            payment.CaptureStatus != PaymentCaptureStatus.Captured)
            return 0;

        var existingRefunds = payment.Refunds?
            .Where(r => r.PaymentSuccess)
            .Sum(r => Math.Abs(r.Amount)) ?? 0;
        return Math.Max(0m, payment.Amount - existingRefunds);
    }

    /// <summary>
    /// Gets the total refunded amount for a payment (excluding lost chargebacks).
    /// </summary>
    public static decimal GetRefundedAmount(this Payment payment)
    {
        if (payment.PaymentType != PaymentType.Payment || !payment.PaymentSuccess)
        {
            return 0m;
        }

        return payment.Refunds?
            .Where(r => r.PaymentSuccess &&
                        r.PaymentType is PaymentType.Refund or PaymentType.PartialRefund)
            .Sum(r => Math.Abs(r.Amount)) ?? 0m;
    }

    /// <summary>
    /// Gets the total lost chargeback amount for a payment (excluding merchant refunds).
    /// </summary>
    public static decimal GetChargedBackAmount(this Payment payment)
    {
        if (payment.PaymentType != PaymentType.Payment || !payment.PaymentSuccess)
        {
            return 0m;
        }

        return payment.Refunds?
            .Where(r => r.PaymentSuccess &&
                        r.PaymentType == PaymentType.Chargeback)
            .Sum(r => Math.Abs(r.Amount)) ?? 0m;
    }
}
