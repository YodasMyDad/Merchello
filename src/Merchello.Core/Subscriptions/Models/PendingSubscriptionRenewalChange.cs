using Merchello.Core.Locality.Models;

namespace Merchello.Core.Subscriptions.Models;

/// <summary>
/// A new quantity or address whose price the buyer still has to approve at the payment provider, or that the provider did
/// not confirm. Until then the subscription keeps its old terms, because the provider may keep charging the old amount.
/// </summary>
internal sealed record PendingSubscriptionRenewalChange
{
    /// <summary>
    /// The provider's plan for the new amount. The provider reports it once the buyer approved.
    /// </summary>
    public string? ProviderPlanId { get; init; }

    public int Quantity { get; init; }

    /// <summary>
    /// The new delivery terms. Null for a subscription from before they were kept.
    /// </summary>
    public SubscriptionRenewalShipping? Shipping { get; init; }

    /// <summary>
    /// The whole new amount of a renewal.
    /// </summary>
    public decimal RenewalTotal { get; init; }

    /// <summary>
    /// The new address, when the change is about the address.
    /// </summary>
    public Address? ShippingAddress { get; init; }

    /// <summary>
    /// The delivery details that go with the new address. A null value removes the detail.
    /// </summary>
    public Dictionary<string, string?> ShippingDetails { get; init; } = [];

    /// <summary>
    /// When the customer asked for the change. For one from an older version: when the first renewal after the upgrade came.
    /// </summary>
    public DateTime? RequestedAtUtc { get; init; }

    /// <summary>
    /// When the customer asked for something else instead. The approval link they were given may still work.
    /// </summary>
    public DateTime? WithdrawnAtUtc { get; init; }

    /// <summary>
    /// Whether the provider gave no clear answer to this change nor to the next one, so it may have made this one.
    /// </summary>
    public bool IsUnclear { get; init; }

    /// <summary>
    /// When the provider reported a withdrawn change as approved. Staff are told with the next renewal.
    /// </summary>
    public DateTime? ConfirmedAtUtc { get; init; }
}
