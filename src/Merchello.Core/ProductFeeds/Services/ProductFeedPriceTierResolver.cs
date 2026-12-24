using System.Globalization;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Products.Extensions;

namespace Merchello.Core.ProductFeeds.Services;

public class ProductFeedPriceTierResolver : IProductFeedValueResolver, IProductFeedResolverMetadata
{
    public string Alias => "price-tier";
    public string Description => "Segments products into configurable price buckets (budget, mid_range, premium).";
    public string DisplayName => "Price Tier";
    public string? HelpText => "Classifies each product by its feed-currency price into budget, mid-range, or premium tiers.";
    public bool SupportsArgs => true;
    public string? ArgsHelpText => "Optional: 'lowMax' (default 25), 'midMax' (default 100), 'lowLabel', 'midLabel', 'highLabel'.";
    public string? ArgsExampleJson => """{"lowMax": "25", "midMax": "100", "lowLabel": "budget", "midLabel": "mid_range", "highLabel": "premium"}""";

    public Task<string?> ResolveAsync(
        ProductFeedResolverContext context,
        IReadOnlyDictionary<string, string> args,
        CancellationToken cancellationToken = default)
    {
        var rate = context.RunContext?.ConversionRate ?? 1m;
        var price = context.Price?.UnitPrice ?? context.Product.GetEffectiveSalePricing().EffectivePrice * rate;

        var lowMax = ParseDecimal(args, "lowMax", 25m);
        var midMax = ParseDecimal(args, "midMax", 100m);

        var lowLabel = GetString(args, "lowLabel", "budget");
        var midLabel = GetString(args, "midLabel", "mid_range");
        var highLabel = GetString(args, "highLabel", "premium");

        var tier = price <= lowMax
            ? lowLabel
            : price <= midMax
                ? midLabel
                : highLabel;

        return Task.FromResult<string?>(tier);
    }

    private static decimal ParseDecimal(IReadOnlyDictionary<string, string> args, string key, decimal fallback) =>
        args.TryGetValue(key, out var raw) &&
        decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : fallback;

    private static string GetString(IReadOnlyDictionary<string, string> args, string key, string fallback) =>
        args.TryGetValue(key, out var raw) && !string.IsNullOrWhiteSpace(raw) ? raw.Trim() : fallback;
}
