using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services.Interfaces;

namespace Merchello.Core.ProductFeeds.Services;

public class ProductFeedOnSaleResolver : IProductFeedValueResolver, IProductFeedResolverMetadata
{
    public string Alias => "on-sale";
    public string Description => "Returns true when sale pricing is active.";
    public string DisplayName => "On Sale";
    public string? HelpText => "Returns true (or a custom label) when a valid sale price is active for the product.";
    public bool SupportsArgs => true;
    public string? ArgsHelpText => "Optional 'trueValue' and 'falseValue' (default 'true' and 'false'; set 'falseValue' to empty to omit non-sale items).";
    public string? ArgsExampleJson => """{"trueValue": "on_sale", "falseValue": "regular"}""";

    public Task<string?> ResolveAsync(
        ProductFeedResolverContext context,
        IReadOnlyDictionary<string, string> args,
        CancellationToken cancellationToken = default)
    {
        var onSale = context.Price?.IsOnSale ?? ProductFeedValueHelpers.HasValidSale(context.Product);
        var trueValue = args.TryGetValue("trueValue", out var tv) && !string.IsNullOrWhiteSpace(tv) ? tv.Trim() : "true";
        var hasCustomFalse = args.TryGetValue("falseValue", out var fv);
        var falseValue = hasCustomFalse
            ? (string.IsNullOrWhiteSpace(fv) ? null : fv.Trim())
            : "false";

        return Task.FromResult<string?>(onSale ? trueValue : falseValue);
    }
}
