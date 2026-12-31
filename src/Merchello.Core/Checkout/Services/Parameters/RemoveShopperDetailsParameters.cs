using Merchello.Core.Locality.Models;

namespace Merchello.Core.Checkout.Services.Parameters;

/// <summary>
/// Parameters for taking out of the checkout session what a shopper typed, before somebody else goes on with it.
/// </summary>
public class RemoveShopperDetailsParameters
{
    /// <summary>
    /// The basket ID.
    /// </summary>
    public required Guid BasketId { get; init; }

    /// <summary>
    /// What stays of the billing address, such as the country.
    /// </summary>
    public required Address Billing { get; init; }

    /// <summary>
    /// What stays of the delivery address, or the address where the order is collected.
    /// </summary>
    public required Address Shipping { get; init; }

    /// <summary>
    /// What stays of the delivery address that comes back when an order is no longer collected.
    /// </summary>
    public Address? StashedShipping { get; init; }

    /// <summary>
    /// Whether the gift cards stay, because a payment that is on its way counts on them.
    /// </summary>
    public bool KeepGiftCards { get; init; }
}
