using Umbraco.Cms.Core.Models.Membership;

namespace Merchello.Core.Payments.Services.Parameters;

/// <summary>
/// Parameters for recording a manual refund (processed externally)
/// </summary>
public class RecordManualRefundParameters
{
    /// <summary>
    /// The original payment ID
    /// </summary>
    public required Guid PaymentId { get; init; }

    /// <summary>
    /// Refund amount (must be positive)
    /// </summary>
    public required decimal Amount { get; init; }

    /// <summary>
    /// Reason for the refund
    /// </summary>
    public required string Reason { get; init; }

    /// <summary>
    /// Optional idempotency key to prevent duplicate manual refunds
    /// </summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>
    /// Optional acting backoffice user or automation service account whose refund cap
    /// must be re-evaluated authoritatively inside the per-invoice refund lock before
    /// persisting the manual refund.
    /// </summary>
    public IUser? AuthorizingUser { get; init; }
}
