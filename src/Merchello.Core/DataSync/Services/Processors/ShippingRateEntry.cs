using System.Globalization;
using Merchello.Core.Shipping.Models;

namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// One rate, tier or excluded region of a shipping option, in the form a row of the file has.
/// </summary>
/// <param name="Source">The rate, tier or region itself.</param>
/// <param name="Rate">Null for an excluded region.</param>
internal sealed record ShippingRateEntry(
    object Source,
    string RateType,
    Guid Id,
    string CountryCode,
    string? RegionCode,
    decimal? Rate = null,
    decimal? Min = null,
    decimal? Max = null)
{
    public bool IsExclusion => RateType == "exclude";

    /// <summary>
    /// Everything a merchant can lose with the entry, for the confirmation.
    /// </summary>
    public string Content => string.Join('|', RateType, CountryCode, RegionCode, Text(Rate), Text(Min), Text(Max));

    public static List<ShippingRateEntry> ReadAll(
        IEnumerable<ShippingCost> costs,
        IEnumerable<ShippingPriceTier> priceTiers,
        IEnumerable<ShippingWeightTier> weightTiers,
        IEnumerable<ShippingQuantityTier> quantityTiers,
        IEnumerable<ShippingOptionExcludedRegion> exclusions) =>
    [
        .. costs.Select(c => Create(c, "flat", c.Id, c.CountryCode, c.RegionCode, c.Cost)),
        .. priceTiers.Select(t => Create(t, "price_tier", t.Id, t.CountryCode, t.RegionCode, t.Rate, t.MinOrderTotal, t.MaxOrderTotal)),
        .. weightTiers.Select(t => Create(t, "weight_tier", t.Id, t.CountryCode, t.RegionCode, t.Surcharge, t.MinWeightKg, t.MaxWeightKg)),
        .. quantityTiers.Select(t => Create(t, "quantity_tier", t.Id, t.CountryCode, t.RegionCode, t.Rate, t.MinQuantity, t.MaxQuantity)),
        .. exclusions.Select(e => Create(e, "exclude", e.Id, e.CountryCode, e.RegionCode))
    ];

    public static List<ShippingRateEntry> ReadAll(ShippingOption option) =>
        ReadAll(option.ShippingCosts, option.PriceTiers, option.WeightTiers, option.QuantityTiers, option.ExcludedRegions);

    public static string? Text(decimal? value) => value?.ToString("0.############################", CultureInfo.InvariantCulture);

    private static ShippingRateEntry Create(object source, string type, Guid id, string country, string? region, decimal? rate = null, decimal? min = null, decimal? max = null) =>
        new(source, type, id, ShippingDataSyncProcessor.NormalizeCountry(country), ShippingDataSyncProcessor.NormalizeRegion(region), rate, min, max);
}
