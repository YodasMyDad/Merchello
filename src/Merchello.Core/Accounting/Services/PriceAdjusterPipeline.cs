using Merchello.Core.Accounting.Providers.Interfaces;
using Merchello.Core.Accounting.Providers.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Shared.Reflection;
using Microsoft.Extensions.Logging;

namespace Merchello.Core.Accounting.Services;

public class PriceAdjusterPipeline(
    ExtensionManager extensionManager,
    IServiceProvider serviceProvider,
    ILogger<PriceAdjusterPipeline> logger) : IPriceAdjusterPipeline
{
    public async Task<List<PriceAdjustment>> ApplyPriceAdjustersAsync(PriceAdjusterContext context, CancellationToken ct = default)
    {
        var adjusters = extensionManager
            .GetInstances<IPriceAdjuster>(predicate: null, useCaching: true, serviceProvider: serviceProvider)
            .Where(a => a != null)
            .OrderBy(a => a!.SortOrder)
            .ToList();

        foreach (var adjuster in adjusters)
        {
            try
            {
                await adjuster!.ApplyPriceAdjustmentsAsync(context, ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "IPriceAdjuster '{Alias}' threw an unhandled error.", adjuster!.Alias);
            }
        }

        return context.Adjustments;
    }

    public async Task<List<PriceAdjustment>> ApplyAmountAdjustersAsync(PriceAdjusterContext context, CancellationToken ct = default)
    {
        var adjusters = extensionManager
            .GetInstances<IAmountAdjuster>(predicate: null, useCaching: true, serviceProvider: serviceProvider)
            .Where(a => a != null)
            .OrderBy(a => a!.SortOrder)
            .ToList();

        foreach (var adjuster in adjusters)
        {
            try
            {
                await adjuster!.ApplyAmountAdjustmentsAsync(context, ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "IAmountAdjuster '{Alias}' threw an unhandled error.", adjuster!.Alias);
            }
        }

        return context.Adjustments;
    }
}
