using Merchello.Core.Shared.Models;

namespace Merchello.Core.Subscriptions.Models;

/// <summary>
/// The result of creating a subscription at the payment provider and in Merchello.
/// </summary>
public class CreateSubscriptionResult : CrudResult<Subscription>
{
    /// <summary>
    /// Whether the provider may have made the subscription although this result is not a success.
    /// </summary>
    public bool IsOutcomeUnknown { get; set; }

    /// <summary>
    /// Whether the request can be sent again without a second subscription.
    /// </summary>
    public bool IsRetrySafe { get; set; }
}
