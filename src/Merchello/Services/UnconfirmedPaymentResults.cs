using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;

namespace Merchello.Services;

/// <summary>
/// Shared wording and results for payment attempts whose outcome the gateway never confirmed. The shopper may have
/// been charged, so these never read as a decline and callers keep split-tender gift card holds.
/// </summary>
internal static class UnconfirmedPaymentResults
{
    internal const string Status = "unconfirmed";

    /// <summary>
    /// This request charged nothing, but it says nothing about an earlier one either. The checkout keeps its
    /// idempotency key, so a retry can still find that earlier payment.
    /// </summary>
    internal const string NotChargedStatus = "notCharged";

    internal const string Message =
        "We couldn't confirm your payment and you may have been charged. Please check your bank or email before trying again.";

    internal static bool IsUnconfirmed(Payment? result) =>
        result?.PaymentResult is { Success: false, IsTransientFailure: true };

    /// <summary>
    /// Whether the gateway was not asked, because another payment for the order is not finished.
    /// </summary>
    internal static bool WasNotSent(Payment? result) => result?.PaymentResult is { WasNotSent: true };

    /// <summary>
    /// Whether the shopper paid, and got part of it back before the shop knew about the payment. The order goes ahead, as
    /// it does after any other partial refund.
    /// </summary>
    internal static bool IsPaidWithLaterRefund(InvoicePaymentStatus status, Payment? payment) =>
        status == InvoicePaymentStatus.PartiallyRefunded && payment?.PaymentResult is { Success: true, Refunds.Count: > 0 };

    internal static ProcessPaymentResultDto CreateNotSent(Guid invoiceId, PaymentResult refusal) => new()
    {
        Success = false,
        InvoiceId = invoiceId,
        Status = NotChargedStatus,
        ErrorMessage = refusal.ErrorMessage
    };

    /// <summary>
    /// The page locks itself on <see cref="Status"/>, as it does after a card payment without an answer.
    /// </summary>
    internal static CheckoutApiResult CreateExpress(Guid? invoiceId, string message = Message) =>
        CheckoutApiResult.Ok(new ExpressCheckoutResponseDto
        {
            Success = false,
            InvoiceId = invoiceId,
            Status = Status,
            ErrorMessage = message,
            ErrorCode = "PAYMENT_UNCONFIRMED"
        });

    internal static ProcessPaymentResultDto Create(Guid invoiceId) => new()
    {
        Success = false,
        InvoiceId = invoiceId,
        Status = Status,
        ErrorMessage = Message
    };
}
