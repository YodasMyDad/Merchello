using Merchello.Core.Accounting.Providers.Models;

namespace Merchello.Core.Accounting.Services.Interfaces;

public interface IPriceAdjusterPipeline
{
    Task<List<PriceAdjustment>> ApplyPriceAdjustersAsync(PriceAdjusterContext context, CancellationToken ct = default);
    Task<List<PriceAdjustment>> ApplyAmountAdjustersAsync(PriceAdjusterContext context, CancellationToken ct = default);
}
