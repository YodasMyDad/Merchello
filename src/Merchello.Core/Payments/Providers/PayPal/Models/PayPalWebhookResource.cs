using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.PayPal.Models;

/// <summary>
/// PayPal webhook resource model.
/// </summary>
internal class PayPalWebhookResource
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("custom_id")]
    public string? CustomId { get; set; }

    [JsonPropertyName("billing_agreement_id")]
    public string? BillingAgreementId { get; set; }

    [JsonPropertyName("plan_id")]
    public string? PlanId { get; set; }

    [JsonPropertyName("quantity")]
    public string? Quantity { get; set; }

    [JsonPropertyName("amount")]
    public PayPalWebhookAmount? Amount { get; set; }

    [JsonPropertyName("purchase_units")]
    public List<PayPalWebhookPurchaseUnit>? PurchaseUnits { get; set; }

    [JsonPropertyName("links")]
    public List<PayPalWebhookLink>? Links { get; set; }
}
