using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Warehouses.Models;

namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// Finds the warehouse and the shipping option of every row. The preview and the import both use it. A blank key or
/// location never moves a rate to another option or warehouse, and never makes a second option.
/// </summary>
internal sealed class ShippingRowResolver(
    IReadOnlyList<ShippingOption> options,
    DataSyncImportOptionsDto importOptions,
    IReadOnlyDictionary<string, Guid> warehousesByName,
    IReadOnlySet<Guid> allowedWarehouseIds,
    Guid firstWarehouseId,
    IReadOnlySet<string> sharedWarehouseNames)
{
    private const int RateDecimals = 4;

    private readonly Dictionary<Guid, ShippingOption> _optionsById = options.ToDictionary(o => o.Id);

    private readonly Dictionary<Guid, ShippingOption> _optionsByRateId = options
        .SelectMany(o => ShippingRateEntry.ReadAll(o).Where(e => e.Id != Guid.Empty).Select(e => (e.Id, Option: o)))
        .GroupBy(e => e.Id)
        .Where(g => g.Count() == 1)
        .ToDictionary(g => g.Key, g => g.Single().Option);

    /// <summary>
    /// The names that several warehouses have, so that a location with this name does not say which one it is.
    /// </summary>
    public static HashSet<string> FindSharedNames(IEnumerable<Warehouse> warehouses) =>
        warehouses.Where(w => !string.IsNullOrWhiteSpace(w.Name))
            .GroupBy(w => w.Name!.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public List<ShippingImportRow> Resolve(IReadOnlyList<DataSyncMappedRow> rows)
    {
        var claimed = rows.Select(FindByIds).OfType<ShippingOption>().Select(o => o.Id).ToHashSet();
        return rows.Select(r => Resolve(r, claimed)).ToList();
    }

    private ShippingImportRow Resolve(DataSyncMappedRow row, HashSet<Guid> claimed)
    {
        var optionName = DataSyncHelpers.Truncate(row.Get("OptionName")!, 200)!;
        var optionKey = DataSyncHelpers.Truncate(row.Get("OptionKey"), 100);
        if (optionKey == null && IsOwnExport(row))
        {
            var option = FindByIds(row);
            if (option == null)
            {
                var candidates = FindByCells(row, claimed);
                if (candidates.Count > 1)
                {
                    return new ShippingImportRow(default, optionName, null, row, "shipping_option_not_identified", "OptionKey",
                        $"Row {row.RowNumber}: {candidates.Count} shipping options are named '{optionName}' and the row has no Option Key, so it was skipped. Fill in the key of the option from the export.");
                }

                option = candidates.SingleOrDefault();
            }

            optionKey = option?.Id.ToString("D");
        }

        var location = row.Get("Location");
        var found = FindWarehouse(location, optionKey);
        if (found == null && location != null && sharedWarehouseNames.Contains(location))
        {
            return new ShippingImportRow(default, optionName, optionKey, row, "shipping_location_ambiguous", "Location",
                $"Row {row.RowNumber}: several warehouses are named '{location}', so the row was skipped. Match the location to a warehouse in the import options.");
        }

        var warehouseId = found ?? DefaultWarehouse(row);
        return warehouseId is { } id
            ? new ShippingImportRow(id, optionName, optionKey, row)
            : new ShippingImportRow(default, optionName, optionKey, row, "shipping_warehouse_not_identified", "Location",
                $"Row {row.RowNumber}: " +
                (location == null ? $"shipping option '{optionName}' has no location" : $"there is no warehouse named '{location}'") +
                ", so the row was skipped. Fill in the location, match it to a warehouse, or choose a default warehouse in the import options.");
    }

    /// <summary>
    /// True for a file that this release or an earlier one exported.
    /// </summary>
    private static bool IsOwnExport(DataSyncMappedRow row) =>
        row.HasRawColumn(ShippingRateMatcher.RateIdHeader) ||
        (row.HasColumn("OptionKey") && row.HasColumn("FixedCost") && row.HasColumn("IncludeTaxInThreshold"));

    private ShippingOption? FindByIds(DataSyncMappedRow row)
    {
        if (row.Get("OptionKey") is { } key)
        {
            return Guid.TryParse(key, out var optionId) ? _optionsById.GetValueOrDefault(optionId) : null;
        }

        return ShippingRateMatcher.RateId(row) is { } rateId ? _optionsByRateId.GetValueOrDefault(rateId) : null;
    }

    /// <summary>
    /// Finds the options that a row without a key can belong to. More than one means that nothing tells which.
    /// </summary>
    private List<ShippingOption> FindByCells(DataSyncMappedRow row, HashSet<Guid> claimed)
    {
        var location = row.Get("Location");
        var warehouseId = FindWarehouse(location, null);
        var isNextDay = row.GetBool("IsNextDay");
        var candidates = options
            .Where(o => DataSyncCellComparer.SameText(row.Get("OptionName"), o.Name) || string.Equals(row.Get("OptionName"), o.Name?.Trim(), StringComparison.OrdinalIgnoreCase))
            .Where(o => location == null || o.WarehouseId == warehouseId || DataSyncCellComparer.SameText(location, o.Warehouse?.Name))
            .Where(o => (isNextDay ?? o.IsNextDay) == o.IsNextDay &&
                        (row.GetInt("DaysFrom") ?? o.DaysFrom) == o.DaysFrom &&
                        (row.GetInt("DaysTo") ?? o.DaysTo) == o.DaysTo)
            .ToList();
        if (candidates.Count > 1)
        {
            candidates = Narrow(candidates, o =>
                (row.GetBool("IsEnabled") ?? o.IsEnabled) == o.IsEnabled &&
                (row.Get("ProviderKey") == null || DataSyncCellComparer.SameText(row.Get("ProviderKey"), o.ProviderKey)) &&
                DataSyncCellComparer.SameText(row.Get("ServiceType"), o.ServiceType) &&
                DataSyncCellComparer.SameNumber(row.GetDecimal("FixedCost"), o.FixedCost, RateDecimals));
            // The other rows of the file have their keys, so an option without a row is the one that is missing
            candidates = Narrow(candidates, o => !claimed.Contains(o.Id));
        }

        return candidates;
    }

    private static List<ShippingOption> Narrow(List<ShippingOption> candidates, Func<ShippingOption, bool> isMatch) =>
        candidates.Where(isMatch).ToList() is { Count: > 0 } matches ? matches : candidates;

    private Guid? FindWarehouse(string? location, string? optionKey)
    {
        if (location != null && importOptions.LocationWarehouseMap.TryGetValue(location, out var mappedId) && allowedWarehouseIds.Contains(mappedId))
        {
            return mappedId;
        }

        // Two warehouses may share a name, so an option of our own export stays in the warehouse it is in
        if (Guid.TryParse(optionKey, out var optionId) &&
            _optionsById.TryGetValue(optionId, out var current) &&
            (location == null || DataSyncCellComparer.SameText(location, current.Warehouse?.Name)))
        {
            return current.WarehouseId;
        }

        return location != null && !sharedWarehouseNames.Contains(location) && warehousesByName.TryGetValue(location, out var namedId) ? namedId : null;
    }

    private Guid? DefaultWarehouse(DataSyncMappedRow row)
    {
        if (importOptions.DefaultWarehouseId is { } chosen && allowedWarehouseIds.Contains(chosen))
        {
            return chosen;
        }

        // With several warehouses, a row that has a location column but no known location must not go to just any of them
        return allowedWarehouseIds.Count > 1 && row.HasColumn("Location") ? null : firstWarehouseId;
    }
}
