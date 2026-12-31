namespace Merchello.Core.Payments.Models;

/// <summary>
/// Result of processing a refund.
/// </summary>
public class RefundResult
{
    /// <summary>
    /// Whether the refund was successful.
    /// </summary>
    public bool Success { get; init; }

    /// <summary>
    /// Parent payment ID associated with this refund when hydrated from persisted idempotency records.
    /// </summary>
    public Guid? ParentPaymentId { get; init; }

    /// <summary>
    /// Invoice ID associated with this refund when hydrated from persisted idempotency records.
    /// </summary>
    public Guid? InvoiceId { get; init; }

    /// <summary>
    /// Refund transaction ID from the payment provider. Give it for a failed or refused refund too, when the provider has
    /// one: then a webhook about that refund is not taken for one about another refund of the same amount.
    /// </summary>
    public string? RefundTransactionId { get; init; }

    /// <summary>
    /// Optional component provider refund transaction IDs when a single logical refund spans
    /// multiple underlying charges (e.g., Nets Easy multi-charge split refunds).
    /// </summary>
    public IReadOnlyList<string>? ComponentRefundTransactionIds { get; init; }

    /// <summary>
    /// Amount that was refunded.
    /// </summary>
    public decimal? AmountRefunded { get; init; }

    /// <summary>
    /// Error message if Success is false.
    /// </summary>
    public string? ErrorMessage { get; init; }

    /// <summary>
    /// Error code from the payment provider.
    /// </summary>
    public string? ErrorCode { get; init; }

    /// <summary>
    /// The refund was not made, and that is certain: the gateway refused it, or was never asked. False for every other
    /// failure, because then the money may have gone back. See <see cref="Refused"/>.
    /// </summary>
    public bool IsRefused { get; init; }

    /// <summary>
    /// Creates a successful refund result.
    /// </summary>
    public static RefundResult Successful(string refundTransactionId, decimal amount) => new()
    {
        Success = true,
        RefundTransactionId = refundTransactionId,
        AmountRefunded = amount
    };

    /// <summary>
    /// Creates the result of a refund that was certainly not made: the gateway refused it, or was never asked. Staff can
    /// refund again at once.
    /// </summary>
    public static RefundResult Refused(string errorMessage, string? errorCode = null) => new()
    {
        Success = false,
        IsRefused = true,
        ErrorMessage = errorMessage,
        ErrorCode = errorCode
    };

    /// <summary>
    /// Creates a failure result that does not say whether the money went back, for example after a timeout. Staff then
    /// have to check the gateway before the payment can be refunded again. Use <see cref="Refused"/> for a clear refusal.
    /// </summary>
    public static RefundResult Failure(string errorMessage, string? errorCode = null) => new()
    {
        Success = false,
        ErrorMessage = errorMessage,
        ErrorCode = errorCode
    };
}

