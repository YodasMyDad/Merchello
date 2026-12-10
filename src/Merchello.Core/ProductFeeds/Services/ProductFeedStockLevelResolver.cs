using System.Globalization;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services.Interfaces;

namespace Merchello.Core.ProductFeeds.Services;

public class ProductFeedStockLevelResolver : IProductFeedValueResolver, IProductFeedResolverMetadata
{
    public string Alias => "stock-level";
    public string Description => "Returns in_stock, low_stock, or out_of_stock (or exact sellable quantity).";
    public string DisplayName => "Stock Level";
    public string? HelpText => "Classifies tracked stock using warehouse ReorderPoint (with store LowStockThreshold fallback), or outputs numeric sellable quantity.";
    public bool SupportsArgs => true;
    public string? ArgsHelpText => "Optional: 'mode' ('tier'|'quantity', default 'tier'), 'lowThreshold' (integer override for low-stock threshold).";
    public string? ArgsExampleJson => """{"mode": "tier", "lowThreshold": "5"}""";

    public Task<string?> ResolveAsync(
        ProductFeedResolverContext context,
        IReadOnlyDictionary<string, string> args,
        CancellationToken cancellationToken = default)
    {
        var scopeToCountry = context.RunContext?.Options.ScopeStockToTargetCountry ?? true;
        var mode = args.TryGetValue("mode", out var modeRaw) && !string.IsNullOrWhiteSpace(modeRaw)
            ? modeRaw.Trim().ToLowerInvariant()
            : "tier";

        if (mode == "quantity")
        {
            var quantity = ProductFeedValueHelpers.ResolveSellableStock(
                context.Product,
                context.ProductRoot,
                context.Feed.CountryCode,
                scopeToCountry,
                context.RunContext);

            return Task.FromResult<string?>(quantity?.ToString(CultureInfo.InvariantCulture));
        }

        var defaultThreshold = context.RunContext?.LowStockThreshold ?? 5;
        if (args.TryGetValue("lowThreshold", out var thresholdRaw) &&
            int.TryParse(thresholdRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedThreshold) &&
            parsedThreshold > 0)
        {
            defaultThreshold = parsedThreshold;
        }

        var level = ProductFeedValueHelpers.ResolveStockLevel(
            context.Product,
            context.ProductRoot,
            context.Feed.CountryCode,
            scopeToCountry,
            defaultThreshold,
            context.RunContext);

        return Task.FromResult<string?>(level);
    }
}
