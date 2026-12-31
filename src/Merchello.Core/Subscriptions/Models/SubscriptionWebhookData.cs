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

    /// <summary>
    /// Whether the event only reports other details, such as a new plan. The subscription then keeps its status.
    /// </summary>
    public bool KeepsStatus { get; init; }

    /// <summary>
    /// What was charged, for a renewal. In any other event the price of one item, and only taken over together with
    /// <see cref="Quantity"/> when the subscription has more than one.
    /// </summary>
    public decimal? Amount { get; init; }

    /// <summary>
    /// Whether the provider says that this is the regular bill for a new period. It is then a renewal, also when nothing
    /// had to be paid, such as with a full discount or a credit.
    /// </summary>
    public bool IsRegularRenewal { get; init; }

    /// <summary>
    /// Whether the provider charged for a change in the middle of a period, such as a proration. The payment is recorded,
    /// but no period begins and nothing is sent without a decision of the staff.
    /// </summary>
    public bool IsBetweenPeriods { get; init; }

    /// <summary>
    /// Whether the bill had no price at all, as for a trial or a skipped delivery. False when there was a price that a
    /// discount or a credit covered.
    /// </summary>
    public bool HasNoPrice { get; init; }

    /// <summary>
    /// Whether the payment provider worked out the tax of this bill and reports it itself, such as with Stripe Tax in Stripe
    /// Billing. The store's tax provider is not told about the sale then.
    /// </summary>
    public bool IsTaxReportedByProvider { get; init; }

    /// <summary>
    /// Until when a delivery was skipped, when the provider keeps that with the bill.
    /// </summary>
    public DateTime? SkippedUntilUtc { get; init; }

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
