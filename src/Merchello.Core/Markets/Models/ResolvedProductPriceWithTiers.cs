namespace Merchello.Core.Markets.Models;

/// <summary>
/// Combined result of resolving a variant's base unit price and quantity-break price tiers
/// in a single Market / Price List evaluation pass.
/// </summary>
public sealed record ResolvedProductPriceWithTiers(
    ResolvedProductPrice UnitPrice,
    IReadOnlyList<ResolvedPriceTier> PriceTiers);
