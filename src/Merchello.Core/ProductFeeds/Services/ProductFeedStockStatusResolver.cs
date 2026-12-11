using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services.Interfaces;

namespace Merchello.Core.ProductFeeds.Services;

public class ProductFeedStockStatusResolver : IProductFeedValueResolver, IProductFeedResolverMetadata
{
    public string Alias => "stock-status";
    public string Description => "Returns in_stock or out_of_stock based on purchasability and stock.";
    public string DisplayName => "Stock Status";
    public string? HelpText => "Returns feed-compatible stock status (in_stock or out_of_stock) based on purchasability and target-country warehouse stock.";
    public bool SupportsArgs => false;
    public string? ArgsHelpText => null;
    public string? ArgsExampleJson => null;

    public Task<string?> ResolveAsync(
        ProductFeedResolverContext context,
        IReadOnlyDictionary<string, string> args,
        CancellationToken cancellationToken = default)
    {
        var scopeToCountry = context.RunContext?.Options.ScopeStockToTargetCountry ?? true;
        var availability = ProductFeedValueHelpers.ResolveAvailability(
            context.Product,
            context.ProductRoot,
            context.Feed.CountryCode,
            scopeToCountry,
            context.RunContext);

        return Task.FromResult<string?>(availability);
    }
}
