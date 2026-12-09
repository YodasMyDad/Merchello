using Merchello.Core.Markets.Models;
using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Services.Interfaces;

/// <summary>
/// Extensible dynamic product pricing hook (P5.3).
/// Default implementation delegates to <see cref="Markets.Services.Interfaces.IPriceResolutionService"/>;
/// agencies may replace or decorate this in DI for formula-priced products (e.g. made-to-measure dimensions).
/// </summary>
public interface IProductPricingResolver
{
    Task<ResolvedProductPrice> ResolveUnitPriceAsync(
        ProductPricingResolutionContext context,
        CancellationToken ct = default);
}
