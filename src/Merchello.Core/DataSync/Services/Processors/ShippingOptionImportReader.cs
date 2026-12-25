using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;

namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// Compares the rows of one shipping option with the option that exists. A missing column keeps what the option has, an
/// unchanged cell changes nothing, and a blank rate never becomes free shipping.
/// </summary>
internal sealed class ShippingOptionImportReader(
    ICurrencyService currencyService,
    string storeCurrency,
    DataSyncImportPlan plan)
{
    private const int RateDecimals = 4;
    private const int ExportedWeightDecimals = 3; // Of earlier releases

    public ShippingOptionUpdate Read(string optionName, List<DataSyncMappedRow> rows, ShippingOption? existing)
    {
        // Leading exclude rows of other systems have no delivery times, so other rows describe the option
        var optionRows = rows.Where(r => ShippingDataSyncProcessor.NormalizeRateType(r.Get("RateType")) != "exclude").ToList();
        if (optionRows.Count == 0)
        {
            optionRows = rows;
        }

        List<ShippingCost> currentCosts = existing?.ShippingCosts ?? [];
        List<ShippingPriceTier> currentPriceTiers = existing?.PriceTiers ?? [];
        List<ShippingWeightTier> currentWeightTiers = existing?.WeightTiers ?? [];
        List<ShippingQuantityTier> currentQuantityTiers = existing?.QuantityTiers ?? [];
        List<ShippingOptionExcludedRegion> currentExclusions = existing?.ExcludedRegions ?? [];
        var entries = ShippingRateEntry.ReadAll(currentCosts, currentPriceTiers, currentWeightTiers, currentQuantityTiers, currentExclusions);
        var rateRows = rows
            .Where(r => ShippingDataSyncProcessor.NormalizeCountry(r.Get("CountryCode")).Length > 0 || ShippingRateMatcher.RateId(r).HasValue)
            .Where(r => rows.Count > 1 || !IsFallbackRowOfEarlierRelease(r, existing, entries.Count > 0))
            .ToList();
        var matcher = new ShippingRateMatcher(entries, rateRows);
        var removed = FindRemovedEntries();

        var costs = new ShippingEntryChanges<ShippingCost>(currentCosts, IsKept);
        var priceTiers = new ShippingEntryChanges<ShippingPriceTier>(currentPriceTiers, IsKept);
        var weightTiers = new ShippingEntryChanges<ShippingWeightTier>(currentWeightTiers, IsKept);
        var quantityTiers = new ShippingEntryChanges<ShippingQuantityTier>(currentQuantityTiers, IsKept);
        var exclusions = new ShippingEntryChanges<ShippingOptionExcludedRegion>(currentExclusions, IsKept);
        var destinations = new List<(string, string?)>();
        var rowsWithoutRate = new List<int>();
        var rowProblems = new List<ShippingRowProblem>();

        foreach (var row in rateRows)
        {
            ReadRate(row);
        }

        AddBaseCosts();

        bool IsKept(object entry) => !removed.Contains(entry);

        // Rates and excluded regions that the file does not list go only after a person confirmed it
        HashSet<object> FindRemovedEntries()
        {
            var unlisted = new HashSet<object>(ReferenceEqualityComparer.Instance);
            if (existing == null || rateRows.Count == 0)
            {
                return unlisted;
            }

            var hasRateTypes = rows[0].HasColumn("RateType");
            var hasRegions = rows[0].HasColumn("RegionCode");
            foreach (var entry in entries.Where(e => !matcher.IsListed(e) && !matcher.MayBeListed(e)))
            {
                // A file without the column cannot list the entry
                var canBeListed = (hasRateTypes || entry.RateType == "flat") && (hasRegions || entry.RegionCode == null);
                if (canBeListed && !IsBaseCostOfListedTier(entry) && plan.TryRemove(entry.IsExclusion ? DataSyncRemovalKind.ExcludedRegion : DataSyncRemovalKind.Rate, existing.Id, entry.Content, entry.Id))
                {
                    unlisted.Add(entry.Source);
                }
            }

            return unlisted;
        }

        // An earlier import of this file added it (see AddBaseCosts)
        bool IsBaseCostOfListedTier(ShippingRateEntry entry) =>
            entry is { RateType: "flat", Rate: 0m } &&
            !HasFixedCost() &&
            entries.Any(t => t.RateType == "weight_tier" && matcher.IsListed(t) && t.CountryCode == entry.CountryCode && t.RegionCode == entry.RegionCode) &&
            !entries.Any(e => !e.IsExclusion && matcher.IsListed(e) && IsOtherCost(e.RateType, e.CountryCode, e.RegionCode, entry)) &&
            !rateRows.Any(r => r.Get("CountryCode") is { } country && IsOtherCost(ShippingRateMatcher.RateType(r), country, r.Get("RegionCode"), entry));

        bool IsOtherCost(string? rateType, string country, string? region, ShippingRateEntry baseCost) =>
            rateType is not (null or "exclude" or "weight_tier") &&
            Covers(country, region, rateType == "flat", baseCost.CountryCode, baseCost.RegionCode);

        bool HasFixedCost() => existing?.FixedCost != null || optionRows.Any(r => r.GetDecimal("FixedCost") is >= 0m);

        void ReadRate(DataSyncMappedRow row)
        {
            if (matcher.IsUnclear(row))
            {
                rowProblems.Add(new ShippingRowProblem(row.RowNumber, "shipping_rate_not_identified", "RateType",
                    $"Row {row.RowNumber}: the row of '{optionName}' has a blank type, country, state or limit and matches no existing rate, so it was skipped and no rate was changed. Fill in the cell."));
                return;
            }

            var match = matcher.Match(row);
            var rateType = row.Get("RateType") == null && match != null ? match.RateType : ShippingRateMatcher.RateType(row)!;
            // A blank cell never turns a rate into the rate of another place
            var country = row.Get("CountryCode") == null && match != null ? match.CountryCode : ShippingDataSyncProcessor.NormalizeCountry(row.Get("CountryCode"));
            var region = row.Get("RegionCode") == null && match?.CountryCode == country ? match.RegionCode : ShippingDataSyncProcessor.NormalizeRegion(row.Get("RegionCode"));
            var rateMode = row.Get("RateMode")?.Trim().ToLowerInvariant();
            var rate = row.GetDecimal("Cost") is { } cell and >= 0m ? cell : (decimal?)null;

            if (rateType != "exclude")
            {
                rate ??= match?.Rate;
                if (rate == null)
                {
                    rowsWithoutRate.Add(row.RowNumber);
                    return;
                }

                destinations.Add((country, region));
            }

            if (match != null && match.RateType != rateType)
            {
                // The type cell was edited, so another kind of rate takes the place of this one
                switch (match.Source)
                {
                    case ShippingCost cost: costs.Replace(cost); break;
                    case ShippingPriceTier tier: priceTiers.Replace(tier); break;
                    case ShippingWeightTier tier: weightTiers.Replace(tier); break;
                    case ShippingQuantityTier tier: quantityTiers.Replace(tier); break;
                    case ShippingOptionExcludedRegion exclusion: exclusions.Replace(exclusion); break;
                }

                match = null;
            }

            var isSamePlace = match != null && match.CountryCode == country && match.RegionCode == region;
            // An earlier import of the file may have rounded the rate
            var isSameRate = match != null &&
                             (DataSyncCellComparer.SameNumber(rate, match.Rate, RateDecimals) ||
                              (rate.HasValue && Rounded(rate.Value) == match.Rate));
            var (min, max) = ReadLimits();

            switch (rateType)
            {
                case "exclude":
                {
                    var current = match?.Source as ShippingOptionExcludedRegion;
                    exclusions.Set(current, current != null && isSamePlace
                        ? current
                        : new ShippingOptionExcludedRegion { Id = current?.Id ?? GuidExtensions.NewSequentialGuid, CountryCode = country, RegionCode = region }, (country, region));
                    return;
                }

                case "price_tier":
                {
                    var current = match?.Source as ShippingPriceTier;
                    var tierMode = IsPercentage() ? ShippingPriceTierRateMode.PercentageOfSubtotal : ShippingPriceTierRateMode.FixedPerOrder;
                    var includeTax = row.GetBool("IncludeTaxInThreshold") ?? current?.IncludeTaxInThreshold ?? false;
                    if (current != null && isSamePlace && isSameRate && IsSameRange() && current.RateMode == tierMode && current.IncludeTaxInThreshold == includeTax)
                    {
                        priceTiers.Set(current, current, current);
                        return;
                    }

                    priceTiers.Set(current, new ShippingPriceTier
                    {
                        Id = current?.Id ?? GuidExtensions.NewSequentialGuid,
                        ShippingOptionId = existing?.Id ?? Guid.Empty,
                        CountryCode = country,
                        RegionCode = region,
                        MinOrderTotal = min,
                        MaxOrderTotal = max,
                        RateMode = tierMode,
                        Rate = NewRate(),
                        IncludeTaxInThreshold = includeTax,
                        CreateDate = current?.CreateDate ?? DateTime.UtcNow,
                        UpdateDate = DateTime.UtcNow
                    }, (country, region, min, max));
                    return;
                }

                case "weight_tier":
                {
                    var current = match?.Source as ShippingWeightTier;
                    if (current != null && isSamePlace && isSameRate && IsSameRange())
                    {
                        weightTiers.Set(current, current, current);
                        return;
                    }

                    weightTiers.Set(current, new ShippingWeightTier
                    {
                        Id = current?.Id ?? GuidExtensions.NewSequentialGuid,
                        ShippingOptionId = existing?.Id ?? Guid.Empty,
                        CountryCode = country,
                        RegionCode = region,
                        MinWeightKg = min,
                        MaxWeightKg = max,
                        Surcharge = NewRate(),
                        CreateDate = current?.CreateDate ?? DateTime.UtcNow,
                        UpdateDate = DateTime.UtcNow
                    }, (country, region, min, max));
                    return;
                }

                case "quantity_tier":
                {
                    var current = match?.Source as ShippingQuantityTier;
                    var tierMode = rateMode == null
                        ? current?.RateMode ?? ShippingQuantityTierRateMode.FixedPerOrder
                        : rateMode is "per_item" or "peritem" or "fixedperitem"
                            ? ShippingQuantityTierRateMode.FixedPerItem
                            : ShippingQuantityTierRateMode.FixedPerOrder;
                    if (current != null && isSamePlace && isSameRate && IsSameRange() && current.RateMode == tierMode)
                    {
                        quantityTiers.Set(current, current, current);
                        return;
                    }

                    quantityTiers.Set(current, new ShippingQuantityTier
                    {
                        Id = current?.Id ?? GuidExtensions.NewSequentialGuid,
                        ShippingOptionId = existing?.Id ?? Guid.Empty,
                        CountryCode = country,
                        RegionCode = region,
                        MinQuantity = (int)min,
                        MaxQuantity = (int?)max,
                        RateMode = tierMode,
                        Rate = NewRate(),
                        CreateDate = current?.CreateDate ?? DateTime.UtcNow,
                        UpdateDate = DateTime.UtcNow
                    }, (country, region, min, max));
                    return;
                }

                default:
                {
                    var current = match?.Source as ShippingCost;
                    costs.Set(current, current != null && isSamePlace && isSameRate
                        ? current
                        : new ShippingCost
                        {
                            Id = current?.Id ?? GuidExtensions.NewSequentialGuid,
                            ShippingOptionId = existing?.Id ?? Guid.Empty,
                            CountryCode = country,
                            RegionCode = region,
                            Cost = NewRate()
                        }, (country, region));
                    return;
                }
            }

            // An export may have rounded the rate, and then the exact one stays
            decimal NewRate() => isSameRate ? match!.Rate!.Value : Rounded(rate!.Value);

            decimal Rounded(decimal value) => IsPercentage()
                ? Math.Round(value, RateDecimals, MidpointRounding.AwayFromZero)
                : currencyService.Round(value, storeCurrency);

            bool IsPercentage() => rateType == "price_tier" &&
                (rateMode == null
                    ? match?.Source is ShippingPriceTier { RateMode: ShippingPriceTierRateMode.PercentageOfSubtotal }
                    : rateMode is "percent" or "percentage" or "percentageofsubtotal");

            bool IsSameRange() => min == match!.Min && max == match.Max;

            (decimal Min, decimal? Max) ReadLimits()
            {
                if (!ShippingRateMatcher.LimitFields.TryGetValue(rateType, out var fields))
                {
                    return (0m, null);
                }

                var lowest = ShippingRateMatcher.LowestMin(rateType);
                if (match == null)
                {
                    var newMin = Math.Max(lowest, Limit(fields.Min) ?? lowest);
                    return (newMin, Limit(fields.Max) is { } newMax && newMax > newMin ? newMax : null);
                }

                // Without its limit a tier applies to other orders, so a blank limit is a cleared value
                var changes = new DataSyncRowChanges(row, plan, existing!.Id, matcher.RowsOf(match));
                var from = row.Get(fields.Min) == null
                    ? match.Min > lowest && changes.TryClearBlank(fields.Min, ShippingRateEntry.Text(match.Min), match.Id) ? lowest : match.Min!.Value
                    : Limit(fields.Min) is { } cellMin && !IsSameLimit(cellMin, match.Min) ? Math.Max(lowest, cellMin) : match.Min!.Value;
                var to = row.Get(fields.Max) == null
                    ? match.Max != null && changes.TryClearBlank(fields.Max, ShippingRateEntry.Text(match.Max), match.Id) ? null : match.Max
                    : Limit(fields.Max) is { } cellMax && !IsSameLimit(cellMax, match.Max) ? cellMax : match.Max;
                if (to > from || to == null)
                {
                    return (from, to);
                }

                rowProblems.Add(new ShippingRowProblem(row.RowNumber, "shipping_tier_range_invalid", fields.Max,
                    $"Row {row.RowNumber}: a tier of '{optionName}' would start at {ShippingRateEntry.Text(from)} and end at {ShippingRateEntry.Text(to)}, so its limits were left as they are. Fill in both limits."));
                return (match.Min!.Value, match.Max);

                decimal? Limit(string field) => rateType == "quantity_tier" ? row.GetInt(field) : row.GetDecimal(field);

                bool IsSameLimit(decimal limit, decimal? currentLimit) =>
                    DataSyncCellComparer.SameNumber(limit, currentLimit, rateType == "weight_tier" ? ExportedWeightDecimals : RateDecimals);
            }
        }

        // A weight tier is a surcharge on a base cost, and an option without a base cost is not offered. So a new weight
        // tier gets a base cost of 0.00, unless another rate already covers the place.
        void AddBaseCosts()
        {
            foreach (var tier in weightTiers.Added)
            {
                var (country, region) = (tier.CountryCode, tier.RegionCode);
                var isCovered = HasFixedCost() ||
                    costs.Result.Any(c => Covers(c.CountryCode, c.RegionCode, true, country, region)) ||
                    priceTiers.Result.Any(t => Covers(t.CountryCode, t.RegionCode, false, country, region)) ||
                    quantityTiers.Result.Any(t => Covers(t.CountryCode, t.RegionCode, false, country, region));
                if (!isCovered)
                {
                    costs.Set(null, new ShippingCost { ShippingOptionId = existing?.Id ?? Guid.Empty, CountryCode = country, RegionCode = region, Cost = 0m }, (country, region));
                }
            }
        }

        static bool Covers(string? c, string? r, bool includeWider, string country, string? region)
        {
            var (otherCountry, otherRegion) = (ShippingDataSyncProcessor.NormalizeCountry(c), ShippingDataSyncProcessor.NormalizeRegion(r));
            return (otherCountry == country && (otherRegion == region || (includeWider && otherRegion == null))) ||
                   (includeWider && otherCountry == "*" && otherRegion == null);
        }

        var isNextDay = Pick("IsNextDay", r => r.GetBool("IsNextDay"))?.GetBool("IsNextDay");
        var daysFrom = Pick("DaysFrom", r => r.GetInt("DaysFrom"))?.GetInt("DaysFrom");
        var daysTo = Pick("DaysTo", r => r.GetInt("DaysTo"))?.GetInt("DaysTo");
        var isEnabled = Pick("IsEnabled", r => r.GetBool("IsEnabled"))?.GetBool("IsEnabled");
        var (from, to) = ReadDays();
        return new ShippingOptionUpdate
        {
            Name = ReadText("OptionName", existing?.Name, 200) ?? optionName,
            ProviderKey = ReadText("ProviderKey", existing?.ProviderKey, 50) ?? "flat-rate",
            ServiceType = ReadServiceType(),
            IsEnabled = isEnabled ?? existing?.IsEnabled ?? true,
            IsNextDay = isNextDay ?? existing?.IsNextDay ?? false,
            DaysFrom = from,
            DaysTo = to,
            FixedCost = ReadFixedCost(),
            Costs = costs,
            PriceTiers = priceTiers,
            WeightTiers = weightTiers,
            QuantityTiers = quantityTiers,
            Exclusions = exclusions,
            Destinations = destinations,
            RowsWithoutRate = rowsWithoutRate,
            RowProblems = rowProblems
        };

        // A new option has nothing to clear, so its name is enough
        DataSyncRowChanges Changes(DataSyncMappedRow row) => new(row, plan, existing?.Id ?? (object)optionName, optionRows);

        // Every row of an option repeats these cells. When they are different, an existing option keeps what it has and a
        // new one gets the value of its first row.
        DataSyncMappedRow? Pick(string field, Func<DataSyncMappedRow, object?>? read = null) =>
            Changes(optionRows[0]).IsContradicted(field, read) && existing != null
                ? null
                : optionRows.FirstOrDefault(r => r.Get(field) != null) ?? optionRows[0];

        string? ReadText(string field, string? current, int maxLength)
        {
            var cell = Pick(field)?.Get(field);
            return cell == null || DataSyncCellComparer.SameText(cell, current) ? current : DataSyncHelpers.Truncate(cell, maxLength);
        }

        string? ReadServiceType()
        {
            var current = existing?.ServiceType;
            return Pick("ServiceType") is not { } row ? current : Changes(row).Text("ServiceType", current, 50).Or(current);
        }

        (int From, int To) ReadDays()
        {
            if (existing == null)
            {
                var first = daysFrom is > 0 ? daysFrom.Value : 3;
                return isNextDay == true ? (1, 1) : (first, Math.Max(first, daysTo is > 0 ? daysTo.Value : 5));
            }

            var newFrom = daysFrom is > 0 && daysFrom != existing.DaysFrom ? daysFrom : null;
            var newTo = daysTo is > 0 && daysTo != existing.DaysTo ? daysTo : null;
            var becomesNextDay = isNextDay == true && !existing.IsNextDay;
            if (newFrom == null && newTo == null && !becomesNextDay)
            {
                return (existing.DaysFrom, existing.DaysTo);
            }

            return isNextDay ?? existing.IsNextDay
                ? (1, 1)
                : (newFrom ?? existing.DaysFrom, Math.Max(newFrom ?? existing.DaysFrom, newTo ?? existing.DaysTo));
        }

        decimal? ReadFixedCost()
        {
            var current = existing?.FixedCost;
            if (Pick("FixedCost", r => r.GetDecimal("FixedCost")) is not { } row)
            {
                return current;
            }

            if (row.Get("FixedCost") == null)
            {
                // A blank never removes the only price an option has
                var hasOtherPrice = costs.Result.Count > 0 || priceTiers.Result.Count > 0 || quantityTiers.Result.Count > 0;
                return hasOtherPrice ? Changes(row).Number("FixedCost", current).Or(current) : current;
            }

            return row.GetDecimal("FixedCost") is { } cell and >= 0m && !DataSyncCellComparer.SameNumber(cell, current, RateDecimals)
                ? currencyService.Round(cell, storeCurrency)
                : current;
        }
    }

    /// <summary>
    /// Exports write an option that has no rates as one row without a destination and without a rate.
    /// </summary>
    public static bool IsRowWithoutDestination(DataSyncMappedRow row) =>
        row.Get("CountryCode") == null && row.Get("RegionCode") == null && row.Get("Cost") == null &&
        ShippingDataSyncProcessor.NormalizeRateType(row.Get("RateType")) == "flat";

    /// <summary>
    /// Earlier releases exported an option without rates as a flat rate for the rest of the world, with the fixed cost
    /// (or 0) as the rate. Read literally, it would offer the option everywhere, for free when it had no price.
    /// </summary>
    private static bool IsFallbackRowOfEarlierRelease(DataSyncMappedRow row, ShippingOption? existing, bool hasEntries)
    {
        if (hasEntries ||
            !row.HasColumn("FixedCost") ||
            row.Get("RegionCode") != null ||
            ShippingDataSyncProcessor.NormalizeCountry(row.Get("CountryCode")) != "*" ||
            ShippingDataSyncProcessor.NormalizeRateType(row.Get("RateType")) != "flat" ||
            row.GetDecimal("Cost") is not { } rate)
        {
            return false;
        }

        return row.GetDecimal("FixedCost") is { } fixedCost
            ? rate == fixedCost
            : rate == 0m && existing is { FixedCost: null } && Guid.TryParse(row.Get("OptionKey"), out _) &&
              string.Equals(row.Get("ZoneName"), "Rest of World", StringComparison.OrdinalIgnoreCase);
    }
}
