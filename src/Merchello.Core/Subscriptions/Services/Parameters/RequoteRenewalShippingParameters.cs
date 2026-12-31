using Merchello.Core.Locality.Models;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Subscriptions.Models;

namespace Merchello.Core.Subscriptions.Services.Parameters;

/// <summary>
/// A subscription's old and new delivery details, to work out whether its renewals cost something else.
/// </summary>
public class RequoteRenewalShippingParameters
{
    public required Subscription Subscription { get; init; }

    public required SubscriptionRenewalShipping Current { get; init; }

    /// <summary>
    /// The flat rate the subscription uses now, or null when a carrier's rate was charged.
    /// </summary>
    public ShippingOption? CurrentOption { get; init; }

    public Address? CurrentAddress { get; init; }

    /// <summary>
    /// The flat rate for the new details, or null when only a carrier's rate is available. The amount then stays the same.
    /// </summary>
    public ShippingOption? NewOption { get; init; }

    public required Address NewAddress { get; init; }

    public required int NewQuantity { get; init; }

    /// <summary>
    /// The product's tax rate (percent) at the new address. Null when it did not change.
    /// </summary>
    public decimal? NewProductTaxRate { get; init; }

    /// <summary>
    /// The product price after the change, when it is not the subscription's own.
    /// </summary>
    public decimal? NewUnitAmount { get; init; }
}
