using Merchello.Core.Locality.Models;

namespace Merchello.Core.Subscriptions.Models;

/// <summary>
/// What a subscription's renewals charge for, and where they go. The terms from before a change are kept for a while,
/// because a renewal that was billed before the change can still be reported after it.
/// </summary>
internal sealed record SubscriptionRenewalTerms
{
    public int Quantity { get; init; }

    public decimal UnitAmount { get; init; }

    public bool IsTaxIncluded { get; init; }

    public SubscriptionRenewalShipping? Shipping { get; init; }

    public Address? ShippingAddress { get; init; }

    /// <summary>
    /// The warehouse and delivery option. A null value means that the detail was not there.
    /// </summary>
    public Dictionary<string, string?> ShippingDetails { get; init; } = [];

    /// <summary>
    /// When other terms took their place. Null for terms that apply now or still wait for the buyer.
    /// </summary>
    public DateTime? ReplacedAtUtc { get; init; }

    /// <summary>
    /// What a renewal charges for delivery.
    /// </summary>
    public decimal ShippingAmount => Shipping is { Mode: RenewalShippingMode.Charged } ? Shipping.Amount : 0m;
}
