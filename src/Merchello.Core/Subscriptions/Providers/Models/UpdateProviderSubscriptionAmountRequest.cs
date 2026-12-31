using Merchello.Core.Subscriptions.Models;

namespace Merchello.Core.Subscriptions.Providers.Models;

/// <summary>
/// The new terms of a subscription that also charges delivery. They replace the old ones from the next renewal, without a
/// charge or credit for the current period.
/// </summary>
public class UpdateProviderSubscriptionAmountRequest
{
    public required string ProviderSubscriptionId { get; init; }

    public required Guid ProductId { get; init; }

    public required string PlanName { get; init; }

    public required decimal UnitAmount { get; init; }

    public required int Quantity { get; init; }

    /// <summary>
    /// What each renewal charges for delivery, tax included, for the whole quantity.
    /// </summary>
    public required decimal ShippingAmount { get; init; }

    public required string CurrencyCode { get; init; }

    public BillingInterval BillingInterval { get; init; } = BillingInterval.Monthly;

    public int BillingIntervalCount { get; init; } = 1;

    /// <summary>
    /// The whole amount of a renewal.
    /// </summary>
    public decimal RenewalTotal => (UnitAmount * Math.Max(1, Quantity)) + Math.Max(0m, ShippingAmount);
}
