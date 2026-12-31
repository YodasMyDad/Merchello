using Merchello.Core.Accounting.Providers.Models;
using Merchello.Core.Accounting.Services.Interfaces;

namespace Merchello.Tests.TestInfrastructure;

/// <summary>
/// The real price adjusters, and one that changes the total after tax, such as a rounding for charity or a credit.
/// </summary>
internal sealed class PipelineWithAmountAfterTax(IPriceAdjusterPipeline inner, Func<decimal> getAmount) : IPriceAdjusterPipeline
{
    public Task<List<PriceAdjustment>> ApplyPriceAdjustersAsync(PriceAdjusterContext context, CancellationToken ct = default) =>
        inner.ApplyPriceAdjustersAsync(context, ct);

    public async Task<List<PriceAdjustment>> ApplyAmountAdjustersAsync(PriceAdjusterContext context, CancellationToken ct = default)
    {
        var adjustments = await inner.ApplyAmountAdjustersAsync(context, ct);
        if (getAmount() is not 0m and var amount)
        {
            adjustments.Add(new PriceAdjustment { AdjusterAlias = "test", Name = "Charity", Amount = amount, IsPostTax = true });
        }

        return adjustments;
    }
}
