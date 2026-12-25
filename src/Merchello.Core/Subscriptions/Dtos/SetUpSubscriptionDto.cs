namespace Merchello.Core.Subscriptions.Dtos;

/// <summary>
/// Request to set up the subscription of a paid order line.
/// </summary>
public class SetUpSubscriptionDto
{
    public Guid LineItemId { get; set; }

    /// <summary>
    /// Staff looked at the payment provider and found no subscription for this order.
    /// </summary>
    public bool HasCheckedProvider { get; set; }
}
