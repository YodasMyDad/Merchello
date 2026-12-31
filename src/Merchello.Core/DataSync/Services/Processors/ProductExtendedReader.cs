using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Merchello.Core.DataSync.Models;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;

namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// Reads the "Merchello:" columns of an extended CSV: the add-on options, the types of the options and the extended data.
/// A file adds to these and changes them. What it leaves out stays, because the columns are JSON and nobody can see in a
/// spreadsheet what is missing.
/// </summary>
internal static class ProductExtendedReader
{
    public const string AddonOptionsHeader = "Merchello:AddonOptionsJson";
    public const string OptionTypeMapHeader = "Merchello:OptionTypeMapJson";
    public const string ExtendedDataHeader = "Merchello:RootExtendedDataJson";

    // Exports write the enum of the input type as a number, and people write its name
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    // These have a column of their own, which is easier to edit and therefore wins
    private static readonly Dictionary<string, string> FieldByExtendedDataKey = new(StringComparer.OrdinalIgnoreCase)
    {
        [ProductExportCells.ShopifyHandleKey] = "Handle",
        [ProductExportCells.ShopifyVendorKey] = "Vendor",
        [ProductExportCells.ShopifyTagsKey] = "Tags",
        [ProductExportCells.ShopifyProductCategoryKey] = "ProductCategory",
        [ProductDataSyncProcessor.ShopifyTypeKey] = "Type",
        [ProductDataSyncProcessor.ShopifyCollectionKey] = "Collection"
    };

    /// <summary>
    /// Changes the add-on options in the list to what the file says, and adds new ones.
    /// </summary>
    /// <returns>True when something in the list is different now.</returns>
    public static bool ApplyAddonOptions(List<SaveProductOptionDto> options, IReadOnlyList<DataSyncMappedRow> rows, List<ProductImportProblem> problems)
    {
        if (FindCell(rows, AddonOptionsHeader) is not var (row, json))
        {
            return false;
        }

        try
        {
            var addons = options.Where(o => !o.IsVariant).ToList();
            List<(SaveProductOptionDto? Existing, SaveProductOptionDto Result)> changes = [];
            foreach (var cell in ParseList(json).Where(o => !IsTrue(o["isVariant"])))
            {
                var existing = Find(cell, addons.Except(changes.Select(c => c.Existing).OfType<SaveProductOptionDto>()), o => (o.Id, o.Name, o.SortOrder));
                var option = Merge(existing ?? new SaveProductOptionDto { SortOrder = options.Count + changes.Count }, cell);
                option.IsVariant = false;
                option.Values = ReadValues(existing, option.Name, cell);
                changes.Add((existing, option));
                if (existing == null && IsDefaultInputType(cell) && ProductExportCells.IsOldProductSyncFile(rows))
                {
                    problems.Add(new ProductImportProblem("product_addon_type_unknown",
                        $"The add-on option '{option.Name}' was made as a list. The file is from an earlier release, which did not write the kind of field and its limits, so check it in the backoffice.",
                        row.RowNumber, AddonOptionsHeader));
                }
            }

            var isChanged = false;
            foreach (var (existing, option) in changes.Where(c => c.Existing == null || !IsSame(c.Existing, c.Result)))
            {
                isChanged = true;
                if (existing == null)
                {
                    options.Add(option);
                }
                else
                {
                    options[options.IndexOf(existing)] = option;
                }
            }

            return isChanged;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or ArgumentException)
        {
            problems.Add(Unreadable(row, AddonOptionsHeader, "add-on options", ex.Message));
            return false;
        }
    }

    /// <summary>
    /// Sets the option types that the file names, such as "colour" for an option that is not called that.
    /// </summary>
    public static bool ApplyOptionTypes(IReadOnlyList<SaveProductOptionDto> options, IReadOnlyList<DataSyncMappedRow> rows, List<ProductImportProblem> problems)
    {
        if (FindCell(rows, OptionTypeMapHeader) is not var (row, json))
        {
            return false;
        }

        try
        {
            var isChanged = false;
            var isOldFile = ProductExportCells.IsOldProductSyncFile(rows);
            foreach (var (name, type) in ParseObject(json))
            {
                var alias = type?.GetValue<string>().Trim();
                var option = options.FirstOrDefault(o => o.IsVariant && string.Equals(o.Name.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase));
                if (option == null || string.IsNullOrEmpty(alias) || alias == option.OptionTypeAlias ||
                    // The older product sync wrote a guess for an option without a type
                    ((isOldFile || (option.Id != null && string.IsNullOrWhiteSpace(option.OptionTypeAlias))) &&
                     (alias == ProductExportCells.GuessedOptionType(option.Name) || alias == ProductDataSyncProcessor.InferOptionTypeAlias(option.Name))))
                {
                    continue;
                }

                option.OptionTypeAlias = alias;
                if (option.Id == null)
                {
                    option.OptionUiAlias = alias == "colour" ? "colour" : "dropdown";
                }

                isChanged = true;
            }

            return isChanged;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            problems.Add(Unreadable(row, OptionTypeMapHeader, "option types", ex.Message));
            return false;
        }
    }

    // Only a digital product has these. They go when a product needs shipping, and must not come back with the next import.
    private static readonly HashSet<string> DigitalKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        Constants.ExtendedDataKeys.DigitalDeliveryMethod,
        Constants.ExtendedDataKeys.DigitalFileIds,
        Constants.ExtendedDataKeys.DownloadLinkExpiryDays,
        Constants.ExtendedDataKeys.MaxDownloadsPerLink
    };

    /// <summary>
    /// The extended data that is new or different in the file.
    /// </summary>
    public static Dictionary<string, object?> ReadExtendedData(
        IReadOnlyDictionary<string, object> current,
        bool isDigital,
        IReadOnlyList<DataSyncMappedRow> rows,
        List<ProductImportProblem> problems)
    {
        Dictionary<string, object?> changes = [];
        if (FindCell(rows, ExtendedDataHeader) is not var (row, json))
        {
            return changes;
        }

        try
        {
            foreach (var (key, value) in ParseObject(json))
            {
                if (!IsBlank(value) &&
                    (isDigital || !DigitalKeys.Contains(key)) &&
                    !(FieldByExtendedDataKey.TryGetValue(key, out var field) && row.HasColumn(field)) &&
                    !(current.TryGetValue(key, out var stored) && JsonNode.DeepEquals(JsonSerializer.SerializeToNode(stored, JsonOptions), value)))
                {
                    changes[key] = value.Deserialize<JsonElement>();
                }
            }

            return changes;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            problems.Add(Unreadable(row, ExtendedDataHeader, "extended data", ex.Message));
            return [];
        }
    }

    private static List<SaveOptionValueDto> ReadValues(SaveProductOptionDto? existingOption, string optionName, JsonObject optionCell)
    {
        var values = existingOption?.Values.ToList() ?? [];
        // Exports of the product list and of the older product sync name the list differently
        if ((optionCell["productOptionValues"] ?? optionCell["values"]) is not JsonArray cells)
        {
            return values;
        }

        HashSet<SaveOptionValueDto> matched = [];
        foreach (var cell in cells.OfType<JsonObject>())
        {
            var existing = Find(cell, existingOption?.Values.Except(matched) ?? [], v => (v.Id, v.Name, v.SortOrder));
            var value = Merge(existing ?? new SaveOptionValueDto { SortOrder = values.Count }, cell);
            if (existing == null)
            {
                value.FullName ??= $"{optionName}: {value.Name}";
                values.Add(value);
                continue;
            }

            matched.Add(existing);
            if (value.FullName == $"{existingOption!.Name}: {existing.Name}")
            {
                value.FullName = $"{optionName}: {value.Name}";
            }

            values[values.IndexOf(existing)] = value;
        }

        return values;
    }

    /// <summary>
    /// Finds what a JSON object describes by its ID and then by its name. The place in the list tells two with the same name apart.
    /// </summary>
    private static T? Find<T>(JsonObject cell, IEnumerable<T> items, Func<T, (Guid? Id, string Name, int SortOrder)> describe) where T : class
    {
        var candidates = items.ToList();
        var id = Guid.TryParse(cell["id"]?.ToString(), out var parsed) ? parsed : (Guid?)null;
        if (id.HasValue && candidates.Find(i => describe(i).Id == id) is { } byId)
        {
            return byId;
        }

        var name = cell["name"]?.ToString().Trim();
        if (string.IsNullOrEmpty(name))
        {
            throw new FormatException("an option or value has no name.");
        }

        var byName = candidates.Where(i => string.Equals(describe(i).Name.Trim(), name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byName.Count > 1)
        {
            byName = byName.Where(i => describe(i).SortOrder.ToString() == cell["sortOrder"]?.ToString()).ToList();
            if (byName.Count != 1)
            {
                throw new FormatException($"several have the name '{name}'. Fill in the ID from the export.");
            }
        }

        return byName.SingleOrDefault();
    }

    /// <summary>
    /// Returns a copy with the filled properties of the file. A property that is missing or empty says nothing, and neither
    /// does the default input type of an export that did not know the type.
    /// </summary>
    private static T Merge<T>(T current, JsonObject cell) where T : class
    {
        var merged = JsonSerializer.SerializeToNode(current, JsonOptions)!.AsObject();
        foreach (var (name, value) in cell)
        {
            if (!IsBlank(value) && merged.ContainsKey(name) && !name.Equals("id", StringComparison.OrdinalIgnoreCase) && !name.Equals("values", StringComparison.OrdinalIgnoreCase) &&
                !(name.Equals("inputType", StringComparison.OrdinalIgnoreCase) && IsDefaultInputType(cell)))
            {
                merged[name] = value!.DeepClone();
            }
        }

        return merged.Deserialize<T>(JsonOptions)!;
    }

    /// <summary>
    /// The older product sync wrote the number 0 for every add-on, whatever its type. It wrote no IDs either, and an export
    /// that knows the type does. People write the name.
    /// </summary>
    private static bool IsDefaultInputType(JsonObject cell) =>
        cell["inputType"] is { } type && type.GetValueKind() == JsonValueKind.Number && type.ToString() == "0" && IsBlank(cell["id"]);

    private static bool IsSame(SaveProductOptionDto left, SaveProductOptionDto right) =>
        JsonNode.DeepEquals(JsonSerializer.SerializeToNode(left, JsonOptions), JsonSerializer.SerializeToNode(right, JsonOptions));

    private static bool IsBlank(JsonNode? value) =>
        value == null || (value.GetValueKind() == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetValue<string>()));

    private static bool IsTrue(JsonNode? value) => value?.GetValueKind() == JsonValueKind.True;

    private static JsonObject ParseObject(string json) =>
        Parse(json) as JsonObject ?? throw new JsonException("it is not a JSON object.");

    private static List<JsonObject> ParseList(string json) =>
        Parse(json) is JsonArray list && list.All(i => i is JsonObject)
            ? list.OfType<JsonObject>().ToList()
            : throw new JsonException("it is not a JSON list of options.");

    private static JsonNode? Parse(string json) => JsonNode.Parse(json, new JsonNodeOptions { PropertyNameCaseInsensitive = true });

    private static (DataSyncMappedRow Row, string Json)? FindCell(IReadOnlyList<DataSyncMappedRow> rows, string header) =>
        rows.Select(r => (Row: r, Json: r.GetFromColumn(header))).FirstOrDefault(c => c.Json != null) is { Json: { } json } cell
            ? (cell.Row, json)
            : null;

    private static ProductImportProblem Unreadable(DataSyncMappedRow row, string header, string what, string reason) =>
        new("product_extended_column_unreadable",
            $"Row {row.RowNumber}: \"{header}\" could not be read, so the {what} were not changed: {reason}",
            row.RowNumber, header, IsError: true);
}
