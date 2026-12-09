namespace Merchello.Core.Shipping.Models;

/// <summary>
/// How a shipping quantity tier calculates its rate.
/// </summary>
public enum ShippingQuantityTierRateMode
{
    /// <summary>
    /// Flat fixed amount for the order/shipment.
    /// </summary>
    FixedPerOrder = 0,

    /// <summary>
    /// Rate multiplied by the total qualifying item quantity.
    /// </summary>
    FixedPerItem = 10
}
