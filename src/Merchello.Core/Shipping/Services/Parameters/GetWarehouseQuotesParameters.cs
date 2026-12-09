using Merchello.Core.Locality.Models;
using Merchello.Core.Shipping.Providers;

namespace Merchello.Core.Shipping.Services.Parameters;

/// <summary>
/// Parameters for getting shipping quotes for a specific warehouse.
/// </summary>
public class GetWarehouseQuotesParameters
{
    /// <summary>
    /// The warehouse ID (used for cache key and provider config lookup).
    /// </summary>
    public required Guid WarehouseId { get; init; }

    /// <summary>
    /// The warehouse address (origin for carrier API calls).
    /// </summary>
    public required Address WarehouseAddress { get; init; }

    /// <summary>
    /// Package dimensions and weights for the items in this group.
    /// </summary>
    public required IReadOnlyCollection<ShipmentPackage> Packages { get; init; }

    /// <summary>
    /// Customer's country code.
    /// </summary>
    public required string DestinationCountry { get; init; }

    /// <summary>
    /// Customer's state/province code.
    /// </summary>
    public string? DestinationState { get; init; }

    /// <summary>
    /// Customer's postal code.
    /// </summary>
    public string? DestinationPostal { get; init; }

    /// <summary>
    /// Customer's city name (optional; used by carriers such as DHL, EasyPost, and Shipmondo).
    /// </summary>
    public string? DestinationCity { get; init; }

    /// <summary>
    /// Full destination address when available (optional; enables accurate street/city rating).
    /// </summary>
    public Address? DestinationAddress { get; init; }

    /// <summary>
    /// The currency code for the rates.
    /// </summary>
    public required string Currency { get; init; }

    /// <summary>
    /// Optional subtotal of shippable items in this warehouse group (in store currency).
    /// Used by international carrier APIs (FedEx, UPS, DHL) for declared/customs value.
    /// </summary>
    public decimal ItemsSubtotal { get; init; }
}
