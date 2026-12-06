namespace Merchello.Core.Protocols.Models;

/// <summary>
/// A fulfillment destination (shipping_address or location).
/// </summary>
public class FulfillmentDestinationState
{
    public string Id { get; init; } = "dest_1";

    /// <summary>
    /// Type: shipping_address, location
    /// </summary>
    public required string Type { get; init; }

    public CheckoutAddressState? Address { get; init; }

    public RetailLocationState? RetailLocation { get; init; }
}
