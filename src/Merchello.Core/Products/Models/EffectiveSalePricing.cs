namespace Merchello.Core.Products.Models;

/// <summary>
/// Effective selling price, compare-at price, and active sale state for a product variant at a point in time.
/// </summary>
public readonly record struct EffectiveSalePricing(
    decimal EffectivePrice,
    decimal? CompareAtPrice,
    bool IsOnSale,
    ProductSaleScheduleStatus Status);
