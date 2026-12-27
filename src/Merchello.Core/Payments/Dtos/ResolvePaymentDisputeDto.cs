namespace Merchello.Core.Payments.Dtos;

/// <summary>
/// Backoffice request body to manually resolve an open payment dispute (won or lost) or mark a lost chargeback as won on appeal.
/// </summary>
public class ResolvePaymentDisputeDto
{
    /// <summary>
    /// Resolution outcome: "won" or "lost".
    /// </summary>
    public required string Outcome { get; set; }

    /// <summary>
    /// Optional chargeback amount in invoice currency when resolving as "lost".
    /// Defaults to the remaining reversible amount.
    /// </summary>
    public decimal? Amount { get; set; }

    /// <summary>
    /// Optional internal staff note/reason explaining how the dispute was verified at the gateway.
    /// </summary>
    public string? Reason { get; set; }
}
