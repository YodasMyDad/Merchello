using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Services;

/// <summary>
/// One attempt to charge an order: every request with the same idempotency key, including its 3D Secure steps. This is
/// the only record of what is known about it. <see cref="PaymentAttempts"/> keeps it on the invoice.
/// </summary>
internal sealed record PaymentAttempt
{
    /// <summary>See <see cref="PaymentAttempts.GetKey"/>.</summary>
    public required string Key { get; init; }

    public required string ProviderAlias { get; init; }

    /// <summary>
    /// The invoice the gateway knows the payment by. Checkout may have replaced it since, but the gateway's reference
    /// contains its ID, so with another ID the payment would be charged a second time.
    /// </summary>
    public required Guid GatewayInvoiceId { get; init; }

    public required PaymentAttemptState State { get; init; }

    /// <summary>When the gateway was first asked.</summary>
    public DateTime? StartedUtc { get; init; }

    /// <summary>When the gateway was last asked.</summary>
    public required DateTime SentUtc { get; init; }

    /// <summary>The reference the gateway uses for the payment, when it has one.</summary>
    public string? GatewayReference { get; init; }

    /// <summary>The gateway's own ID of the payment, when it is known.</summary>
    public string? TransactionId { get; init; }

    /// <summary>How often the gateway was asked and gave no clear answer.</summary>
    public int UnclearAnswers { get; init; }

    /// <summary>How often the gateway refused to be asked again, for example because it had too many requests.</summary>
    public int RefusedRetries { get; init; }

    /// <summary>The shopper was warned about this payment and chose to pay again.</summary>
    public bool IsReleased { get; init; }

    /// <summary>The shopper's browser can still complete this payment without the server.</summary>
    public bool IsOpenInBrowser { get; init; }

    /// <summary>The server made up the key, so the shopper's browser does not have it.</summary>
    public bool IsServerKey { get; init; }

    /// <summary>The payment that staff recorded after they looked this one up at the gateway.</summary>
    public Guid? RecordedPaymentId { get; init; }

    /// <summary>Staff cancelled the invoice after they were asked to settle this payment.</summary>
    public bool IsSettledByStaff { get; init; }

    [JsonIgnore]
    public bool MayBeCharged => State is
        PaymentAttemptState.Sent or
        PaymentAttemptState.Unknown or
        PaymentAttemptState.Pending or
        PaymentAttemptState.Unsettled;

    /// <summary>
    /// Whether paying again must ask about this payment. The shopper may give up on it when the wait is over: at once
    /// for a payment the gateway only had to confirm, otherwise after the gateway was asked once more, or refused twice.
    /// </summary>
    [JsonIgnore]
    public bool KeepsItsKey => State == PaymentAttemptState.NeedsAction ||
                               (MayBeCharged && (!IsReleased || (State != PaymentAttemptState.Pending && UnclearAnswers < 2 && RefusedRetries < 2)));

    internal bool IsNamed(string? reference) =>
        !string.IsNullOrWhiteSpace(reference) &&
        (string.Equals(GatewayReference, reference.Trim(), StringComparison.Ordinal) ||
         string.Equals(TransactionId, reference.Trim(), StringComparison.Ordinal));
}
