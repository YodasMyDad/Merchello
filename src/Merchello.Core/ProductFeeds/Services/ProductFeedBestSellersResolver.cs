using System.Globalization;
using Merchello.Core.Data;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.ProductFeeds.Services;

/// <summary>
/// Flags top-selling products based on recent completed/active order volume or revenue.
/// Preloads aggregated sales data once per feed run (zero N+1 queries).
/// </summary>
public class ProductFeedBestSellersResolver(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider)
    : IProductFeedPreloadableResolver, IProductFeedResolverMetadata
{
    public string Alias => "best-sellers";
    public string Description => "Flags top-selling products by units sold or revenue over a rolling window.";
    public string DisplayName => "Best Sellers";
    public string? HelpText => "Preloads order sales once per feed run and tags top-selling variants (great for Google custom labels and OpenAI ads_metadata).";
    public bool SupportsArgs => true;
    public string? ArgsHelpText => "Optional: 'days' (default 30), 'metric' ('units'|'revenue'), 'topPercent' (default 20), 'topCount' (exact top N), 'tiered' ('true' for top_10/top_25/standard/no_sales), 'label' (default 'best_seller'), 'otherLabel'.";
    public string? ArgsExampleJson => """{"days": "30", "metric": "units", "topPercent": "20", "label": "best_seller"}""";

    public async Task PreloadAsync(
        ProductFeedRunContext runContext,
        IReadOnlyCollection<IReadOnlyDictionary<string, string>> configuredArgSets,
        CancellationToken cancellationToken = default)
    {
        var distinctDays = configuredArgSets.Count == 0
            ? [30]
            : configuredArgSets
                .Select(args => ProductFeedSalesSnapshot.ParseDaysArg(args))
                .Distinct()
                .ToList();

        foreach (var days in distinctDays)
        {
            await ProductFeedSalesSnapshot.GetOrLoadAsync(runContext, efCoreScopeProvider, days, cancellationToken);
        }
    }

    public async Task<string?> ResolveAsync(
        ProductFeedResolverContext context,
        IReadOnlyDictionary<string, string> args,
        CancellationToken cancellationToken = default)
    {
        var days = ProductFeedSalesSnapshot.ParseDaysArg(args);
        var runContext = context.RunContext ?? new ProductFeedRunContext { Feed = context.Feed };
        var snapshot = await ProductFeedSalesSnapshot.GetOrLoadAsync(
            runContext,
            efCoreScopeProvider,
            days,
            cancellationToken);

        var useRevenue = args.TryGetValue("metric", out var metric) &&
                         string.Equals(metric.Trim(), "revenue", StringComparison.OrdinalIgnoreCase);
        var tiered = args.TryGetValue("tiered", out var tieredRaw) &&
                     string.Equals(tieredRaw.Trim(), "true", StringComparison.OrdinalIgnoreCase);
        var otherLabel = args.TryGetValue("otherLabel", out var ol) && !string.IsNullOrWhiteSpace(ol)
            ? ol.Trim()
            : null;

        if (!snapshot.ByProductId.TryGetValue(context.Product.Id, out var stats))
        {
            return tiered ? (otherLabel ?? "no_sales") : otherLabel;
        }

        var rank = useRevenue ? stats.RevenueRank : stats.UnitsRank;
        var totalRanked = Math.Max(1, useRevenue ? snapshot.TotalRankedByRevenue : snapshot.TotalRankedByUnits);
        var percentile = (decimal)rank / totalRanked * 100m;

        if (tiered)
        {
            if (percentile <= 10m) return "top_10";
            if (percentile <= 25m) return "top_25";
            return otherLabel ?? "standard";
        }

        var label = args.TryGetValue("label", out var lbl) && !string.IsNullOrWhiteSpace(lbl)
            ? lbl.Trim()
            : "best_seller";

        if (args.TryGetValue("topCount", out var topCountRaw) &&
            int.TryParse(topCountRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var topCount) &&
            topCount > 0)
        {
            return rank <= topCount ? label : otherLabel;
        }

        var topPercent = 20m;
        if (args.TryGetValue("topPercent", out var topPctRaw) &&
            decimal.TryParse(topPctRaw, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedPct) &&
            parsedPct > 0m && parsedPct <= 100m)
        {
            topPercent = parsedPct;
        }

        var cutoffRank = Math.Max(1, (int)Math.Ceiling(totalRanked * (topPercent / 100m)));
        return rank <= cutoffRank ? label : otherLabel;
    }
}
