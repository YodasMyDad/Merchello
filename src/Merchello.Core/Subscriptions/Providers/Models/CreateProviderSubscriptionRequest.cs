using Merchello.Core.Subscriptions.Models;

namespace Merchello.Core.Subscriptions.Providers.Models;

/// <summary>
/// Request sent to an <see cref="Interfaces.ISubscriptionPaymentProvider"/> to provision a recurring subscription.
/// </summary>
public class CreateProviderSubscriptionRequest
{
    public required Guid CustomerId { get; init; }
    public required string CustomerEmail { get; init; }
    public string? CustomerName { get; init; }
    public string? ProviderCustomerId { get; init; }
    public string? ProviderPaymentMethodId { get; init; }
    public required Guid ProductId { get; init; }
    public required string PlanName { get; init; }
    public string? ProviderPlanId { get; init; }
    public required decimal UnitAmount { get; init; }
    public required string CurrencyCode { get; init; }
    public int Quantity { get; init; } = 1;
    public BillingInterval BillingInterval { get; init; } = BillingInterval.Monthly;
    public int BillingIntervalCount { get; init; } = 1;
    public int? TrialDays { get; init; }
    public DateTime? FirstBillingDateUtc { get; init; }
    public string? ReturnUrl { get; init; }
    public string? CancelUrl { get; init; }
    public Dictionary<string, string> Metadata { get; init; } = [];
}
