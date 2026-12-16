using Merchello.Core.Subscriptions.Models;

namespace Merchello.Core.Subscriptions.Models;

/// <summary>
/// Normalized provider subscription payload extracted from inbound payment gateway webhooks (P5.1).
/// </summary>
public class SubscriptionWebhookData
{
    public string ProviderSubscriptionId { get; init; } = string.Empty;
    public string? ProviderCustomerId { get; init; }
    public string? ProviderPlanId { get; init; }
    public string? ProviderInvoiceId { get; init; }
    public SubscriptionStatus? Status { get; init; }
    public decimal? Amount { get; init; }
    public string? CurrencyCode { get; init; }
    public int? Quantity { get; init; }
    public DateTime? CurrentPeriodStartUtc { get; init; }
    public DateTime? CurrentPeriodEndUtc { get; init; }
    public DateTime? NextBillingDateUtc { get; init; }
    public DateTime? TrialEndsAtUtc { get; init; }
    public DateTime? ResumeAtUtc { get; init; }
    public bool? CancelAtPeriodEnd { get; init; }
    public string? CancellationReason { get; init; }
    public string? FailureReason { get; init; }
}
