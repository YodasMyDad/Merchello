using System.Globalization;
using Merchello.Core.Data;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.ProductFeeds.Services;

/// <summary>
/// Outputs a product's sales rank, units sold, or revenue over a configurable rolling window.
/// Shares the preloaded <see cref="ProductFeedSalesSnapshot"/> cache with <see cref="ProductFeedBestSellersResolver"/>.
/// </summary>
public class ProductFeedSalesRankResolver(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider)
    : IProductFeedPreloadableResolver, IProductFeedResolverMetadata
{
    public string Alias => "sales-rank";
    public string Description => "Returns product sales rank, units sold, or revenue over a rolling window.";
    public string DisplayName => "Sales Rank / Volume";
    public string? HelpText => "Preloads order sales once per feed run and outputs numeric sales rank, units sold, or store-currency revenue.";
    public bool SupportsArgs => true;
    public string? ArgsHelpText => "Optional: 'days' (default 30), 'mode' ('units'|'rank'|'revenue', default 'units'), 'metric' ('units'|'revenue' for rank), 'zeroValue' (optional fallback when 0 sales).";
    public string? ArgsExampleJson => """{"days": "30", "mode": "rank", "metric": "revenue"}""";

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

        var zeroValue = args.TryGetValue("zeroValue", out var zv) && !string.IsNullOrWhiteSpace(zv)
            ? zv.Trim()
            : null;

        if (!snapshot.ByProductId.TryGetValue(context.Product.Id, out var stats))
        {
            return zeroValue;
        }

        var mode = args.TryGetValue("mode", out var modeRaw) && !string.IsNullOrWhiteSpace(modeRaw)
            ? modeRaw.Trim().ToLowerInvariant()
            : "units";

        var useRevenue = args.TryGetValue("metric", out var metric) &&
                         string.Equals(metric.Trim(), "revenue", StringComparison.OrdinalIgnoreCase);

        return mode switch
        {
            "rank" => (useRevenue ? stats.RevenueRank : stats.UnitsRank).ToString(CultureInfo.InvariantCulture),
            "revenue" => stats.RevenueStoreCurrency.ToString("0.00", CultureInfo.InvariantCulture),
            _ => stats.UnitsSold.ToString(CultureInfo.InvariantCulture)
        };
    }
}
