using System.Text.Json.Serialization;

namespace Merchello.Core.Payments.Providers.PayPal.Models;

/// <summary>
/// PayPal webhook resource model.
/// </summary>
internal class PayPalWebhookResource
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("dispute_id")]
    public string? DisputeId { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("reason")]
    public string? Reason { get; set; }

    [JsonPropertyName("custom_id")]
    public string? CustomId { get; set; }

    [JsonPropertyName("billing_agreement_id")]
    public string? BillingAgreementId { get; set; }

    [JsonPropertyName("plan_id")]
    public string? PlanId { get; set; }

    [JsonPropertyName("quantity")]
    public string? Quantity { get; set; }

    [JsonPropertyName("status_change_note")]
    public string? StatusChangeNote { get; set; }

    [JsonPropertyName("billing_info")]
    public PayPalWebhookSubscriptionBillingInfo? BillingInfo { get; set; }

    [JsonPropertyName("sale_id")]
    public string? SaleId { get; set; }

    [JsonPropertyName("parent_payment")]
    public string? ParentPayment { get; set; }

    [JsonPropertyName("amount")]
    public PayPalWebhookAmount? Amount { get; set; }

    [JsonPropertyName("dispute_amount")]
    public PayPalWebhookAmount? DisputeAmount { get; set; }

    [JsonPropertyName("seller_receivable_breakdown")]
    public PayPalWebhookSellerReceivableBreakdown? SellerReceivableBreakdown { get; set; }

    [JsonPropertyName("status_details")]
    public PayPalWebhookStatusDetails? StatusDetails { get; set; }

    [JsonPropertyName("dispute_outcome")]
    public PayPalWebhookDisputeOutcome? DisputeOutcome { get; set; }

    [JsonPropertyName("disputed_transactions")]
    public List<PayPalWebhookDisputedTransaction>? DisputedTransactions { get; set; }

    [JsonPropertyName("invoice")]
    public PayPalWebhookInvoice? Invoice { get; set; }

    [JsonPropertyName("purchase_units")]
    public List<PayPalWebhookPurchaseUnit>? PurchaseUnits { get; set; }

    [JsonPropertyName("links")]
    public List<PayPalWebhookLink>? Links { get; set; }
}
