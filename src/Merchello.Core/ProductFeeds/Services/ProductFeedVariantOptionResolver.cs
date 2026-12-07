using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services.Interfaces;

namespace Merchello.Core.ProductFeeds.Services;

public class ProductFeedVariantOptionResolver : IProductFeedValueResolver, IProductFeedResolverMetadata
{
    public string Alias => "variant-option";
    public string Description => "Resolves a specific variant option value (e.g. color, size, finish, material).";
    public string DisplayName => "Variant Option Value";
    public string? HelpText => "Extracts the selected value of any variant option by option type alias, alias, or display name.";
    public bool SupportsArgs => true;
    public string? ArgsHelpText => "Required: 'option' (option alias or name, e.g. 'color', 'size', 'finish').";
    public string? ArgsExampleJson => """{"option": "finish"}""";

    public Task<string?> ResolveAsync(
        ProductFeedResolverContext context,
        IReadOnlyDictionary<string, string> args,
        CancellationToken cancellationToken = default)
    {
        if (!args.TryGetValue("option", out var optionName) || string.IsNullOrWhiteSpace(optionName))
        {
            return Task.FromResult<string?>(null);
        }

        var value = ProductFeedValueHelpers.InferVariantOptionValue(
            context.Product,
            context.ProductRoot,
            optionName.Trim());

        return Task.FromResult(value);
    }
}
