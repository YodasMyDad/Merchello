namespace Merchello.Core.Checkout.Dtos;

using Merchello.Core.Locality.Dtos;

/// <summary>
/// Request to save billing and shipping addresses during checkout.
/// </summary>
public class SaveAddressesRequestDto
{
    /// <summary>
    /// Customer email address.
    /// Optional for partial saves (capture mode).
    /// </summary>
    public string? Email { get; set; }

    /// <summary>
    /// Billing address.
    /// Optional for partial saves (capture mode).
    /// </summary>
    public AddressDto? BillingAddress { get; set; }

    /// <summary>
    /// Shipping address. Null if same as billing.
    /// </summary>
    public AddressDto? ShippingAddress { get; set; }

    /// <summary>
    /// Whether shipping address is the same as billing address.
    /// </summary>
    public bool ShippingSameAsBilling { get; set; } = true;

    /// <summary>
    /// Whether the customer accepts marketing communications.
    /// </summary>
    public bool AcceptsMarketing { get; set; }

    /// <summary>
    /// Whether <see cref="AcceptsMarketing"/> is a choice of the customer. Send false when they did not touch the box and it
    /// is not ticked: their subscription then stays as it is. Without a value it counts as a choice.
    /// </summary>
    public bool? HasExplicitMarketingPreference { get; set; }

    /// <summary>
    /// When true, performs a partial save without recalculation (capture mode).
    /// </summary>
    public bool IsPartial { get; set; }

    /// <summary>
    /// Optional password for creating an Umbraco member account.
    /// When provided, a member account will be created and linked to the customer.
    /// </summary>
    public string? Password { get; set; }

    /// <summary>
    /// When true, checkout is in Click &amp; Collect local pickup mode, so shipping address
    /// fields are supplied by the selected pickup warehouse rather than the shopper.
    /// </summary>
    public bool IsLocalPickup { get; set; }
}
