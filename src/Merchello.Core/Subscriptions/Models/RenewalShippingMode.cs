using System.Text.Json.Serialization;

namespace Merchello.Core.Subscriptions.Models;

/// <summary>
/// How the delivery of a subscription's renewals is paid.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<RenewalShippingMode>))]
public enum RenewalShippingMode
{
    /// <summary>
    /// Each renewal charges delivery on top of the product price. The amount can be zero when delivery costs nothing.
    /// </summary>
    Charged = 0,

    /// <summary>
    /// The selling plan offers free delivery on renewals.
    /// </summary>
    Free = 1,

    /// <summary>
    /// The plan uses a price that the merchant manages at the payment provider. That price is the whole renewal amount, so
    /// nothing is added to it.
    /// </summary>
    InPlanPrice = 2
}
