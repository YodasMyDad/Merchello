namespace Merchello.Core.Products.Models;

/// <summary>
/// Evaluated immediate and backorder capacity for an exploded product bundle at a single warehouse.
/// </summary>
/// <param name="ImmediateAvailable">Maximum complete bundles fulfillable from on-hand available stock (int.MaxValue when all components are untracked).</param>
/// <param name="AllowsBackorder">True when the bundle can accept orders beyond immediate available stock via component backorder settings.</param>
/// <param name="MaxOrderableQuantity">Maximum total bundles orderable including backorder capacity; null indicates unlimited capacity.</param>
public record BundleStockCapacity(
    int ImmediateAvailable,
    bool AllowsBackorder,
    int? MaxOrderableQuantity);
