using System.Globalization;
using System.Runtime.CompilerServices;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Factories;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Factories;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Warehouses.Factories;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.DataSync.Services.Processors;

public class ShippingDataSyncProcessor(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ShippingOptionFactory shippingOptionFactory,
    WarehouseFactory warehouseFactory,
    IWarehouseService warehouseService,
    ICurrencyService currencyService,
    IMerchelloStoreSettingsService storeSettingsService,
    DataSyncIssueFactory issueFactory,
    DataSyncRunRecordFactory recordFactory,
    ILogger<ShippingDataSyncProcessor> logger,
    ICacheService? cacheService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IDataSyncEntityProcessor
{
    public DataSyncEntityType EntityType => DataSyncEntityType.Shipping;

    public async Task<DataSyncProcessingResult> ImportAsync(DataSyncProcessingContext context)
    {
        var result = new DataSyncProcessingResult();
        var ct = context.CancellationToken;
        var opts = context.Options;

        var mappedRows = context.Document.Rows
            .Select(r => new DataSyncMappedRow(r, context.TargetToSourceMap))
            .Where(r => !string.IsNullOrWhiteSpace(r.Get("OptionName")))
            .ToList();

        var storeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var storeCurrency = storeSettings.Merchello.StoreCurrencyCode;

        var allowedWarehouseIds = await storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, ct);
        var warehouses = (await warehouseService.GetWarehouses(ct))
            .Where(w => allowedWarehouseIds == null || allowedWarehouseIds.Contains(w.Id))
            .ToList();

        var allowedWarehouseIdSet = warehouses.Select(w => w.Id).ToHashSet();
        var warehousesByName = warehouses
            .Where(w => !string.IsNullOrWhiteSpace(w.Name))
            .GroupBy(w => w.Name!.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);

        var defaultWarehouseId = opts.DefaultWarehouseId.HasValue && allowedWarehouseIdSet.Contains(opts.DefaultWarehouseId.Value)
            ? opts.DefaultWarehouseId.Value
            : warehouses.FirstOrDefault()?.Id ?? Guid.Empty;

        // Pre-create missing warehouses if explicitly opted in
        var newlyCreatedWarehouseIds = new List<Guid>();
        bool runPersistedInDb;
        using (var checkScope = efCoreScopeProvider.CreateScope())
        {
            runPersistedInDb = await checkScope.ExecuteWithContextAsync(async db =>
                await db.DataSyncRuns.AsNoTracking().AnyAsync(r => r.Id == context.Run.Id, ct));
            checkScope.Complete();
        }

        if (opts.CreateMissingWarehouses)
        {
            var missingLocationNames = mappedRows
                .Select(r => r.Get("Location")?.Trim())
                .Where(loc => !string.IsNullOrWhiteSpace(loc))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(loc =>
                    !(opts.LocationWarehouseMap.TryGetValue(loc!, out var mappedId) && allowedWarehouseIdSet.Contains(mappedId)) &&
                    !warehousesByName.ContainsKey(loc!))
                .ToList();

            if (missingLocationNames.Count > 0)
            {
                using (var createWhScope = efCoreScopeProvider.CreateScope())
                {
                    await createWhScope.ExecuteWriteWithContextAsync(async db =>
                    {
                        var whRecords = new List<DataSyncRunRecord>();
                        foreach (var locName in missingLocationNames)
                        {
                            var safeName = DataSyncHelpers.Truncate(locName!, 200)!;
                            var wh = warehouseFactory.Create(safeName);
                            db.Warehouses.Add(wh);

                            warehousesByName[locName!] = wh.Id;
                            allowedWarehouseIdSet.Add(wh.Id);
                            newlyCreatedWarehouseIds.Add(wh.Id);
                            if (defaultWarehouseId == Guid.Empty)
                            {
                                defaultWarehouseId = wh.Id;
                            }

                            var whRecord = recordFactory.Create(context.Run.Id, "Warehouse", wh.Id, DataSyncRecordAction.Created, safeName);
                            whRecords.Add(whRecord);
                            result.Records.Add(whRecord);
                            context.SharedRecords.Add(whRecord);
                        }

                        if (runPersistedInDb && whRecords.Count > 0)
                        {
                            db.DataSyncRunRecords.AddRange(whRecords);
                        }

                        await db.SaveChangesAsync(ct);
                        return true;
                    });
                    createWhScope.Complete();
                }

                // Auto-assign newly created warehouses to warehouse-restricted stores outside the DB scope
                if (newlyCreatedWarehouseIds.Count > 0 &&
                    multiStoreService != null &&
                    storeContext != null &&
                    !storeContext.IsAllStoresScope &&
                    storeContext.CurrentStoreId != Guid.Empty)
                {
                    var currentAllowed = await multiStoreService.GetAllowedWarehouseIdsAsync(storeContext.CurrentStoreId, ct);
                    if (currentAllowed != null)
                    {
                        await multiStoreService.ChangeStoreWarehousesAsync(
                            new ChangeStoreWarehousesParameters
                            {
                                StoreId = storeContext.CurrentStoreId,
                                AddWarehouseIds = [.. newlyCreatedWarehouseIds]
                            },
                            ct);
                    }
                }
            }
        }

        // Resolve target warehouse per row and group cleanly (respecting explicit OptionKey and distinct transit windows)
        var resolvedRows = new List<(Guid WarehouseId, string OptionName, string? OptionKey, DataSyncMappedRow Row)>();
        var skippedMissingWarehouse = 0;

        foreach (var row in mappedRows)
        {
            var optionName = DataSyncHelpers.Truncate(row.Get("OptionName")!.Trim(), 200)!;
            var optionKey = DataSyncHelpers.Truncate(row.Get("OptionKey")?.Trim(), 100);
            if (string.IsNullOrWhiteSpace(optionKey))
            {
                optionKey = null;
            }

            var locationName = row.Get("Location")?.Trim();
            var warehouseId = ResolveWarehouseId(locationName, opts, warehousesByName, allowedWarehouseIdSet, defaultWarehouseId);

            if (warehouseId == Guid.Empty)
            {
                skippedMissingWarehouse++;
                result.Issues.Add(issueFactory.Create(
                    context.Run.Id,
                    DataSyncIssueSeverity.Error,
                    DataSyncStage.Import,
                    "missing_warehouse",
                    $"Shipping option '{optionName}' skipped: no warehouse is configured in this store. Create a warehouse first or enable 'Auto-create missing warehouses'.",
                    row.RowNumber,
                    optionName,
                    field: "Location",
                    rawValue: locationName));
                continue;
            }

            resolvedRows.Add((warehouseId, optionName, optionKey, row));
        }

        var optionGroups = BuildOptionGroups(resolvedRows);

        if (skippedMissingWarehouse > 0)
        {
            result.ItemsSkipped += skippedMissingWarehouse;
        }

        var carrierSkippedTotal = 0;
        var regionsSyncedTotal = 0;
        var anyPersistedChanges = newlyCreatedWarehouseIds.Count > 0;
        var targetWarehouseIds = optionGroups.Select(g => g.WarehouseId).Distinct().ToList();
        var incomingCountByWarehouseAndName = optionGroups
            .GroupBy(g => (g.WarehouseId, g.OptionName.ToUpperInvariant()))
            .ToDictionary(g => g.Key, g => g.Count());

        if (optionGroups.Count > 0)
        {
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                await scope.ExecuteWriteWithContextAsync(async db =>
                {
                    var trackedWarehouses = await db.Warehouses
                        .Where(w => targetWarehouseIds.Contains(w.Id))
                        .ToDictionaryAsync(w => w.Id, ct);

                    var existingOptions = await db.ShippingOptions
                        .Where(o => targetWarehouseIds.Contains(o.WarehouseId))
                        .OrderBy(o => o.CreateDate)
                        .ThenBy(o => o.Id)
                        .ToListAsync(ct);

                    var existingById = existingOptions.ToDictionary(o => (o.WarehouseId, o.Id));
                    var existingByName = new Dictionary<(Guid WarehouseId, string Name), List<ShippingOption>>();
                    foreach (var existing in existingOptions)
                    {
                        if (!string.IsNullOrWhiteSpace(existing.Name))
                        {
                            var nameKey = (existing.WarehouseId, existing.Name.Trim().ToUpperInvariant());
                            if (!existingByName.TryGetValue(nameKey, out var list))
                            {
                                list = [];
                                existingByName[nameKey] = list;
                            }
                            list.Add(existing);
                        }
                    }

                    var matchedOptionIds = new HashSet<Guid>();
                    var destinationsByWarehouse = new Dictionary<Guid, HashSet<(string CountryCode, string? RegionCode)>>();
                    var runRecords = new List<DataSyncRunRecord>();
                    var warnedCurrencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (var group in optionGroups)
                    {
                        ct.ThrowIfCancellationRequested();
                        var warehouseId = group.WarehouseId;
                        var rows = group.Rows;
                        var optionName = group.OptionName;
                        var primary = rows[0];
                        var warehouseName = trackedWarehouses.TryGetValue(warehouseId, out var whEntity)
                            ? whEntity.Name ?? warehouseId.ToString("N")
                            : warehouseId.ToString("N");

                        try
                        {
                            // Filter out carrier-calculated rows (log clear warning so merchant configures live providers)
                            var actionableRows = new List<DataSyncMappedRow>();
                            foreach (var row in rows)
                            {
                                var rateType = NormalizeRateType(row.Get("RateType"));
                                if (rateType == "carrier_calculated")
                                {
                                    carrierSkippedTotal++;
                                    var providerLabel = row.Get("ProviderKey") ?? "external carrier";
                                    result.Issues.Add(issueFactory.Create(
                                        context.Run.Id,
                                        DataSyncIssueSeverity.Warning,
                                        DataSyncStage.Import,
                                        "carrier_calculated_rate_skipped",
                                        $"Shipping option '{optionName}' uses carrier-calculated rates ({providerLabel}) in the source store. Configure the corresponding live carrier provider under Settings > Shipping Providers.",
                                        row.RowNumber,
                                        optionName,
                                        field: "RateType",
                                        rawValue: rateType));
                                    continue;
                                }

                                actionableRows.Add(row);
                            }

                            if (actionableRows.Count == 0)
                            {
                                result.ItemsSkipped++;
                                continue;
                            }

                            // Prefer a non-exclude row for option-level delivery metadata so leading exclude rows don't reset transit days
                            var firstActionable = actionableRows.FirstOrDefault(r => NormalizeRateType(r.Get("RateType")) != "exclude")
                                ?? actionableRows[0];
                            var isNextDay = firstActionable.GetBool("IsNextDay") ?? false;
                            var rawDaysFrom = firstActionable.GetInt("DaysFrom");
                            var rawDaysTo = firstActionable.GetInt("DaysTo");
                            var daysFrom = isNextDay ? 1 : (rawDaysFrom is > 0 ? rawDaysFrom.Value : 3);
                            var daysTo = isNextDay ? 1 : (rawDaysTo is > 0 ? Math.Max(daysFrom, rawDaysTo.Value) : Math.Max(daysFrom, 5));
                            var isEnabled = firstActionable.GetBool("IsEnabled") ?? true;
                            var providerKey = DataSyncHelpers.Truncate(firstActionable.Get("ProviderKey")?.Trim(), 50);
                            if (string.IsNullOrWhiteSpace(providerKey))
                            {
                                providerKey = "flat-rate";
                            }

                            var serviceType = DataSyncHelpers.Truncate(firstActionable.Get("ServiceType")?.Trim(), 50);

                            // Parse optional explicit FixedCost fallback (blank = null, i.e. destination-only)
                            decimal? explicitFixedCost = null;
                            var hasExplicitFixedCostColumn = false;
                            foreach (var row in actionableRows)
                            {
                                var rawFixed = row.Get("FixedCost");
                                if (!string.IsNullOrWhiteSpace(rawFixed))
                                {
                                    var parsedFixed = row.GetDecimal("FixedCost");
                                    if (parsedFixed.HasValue && parsedFixed.Value >= 0m)
                                    {
                                        explicitFixedCost = currencyService.Round(parsedFixed.Value, storeCurrency);
                                        hasExplicitFixedCostColumn = true;
                                        break;
                                    }
                                }
                            }

                            // Resolve existing option: OptionKey GUID -> exact (Name, DaysFrom, DaysTo, IsNextDay) -> sole same-named option
                            var existingOption = ResolveExistingOption(
                                warehouseId,
                                optionName,
                                group.OptionKey,
                                daysFrom,
                                daysTo,
                                isNextDay,
                                incomingCountByWarehouseAndName.GetValueOrDefault((warehouseId, optionName.ToUpperInvariant()), 1),
                                existingById,
                                existingByName,
                                matchedOptionIds);
                            var hasExisting = existingOption != null;
                            if (hasExisting)
                            {
                                matchedOptionIds.Add(existingOption!.Id);
                            }

                            if (hasExisting && opts.UpdateMode == DataSyncUpdateMode.CreateOnly)
                            {
                                result.ItemsSkipped++;
                                continue;
                            }

                            // Warn once per warehouse + option + foreign/invalid currency encountered (skipping exclude rows)
                            foreach (var row in actionableRows)
                            {
                                if (NormalizeRateType(row.Get("RateType")) == "exclude")
                                {
                                    continue;
                                }

                                var rowCurrency = row.Get("Currency")?.Trim().ToUpperInvariant();
                                if (string.IsNullOrWhiteSpace(rowCurrency))
                                {
                                    continue;
                                }

                                var isValidThreeLetter = rowCurrency.Length == 3 && rowCurrency.All(char.IsAsciiLetter);
                                if (!isValidThreeLetter)
                                {
                                    if (warnedCurrencies.Add($"{warehouseId:N}:{optionName}:invalid:{rowCurrency}"))
                                    {
                                        result.Issues.Add(issueFactory.Create(
                                            context.Run.Id,
                                            DataSyncIssueSeverity.Warning,
                                            DataSyncStage.Import,
                                            "shipping_currency_mismatch",
                                            $"Shipping option '{optionName}' has unrecognized currency '{rowCurrency}'; rates were imported as entered under store currency {storeCurrency}.",
                                            row.RowNumber,
                                            optionName,
                                            field: "Currency",
                                            rawValue: rowCurrency));
                                    }
                                }
                                else if (!string.Equals(rowCurrency, storeCurrency, StringComparison.OrdinalIgnoreCase) &&
                                         warnedCurrencies.Add($"{warehouseId:N}:{optionName}:{rowCurrency}"))
                                {
                                    result.Issues.Add(issueFactory.Create(
                                        context.Run.Id,
                                        DataSyncIssueSeverity.Warning,
                                        DataSyncStage.Import,
                                        "shipping_currency_mismatch",
                                        $"Shipping option '{optionName}' contains rates in {rowCurrency}, while this store's currency is {storeCurrency}. Rates were imported as entered; review amounts in Shipping Settings.",
                                        row.RowNumber,
                                        optionName,
                                        field: "Currency",
                                        rawValue: rowCurrency));
                                }
                            }

                            var option = hasExisting
                                ? existingOption!
                                : shippingOptionFactory.Create(
                                    name: optionName,
                                    warehouseId: warehouseId,
                                    providerKey: providerKey,
                                    serviceType: serviceType,
                                    isEnabled: isEnabled,
                                    fixedCost: explicitFixedCost,
                                    daysFrom: daysFrom,
                                    daysTo: daysTo,
                                    isNextDay: isNextDay);

                            var flatCosts = new Dictionary<(string Country, string? Region), ShippingCost>();
                            var priceTiers = new Dictionary<(string Country, string? Region, decimal Min, decimal? Max), ShippingPriceTier>();
                            var weightTiers = new Dictionary<(string Country, string? Region, decimal Min, decimal? Max), ShippingWeightTier>();
                            var quantityTiers = new Dictionary<(string Country, string? Region, int Min, int? Max), ShippingQuantityTier>();
                            var exclusions = new Dictionary<(string Country, string? Region), ShippingOptionExcludedRegion>();

                            // In PatchNonEmpty mode, preserve existing entries and merge incoming rows on top
                            if (hasExisting && opts.UpdateMode == DataSyncUpdateMode.PatchNonEmpty)
                            {
                                foreach (var c in option.ShippingCosts)
                                {
                                    flatCosts[(NormalizeCountry(c.CountryCode), NormalizeRegion(c.RegionCode))] = c;
                                }

                                foreach (var t in option.PriceTiers)
                                {
                                    priceTiers[(NormalizeCountry(t.CountryCode), NormalizeRegion(t.RegionCode), t.MinOrderTotal, t.MaxOrderTotal)] = t;
                                }

                                foreach (var t in option.WeightTiers)
                                {
                                    weightTiers[(NormalizeCountry(t.CountryCode), NormalizeRegion(t.RegionCode), t.MinWeightKg, t.MaxWeightKg)] = t;
                                }

                                foreach (var t in option.QuantityTiers)
                                {
                                    quantityTiers[(NormalizeCountry(t.CountryCode), NormalizeRegion(t.RegionCode), t.MinQuantity, t.MaxQuantity)] = t;
                                }

                                foreach (var e in option.ExcludedRegions)
                                {
                                    exclusions[(NormalizeCountry(e.CountryCode), NormalizeRegion(e.RegionCode))] = e;
                                }
                            }

                            foreach (var row in actionableRows)
                            {
                                var countryCode = NormalizeCountry(row.Get("CountryCode"));
                                if (string.IsNullOrEmpty(countryCode))
                                {
                                    continue;
                                }

                                var regionCode = NormalizeRegion(row.Get("RegionCode"));
                                var rateType = NormalizeRateType(row.Get("RateType"));
                                var rawCost = row.GetDecimal("Cost") ?? 0m;
                                if (rawCost < 0m)
                                {
                                    rawCost = 0m;
                                }

                                var rateModeRaw = (row.Get("RateMode") ?? "fixed").Trim().ToLowerInvariant();

                                switch (rateType)
                                {
                                    case "exclude":
                                        exclusions[(countryCode, regionCode)] = new ShippingOptionExcludedRegion
                                        {
                                            CountryCode = countryCode,
                                            RegionCode = regionCode
                                        };
                                        break;

                                    case "price_tier":
                                    {
                                        var minTotal = Math.Max(0m, row.GetDecimal("MinOrderTotal") ?? 0m);
                                        var maxTotal = row.GetDecimal("MaxOrderTotal");
                                        if (maxTotal.HasValue && maxTotal.Value <= minTotal)
                                        {
                                            maxTotal = null;
                                        }

                                        var priceRateMode = rateModeRaw is "percent" or "percentage" or "percentageofsubtotal"
                                            ? ShippingPriceTierRateMode.PercentageOfSubtotal
                                            : ShippingPriceTierRateMode.FixedPerOrder;
                                        var rateVal = priceRateMode == ShippingPriceTierRateMode.PercentageOfSubtotal
                                            ? Math.Round(rawCost, 4, MidpointRounding.AwayFromZero)
                                            : currencyService.Round(rawCost, storeCurrency);

                                        priceTiers[(countryCode, regionCode, minTotal, maxTotal)] = new ShippingPriceTier
                                        {
                                            ShippingOptionId = option.Id,
                                            CountryCode = countryCode,
                                            RegionCode = regionCode,
                                            MinOrderTotal = minTotal,
                                            MaxOrderTotal = maxTotal,
                                            RateMode = priceRateMode,
                                            Rate = rateVal,
                                            IncludeTaxInThreshold = row.GetBool("IncludeTaxInThreshold") ?? false,
                                            CreateDate = DateTime.UtcNow,
                                            UpdateDate = DateTime.UtcNow
                                        };
                                        TrackWarehouseDestination(destinationsByWarehouse, warehouseId, countryCode, regionCode);
                                        break;
                                    }

                                    case "weight_tier":
                                    {
                                        var minKg = Math.Max(0m, row.GetDecimal("MinWeightKg") ?? 0m);
                                        var maxKg = row.GetDecimal("MaxWeightKg");
                                        if (maxKg.HasValue && maxKg.Value <= minKg)
                                        {
                                            maxKg = null;
                                        }

                                        weightTiers[(countryCode, regionCode, minKg, maxKg)] = new ShippingWeightTier
                                        {
                                            ShippingOptionId = option.Id,
                                            CountryCode = countryCode,
                                            RegionCode = regionCode,
                                            MinWeightKg = minKg,
                                            MaxWeightKg = maxKg,
                                            Surcharge = currencyService.Round(rawCost, storeCurrency),
                                            CreateDate = DateTime.UtcNow,
                                            UpdateDate = DateTime.UtcNow
                                        };
                                        TrackWarehouseDestination(destinationsByWarehouse, warehouseId, countryCode, regionCode);
                                        break;
                                    }

                                    case "quantity_tier":
                                    {
                                        var minQty = Math.Max(1, row.GetInt("MinQuantity") ?? 1);
                                        var maxQty = row.GetInt("MaxQuantity");
                                        if (maxQty.HasValue && maxQty.Value <= minQty)
                                        {
                                            maxQty = null;
                                        }

                                        var qtyRateMode = rateModeRaw is "per_item" or "peritem" or "fixedperitem"
                                            ? ShippingQuantityTierRateMode.FixedPerItem
                                            : ShippingQuantityTierRateMode.FixedPerOrder;

                                        quantityTiers[(countryCode, regionCode, minQty, maxQty)] = new ShippingQuantityTier
                                        {
                                            ShippingOptionId = option.Id,
                                            CountryCode = countryCode,
                                            RegionCode = regionCode,
                                            MinQuantity = minQty,
                                            MaxQuantity = maxQty,
                                            RateMode = qtyRateMode,
                                            Rate = currencyService.Round(rawCost, storeCurrency),
                                            CreateDate = DateTime.UtcNow,
                                            UpdateDate = DateTime.UtcNow
                                        };
                                        TrackWarehouseDestination(destinationsByWarehouse, warehouseId, countryCode, regionCode);
                                        break;
                                    }

                                    default:
                                    {
                                        flatCosts[(countryCode, regionCode)] = new ShippingCost
                                        {
                                            ShippingOptionId = option.Id,
                                            CountryCode = countryCode,
                                            RegionCode = regionCode,
                                            Cost = currencyService.Round(rawCost, storeCurrency)
                                        };
                                        TrackWarehouseDestination(destinationsByWarehouse, warehouseId, countryCode, regionCode);
                                        break;
                                    }
                                }
                            }

                            // WeightTiers in Merchello are surcharges added to base ShippingCost, and ShippingOptionEligibilityService
                            // requires a resolved base cost for weight-only options. Ensure a 0.00 base cost exists per weight-tier destination
                            // ONLY when no explicit flat cost (exact, country-level, wildcard '*'), FixedCost fallback, or price/qty tier already covers it.
                            var effectiveFixedCost = hasExisting && opts.UpdateMode == DataSyncUpdateMode.PatchNonEmpty
                                ? (hasExplicitFixedCostColumn ? explicitFixedCost : option.FixedCost)
                                : explicitFixedCost;
                            foreach (var wt in weightTiers.Values)
                            {
                                var destKey = (NormalizeCountry(wt.CountryCode), NormalizeRegion(wt.RegionCode));
                                var hasCoveringFlatCost = flatCosts.ContainsKey(destKey) ||
                                                          (destKey.Item2 != null && flatCosts.ContainsKey((destKey.Item1, null))) ||
                                                          flatCosts.ContainsKey(("*", null)) ||
                                                          effectiveFixedCost.HasValue;
                                var hasPriceOrQtyTier = priceTiers.Keys.Any(k => k.Country == destKey.Item1 && k.Region == destKey.Item2) ||
                                                        quantityTiers.Keys.Any(k => k.Country == destKey.Item1 && k.Region == destKey.Item2);
                                if (!hasCoveringFlatCost && !hasPriceOrQtyTier)
                                {
                                    flatCosts[destKey] = new ShippingCost
                                    {
                                        ShippingOptionId = option.Id,
                                        CountryCode = destKey.Item1,
                                        RegionCode = destKey.Item2,
                                        Cost = 0m
                                    };
                                }
                            }

                            if (hasExisting)
                            {
                                if (opts.UpdateMode == DataSyncUpdateMode.CreateAndUpdate)
                                {
                                    option.Name = optionName;
                                    option.IsEnabled = isEnabled;
                                    option.DaysFrom = daysFrom;
                                    option.DaysTo = daysTo;
                                    option.IsNextDay = isNextDay;
                                    option.ProviderKey = providerKey;
                                    option.ServiceType = serviceType;
                                    option.FixedCost = explicitFixedCost;
                                }
                                else
                                {
                                    if (firstActionable.GetBool("IsEnabled").HasValue) option.IsEnabled = isEnabled;
                                    var patchedNextDay = firstActionable.GetBool("IsNextDay");
                                    if (patchedNextDay.HasValue)
                                    {
                                        option.IsNextDay = patchedNextDay.Value;
                                        if (patchedNextDay.Value)
                                        {
                                            option.DaysFrom = 1;
                                            option.DaysTo = 1;
                                        }
                                    }

                                    if (!option.IsNextDay)
                                    {
                                        if (rawDaysFrom is > 0) option.DaysFrom = daysFrom;
                                        if (rawDaysTo is > 0) option.DaysTo = Math.Max(option.DaysFrom, daysTo);
                                        if (option.DaysTo < option.DaysFrom) option.DaysTo = option.DaysFrom;
                                    }

                                    if (hasExplicitFixedCostColumn) option.FixedCost = explicitFixedCost;
                                    if (!string.IsNullOrWhiteSpace(firstActionable.Get("ProviderKey"))) option.ProviderKey = providerKey;
                                    if (!string.IsNullOrWhiteSpace(serviceType)) option.ServiceType = serviceType;
                                }

                                option.UpdateDate = DateTime.UtcNow;
                            }

                            option.SetShippingCosts(flatCosts.Values.OrderBy(c => c.CountryCode, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.RegionCode, StringComparer.OrdinalIgnoreCase).ToList());
                            option.SetPriceTiers(priceTiers.Values.OrderBy(t => t.CountryCode, StringComparer.OrdinalIgnoreCase).ThenBy(t => t.RegionCode, StringComparer.OrdinalIgnoreCase).ThenBy(t => t.MinOrderTotal).ToList());
                            option.SetShippingWeightTiers(weightTiers.Values.OrderBy(t => t.CountryCode, StringComparer.OrdinalIgnoreCase).ThenBy(t => t.RegionCode, StringComparer.OrdinalIgnoreCase).ThenBy(t => t.MinWeightKg).ToList());
                            option.SetQuantityTiers(quantityTiers.Values.OrderBy(t => t.CountryCode, StringComparer.OrdinalIgnoreCase).ThenBy(t => t.RegionCode, StringComparer.OrdinalIgnoreCase).ThenBy(t => t.MinQuantity).ToList());
                            option.SetExcludedRegions(exclusions.Values.OrderBy(e => e.CountryCode, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.RegionCode, StringComparer.OrdinalIgnoreCase).ToList());

                            if (!hasExisting)
                            {
                                db.ShippingOptions.Add(option);
                                existingById[(warehouseId, option.Id)] = option;
                                var nameKey = (warehouseId, optionName.ToUpperInvariant());
                                if (!existingByName.TryGetValue(nameKey, out var list))
                                {
                                    list = [];
                                    existingByName[nameKey] = list;
                                }
                                list.Add(option);
                                matchedOptionIds.Add(option.Id);
                                result.ItemsCreated++;

                                var rec = recordFactory.Create(context.Run.Id, "ShippingOption", option.Id, DataSyncRecordAction.Created, $"{warehouseName}:{optionName}");
                                runRecords.Add(rec);
                                result.Records.Add(rec);
                                context.SharedRecords.Add(rec);
                            }
                            else
                            {
                                result.ItemsUpdated++;

                                var rec = recordFactory.Create(context.Run.Id, "ShippingOption", option.Id, DataSyncRecordAction.Updated, $"{warehouseName}:{optionName}");
                                runRecords.Add(rec);
                                result.Records.Add(rec);
                                context.SharedRecords.Add(rec);
                            }

                            anyPersistedChanges = true;
                        }
                        catch (Exception ex)
                        {
                            logger.LogError(ex, "Shipping option import failed for '{OptionName}'", optionName);
                            result.Issues.Add(issueFactory.Create(
                                context.Run.Id,
                                DataSyncIssueSeverity.Error,
                                DataSyncStage.Import,
                                "shipping_import_exception",
                                $"Failed to import shipping option '{optionName}': {ex.Message}",
                                primary.RowNumber,
                                optionName));
                        }
                    }

                    // Sync Warehouse.ServiceRegions so checkout accepts the exact destinations configured in imported rates
                    if (opts.SyncWarehouseServiceRegions && destinationsByWarehouse.Count > 0)
                    {
                        foreach (var (whId, importedDestinations) in destinationsByWarehouse)
                        {
                            if (!trackedWarehouses.TryGetValue(whId, out var wh) || importedDestinations.Count == 0)
                            {
                                continue;
                            }

                            var currentRegions = wh.ServiceRegions;
                            var hasWildcardInclude = currentRegions.Any(r =>
                                !r.IsExcluded &&
                                string.Equals(r.CountryCode?.Trim(), "*", StringComparison.Ordinal) &&
                                string.IsNullOrWhiteSpace(r.RegionCode));

                            // When a warehouse already has an explicit Worldwide '*' rule, skip duplicating individual countries
                            // (which would be redundant under '*') and inform the merchant if the import had no '*' rule.
                            if (hasWildcardInclude)
                            {
                                var importIncludesWildcard = importedDestinations.Any(d => d.CountryCode == "*");
                                if (!importIncludesWildcard)
                                {
                                    result.Issues.Add(issueFactory.Create(
                                        context.Run.Id,
                                        DataSyncIssueSeverity.Warning,
                                        DataSyncStage.Import,
                                        "warehouse_has_wildcard_service_region",
                                        $"Warehouse '{wh.Name}' currently has a Worldwide ('*') service region rule, so all destinations remain enabled. Remove the '*' service region in Warehouse settings if you want to restrict checkout strictly to the imported destinations.",
                                        null,
                                        wh.Name));
                                }

                                continue;
                            }

                            // Track ALL existing (Country, Region) entries (both included AND excluded) so we never create contradictory duplicates
                            var existingRegionKeys = currentRegions
                                .Select(r => (NormalizeCountry(r.CountryCode), NormalizeRegion(r.RegionCode)))
                                .ToHashSet();

                            var addedAny = false;
                            foreach (var (destCountry, destRegion) in importedDestinations.OrderBy(d => d.CountryCode, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.RegionCode, StringComparer.OrdinalIgnoreCase))
                            {
                                if (existingRegionKeys.Add((destCountry, destRegion)))
                                {
                                    currentRegions.Add(new WarehouseServiceRegion
                                    {
                                        CountryCode = destCountry,
                                        RegionCode = destRegion,
                                        IsExcluded = false
                                    });
                                    regionsSyncedTotal++;
                                    addedAny = true;
                                }
                            }

                            if (addedAny)
                            {
                                wh.SetServiceRegions(currentRegions);
                                wh.DateUpdated = DateTime.UtcNow;
                            }
                        }
                    }

                    if (runPersistedInDb && runRecords.Count > 0)
                    {
                        db.DataSyncRunRecords.AddRange(runRecords);
                    }

                    await db.SaveChangesAsync(ct);
                    return true;
                });
                scope.Complete();
            }
        }

        if (anyPersistedChanges && cacheService != null)
        {
            await cacheService.RemoveByTagAsync(Constants.CacheTags.ShippingQuotes, ct);
            await cacheService.RemoveByTagAsync(Constants.CacheTags.Locations, ct);
        }

        result.ItemsProcessed = optionGroups.Count + skippedMissingWarehouse;
        result.SummaryMetrics["CarrierCalculatedRatesSkipped"] = carrierSkippedTotal;
        result.SummaryMetrics["WarehouseServiceRegionsSynced"] = regionsSyncedTotal;
        result.SummaryMetrics["WarehousesAutoCreated"] = newlyCreatedWarehouseIds.Count;

        if (context.ReportProgressAsync != null)
        {
            await context.ReportProgressAsync(new DataSyncProgressUpdate
            {
                RunId = context.Run.Id,
                EntityType = DataSyncEntityType.Shipping,
                Direction = DataSyncDirection.Import,
                Status = DataSyncRunStatus.Running,
                StatusLabel = DataSyncHelpers.GetRunStatusLabel(DataSyncRunStatus.Running),
                StatusCssClass = DataSyncHelpers.GetRunStatusCssClass(DataSyncRunStatus.Running),
                Stage = $"Imported {result.ItemsProcessed} shipping option(s)",
                ProcessedItems = result.ItemsProcessed,
                TotalItems = Math.Max(1, result.ItemsProcessed),
                CreatedCount = result.ItemsCreated,
                UpdatedCount = result.ItemsUpdated,
                SkippedCount = result.ItemsSkipped,
                WarningCount = result.WarningCount,
                ErrorCount = result.ErrorCount
            }, ct);
        }

        logger.LogInformation(
            "Shipping import run {RunId}: created {Created}, updated {Updated}, skipped {Skipped}, regions synced {Regions}",
            context.Run.Id, result.ItemsCreated, result.ItemsUpdated, result.ItemsSkipped, regionsSyncedTotal);

        return result;
    }

    public async Task<(int ItemCount, IReadOnlyList<string> Headers, List<Dictionary<string, string?>> Rows)> ExportAsync(
        StartDataSyncExportDto request,
        CancellationToken cancellationToken = default)
    {
        var headers = BuildExportHeaders();
        var rows = new List<Dictionary<string, string?>>();
        var itemCounter = new int[1];

        await foreach (var row in StreamExportRowsAsync(itemCounter, cancellationToken))
        {
            rows.Add(new Dictionary<string, string?>(row, StringComparer.OrdinalIgnoreCase));
        }

        return (itemCounter[0], headers, rows);
    }

    public async Task<(int ItemCount, int RowCount)> ExportStreamAsync(
        StartDataSyncExportDto request,
        Stream outputStream,
        IDataSyncCsvEngine csvEngine,
        CancellationToken cancellationToken = default)
    {
        var headers = BuildExportHeaders();
        var itemCounter = new int[1];

        var rowCount = await csvEngine.WriteCsvAsync(
            outputStream,
            headers,
            StreamExportRowsAsync(itemCounter, cancellationToken),
            sanitizeFormulas: true,
            cancellationToken);

        return (itemCounter[0], rowCount);
    }

    internal static string[] BuildExportHeaders() =>
    [
        "Option Key", "Shipping Option", "Warehouse / Location", "Profile", "Zone", "Country Code", "State / Province Code",
        "Rate Type", "Rate", "Fixed Cost", "Currency", "Rate Mode",
        "Min Order Value", "Max Order Value", "Include Tax In Threshold", "Min Weight (kg)", "Max Weight (kg)",
        "Min Quantity", "Max Quantity", "Min Delivery Days", "Max Delivery Days",
        "Next Day", "Enabled", "Provider", "Service Code", "Description"
    ];

    private async IAsyncEnumerable<IReadOnlyDictionary<string, string?>> StreamExportRowsAsync(
        int[] itemCounter,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var storeSettings = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
        var storeCurrency = storeSettings.Merchello.StoreCurrencyCode;
        var allowedWarehouseIds = await storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, cancellationToken);

        List<ShippingOption> options;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            options = await scope.ExecuteWithContextAsync(async db =>
            {
                var query = db.ShippingOptions
                    .AsNoTracking()
                    .Include(o => o.Warehouse)
                    .AsQueryable();

                if (allowedWarehouseIds != null)
                {
                    query = allowedWarehouseIds.Count == 0
                        ? query.Where(_ => false)
                        : query.Where(o => allowedWarehouseIds.Contains(o.WarehouseId));
                }

                return await query
                    .OrderBy(o => o.Warehouse.Name)
                    .ThenBy(o => o.Name)
                    .ThenBy(o => o.DaysFrom)
                    .ThenBy(o => o.DaysTo)
                    .ThenBy(o => o.Id)
                    .ToListAsync(cancellationToken);
            });
            scope.Complete();
        }

        foreach (var opt in options)
        {
            itemCounter[0]++;
            var warehouseName = opt.Warehouse?.Name ?? string.Empty;
            var emittedAny = false;

            foreach (var cost in opt.ShippingCosts)
            {
                emittedAny = true;
                yield return BuildExportRow(opt, warehouseName, storeCurrency, cost.CountryCode, cost.RegionCode, "flat", FormatExportDecimal(cost.Cost));
            }

            foreach (var tier in opt.PriceTiers)
            {
                emittedAny = true;
                var rateMode = tier.RateMode == ShippingPriceTierRateMode.PercentageOfSubtotal ? "percent" : "fixed";
                yield return BuildExportRow(
                    opt, warehouseName, storeCurrency, tier.CountryCode, tier.RegionCode, "price_tier",
                    FormatExportDecimal(tier.Rate),
                    rateMode: rateMode,
                    minOrder: FormatExportDecimal(tier.MinOrderTotal),
                    maxOrder: tier.MaxOrderTotal.HasValue ? FormatExportDecimal(tier.MaxOrderTotal.Value) : null,
                    includeTaxInThreshold: tier.IncludeTaxInThreshold);
            }

            foreach (var tier in opt.WeightTiers)
            {
                emittedAny = true;
                yield return BuildExportRow(
                    opt, warehouseName, storeCurrency, tier.CountryCode, tier.RegionCode, "weight_tier",
                    FormatExportDecimal(tier.Surcharge),
                    minWeight: tier.MinWeightKg.ToString("0.###", CultureInfo.InvariantCulture),
                    maxWeight: tier.MaxWeightKg?.ToString("0.###", CultureInfo.InvariantCulture));
            }

            foreach (var tier in opt.QuantityTiers)
            {
                emittedAny = true;
                var rateMode = tier.RateMode == ShippingQuantityTierRateMode.FixedPerItem ? "per_item" : "fixed";
                yield return BuildExportRow(
                    opt, warehouseName, storeCurrency, tier.CountryCode, tier.RegionCode, "quantity_tier",
                    FormatExportDecimal(tier.Rate),
                    rateMode: rateMode,
                    minQty: tier.MinQuantity.ToString(CultureInfo.InvariantCulture),
                    maxQty: tier.MaxQuantity?.ToString(CultureInfo.InvariantCulture));
            }

            foreach (var excl in opt.ExcludedRegions)
            {
                emittedAny = true;
                yield return BuildExportRow(opt, warehouseName, storeCurrency, excl.CountryCode, excl.RegionCode, "exclude", string.Empty);
            }

            if (!emittedAny)
            {
                yield return BuildExportRow(
                    opt, warehouseName, storeCurrency, "*", null, "flat",
                    FormatExportDecimal(opt.FixedCost ?? 0m));
            }
        }
    }

    private static string FormatExportDecimal(decimal value) =>
        value.ToString("0.00##", CultureInfo.InvariantCulture);

    private static Dictionary<string, string?> BuildExportRow(
        ShippingOption opt,
        string warehouseName,
        string storeCurrency,
        string countryCode,
        string? regionCode,
        string rateType,
        string rate,
        string rateMode = "fixed",
        string? minOrder = null,
        string? maxOrder = null,
        string? minWeight = null,
        string? maxWeight = null,
        string? minQty = null,
        string? maxQty = null,
        bool? includeTaxInThreshold = null) =>
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["Option Key"] = opt.Id.ToString("D"),
            ["Shipping Option"] = opt.Name,
            ["Warehouse / Location"] = warehouseName,
            ["Profile"] = string.Empty,
            ["Zone"] = countryCode == "*" ? "Rest of World" : countryCode,
            ["Country Code"] = countryCode,
            ["State / Province Code"] = regionCode ?? string.Empty,
            ["Rate Type"] = rateType,
            ["Rate"] = rate,
            ["Fixed Cost"] = opt.FixedCost.HasValue ? FormatExportDecimal(opt.FixedCost.Value) : string.Empty,
            ["Currency"] = storeCurrency,
            ["Rate Mode"] = rateMode,
            ["Min Order Value"] = minOrder ?? string.Empty,
            ["Max Order Value"] = maxOrder ?? string.Empty,
            ["Include Tax In Threshold"] = includeTaxInThreshold.HasValue ? (includeTaxInThreshold.Value ? "true" : "false") : string.Empty,
            ["Min Weight (kg)"] = minWeight ?? string.Empty,
            ["Max Weight (kg)"] = maxWeight ?? string.Empty,
            ["Min Quantity"] = minQty ?? string.Empty,
            ["Max Quantity"] = maxQty ?? string.Empty,
            ["Min Delivery Days"] = opt.DaysFrom.ToString(CultureInfo.InvariantCulture),
            ["Max Delivery Days"] = opt.DaysTo.ToString(CultureInfo.InvariantCulture),
            ["Next Day"] = opt.IsNextDay ? "true" : "false",
            ["Enabled"] = opt.IsEnabled ? "true" : "false",
            ["Provider"] = opt.ProviderKey,
            ["Service Code"] = opt.ServiceType ?? string.Empty,
            ["Description"] = string.Empty
        };

    internal static string NormalizeRateType(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "flat";
        }

        return raw.Trim().ToLowerInvariant().Replace("-", "_", StringComparison.Ordinal).Replace(" ", "_", StringComparison.Ordinal) switch
        {
            "flat" or "flat_rate" or "standard" => "flat",
            "price_tier" or "price" or "order_value" or "subtotal" => "price_tier",
            "weight_tier" or "weight" => "weight_tier",
            "quantity_tier" or "quantity" or "qty" => "quantity_tier",
            "exclude" or "excluded" or "block" => "exclude",
            "carrier_calculated" or "carrier" or "live" or "dynamic" => "carrier_calculated",
            var other => other
        };
    }

    internal static string NormalizeCountry(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var trimmed = raw.Trim().ToUpperInvariant();
        if (trimmed is "*" or "ROW" or "REST OF WORLD" or "ALL" or "WORLDWIDE")
        {
            return "*";
        }

        return trimmed.Length > 10 ? trimmed[..10] : trimmed;
    }

    internal static string? NormalizeRegion(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? null : DataSyncHelpers.Truncate(raw.Trim().ToUpperInvariant(), 20);

    private static Guid ResolveWarehouseId(
        string? locationName,
        DataSyncImportOptionsDto opts,
        Dictionary<string, Guid> warehousesByName,
        HashSet<Guid> allowedWarehouseIds,
        Guid fallbackWarehouseId)
    {
        if (!string.IsNullOrWhiteSpace(locationName))
        {
            if (opts.LocationWarehouseMap.TryGetValue(locationName, out var mappedId) &&
                allowedWarehouseIds.Contains(mappedId))
            {
                return mappedId;
            }

            if (warehousesByName.TryGetValue(locationName, out var exactId))
            {
                return exactId;
            }
        }

        return fallbackWarehouseId;
    }

    private static void TrackWarehouseDestination(
        Dictionary<Guid, HashSet<(string CountryCode, string? RegionCode)>> map,
        Guid warehouseId,
        string countryCode,
        string? regionCode)
    {
        if (!map.TryGetValue(warehouseId, out var set))
        {
            map[warehouseId] = set = [];
        }

        set.Add((countryCode, regionCode));
    }

    internal sealed record ShippingOptionImportGroup(
        Guid WarehouseId,
        string OptionName,
        string? OptionKey,
        List<DataSyncMappedRow> Rows);

    internal static (int DaysFrom, int DaysTo, bool IsNextDay)? ExtractExplicitTransitSignature(DataSyncMappedRow row)
    {
        var isNextDay = row.GetBool("IsNextDay");
        if (isNextDay == true)
        {
            return (1, 1, true);
        }

        var rawFrom = row.GetInt("DaysFrom");
        var rawTo = row.GetInt("DaysTo");
        if (rawFrom is > 0 || rawTo is > 0)
        {
            var daysFrom = rawFrom is > 0 ? rawFrom.Value : rawTo!.Value;
            var daysTo = rawTo is > 0 ? Math.Max(daysFrom, rawTo.Value) : daysFrom;
            return (daysFrom, daysTo, false);
        }

        return null;
    }

    internal static List<ShippingOptionImportGroup> BuildOptionGroups(
        List<(Guid WarehouseId, string OptionName, string? OptionKey, DataSyncMappedRow Row)> resolvedRows)
    {
        var groups = new List<ShippingOptionImportGroup>();

        // 1. Rows with an explicit OptionKey group directly by (WarehouseId, OptionKey)
        var keyedRows = resolvedRows.Where(x => !string.IsNullOrWhiteSpace(x.OptionKey));
        foreach (var g in keyedRows.GroupBy(x => (x.WarehouseId, Key: x.OptionKey!.ToUpperInvariant())))
        {
            var first = g.First();
            groups.Add(new ShippingOptionImportGroup(
                first.WarehouseId,
                first.OptionName,
                first.OptionKey,
                g.Select(x => x.Row).ToList()));
        }

        // 2. Rows without an OptionKey group by (WarehouseId, OptionName), splitting cleanly when
        //    multiple distinct explicit transit windows exist for the same customer-facing name
        //    (e.g. "Standard International" 2-11d for EU vs "Standard International" 3-17d for US/CA/AU).
        var unkeyedRows = resolvedRows.Where(x => string.IsNullOrWhiteSpace(x.OptionKey));
        foreach (var byName in unkeyedRows.GroupBy(x => (x.WarehouseId, NameKey: x.OptionName.ToUpperInvariant())))
        {
            var items = byName.ToList();
            var explicitSignatures = new List<(int DaysFrom, int DaysTo, bool IsNextDay)>();
            var signatureSet = new HashSet<(int DaysFrom, int DaysTo, bool IsNextDay)>();

            foreach (var item in items)
            {
                var rateType = NormalizeRateType(item.Row.Get("RateType"));
                if (rateType is "exclude" or "carrier_calculated")
                {
                    continue;
                }

                var sig = ExtractExplicitTransitSignature(item.Row);
                if (sig.HasValue && signatureSet.Add(sig.Value))
                {
                    explicitSignatures.Add(sig.Value);
                }
            }

            if (explicitSignatures.Count <= 1)
            {
                groups.Add(new ShippingOptionImportGroup(
                    byName.Key.WarehouseId,
                    items[0].OptionName,
                    OptionKey: null,
                    items.Select(x => x.Row).ToList()));
                continue;
            }

            // Multiple distinct transit windows share this name -> create one group per transit window
            var rowsBySig = explicitSignatures.ToDictionary(s => s, _ => new List<DataSyncMappedRow>());
            var countriesBySig = explicitSignatures.ToDictionary(s => s, _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            var unassignedRows = new List<DataSyncMappedRow>();

            foreach (var item in items)
            {
                var sig = ExtractExplicitTransitSignature(item.Row);
                if (sig.HasValue && rowsBySig.TryGetValue(sig.Value, out var bucket))
                {
                    bucket.Add(item.Row);
                    var country = NormalizeCountry(item.Row.Get("CountryCode"));
                    if (!string.IsNullOrEmpty(country))
                    {
                        countriesBySig[sig.Value].Add(country);
                    }
                }
                else
                {
                    unassignedRows.Add(item.Row);
                }
            }

            // Attach unspecified-day rows (e.g. exclusions) to the bucket that serves that country, else the first bucket
            foreach (var row in unassignedRows)
            {
                var country = NormalizeCountry(row.Get("CountryCode"));
                var matchedBucket = explicitSignatures.FirstOrDefault(sig =>
                    !string.IsNullOrEmpty(country) && countriesBySig[sig].Contains(country));
                if (matchedBucket == default && !rowsBySig.ContainsKey(matchedBucket))
                {
                    matchedBucket = explicitSignatures[0];
                }

                rowsBySig[matchedBucket].Add(row);
            }

            foreach (var sig in explicitSignatures)
            {
                if (rowsBySig[sig].Count > 0)
                {
                    groups.Add(new ShippingOptionImportGroup(
                        byName.Key.WarehouseId,
                        items[0].OptionName,
                        OptionKey: null,
                        rowsBySig[sig]));
                }
            }
        }

        return groups;
    }

    private static ShippingOption? ResolveExistingOption(
        Guid warehouseId,
        string optionName,
        string? optionKey,
        int daysFrom,
        int daysTo,
        bool isNextDay,
        int incomingCountForName,
        Dictionary<(Guid WarehouseId, Guid OptionId), ShippingOption> existingById,
        Dictionary<(Guid WarehouseId, string Name), List<ShippingOption>> existingByName,
        HashSet<Guid> matchedOptionIds)
    {
        if (!string.IsNullOrWhiteSpace(optionKey) &&
            Guid.TryParse(optionKey, out var parsedId) &&
            existingById.TryGetValue((warehouseId, parsedId), out var byId) &&
            !matchedOptionIds.Contains(byId.Id))
        {
            return byId;
        }

        if (!existingByName.TryGetValue((warehouseId, optionName.ToUpperInvariant()), out var candidates))
        {
            return null;
        }

        var available = candidates.Where(c => !matchedOptionIds.Contains(c.Id)).ToList();
        if (available.Count == 0)
        {
            return null;
        }

        var exactTransit = available.FirstOrDefault(c =>
            c.IsNextDay == isNextDay &&
            (isNextDay || (c.DaysFrom == daysFrom && c.DaysTo == daysTo)));
        if (exactTransit != null)
        {
            return exactTransit;
        }

        // Only fall back to name-only match when unambiguous (single incoming option and single existing option with this name)
        if (incomingCountForName == 1 && available.Count == 1)
        {
            return available[0];
        }

        return null;
    }
}
