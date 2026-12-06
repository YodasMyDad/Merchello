using Merchello.Core.Locality.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Warehouses.Models;

namespace Merchello.Core.Warehouses.Services.Parameters;

/// <summary>
/// Parameters for selecting a warehouse for product fulfillment
/// </summary>
public class SelectWarehouseForProductParameters
{
    /// <summary>
    /// The product to fulfill
    /// </summary>
    public required Product Product { get; init; }

    /// <summary>
    /// The destination shipping address
    /// </summary>
    public required Address ShippingAddress { get; init; }

    /// <summary>
    /// The quantity required
    /// </summary>
    public int Quantity { get; init; } = 1;

    /// <summary>
    /// Optional stock reservations held by the caller's own prior unpaid checkout invoices
    /// that will be superseded atomically, keyed by (ProductId, WarehouseId).
    /// </summary>
    public IReadOnlyDictionary<(Guid ProductId, Guid WarehouseId), int>? ReleasableReservations { get; init; }

    /// <summary>
    /// Optional stock already allocated to earlier line items in the same basket,
    /// keyed by (ProductId, WarehouseId), so multi-line baskets sharing a variant do not over-allocate a warehouse.
    /// </summary>
    public IReadOnlyDictionary<(Guid ProductId, Guid WarehouseId), int>? AlreadyAllocatedStock { get; init; }

    /// <summary>
    /// Optional predicate indicating whether a candidate warehouse has at least one eligible shipping method
    /// (flat-rate or live-rate carrier) for the destination country/region/postcode.
    /// When provided, shippable warehouses are prioritized over warehouses whose options are excluded or postcode-blocked.
    /// </summary>
    public Func<Warehouse, bool>? CanWarehouseShipToDestination { get; init; }
}
