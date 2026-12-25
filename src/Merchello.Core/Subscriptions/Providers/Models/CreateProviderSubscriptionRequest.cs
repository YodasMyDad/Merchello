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

    /// <summary>
    /// What each renewal charges for delivery on top of the product, tax included, for the whole quantity. Only given to
    /// providers with <see cref="SubscriptionProviderCapabilities.SupportsRenewalShipping"/>, and never together with a
    /// price the merchant manages at the provider. For other providers it is already part of <see cref="UnitAmount"/>.
    /// </summary>
    public decimal? ShippingAmount { get; init; }

    /// <summary>
    /// The whole amount of a renewal.
    /// </summary>
    public decimal RenewalTotal => (UnitAmount * Math.Max(1, Quantity)) + Math.Max(0m, ShippingAmount ?? 0m);

    /// <summary>
    /// Whether an earlier request for the same order line may have reached the provider. The provider must then return the
    /// subscription that was already made, if there is one.
    /// </summary>
    public bool IsRetry { get; init; }

    /// <summary>
    /// Goes up by one after the provider clearly refused. The same number always means the same subscription. Already part
    /// of the idempotency key in <see cref="Metadata"/>.
    /// </summary>
    public int Attempt { get; init; } = 1;

    public BillingInterval BillingInterval { get; init; } = BillingInterval.Monthly;
    public int BillingIntervalCount { get; init; } = 1;
    public int? TrialDays { get; init; }
    public DateTime? FirstBillingDateUtc { get; init; }
    public string? ReturnUrl { get; init; }
    public string? CancelUrl { get; init; }
    public Dictionary<string, string> Metadata { get; init; } = [];
}
