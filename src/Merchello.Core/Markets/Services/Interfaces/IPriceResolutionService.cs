using Merchello.Core.Markets.Models;

namespace Merchello.Core.Markets.Services.Interfaces;

/// <summary>
/// Single source of truth for resolving product unit prices across Member/Segment Price Lists,
/// Market fixed multi-currency Price Lists, Market formula + psychological rounding, and live FX fallback (P4.2).
/// </summary>
public interface IPriceResolutionService
{
    Task<ResolvedProductPrice> ResolveProductPriceAsync(
        PriceResolutionRequest request,
        CancellationToken ct = default);

    /// <summary>
    /// Resolves effective quantity-break price tiers (<see cref="PriceListEntry.MinQuantity"/>)
    /// for a product variant in the caller's Market / Member / Currency context.
    /// Returns an empty list when no quantity breaks above 1 apply.
    /// </summary>
    Task<IReadOnlyList<ResolvedPriceTier>> ResolvePriceTiersAsync(
        PriceResolutionRequest request,
        CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ResolvedPriceTier>>([]);

    decimal ApplyRoundingRule(decimal amount, MarketRoundingRule roundingRule, string currencyCode);
}
