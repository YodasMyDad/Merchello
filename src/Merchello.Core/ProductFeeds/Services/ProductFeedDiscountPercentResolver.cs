using System.Globalization;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services.Interfaces;

namespace Merchello.Core.ProductFeeds.Services;

public class ProductFeedDiscountPercentResolver : IProductFeedValueResolver, IProductFeedResolverMetadata
{
    public string Alias => "discount-percent";
    public string Description => "Calculates the sale discount percentage when a product is on sale.";
    public string DisplayName => "Discount Percentage";
    public string? HelpText => "Computes the percentage off from the feed price and the price before the sale, including Market and price list prices (omitted when not on sale).";
    public bool SupportsArgs => true;
    public string? ArgsHelpText => "Optional: 'mode' ('percent' e.g. '25%', 'number' e.g. '25', or 'bucket' e.g. '25_to_50_off'), 'minPercent' (minimum discount % required to emit a value).";
    public string? ArgsExampleJson => """{"mode": "bucket", "minPercent": "10"}""";

    public Task<string?> ResolveAsync(
        ProductFeedResolverContext context,
        IReadOnlyDictionary<string, string> args,
        CancellationToken cancellationToken = default)
    {
        if (!(context.Price?.IsOnSale ?? ProductFeedValueHelpers.HasValidSale(context.Product)))
        {
            return Task.FromResult<string?>(null);
        }

        var previous = context.Price?.CompareAtPrice ?? context.Product.PreviousPrice!.Value;
        var current = context.Price?.UnitPrice ?? context.Product.Price;
        var percentOff = Math.Round((previous - current) / previous * 100m, 0, MidpointRounding.AwayFromZero);
        if (percentOff <= 0m)
        {
            return Task.FromResult<string?>(null);
        }

        if (args.TryGetValue("minPercent", out var minRaw) &&
            decimal.TryParse(minRaw, NumberStyles.Number, CultureInfo.InvariantCulture, out var minPercent) &&
            percentOff < minPercent)
        {
            return Task.FromResult<string?>(null);
        }

        var mode = args.TryGetValue("mode", out var modeRaw) && !string.IsNullOrWhiteSpace(modeRaw)
            ? modeRaw.Trim().ToLowerInvariant()
            : "percent";

        string result = mode switch
        {
            "number" => percentOff.ToString("0", CultureInfo.InvariantCulture),
            "bucket" => percentOff switch
            {
                >= 50m => "50_plus_off",
                >= 25m => "25_to_50_off",
                >= 10m => "10_to_25_off",
                _ => "under_10_off"
            },
            _ => $"{percentOff.ToString("0", CultureInfo.InvariantCulture)}%"
        };

        return Task.FromResult<string?>(result);
    }
}
