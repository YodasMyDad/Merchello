namespace Merchello.Core.Payments.Models;

/// <summary>
/// What a gateway says has been captured of an authorised payment.
/// </summary>
public class PaymentCaptureLookup
{
    /// <summary>False when the gateway could not be asked, or its answer does not tell.</summary>
    public bool IsKnown { get; init; }

    /// <summary>The amount captured, including a capture that still has to be confirmed. 0 when nothing was.</summary>
    public decimal AmountCaptured { get; init; }

    /// <summary>The gateway has accepted the capture and confirms it later.</summary>
    public bool IsPending { get; init; }

    /// <summary>The gateway's ID of the capture, when it has one.</summary>
    public string? TransactionId { get; init; }

    /// <summary>See <see cref="PaymentCaptureResult.ReplacePaymentTransactionId"/>.</summary>
    public bool ReplacePaymentTransactionId { get; init; }

    /// <summary>The gateway could not be asked.</summary>
    public static PaymentCaptureLookup Unknown { get; } = new();

    /// <summary>The gateway has captured nothing.</summary>
    public static PaymentCaptureLookup Nothing { get; } = new() { IsKnown = true };

    /// <summary>The gateway has captured an amount, or is about to.</summary>
    public static PaymentCaptureLookup Captured(
        decimal amount,
        string? transactionId,
        bool isPending = false,
        bool replacePaymentTransactionId = false) => new()
    {
        IsKnown = true,
        AmountCaptured = amount,
        TransactionId = transactionId,
        IsPending = isPending,
        ReplacePaymentTransactionId = replacePaymentTransactionId
    };
}
