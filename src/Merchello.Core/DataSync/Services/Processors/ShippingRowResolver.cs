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
    private const string NotIdentified = "shipping_option_not_identified";

    private readonly Dictionary<Guid, ShippingOption> _optionsById = options.ToDictionary(o => o.Id);

    private readonly Dictionary<Guid, ShippingOption> _optionsByRateId = MapByRateId(options);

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
        var resolved = rows.Select(r => Resolve(r, claimed)).ToList();

        // A row that was skipped may belong to an option that other rows without a key were matched to. That option would
        // then look as if it had lost a rate.
        var unclearNames = resolved
            .Where(r => r.ProblemCode == NotIdentified && FindByIds(r.Row) == null)
            .Select(r => r.OptionName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return resolved
            .Select(r => r.ProblemCode == null && unclearNames.Contains(r.OptionName) && r.Row.Get("OptionKey") == null && FindByIds(r.Row) == null
                ? CreateNotIdentified(r.Row, r.OptionName, $"another row of shipping option '{r.OptionName}' does not say which option it is about")
                : r)
            .ToList();
    }

    /// <summary>
    /// The locations that can get a new option. A row that belongs to an existing option, or that is an error because it does
    /// not say to which one, does not need its location.
    /// </summary>
    public static IEnumerable<string> FindNeededLocations(IEnumerable<DataSyncMappedRow> rows, IReadOnlyList<ShippingOption> options)
    {
        var ids = options.Select(o => o.Id).ToHashSet();
        var optionsByRateId = MapByRateId(options);
        return rows
            .Where(r => r.Get("OptionKey") is { } key
                ? !Guid.TryParse(key, out var id) || !ids.Contains(id)
                : !IsOwnExport(r) ||
                  (!(ShippingRateMatcher.RateId(r) is { } rateId && optionsByRateId.ContainsKey(rateId)) && !options.Any(o => HasName(o, r))))
            .Select(r => r.Get("Location")?.Trim())
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => l!)
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static Dictionary<Guid, ShippingOption> MapByRateId(IReadOnlyList<ShippingOption> options) => options
        .SelectMany(o => ShippingRateEntry.ReadAll(o).Where(e => e.Id != Guid.Empty).Select(e => (e.Id, Option: o)))
        .GroupBy(e => e.Id)
        .Where(g => g.Count() == 1)
        .ToDictionary(g => g.Key, g => g.Single().Option);

    private ShippingImportRow Resolve(DataSyncMappedRow row, HashSet<Guid> claimed)
    {
        var optionName = DataSyncHelpers.Truncate(row.Get("OptionName")!, 200)!;
        var optionKey = DataSyncHelpers.Truncate(row.Get("OptionKey"), 100);
        if (optionKey == null && IsOwnExport(row))
        {
            var option = FindByIds(row);
            if (option == null)
            {
                var candidates = FindByCells(row, claimed, out var isElsewhere);
                if (isElsewhere)
                {
                    return CreateNotIdentified(row, optionName, $"there is no warehouse named '{row.Get("Location")}', and shipping option '{optionName}' exists in another warehouse");
                }

                if (candidates.Count > 1)
                {
                    return CreateNotIdentified(row, optionName, $"{candidates.Count} shipping options are named '{optionName}'");
                }

                // It may be an edited option or a new one, and only a new name says that it is new
                if (candidates.Count == 0 && options.Any(o => HasName(o, row)))
                {
                    return CreateNotIdentified(row, optionName, $"shipping option '{optionName}' exists with other delivery days or in another warehouse");
                }

                option = candidates.SingleOrDefault();
            }

            optionKey = option?.Id.ToString("D");
        }

        var location = row.Get("Location");
        var found = FindWarehouse(location, optionKey);
        if (Guid.TryParse(optionKey, out var keyId) && _optionsById.TryGetValue(keyId, out var keyed))
        {
            // The key decides. A warehouse can have another name now, but another warehouse is a different answer.
            return found is { } other && other != keyed.WarehouseId
                ? new ShippingImportRow(default, optionName, optionKey, row, "shipping_location_conflict", "Location",
                    $"Row {row.RowNumber}: shipping option '{optionName}' is in warehouse '{keyed.Warehouse?.Name}' and not in '{location}', so the row was skipped. An import does not move options. Fill in the warehouse of the option, or blank the Option Key and give the option another name to add a new one.")
                : new ShippingImportRow(keyed.WarehouseId, optionName, optionKey, row);
        }

        if (found == null && location != null && sharedWarehouseNames.Contains(location))
        {
            return new ShippingImportRow(default, optionName, optionKey, row, "shipping_location_ambiguous", "Location",
                $"Row {row.RowNumber}: several warehouses are named '{location}', so the row was skipped. Match the location to a warehouse in the import options.");
        }

        return (found ?? DefaultWarehouse()) is { } id
            ? new ShippingImportRow(id, optionName, optionKey, row)
            : new ShippingImportRow(default, optionName, optionKey, row, "shipping_warehouse_not_identified", "Location",
                $"Row {row.RowNumber}: " +
                (location == null ? $"shipping option '{optionName}' has no location" : $"there is no warehouse named '{location}'") +
                ", so the row was skipped. Fill in the location, match it to a warehouse, or choose a default warehouse in the import options.");
    }

    private static ShippingImportRow CreateNotIdentified(DataSyncMappedRow row, string optionName, string reason) =>
        new(default, optionName, null, row, NotIdentified, "OptionKey",
            $"Row {row.RowNumber}: {reason}, and the row has no Option Key, so it was skipped. Fill in the key of the option from the export, or give a new option another name.");

    /// <summary>
    /// True for a file that this release or an earlier one exported.
    /// </summary>
    private static bool IsOwnExport(DataSyncMappedRow row) =>
        row.HasRawColumn(ShippingRateMatcher.RateIdHeader) || (row.HasColumn("FixedCost") && row.HasColumn("IncludeTaxInThreshold"));

    private static bool HasName(ShippingOption option, DataSyncMappedRow row) =>
        DataSyncCellComparer.SameText(row.Get("OptionName"), option.Name) ||
        string.Equals(row.Get("OptionName"), option.Name?.Trim(), StringComparison.OrdinalIgnoreCase);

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
    private List<ShippingOption> FindByCells(DataSyncMappedRow row, HashSet<Guid> claimed, out bool isElsewhere)
    {
        var location = row.Get("Location");
        var warehouseId = FindWarehouse(location, null);
        var isNextDay = row.GetBool("IsNextDay");
        var candidates = options
            .Where(o => HasName(o, row))
            .Where(o => (isNextDay ?? o.IsNextDay) == o.IsNextDay &&
                        (row.GetInt("DaysFrom") ?? o.DaysFrom) == o.DaysFrom &&
                        (row.GetInt("DaysTo") ?? o.DaysTo) == o.DaysTo)
            .ToList();
        var here = candidates
            .Where(o => location == null || o.WarehouseId == warehouseId || DataSyncCellComparer.SameText(location, o.Warehouse?.Name))
            .ToList();

        // The warehouse may have another name now. The option is only certain when it is in the warehouse the row goes to
        var isUnknownLocation = location != null && warehouseId == null && here.Count == 0 && !sharedWarehouseNames.Contains(location);
        if (isUnknownLocation && DefaultWarehouse() is { } defaultId)
        {
            here = candidates.Where(o => o.WarehouseId == defaultId).ToList();
        }

        isElsewhere = isUnknownLocation && here.Count == 0 && candidates.Count > 0;

        // The other rows of the file have their keys, so an option without a row is the one that is missing. Costs do not
        // tell options apart, because they may be what was edited.
        return here.Count > 1 && here.Where(o => !claimed.Contains(o.Id)).ToList() is { Count: > 0 } missing ? missing : here;
    }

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

    private Guid? DefaultWarehouse()
    {
        if (importOptions.DefaultWarehouseId is { } chosen && allowedWarehouseIds.Contains(chosen))
        {
            return chosen;
        }

        // With several warehouses, a row without a known location must not go to just any of them
        return allowedWarehouseIds.Count > 1 ? null : firstWarehouseId;
    }
}
