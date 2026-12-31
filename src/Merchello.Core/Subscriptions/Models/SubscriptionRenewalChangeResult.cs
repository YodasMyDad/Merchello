using Merchello.Core.Shared.Models;
using Merchello.Core.Subscriptions.Dtos;

namespace Merchello.Core.Subscriptions.Models;

/// <summary>
/// The result of changing the delivery address or the quantity of a subscription.
/// </summary>
public class SubscriptionRenewalChangeResult : CrudResult<Subscription>
{
    /// <summary>
    /// The new price that has to be agreed to first. Nothing was saved, and the payment provider was not told, when
    /// this has a value.
    /// </summary>
    public SubscriptionRenewalPriceChangeDto? RequiredConfirmation { get; set; }
}
