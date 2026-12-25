using System.Globalization;
using Merchello.Core.Shipping.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Tests.DataSync.Release2142;

/// <summary>
/// The shipping file of release 2.14.2.
/// </summary>
internal static class Release2142Shipping
{
    private static readonly string[] Headers =
    [
        "Option Key", "Shipping Option", "Warehouse / Location", "Profile", "Zone", "Country Code", "State / Province Code",
        "Rate Type", "Rate", "Fixed Cost", "Currency", "Rate Mode",
        "Min Order Value", "Max Order Value", "Include Tax In Threshold", "Min Weight (kg)", "Max Weight (kg)",
        "Min Quantity", "Max Quantity", "Min Delivery Days", "Max Delivery Days",
        "Next Day", "Enabled", "Provider", "Service Code", "Description"
    ];

    public static async Task<string> ExportAsync(ServiceTestFixture fixture, string storeCurrency)
    {
        await using var db = fixture.CreateDbContext();
        var options = await db.ShippingOptions
            .AsNoTracking()
            .Include(o => o.Warehouse)
            .OrderBy(o => o.Warehouse.Name)
            .ThenBy(o => o.Name)
            .ThenBy(o => o.DaysFrom)
            .ThenBy(o => o.DaysTo)
            .ThenBy(o => o.Id)
            .ToListAsync();
        return Release2142Csv.Write(Headers, options.SelectMany(o => MapOption(o, storeCurrency)));
    }

    private static IEnumerable<Dictionary<string, string?>> MapOption(ShippingOption opt, string currency)
    {
        var count = 0;
        foreach (var cost in opt.ShippingCosts)
        {
            count++;
            yield return Row(opt, currency, cost.CountryCode, cost.RegionCode, "flat", Number(cost.Cost));
        }

        foreach (var tier in opt.PriceTiers)
        {
            count++;
            var row = Row(opt, currency, tier.CountryCode, tier.RegionCode, "price_tier", Number(tier.Rate),
                tier.RateMode == ShippingPriceTierRateMode.PercentageOfSubtotal ? "percent" : "fixed");
            row["Min Order Value"] = Number(tier.MinOrderTotal);
            row["Max Order Value"] = tier.MaxOrderTotal is { } max ? Number(max) : null;
            row["Include Tax In Threshold"] = tier.IncludeTaxInThreshold ? "true" : "false";
            yield return row;
        }

        foreach (var tier in opt.WeightTiers)
        {
            count++;
            var row = Row(opt, currency, tier.CountryCode, tier.RegionCode, "weight_tier", Number(tier.Surcharge));
            row["Min Weight (kg)"] = tier.MinWeightKg.ToString("0.###", CultureInfo.InvariantCulture);
            row["Max Weight (kg)"] = tier.MaxWeightKg?.ToString("0.###", CultureInfo.InvariantCulture);
            yield return row;
        }

        foreach (var tier in opt.QuantityTiers)
        {
            count++;
            var row = Row(opt, currency, tier.CountryCode, tier.RegionCode, "quantity_tier", Number(tier.Rate),
                tier.RateMode == ShippingQuantityTierRateMode.FixedPerItem ? "per_item" : "fixed");
            row["Min Quantity"] = tier.MinQuantity.ToString(CultureInfo.InvariantCulture);
            row["Max Quantity"] = tier.MaxQuantity?.ToString(CultureInfo.InvariantCulture);
            yield return row;
        }

        foreach (var region in opt.ExcludedRegions)
        {
            count++;
            yield return Row(opt, currency, region.CountryCode, region.RegionCode, "exclude", string.Empty);
        }

        if (count == 0)
        {
            yield return Row(opt, currency, "*", null, "flat", Number(opt.FixedCost ?? 0m));
        }
    }

    private static string Number(decimal value) => value.ToString("0.00##", CultureInfo.InvariantCulture);

    private static Dictionary<string, string?> Row(
        ShippingOption opt, string currency, string country, string? region, string rateType, string rate, string rateMode = "fixed") =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["Option Key"] = opt.Id.ToString("D"),
            ["Shipping Option"] = opt.Name,
            ["Warehouse / Location"] = opt.Warehouse?.Name,
            ["Zone"] = country == "*" ? "Rest of World" : country,
            ["Country Code"] = country,
            ["State / Province Code"] = region,
            ["Rate Type"] = rateType,
            ["Rate"] = rate,
            ["Fixed Cost"] = opt.FixedCost is { } cost ? Number(cost) : null,
            ["Currency"] = currency,
            ["Rate Mode"] = rateMode,
            ["Min Delivery Days"] = opt.DaysFrom.ToString(CultureInfo.InvariantCulture),
            ["Max Delivery Days"] = opt.DaysTo.ToString(CultureInfo.InvariantCulture),
            ["Next Day"] = opt.IsNextDay ? "true" : "false",
            ["Enabled"] = opt.IsEnabled ? "true" : "false",
            ["Provider"] = opt.ProviderKey,
            ["Service Code"] = opt.ServiceType
        };
}
