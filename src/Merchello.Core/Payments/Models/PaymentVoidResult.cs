namespace Merchello.Core.Payments.Models;

/// <summary>
/// Result of voiding/cancelling an authorized payment with a payment provider.
/// </summary>
public class PaymentVoidResult
{
    /// <summary>
    /// Whether the authorization void succeeded.
    /// </summary>
    public bool Success { get; init; }

    /// <summary>
    /// Transaction ID that was voided.
    /// </summary>
    public string? TransactionId { get; init; }

    /// <summary>
    /// Error message if Success is false.
    /// </summary>
    public string? ErrorMessage { get; init; }

    /// <summary>
    /// Error code from the payment provider.
    /// </summary>
    public string? ErrorCode { get; init; }

    /// <summary>
    /// Creates a successful void result.
    /// </summary>
    public static PaymentVoidResult Successful(string transactionId) => new()
    {
        Success = true,
        TransactionId = transactionId
    };

    /// <summary>
    /// Creates a failure result.
    /// </summary>
    public static PaymentVoidResult Failure(string errorMessage, string? errorCode = null) => new()
    {
        Success = false,
        ErrorMessage = errorMessage,
        ErrorCode = errorCode
    };
}
