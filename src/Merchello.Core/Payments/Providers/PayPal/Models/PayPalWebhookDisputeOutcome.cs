using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.PayPal.Models;

/// <summary>
/// Dispute outcome details inside a CUSTOMER.DISPUTE.RESOLVED webhook resource.
/// </summary>
internal class PayPalWebhookDisputeOutcome
{
    [JsonPropertyName("outcome_code")]
    public string? OutcomeCode { get; set; }

    [JsonPropertyName("amount_refunded")]
    public PayPalWebhookAmount? AmountRefunded { get; set; }
}
