namespace Merchello.Core.Subscriptions.Services.Parameters;

/// <summary>
/// A new quantity for a subscription's renewals.
/// </summary>
public class UpdateSubscriptionQuantityParameters
{
    public required Guid SubscriptionId { get; init; }

    public required int Quantity { get; init; }

    /// <summary>
    /// The total of each renewal that was agreed to. Optional: when it is set and the new total is another one, nothing is
    /// changed and the result says what each renewal would cost.
    /// </summary>
    public decimal? ConfirmedRenewalTotal { get; init; }
}
