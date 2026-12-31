namespace Merchello.Core.Subscriptions.Dtos;

/// <summary>
/// Cancels a subscription in the shop that staff stopped at the payment provider themselves.
/// </summary>
public class CancelStoppedSubscriptionDto
{
    public string? Reason { get; set; }
}
