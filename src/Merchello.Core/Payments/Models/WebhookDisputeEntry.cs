namespace Merchello.Core.Payments.Models;

/// <summary>
/// One dispute in a webhook that is about several (for example, a Mollie payment with more than one chargeback).
/// </summary>
public class WebhookDisputeEntry
{
    /// <summary>
    /// The provider's ID of the dispute, the same in every webhook about it (e.g., Mollie <c>chb_*</c>).
    /// </summary>
    public required string DisputeId { get; init; }

    /// <summary>
    /// How the dispute ended ("won" or "lost"), or null while it is open.
    /// </summary>
    public string? Outcome { get; init; }

    /// <summary>
    /// Positive disputed amount in major currency units.
    /// </summary>
    public decimal? Amount { get; init; }

    /// <summary>
    /// ISO 4217 currency code of the disputed amount.
    /// </summary>
    public string? CurrencyCode { get; init; }

    /// <summary>
    /// Dispute reason reported by the provider.
    /// </summary>
    public string? Reason { get; init; }

    /// <summary>
    /// When the dispute got to this state, if the provider says so.
    /// </summary>
    public DateTime? OccurredAtUtc { get; init; }
}
