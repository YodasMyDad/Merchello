using System.Globalization;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Products.Extensions;

namespace Merchello.Core.ProductFeeds.Services;

public class ProductFeedMarginTierResolver : IProductFeedValueResolver, IProductFeedResolverMetadata
{
    public string Alias => "margin-tier";
    public string Description => "Segments products by gross profit margin (high/medium/low) or outputs margin %.";
    public string DisplayName => "Profit Margin Tier";
    public string? HelpText => "Calculates gross profit margin from the price without tax and CostOfGoods for smart bidding labels or OpenAI ads_metadata. Omits products without CostOfGoods.";
    public bool SupportsArgs => true;
    public string? ArgsHelpText => "Optional: 'mode' ('tier'|'percent'), 'highMin' (default 50), 'mediumMin' (default 25), 'highLabel', 'mediumLabel', 'lowLabel'.";
    public string? ArgsExampleJson => """{"highMin": "50", "mediumMin": "25", "highLabel": "high_margin"}""";

    public Task<string?> ResolveAsync(
        ProductFeedResolverContext context,
        IReadOnlyDictionary<string, string> args,
        CancellationToken cancellationToken = default)
    {
        // A cost never includes tax, so neither can the price
        var price = context.Price?.NetUnitPriceInStoreCurrency
            ?? context.Price?.UnitPriceInStoreCurrency
            ?? context.Product.GetEffectiveSalePricing().EffectivePrice;
        var cogs = context.Product.CostOfGoods;
        if (price <= 0m || cogs <= 0m)
        {
            return Task.FromResult<string?>(null);
        }

        var marginPercent = (price - cogs) / price * 100m;

        if (args.TryGetValue("mode", out var mode) &&
            string.Equals(mode.Trim(), "percent", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult<string?>($"{Math.Round(marginPercent, 1, MidpointRounding.AwayFromZero).ToString("0.#", CultureInfo.InvariantCulture)}%");
        }

        var highMin = ParseDecimal(args, "highMin", 50m);
        var mediumMin = ParseDecimal(args, "mediumMin", 25m);

        var highLabel = GetString(args, "highLabel", "high_margin");
        var mediumLabel = GetString(args, "mediumLabel", "medium_margin");
        var lowLabel = GetString(args, "lowLabel", "low_margin");

        var tier = marginPercent >= highMin
            ? highLabel
            : marginPercent >= mediumMin
                ? mediumLabel
                : lowLabel;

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
