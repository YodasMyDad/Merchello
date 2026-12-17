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

    /// <summary>
    /// Batch-resolves unit prices and quantity-break price tiers for multiple variants sharing
    /// the same Market / Member / Currency context in a single candidate-loading pass.
    /// </summary>
    async Task<Dictionary<Guid, ResolvedProductPriceWithTiers>> ResolveProductPricesWithTiersBatchAsync(
        IReadOnlyList<PriceResolutionRequest> requests,
        CancellationToken ct = default)
    {
        var results = new Dictionary<Guid, ResolvedProductPriceWithTiers>(requests.Count);
        foreach (var request in requests)
        {
            if (request.ProductId == Guid.Empty || results.ContainsKey(request.ProductId))
            {
                continue;
            }

            var unitPrice = await ResolveProductPriceAsync(request, ct);
            var tiers = await ResolvePriceTiersAsync(request, ct);
            results[request.ProductId] = new ResolvedProductPriceWithTiers(unitPrice, tiers);
        }

        return results;
    }

    decimal ApplyRoundingRule(decimal amount, MarketRoundingRule roundingRule, string currencyCode);
}
