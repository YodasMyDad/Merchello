namespace Merchello.Core.Payments.Services.Parameters;

/// <summary>
/// Parameters for manually resolving an open dispute or reversing a lost chargeback from the Backoffice.
/// </summary>
public class ResolvePaymentDisputeParameters
{
    /// <summary>
    /// The payment whose dispute is being resolved.
    /// </summary>
    public required Guid PaymentId { get; init; }

    /// <summary>
    /// The resolution outcome: "won" or "lost".
    /// </summary>
    public required string Outcome { get; init; }

    /// <summary>
    /// Optional disputed/chargeback amount in invoice currency when resolving as "lost".
    /// Defaults to the remaining reversible amount on the payment.
    /// </summary>
    public decimal? Amount { get; init; }

    /// <summary>
    /// Optional staff note or reason for the manual resolution.
    /// </summary>
    public string? Reason { get; init; }

    /// <summary>
    /// Display name or username of the Backoffice staff member recording the resolution.
    /// </summary>
    public string? ResolvedBy { get; init; }
}
