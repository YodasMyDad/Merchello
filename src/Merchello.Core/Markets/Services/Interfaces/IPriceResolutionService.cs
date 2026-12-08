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

    decimal ApplyRoundingRule(decimal amount, MarketRoundingRule roundingRule, string currencyCode);
}
