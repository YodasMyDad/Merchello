using Merchello.Core.Shared.Models;

namespace Merchello.Core.Subscriptions.Models;

/// <summary>
/// The result of cancelling a subscription.
/// </summary>
public class SubscriptionCancelResult : CrudResult<Subscription>
{
    /// <summary>
    /// True when nothing was cancelled because the payment provider is not installed, or did not cancel it. Once staff
    /// have stopped the subscription at the provider themselves, it can still be cancelled in the shop.
    /// </summary>
    public bool IsProviderUnable { get; set; }
}
