namespace Merchello.Core.Payments.Models;

/// <summary>
/// A capture of an authorised payment.
/// </summary>
public class PaymentCaptureRequest
{
    /// <summary>The gateway's ID of the authorised payment.</summary>
    public required string TransactionId { get; init; }

    /// <summary>The amount to capture, or null for everything that was authorised.</summary>
    public decimal? Amount { get; init; }

    /// <summary>The currency of the payment.</summary>
    public string? CurrencyCode { get; init; }

    /// <summary>The amount that was authorised.</summary>
    public decimal? AuthorizedAmount { get; init; }

    /// <summary>
    /// The key of this capture: 32 letters and digits, the same for every retry. Send it to the gateway when it takes one.
    /// </summary>
    public string? IdempotencyKey { get; init; }
}
