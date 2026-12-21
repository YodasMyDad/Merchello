namespace Merchello.Core.Payments.Models;

/// <summary>
/// Individual refund item reported by a provider webhook that returns multiple refunds on a single charge
/// (for example, Stripe <c>charge.refunded</c> after multiple partial refunds).
/// </summary>
public class WebhookRefundEntry
{
    /// <summary>
    /// Canonical provider refund transaction identifier (e.g., Stripe <c>re_*</c>).
    /// </summary>
    public required string TransactionId { get; init; }

    /// <summary>
    /// Positive refund amount in major currency units.
    /// </summary>
    public required decimal Amount { get; init; }

    /// <summary>
    /// Optional ISO 4217 currency code for this refund.
    /// </summary>
    public string? CurrencyCode { get; init; }

    /// <summary>
    /// Optional refund reason reported by the provider.
    /// </summary>
    public string? Reason { get; init; }
}
