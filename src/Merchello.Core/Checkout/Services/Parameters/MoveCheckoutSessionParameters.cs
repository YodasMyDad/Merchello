namespace Merchello.Core.Checkout.Services.Parameters;

/// <summary>
/// Parameters for going on with another basket, which got the items of the one in use.
/// </summary>
public class MoveCheckoutSessionParameters
{
    /// <summary>
    /// The basket that is gone.
    /// </summary>
    public required Guid FromBasketId { get; init; }

    /// <summary>
    /// The basket to go on with. What its own session has stays.
    /// </summary>
    public required Guid ToBasketId { get; init; }

    /// <summary>
    /// Whether that basket got the addresses too, and with them the way of delivery.
    /// </summary>
    public bool WithAddresses { get; init; }
}
