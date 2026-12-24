using Merchello.Core.Payments.Models;

namespace Merchello.Core.Payments.Providers;

/// <summary>
/// The answer for a payment that does not fit the order: another amount or currency, for example because the order changed
/// while the payment page was open, or nothing that says which order it is for.
/// </summary>
internal static class PaymentMismatch
{
    /// <summary>
    /// Never record it as asked. But when the gateway took the money, it is no failed payment either: the shopper would pay
    /// once more. The webhook records what was really paid, and staff see the reference.
    /// </summary>
    internal static PaymentResult Create(bool isMoneyTaken, string message, string errorCode, string? transactionId) => new()
    {
        Success = false,
        Status = PaymentResultStatus.Failed,
        ErrorMessage = message,
        ErrorCode = errorCode,
        TransactionId = isMoneyTaken ? transactionId : null,
        IsTransientFailure = isMoneyTaken
    };

    /// <summary>
    /// For a payment that names no order. That does not make it the payment of somebody else, and it is no proof that this
    /// order was paid either. Only a payment that names another order is a plain failure.
    /// </summary>
    internal static PaymentResult CreateWithoutReference(bool isKnownUnpaid, string? transactionId) =>
        Create(!isKnownUnpaid, "The gateway does not say which order this payment is for.", "invoice_mismatch", transactionId);

    /// <summary>
    /// The same for an express payment whose money was taken.
    /// </summary>
    internal static ExpressCheckoutResult CreateExpress(string message, string errorCode, string transactionId) => new()
    {
        Success = false,
        Status = PaymentResultStatus.Failed,
        ErrorMessage = message,
        ErrorCode = errorCode,
        TransactionId = transactionId,
        IsTransientFailure = true
    };
}
