using Merchello.Core.Checkout.Models;

namespace Merchello.Core.Checkout.Services.Parameters;

/// <summary>
/// Parameters for switching the checkout fulfillment mode between shipping and local pickup.
/// </summary>
public class SetFulfillmentModeParameters
{
    /// <summary>
    /// The active checkout basket.
    /// </summary>
    public required Basket Basket { get; init; }

    /// <summary>
    /// The active checkout session.
    /// </summary>
    public required CheckoutSession Session { get; init; }

    /// <summary>
    /// Desired fulfillment mode ("ship" or "pickup").
    /// </summary>
    public required string FulfillmentMode { get; init; }

    /// <summary>
    /// Optional pickup warehouse ID when <see cref="FulfillmentMode"/> is "pickup".
    /// When omitted, the first available pickup warehouse is auto-selected.
    /// </summary>
    public Guid? PickupWarehouseId { get; init; }

    /// <summary>
    /// Works out what the page shows without saving the basket. Set it to show a checkout that somebody else may still pay.
    /// </summary>
    public bool IsPreview { get; init; }
}
