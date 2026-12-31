namespace Merchello.Core.Payments.Services;

/// <summary>
/// A refund that was sent to a gateway. Until the gateway or staff say what became of it, the money may have gone back, so
/// it counts as refunded.
/// </summary>
internal sealed record RefundAttempt
{
    public required Guid Id { get; init; }

    public required Guid PaymentId { get; init; }

    /// <summary>The idempotency key that the gateway got. A repeat uses it again.</summary>
    public required string Key { get; init; }

    public required decimal Amount { get; init; }

    public bool IsPartialRefund { get; init; }

    /// <summary>
    /// The reason that the gateway got: a repeat has to be the same request. Staff type it, so it is removed when the
    /// customer is erased, and then the refund cannot be sent again.
    /// </summary>
    public string? Reason { get; init; }

    /// <summary>When the gateway was first asked. Gateways forget a key after a while.</summary>
    public required DateTime StartedUtc { get; init; }

    /// <summary>When the gateway was last asked.</summary>
    public required DateTime SentUtc { get; init; }

    /// <summary>The request has ended without a clear answer.</summary>
    public bool IsUnknown { get; init; }

    public RefundAttemptState State { get; init; }

    /// <summary>
    /// The refund on record that belongs to it.
    /// </summary>
    public Guid? RefundId { get; init; }

    /// <summary>
    /// The backoffice user who asked for it, or null when it was not a user.
    /// </summary>
    public Guid? StartedBy { get; init; }

    /// <summary>
    /// The gateway's own ID of the refund, when it is known. Events with another ID are about another refund.
    /// </summary>
    public string? GatewayReference { get; init; }

    /// <summary>
    /// For <see cref="RefundAttemptState.ReportedEvent"/>: the gateway reported the refund as made, not as failed.
    /// </summary>
    public bool IsReportedMade { get; init; }

    /// <summary>
    /// For <see cref="RefundAttemptState.ReportedEvent"/>: the IDs of the events, so that a repeated one changes nothing.
    /// </summary>
    public List<string>? EventIds { get; init; }
}
