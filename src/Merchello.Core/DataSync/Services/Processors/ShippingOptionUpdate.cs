using Merchello.Core.Shipping.Models;

namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// What the rows of one shipping option change. The preview and the import read it with the same code.
/// </summary>
internal sealed record ShippingOptionUpdate
{
    public required string Name { get; init; }
    public required string ProviderKey { get; init; }
    public string? ServiceType { get; init; }
    public bool IsEnabled { get; init; }
    public bool IsNextDay { get; init; }
    public int DaysFrom { get; init; }
    public int DaysTo { get; init; }
    public decimal? FixedCost { get; init; }
    public required ShippingEntryChanges<ShippingCost> Costs { get; init; }
    public required ShippingEntryChanges<ShippingPriceTier> PriceTiers { get; init; }
    public required ShippingEntryChanges<ShippingWeightTier> WeightTiers { get; init; }
    public required ShippingEntryChanges<ShippingQuantityTier> QuantityTiers { get; init; }
    public required ShippingEntryChanges<ShippingOptionExcludedRegion> Exclusions { get; init; }

    /// <summary>
    /// The places this option has imported rates for.
    /// </summary>
    public required IReadOnlyList<(string CountryCode, string? RegionCode)> Destinations { get; init; }

    /// <summary>
    /// Rows without a rate, for a place the option has no rate for yet. They are left out: a blank is not free shipping.
    /// </summary>
    public required IReadOnlyList<int> RowsWithoutRate { get; init; }

    /// <summary>
    /// Rows that were left out, or limits that were not changed.
    /// </summary>
    public required IReadOnlyList<ShippingRowProblem> RowProblems { get; init; }

    public bool HasPrice => FixedCost.HasValue || Costs.Result.Count > 0 || PriceTiers.Result.Count > 0 || QuantityTiers.Result.Count > 0;

    public bool HasChanges(ShippingOption option) =>
        Costs.HasChanges || PriceTiers.HasChanges || WeightTiers.HasChanges || QuantityTiers.HasChanges || Exclusions.HasChanges ||
        (Name, ProviderKey, ServiceType, IsEnabled, IsNextDay, DaysFrom, DaysTo, FixedCost) !=
        (option.Name, option.ProviderKey, option.ServiceType, option.IsEnabled, option.IsNextDay, option.DaysFrom, option.DaysTo, option.FixedCost);

    public void ApplyTo(ShippingOption option)
    {
        option.Name = Name;
        option.ProviderKey = ProviderKey;
        option.ServiceType = ServiceType;
        option.IsEnabled = IsEnabled;
        option.IsNextDay = IsNextDay;
        option.DaysFrom = DaysFrom;
        option.DaysTo = DaysTo;
        option.FixedCost = FixedCost;
        option.UpdateDate = DateTime.UtcNow;

        foreach (var cost in Costs.Added) cost.ShippingOptionId = option.Id;
        foreach (var tier in PriceTiers.Added) tier.ShippingOptionId = option.Id;
        foreach (var tier in WeightTiers.Added) tier.ShippingOptionId = option.Id;
        foreach (var tier in QuantityTiers.Added) tier.ShippingOptionId = option.Id;

        if (Costs.HasChanges) option.SetShippingCosts(Costs.Result);
        if (PriceTiers.HasChanges) option.SetPriceTiers(PriceTiers.Result);
        if (WeightTiers.HasChanges) option.SetShippingWeightTiers(WeightTiers.Result);
        if (QuantityTiers.HasChanges) option.SetQuantityTiers(QuantityTiers.Result);
        if (Exclusions.HasChanges) option.SetExcludedRegions(Exclusions.Result);
    }
}
