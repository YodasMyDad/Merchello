using Merchello.Core.Checkout.Models;
using Merchello.Core.Locality.Models;

namespace Merchello.Core.Shipping.Services.Parameters;

/// <summary>
/// Parameters for retrieving available shipping options for a basket.
/// </summary>
public class GetShippingOptionsParameters
{
    /// <summary>
    /// The shopping basket.
    /// </summary>
    public required Basket Basket { get; init; }

    /// <summary>
    /// The shipping destination address.
    /// </summary>
    public required Address ShippingAddress { get; init; }

    /// <summary>
    /// Previously selected shipping options (keyed by GroupId). Value is SelectionKey format.
    /// </summary>
    public Dictionary<Guid, string>? SelectedShippingOptions { get; init; }

    /// <summary>
    /// Optional reservations held by this basket's own prior unpaid checkout invoices that will be
    /// superseded on order creation, keyed by (ProductId, WarehouseId).
    /// </summary>
    public IReadOnlyDictionary<(Guid ProductId, Guid WarehouseId), int>? ReleasableReservations { get; init; }

    /// <summary>
    /// Optional fulfillment mode ("ship" or "pickup"). Defaults to "ship" when omitted.
    /// </summary>
    public string? FulfillmentMode { get; init; }

    /// <summary>
    /// Optional selected pickup warehouse ID when <see cref="FulfillmentMode"/> is "pickup".
    /// </summary>
    public Guid? SelectedPickupWarehouseId { get; init; }
}
