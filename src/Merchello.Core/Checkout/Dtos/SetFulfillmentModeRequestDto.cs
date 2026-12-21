namespace Merchello.Core.Checkout.Dtos;

/// <summary>
/// Request to switch checkout fulfillment mode between parcel shipping and local pickup.
/// </summary>
public class SetFulfillmentModeRequestDto
{
    /// <summary>
    /// Desired fulfillment mode ("ship" or "pickup").
    /// </summary>
    public string FulfillmentMode { get; set; } = "ship";

    /// <summary>
    /// Optional pickup warehouse ID when <see cref="FulfillmentMode"/> is "pickup".
    /// </summary>
    public Guid? PickupWarehouseId { get; set; }
}
