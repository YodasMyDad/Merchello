namespace Merchello.Core.Products.Models;

/// <summary>
/// Resolved component line emitted when exploding an <see cref="BundleFulfilmentMode.ExplodeComponents"/> bundle
/// for warehouse pick lists, packing slips, or 3PL fulfilment submissions (P5.2).
/// </summary>
public sealed record BundleExplosionLine(
    Guid BundleProductId,
    Guid ComponentProductId,
    string ComponentSku,
    string ComponentName,
    int ComponentQuantityPerBundle,
    int TotalQuantity,
    decimal UnitCostOfGoods);
