using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services.Interfaces;

namespace Merchello.Core.ProductFeeds.Services;

public class ProductFeedShippingWeightResolver : IProductFeedValueResolver, IProductFeedResolverMetadata
{
    public string Alias => "shipping-weight";
    public string Description => "Resolves formatted total package weight in kg, g, lb, or oz.";
    public string DisplayName => "Shipping Weight";
    public string? HelpText => "Sums variant package weights (falling back to product root default packages) and converts to the requested unit.";
    public bool SupportsArgs => true;
    public string? ArgsHelpText => "Optional: 'unit' ('kg'|'g'|'lb'|'oz', default 'kg'), 'includeUnit' ('true'|'false', default 'true').";
    public string? ArgsExampleJson => """{"unit": "kg", "includeUnit": "true"}""";

    public Task<string?> ResolveAsync(
        ProductFeedResolverContext context,
        IReadOnlyDictionary<string, string> args,
        CancellationToken cancellationToken = default)
    {
        var totalKg = ProductFeedValueHelpers.ResolveTotalWeightKg(context.Product, context.ProductRoot);
        if (!totalKg.HasValue)
        {
            return Task.FromResult<string?>(null);
        }

        var targetUnit = args.TryGetValue("unit", out var u) && !string.IsNullOrWhiteSpace(u)
            ? u
            : context.RunContext?.Options.WeightUnit ?? "kg";

        var (converted, unit) = ProductFeedValueHelpers.ConvertWeight(totalKg.Value, targetUnit);
        var formatted = ProductFeedValueHelpers.FormatDecimalInvariant(converted);

        var includeUnit = !args.TryGetValue("includeUnit", out var iu) ||
                          !string.Equals(iu.Trim(), "false", StringComparison.OrdinalIgnoreCase);

        return Task.FromResult<string?>(includeUnit ? $"{formatted} {unit}" : formatted);
    }
}
