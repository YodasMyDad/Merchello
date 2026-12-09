namespace Merchello.Core.Products.Models;

/// <summary>
/// Controls how a bundle/kit product handles inventory and fulfilment (P5.2).
/// </summary>
public enum BundleFulfilmentMode
{
    /// <summary>
    /// The bundle is pre-assembled as its own stock-keeping SKU; standard ProductWarehouse stock applies.
    /// </summary>
    PrePacked = 0,

    /// <summary>
    /// Bundle availability is dynamically calculated as min(floor(componentAvailable / componentQuantity)),
    /// and inventory reservation/allocation/release/reversal atomically updates all component SKUs.
    /// </summary>
    ExplodeComponents = 1
}
