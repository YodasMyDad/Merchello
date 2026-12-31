namespace Merchello.Core.Payments.Services;

/// <summary>
/// Whether a refund may be sent to the gateway now.
/// </summary>
internal sealed record RefundClaim
{
    /// <summary>What to send, already saved as sent. Null when nothing may be sent.</summary>
    public RefundAttempt? Attempt { get; init; }

    /// <summary>
    /// The gateway was asked for this refund before. If it refuses now, that says nothing about the first request.
    /// </summary>
    public bool IsRepeat { get; init; }

    /// <summary>Why nothing may be sent, in words for staff.</summary>
    public string? Refusal { get; init; }

    /// <summary>A payment or refund with this key is on record already, so nothing may be sent.</summary>
    public bool IsRecorded { get; init; }

    /// <summary>With <see cref="Refusal"/>: this same refund was sent before and may have been made.</summary>
    public bool IsOutcomeUnknown { get; init; }
}
