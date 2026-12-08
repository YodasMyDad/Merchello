namespace Merchello.Core.Shipping.Models;

/// <summary>
/// How a shipping price tier calculates its rate.
/// </summary>
public enum ShippingPriceTierRateMode
{
    /// <summary>
    /// Flat fixed amount for the order/shipment.
    /// </summary>
    FixedPerOrder = 0,

    /// <summary>
    /// Percentage of the qualifying subtotal (e.g., 10 = 10%).
    /// </summary>
    PercentageOfSubtotal = 10
}
