using System.Globalization;
using System.Runtime.CompilerServices;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Factories;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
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
    IMerchelloMultiStoreService? multiStoreService = null) : IDataSyncEntityProcessor, IDataSyncImportPlanner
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

        var options = await LoadOptionsAsync(allowedWarehouseIdSet, ct);
        if (opts.CreateMissingWarehouses)
        {
            var missingLocationNames = ShippingRowResolver.FindNeededLocations(mappedRows, options)
                .Where(loc =>
                    !(opts.LocationWarehouseMap.TryGetValue(loc, out var mappedId) && allowedWarehouseIdSet.Contains(mappedId)) &&
                    !warehousesByName.ContainsKey(loc))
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
                            var safeName = DataSyncHelpers.Truncate(locName, 200)!;
                            var wh = warehouseFactory.Create(safeName);
                            db.Warehouses.Add(wh);

                            warehousesByName[locName] = wh.Id;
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

        // Resolve the warehouse and the option of each row, then group cleanly (respecting OptionKey and distinct transit windows)
        var importRows = new ShippingRowResolver(
            options, opts, warehousesByName, allowedWarehouseIdSet, defaultWarehouseId,
            ShippingRowResolver.FindSharedNames(warehouses)).Resolve(mappedRows);
        var resolvedRows = importRows
            .Where(r => r.WarehouseId != Guid.Empty)
            .Select(r => (r.WarehouseId, r.OptionName, r.OptionKey, r.Row))
            .ToList();
        var skippedRows = importRows.Where(r => r.WarehouseId == Guid.Empty).ToList();
        foreach (var skipped in skippedRows)
        {
            result.Issues.Add(issueFactory.Create(
                context.Run.Id,
                DataSyncIssueSeverity.Error,
                DataSyncStage.Import,
                skipped.ProblemCode ?? "missing_warehouse",
                skipped.Problem ?? $"Shipping option '{skipped.OptionName}' skipped: no warehouse is configured in this store. Create a warehouse first or enable 'Auto-create missing warehouses'.",
                skipped.Row.RowNumber,
                skipped.OptionName,
                field: skipped.ProblemField ?? "Location",
                rawValue: skipped.Row.Get("Location")));
        }

        var optionGroups = BuildOptionGroups(resolvedRows);

        result.ItemsSkipped += skippedRows.Count;

        var carrierSkippedTotal = 0;
        var regionsSyncedTotal = 0;
        var anyPersistedChanges = newlyCreatedWarehouseIds.Count > 0;
        var reader = new ShippingOptionImportReader(currencyService, storeCurrency, context.Plan);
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

                    var existingLookup = new ShippingOptionLookup(existingOptions, optionGroups, incomingCountByWarehouseAndName);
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

                            // Resolve existing option: OptionKey GUID -> exact (Name, DaysFrom, DaysTo, IsNextDay) -> sole same-named option
                            var existingOption = existingLookup.Take(group, actionableRows, out var isAmbiguous);
                            if (isAmbiguous)
                            {
                                result.Issues.Add(issueFactory.Create(context.Run.Id, DataSyncIssueSeverity.Error, DataSyncStage.Import,
                                    "shipping_option_not_identified", DescribeAmbiguousOption(optionName), actionableRows[0].RowNumber, optionName, field: "OptionName"));
                                result.ItemsSkipped++;
                                continue;
                            }

                            if (existingOption != null && opts.UpdateMode == DataSyncUpdateMode.CreateOnly)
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

                            var update = reader.Read(optionName, actionableRows, existingOption);
                            foreach (var rowNumber in update.RowsWithoutRate)
                            {
                                result.Issues.Add(issueFactory.Create(
                                    context.Run.Id,
                                    DataSyncIssueSeverity.Warning,
                                    DataSyncStage.Import,
                                    "shipping_rate_missing",
                                    $"Row {rowNumber}: '{optionName}' has no rate for this destination, so the row was left out. Enter 0 for free shipping.",
                                    rowNumber,
                                    optionName,
                                    field: "Cost"));
                            }

                            foreach (var problem in update.RowProblems)
                            {
                                result.Issues.Add(issueFactory.Create(
                                    context.Run.Id,
                                    DataSyncIssueSeverity.Error,
                                    DataSyncStage.Import,
                                    problem.Code,
                                    problem.Message,
                                    problem.RowNumber,
                                    optionName,
                                    field: problem.Field));
                            }

                            if (existingOption == null && update.RowsWithoutRate.Count > 0 && !update.HasPrice)
                            {
                                result.ItemsSkipped++;
                                continue;
                            }

                            foreach (var (countryCode, regionCode) in update.Destinations)
                            {
                                TrackWarehouseDestination(destinationsByWarehouse, warehouseId, countryCode, regionCode);
                            }

                            var option = existingOption;
                            if (option == null)
                            {
                                option = shippingOptionFactory.Create(
                                    name: optionName,
                                    warehouseId: warehouseId,
                                    providerKey: update.ProviderKey,
                                    serviceType: update.ServiceType,
                                    isEnabled: update.IsEnabled,
                                    fixedCost: update.FixedCost,
                                    daysFrom: update.DaysFrom,
                                    daysTo: update.DaysTo,
                                    isNextDay: update.IsNextDay);
                                update.ApplyTo(option);
                                db.ShippingOptions.Add(option);
                                existingLookup.AddTaken(option);
                                result.ItemsCreated++;
                            }
                            else
                            {
                                result.ItemsUpdated++;
                                if (!update.HasChanges(option))
                                {
                                    continue;
                                }

                                update.ApplyTo(option);
                            }

                            var rec = recordFactory.Create(context.Run.Id, "ShippingOption", option.Id,
                                existingOption == null ? DataSyncRecordAction.Created : DataSyncRecordAction.Updated, $"{warehouseName}:{optionName}");
                            runRecords.Add(rec);
                            result.Records.Add(rec);
                            context.SharedRecords.Add(rec);
                            anyPersistedChanges = true;
                        }
                        catch (Exception ex) when (!DatabaseCancellation.IsCausedBy(ex, ct))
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

                    foreach (var (whId, importedDestinations) in destinationsByWarehouse)
                    {
                        if (!trackedWarehouses.TryGetValue(whId, out var wh))
                        {
                            continue;
                        }

                        if (opts.SyncWarehouseServiceRegions)
                        {
                            var added = AddServiceRegions(wh, importedDestinations, newlyCreatedWarehouseIds.Contains(whId));
                            if (added > 0)
                            {
                                regionsSyncedTotal += added;
                                wh.DateUpdated = DateTime.UtcNow;
                                anyPersistedChanges = true;
                            }
                        }

                        if (DescribeUnservedDestinations(wh, importedDestinations) is { } unserved)
                        {
                            result.Issues.Add(issueFactory.Create(
                                context.Run.Id,
                                DataSyncIssueSeverity.Warning,
                                DataSyncStage.Import,
                                "shipping_destination_not_served",
                                unserved,
                                null,
                                wh.Name));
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

        result.ItemsProcessed = optionGroups.Count + skippedRows.Count;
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
        "Next Day", "Enabled", "Provider", "Service Code", "Description", ShippingRateMatcher.RateIdHeader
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
                yield return BuildExportRow(opt, warehouseName, storeCurrency, cost.CountryCode, cost.RegionCode, "flat", FormatExportDecimal(cost.Cost), rateId: cost.Id);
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
                    includeTaxInThreshold: tier.IncludeTaxInThreshold,
                    rateId: tier.Id);
            }

            foreach (var tier in opt.WeightTiers)
            {
                emittedAny = true;
                yield return BuildExportRow(
                    opt, warehouseName, storeCurrency, tier.CountryCode, tier.RegionCode, "weight_tier",
                    FormatExportDecimal(tier.Surcharge),
                    minWeight: tier.MinWeightKg.ToString("0.##########", CultureInfo.InvariantCulture),
                    maxWeight: tier.MaxWeightKg?.ToString("0.##########", CultureInfo.InvariantCulture),
                    rateId: tier.Id);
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
                    maxQty: tier.MaxQuantity?.ToString(CultureInfo.InvariantCulture),
                    rateId: tier.Id);
            }

            foreach (var excl in opt.ExcludedRegions)
            {
                emittedAny = true;
                yield return BuildExportRow(opt, warehouseName, storeCurrency, excl.CountryCode, excl.RegionCode, "exclude", string.Empty, rateId: excl.Id);
            }

            if (!emittedAny)
            {
                // The option has no rate for any destination. "*" would say that it has one for the whole world.
                yield return BuildExportRow(opt, warehouseName, storeCurrency, string.Empty, null, "flat", string.Empty);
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
        bool? includeTaxInThreshold = null,
        Guid? rateId = null) =>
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
            ["Description"] = string.Empty,
            [ShippingRateMatcher.RateIdHeader] = rateId is { } id && id != Guid.Empty ? id.ToString("D") : string.Empty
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

    private async Task<List<ShippingOption>> LoadOptionsAsync(HashSet<Guid> allowedWarehouseIds, CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var options = await scope.ExecuteWithContextAsync(async db =>
            await db.ShippingOptions.AsNoTracking()
                .Include(o => o.Warehouse)
                .OrderBy(o => o.CreateDate)
                .ThenBy(o => o.Id)
                .ToListAsync(ct));
        scope.Complete();
        return options.Where(o => allowedWarehouseIds.Contains(o.WarehouseId)).ToList();
    }

    /// <summary>
    /// Adds the imported destinations to a warehouse that only ships to a list of places. A warehouse without a list ships
    /// everywhere, so a list would stop it from shipping elsewhere. The exception is a warehouse this import created.
    /// "*" is never added: a rate for the rest of the world does not say that the warehouse ships there.
    /// </summary>
    private static int AddServiceRegions(
        Warehouse warehouse,
        HashSet<(string CountryCode, string? RegionCode)> destinations,
        bool isCreatedByThisImport)
    {
        var regions = warehouse.ServiceRegions;
        var shipsEverywhere = regions.Count == 0
            ? !isCreatedByThisImport || destinations.Any(d => d.CountryCode == "*")
            : regions.Any(r => !r.IsExcluded && NormalizeCountry(r.CountryCode) == "*");
        if (shipsEverywhere)
        {
            return 0;
        }

        // Excluded places count as listed: the merchant chose not to ship there
        var listed = regions.Select(r => (NormalizeCountry(r.CountryCode), NormalizeRegion(r.RegionCode))).ToHashSet();
        var added = destinations
            .Where(d => d.CountryCode != "*" && listed.Add((d.CountryCode, d.RegionCode)))
            .OrderBy(d => d.CountryCode, StringComparer.Ordinal)
            .ThenBy(d => d.RegionCode, StringComparer.Ordinal)
            .Select(d => new WarehouseServiceRegion { CountryCode = d.CountryCode, RegionCode = d.RegionCode })
            .ToList();
        if (added.Count > 0)
        {
            warehouse.SetServiceRegions([.. regions, .. added]);
        }

        return added.Count;
    }

    private static string? DescribeUnservedDestinations(Warehouse warehouse, HashSet<(string CountryCode, string? RegionCode)> destinations)
    {
        const int maxListed = 10;
        var unserved = destinations
            .Where(d => d.CountryCode != "*" &&
                        !(d.RegionCode == null ? warehouse.CanServeCountry(d.CountryCode) : warehouse.CanServeRegion(d.CountryCode, d.RegionCode)))
            .Select(d => d.RegionCode == null ? d.CountryCode : $"{d.CountryCode}-{d.RegionCode}")
            .Order(StringComparer.Ordinal)
            .ToList();
        if (unserved.Count == 0)
        {
            return null;
        }

        var names = string.Join(", ", unserved.Take(maxListed)) + (unserved.Count > maxListed ? $" and {unserved.Count - maxListed} more" : string.Empty);
        return $"Warehouse '{warehouse.Name}' does not ship to {names}, so the rates for these destinations will not be used. " +
               "Add the destinations to the service regions of the warehouse to use them.";
    }

    public async Task<DataSyncImportPlan> PlanImportAsync(
        PlanDataSyncImportParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var plan = new DataSyncImportPlan { UpdateMode = parameters.Options.UpdateMode, WillCreateCount = 0, WillUpdateCount = 0, WillSkipCount = 0 };
        var opts = parameters.Options;
        var rows = parameters.Document.Rows
            .Select(r => new DataSyncMappedRow(r, parameters.TargetToSourceMap))
            .Where(r => r.Get("OptionName") != null)
            .ToList();
        var storeCurrency = (await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)).Merchello.StoreCurrencyCode;
        var allowedIds = await storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, cancellationToken);
        var warehouses = (await warehouseService.GetWarehouses(cancellationToken))
            .Where(w => allowedIds == null || allowedIds.Contains(w.Id))
            .ToDictionary(w => w.Id);
        var warehousesByName = warehouses.Values
            .Where(w => !string.IsNullOrWhiteSpace(w.Name))
            .GroupBy(w => w.Name!.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);
        var defaultWarehouseId = opts.DefaultWarehouseId is { } chosen && warehouses.ContainsKey(chosen)
            ? chosen
            : warehouses.Keys.FirstOrDefault();
        var allowedIdSet = warehouses.Keys.ToHashSet();

        var createdIds = new HashSet<Guid>();
        var options = await LoadOptionsAsync(allowedIdSet, cancellationToken);
        if (opts.CreateMissingWarehouses)
        {
            foreach (var name in ShippingRowResolver.FindNeededLocations(rows, options))
            {
                if (warehousesByName.ContainsKey(name) || (opts.LocationWarehouseMap.TryGetValue(name, out var mapped) && allowedIdSet.Contains(mapped)))
                {
                    continue;
                }

                var warehouse = warehouseFactory.Create(DataSyncHelpers.Truncate(name, 200)!);
                warehouses[warehouse.Id] = warehouse;
                warehousesByName[name] = warehouse.Id;
                allowedIdSet.Add(warehouse.Id);
                createdIds.Add(warehouse.Id);
                defaultWarehouseId = defaultWarehouseId == Guid.Empty ? warehouse.Id : defaultWarehouseId;
            }
        }

        var importRows = new ShippingRowResolver(
            options, opts, warehousesByName, allowedIdSet, defaultWarehouseId,
            ShippingRowResolver.FindSharedNames(warehouses.Values)).Resolve(rows);
        plan.WillSkipCount += importRows.Count(r => r.WarehouseId == Guid.Empty);
        AddProblemWarnings(importRows.Select(r => r.Problem));
        var groups = BuildOptionGroups(importRows
            .Where(r => r.WarehouseId != Guid.Empty)
            .Select(r => (r.WarehouseId, r.OptionName, r.OptionKey, r.Row))
            .ToList());
        var warehouseIds = groups.Select(g => g.WarehouseId).Distinct().ToList();
        List<ShippingOption> existingOptions;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            existingOptions = await scope.ExecuteWithContextAsync(async db =>
                await db.ShippingOptions.AsNoTracking()
                    .Where(o => warehouseIds.Contains(o.WarehouseId))
                    .OrderBy(o => o.CreateDate)
                    .ThenBy(o => o.Id)
                    .ToListAsync(cancellationToken));
            scope.Complete();
        }

        var lookup = new ShippingOptionLookup(existingOptions, groups, groups
            .GroupBy(g => (g.WarehouseId, g.OptionName.ToUpperInvariant()))
            .ToDictionary(g => g.Key, g => g.Count()));
        var reader = new ShippingOptionImportReader(currencyService, storeCurrency, plan);
        var destinations = new Dictionary<Guid, HashSet<(string CountryCode, string? RegionCode)>>();
        var rowsWithoutRate = new List<int>();
        var rowProblems = new List<string>();

        foreach (var group in groups)
        {
            var actionableRows = group.Rows.Where(r => NormalizeRateType(r.Get("RateType")) != "carrier_calculated").ToList();
            var isAmbiguous = false;
            var existing = actionableRows.Count == 0 ? null : lookup.Take(group, actionableRows, out isAmbiguous);
            if (isAmbiguous)
            {
                rowProblems.Add(DescribeAmbiguousOption(group.OptionName));
            }

            if (actionableRows.Count == 0 || isAmbiguous || (existing != null && opts.UpdateMode == DataSyncUpdateMode.CreateOnly))
            {
                plan.WillSkipCount++;
                continue;
            }

            var update = reader.Read(group.OptionName, actionableRows, existing);
            rowsWithoutRate.AddRange(update.RowsWithoutRate);
            rowProblems.AddRange(update.RowProblems.Select(p => p.Message));
            foreach (var (countryCode, regionCode) in update.Destinations)
            {
                TrackWarehouseDestination(destinations, group.WarehouseId, countryCode, regionCode);
            }

            if (existing != null)
            {
                plan.WillUpdateCount++;
            }
            else if (update.RowsWithoutRate.Count > 0 && !update.HasPrice)
            {
                plan.WillSkipCount++;
            }
            else
            {
                plan.WillCreateCount++;
            }
        }

        AddProblemWarnings(rowProblems);
        if (rowsWithoutRate.Count > 0)
        {
            plan.AddWarning($"{rowsWithoutRate.Count} row(s) have no rate and will be left out (row {string.Join(", ", rowsWithoutRate.Take(10))}). Enter 0 for free shipping.");
        }

        foreach (var (warehouseId, places) in destinations)
        {
            var warehouse = warehouses[warehouseId];
            if (opts.SyncWarehouseServiceRegions)
            {
                AddServiceRegions(warehouse, places, createdIds.Contains(warehouseId));
            }

            if (DescribeUnservedDestinations(warehouse, places) is { } unserved)
            {
                plan.AddWarning(unserved);
            }
        }

        return plan;

        void AddProblemWarnings(IEnumerable<string?> problems)
        {
            const int maxListed = 10;
            var messages = problems.OfType<string>().ToList();
            foreach (var message in messages.Take(maxListed))
            {
                plan.AddWarning(message);
            }

            if (messages.Count > maxListed)
            {
                plan.AddWarning($"{messages.Count - maxListed} more row(s) have a problem of the same kind.");
            }
        }
    }

    private static string DescribeAmbiguousOption(string optionName) =>
        $"Several shipping options of the warehouse are named '{optionName}' and have the same delivery time, so its rows were skipped. " +
        "Export the shipping options and keep the Option Key column.";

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

    /// <summary>
    /// Finds the existing option a group of rows belongs to. Every option is taken once.
    /// </summary>
    private sealed class ShippingOptionLookup
    {
        private readonly Dictionary<(Guid WarehouseId, Guid OptionId), ShippingOption> _byId;
        private readonly ILookup<(Guid WarehouseId, string Name), ShippingOption> _byName;
        private readonly Dictionary<(Guid WarehouseId, string Name), int> _incomingCounts;
        private readonly HashSet<Guid> _taken = [];

        // A row with an unknown key must not take the option that another row names
        private readonly HashSet<Guid> _named;

        public ShippingOptionLookup(
            List<ShippingOption> options,
            List<ShippingOptionImportGroup> groups,
            Dictionary<(Guid WarehouseId, string Name), int> incomingCounts)
        {
            _named = groups.Select(g => Guid.TryParse(g.OptionKey, out var id) ? id : (Guid?)null).OfType<Guid>().ToHashSet();
            _byId = options.ToDictionary(o => (o.WarehouseId, o.Id));
            _byName = options
                .Where(o => !string.IsNullOrWhiteSpace(o.Name))
                .ToLookup(o => (o.WarehouseId, o.Name!.Trim().ToUpperInvariant()));
            _incomingCounts = incomingCounts;
        }

        public void AddTaken(ShippingOption option) => _taken.Add(option.Id);

        /// <param name="isAmbiguous">True when several options fit equally well, so that none of them may be changed.</param>
        public ShippingOption? Take(ShippingOptionImportGroup group, List<DataSyncMappedRow> rows, out bool isAmbiguous)
        {
            var option = Find(group, rows, out isAmbiguous);
            if (option != null)
            {
                _taken.Add(option.Id);
            }

            return option;
        }

        private ShippingOption? Find(ShippingOptionImportGroup group, List<DataSyncMappedRow> rows, out bool isAmbiguous)
        {
            isAmbiguous = false;
            if (Guid.TryParse(group.OptionKey, out var optionId) &&
                _byId.TryGetValue((group.WarehouseId, optionId), out var byId) &&
                !_taken.Contains(byId.Id))
            {
                return byId;
            }

            var nameKey = (group.WarehouseId, group.OptionName.Trim().ToUpperInvariant());
            var available = _byName[nameKey].Where(c => !_taken.Contains(c.Id) && !_named.Contains(c.Id)).ToList();
            if (available.Count == 0)
            {
                return null;
            }

            // Leading exclude rows of other systems have no delivery times
            var row = rows.FirstOrDefault(r => NormalizeRateType(r.Get("RateType")) != "exclude") ?? rows[0];
            var isNextDay = row.GetBool("IsNextDay") ?? false;
            var daysFrom = row.GetInt("DaysFrom") is { } from and > 0 ? from : 3;
            var daysTo = Math.Max(daysFrom, row.GetInt("DaysTo") is { } to and > 0 ? to : 5);
            var exactTransit = available
                .Where(c => c.IsNextDay == isNextDay && (isNextDay || (c.DaysFrom == daysFrom && c.DaysTo == daysTo)))
                .ToList();
            if (exactTransit.Count > 1)
            {
                isAmbiguous = true;
                return null;
            }

            // Only fall back to a name-only match when unambiguous (single incoming option and single existing option with this name)
            return exactTransit.SingleOrDefault() ?? (_incomingCounts.GetValueOrDefault((group.WarehouseId, group.OptionName.ToUpperInvariant()), 1) == 1 && available.Count == 1
                ? available[0]
                : null);
        }
    }
}
