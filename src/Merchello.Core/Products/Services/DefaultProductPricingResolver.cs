using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;

namespace Merchello.Core.Products.Services;

/// <summary>
/// Default <see cref="IProductPricingResolver"/> delegating to <see cref="IPriceResolutionService"/> (P5.3).
/// </summary>
public class DefaultProductPricingResolver(
    IPriceResolutionService priceResolutionService) : IProductPricingResolver
{
    public Task<ResolvedProductPrice> ResolveUnitPriceAsync(
        ProductPricingResolutionContext context,
        CancellationToken ct = default) =>
        priceResolutionService.ResolveProductPriceAsync(
            new PriceResolutionRequest
            {
                ProductId = context.ProductId,
                BasePriceInStoreCurrency = context.BasePriceInStoreCurrency,
                CompareAtPriceInStoreCurrency = context.CompareAtPriceInStoreCurrency,
                StoreCurrencyCode = context.StoreCurrencyCode,
                TargetCurrencyCode = context.TargetCurrencyCode,
                Quantity = context.Quantity,
                CountryCode = context.CountryCode,
                MarketId = context.MarketId,
                CustomerSegmentIds = context.CustomerSegmentIds,
                MemberGroupKeys = context.MemberGroupKeys,
                MemberGroupNames = context.MemberGroupNames,
                StorePricesIncludeTax = context.StorePricesIncludeTax
            },
            ct);
}
