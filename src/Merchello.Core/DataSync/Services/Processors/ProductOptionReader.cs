using Merchello.Core.DataSync.Models;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Parameters;

namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// Matches the variant rows of a file with the variants of an existing product, and finds out which option values are
/// new or renamed. Options and values the file does not mention are never removed.
/// </summary>
internal sealed class ProductOptionReader
{
    private readonly ProductRoot _root;
    private readonly Func<string, string>? _normalizeValue;
    private readonly List<ProductOption> _rootOptions;
    private readonly List<FileOption> _fileOptions = [];
    private readonly Dictionary<Guid, string> _renamedValues = [];
    private readonly Dictionary<Guid, string> _renamedOptions = [];
    private readonly Dictionary<DataSyncMappedRow, Product> _matches = [];
    private readonly HashSet<Guid> _matchedIds = [];

    public ProductOptionReader(ProductRoot root, IReadOnlyList<DataSyncMappedRow> rows, IReadOnlyList<DataSyncMappedRow> variantRows, Func<string, string>? normalizeValue)
    {
        _root = root;
        _normalizeValue = normalizeValue;
        _rootOptions = root.ProductOptions.Where(o => o.IsVariant).OrderBy(o => o.SortOrder).ToList();
        ReadFileOptions(rows);
        ReadRenamedValues(variantRows);
        MatchRows(variantRows);
    }

    public IReadOnlyDictionary<DataSyncMappedRow, Product> Matches => _matches;

    /// <summary>
    /// True when the file has option columns, so that it can describe the complete set of variants.
    /// </summary>
    public bool HasOptions => _fileOptions.Count > 0;

    public IReadOnlyList<string> NewOptionNames => _fileOptions.Where(o => o.Existing == null).Select(o => o.Name).ToList();

    public bool HasChanges(IReadOnlyList<DataSyncMappedRow> newRows) =>
        newRows.Count > 0 || _renamedOptions.Count > 0 || _renamedValues.Count > 0;

    /// <summary>
    /// True when the row describes a combination that needs an option value the product does not have yet.
    /// </summary>
    public bool IsNewVariant(DataSyncMappedRow row) =>
        !_matches.ContainsKey(row) &&
        _rootOptions.Count > 0 &&
        _rootOptions.All(o => _fileOptions.Any(f => f.Existing == o && Value(row, f) != null)) &&
        _fileOptions.Any(f => f.Existing != null && Value(row, f) is { } value && FindValue(f.Existing, value) == null);

    /// <summary>
    /// Every option of the product, with the changes of the file.
    /// </summary>
    public List<SaveProductOptionDto> BuildOptions(IReadOnlyList<DataSyncMappedRow> newRows, bool addsOptions)
    {
        var options = _root.ProductOptions.OrderBy(o => o.SortOrder).Select(ToDto).ToList();
        foreach (var file in _fileOptions.Where(f => f.Existing != null || addsOptions))
        {
            var option = file.Existing == null ? null : options.Single(o => o.Id == file.Existing.Id);
            if (option == null)
            {
                option = CreateOption(file.Name, options.Where(o => o.IsVariant).Select(o => o.SortOrder + 1).DefaultIfEmpty(0).Max());
                options.Add(option);
            }

            foreach (var value in newRows.Select(r => Value(r, file)).OfType<string>())
            {
                if ((file.Existing == null || FindValue(file.Existing, value) == null) &&
                    !option.Values.Any(v => IsSame(v.Name, value)))
                {
                    option.Values.Add(new SaveOptionValueDto
                    {
                        Name = value,
                        FullName = $"{option.Name}: {value}",
                        SortOrder = option.Values.Select(v => v.SortOrder + 1).DefaultIfEmpty(0).Max()
                    });
                }
            }
        }

        return options;
    }

    /// <summary>
    /// For a file that adds an option: the SKU of a row decides which combination an existing variant goes on as. Next
    /// comes its variant ID, and then the first row without a SKU that fits. Every other row is a new variant.
    /// </summary>
    public ProductOptionPlacement PlaceRows(IReadOnlyList<DataSyncMappedRow> variantRows)
    {
        var options = BuildOptions(variantRows, addsOptions: true);
        var newOptions = new Queue<FileOption>(_fileOptions.Where(f => f.Existing == null));
        var columns = options.Where(o => o.IsVariant)
            .Select(o => (Option: o, File: o.Id == null ? newOptions.Dequeue() : _fileOptions.FirstOrDefault(f => f.Existing?.Id == o.Id)))
            .ToList();

        Dictionary<DataSyncMappedRow, ProductVariantAssignment> placed = [];
        HashSet<Guid> placedIds = [];
        HashSet<string> combinations = new(StringComparer.OrdinalIgnoreCase);
        PlaceEach(row => FindBySku(row, _root.Products));
        PlaceEach(row => ProductExportCells.VariantId(row) is { } id && FindBySku(row, _root.Products) == null ? Unplaced().FirstOrDefault(p => p.Id == id) : null);
        PlaceEach(row => row.Get("VariantSku") == null ? Unplaced().FirstOrDefault(p => Agrees(row, p)) : null);
        foreach (var row in variantRows.Where(r => !placed.ContainsKey(r)))
        {
            Place(row, null);
        }

        return new ProductOptionPlacement(options, placed, FindRemoved());

        IEnumerable<Product> Unplaced() => _root.Products.Where(p => !placedIds.Contains(p.Id));

        void PlaceEach(Func<DataSyncMappedRow, Product?> find)
        {
            foreach (var row in variantRows.Where(r => !placed.ContainsKey(r)).ToList())
            {
                if (find(row) is { } variant && !placedIds.Contains(variant.Id))
                {
                    Place(row, variant);
                }
            }
        }

        void Place(DataSyncMappedRow row, Product? variant)
        {
            var names = columns.Select(c => ValueName(row, c.Option, c.File, variant)).OfType<string>().ToList();
            if (names.Count == columns.Count && combinations.Add(string.Join('\n', names)))
            {
                placed[row] = new ProductVariantAssignment { ValueNames = names, VariantId = variant?.Id };
                if (variant != null)
                {
                    placedIds.Add(variant.Id);
                }
            }
        }

        // The same order as in VariantCombinationPlanner, so that the variant that it lets go on is not listed
        List<Product> FindRemoved()
        {
            List<Product> removed = [];
            foreach (var equal in Unplaced()
                .OrderByDescending(p => p.Default)
                .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => p.Id)
                .GroupBy(p => string.Join('\n', columns.Select(c => OwnValueName(c.Option, p)))))
            {
                var own = columns.Select(c => OwnValueName(c.Option, equal.First())).ToList();
                var free = columns.Where((_, i) => own[i] == null).Aggregate(1L, (count, c) => count * c.Option.Values.Count) -
                           placed.Values.Count(a => own.Zip(a.ValueNames).All(n => n.First == null || n.First == n.Second));
                removed.AddRange(equal.Skip(free > 0 ? 1 : 0));
            }

            return removed;
        }
    }

    private string? ValueName(DataSyncMappedRow row, SaveProductOptionDto option, FileOption? file, Product? variant)
    {
        if (file == null || Value(row, file) is not { } value)
        {
            return variant == null ? null : OwnValueName(option, variant);
        }

        var known = file.Existing == null ? null : FindValue(file.Existing, value);
        return option.Values.FirstOrDefault(v => known == null ? IsSame(v.Name, value) : v.Id == known.Id)?.Name;
    }

    private static string? OwnValueName(SaveProductOptionDto option, Product variant)
    {
        var valueIds = VariantCombinationPlanner.ParseKey(variant.VariantOptionsKey);
        return option.Values.FirstOrDefault(v => v.Id is { } id && valueIds.Contains(id))?.Name;
    }

    public static SaveProductOptionDto CreateOption(string name, int sortOrder)
    {
        var type = ProductDataSyncProcessor.InferOptionTypeAlias(name);
        return new SaveProductOptionDto
        {
            Name = name,
            Alias = ProductInputValidation.SlugifyOptionAlias(name),
            SortOrder = sortOrder,
            OptionTypeAlias = type,
            OptionUiAlias = type == "colour" ? "colour" : "dropdown",
            IsVariant = true,
            IsMultiSelect = false
        };
    }

    private SaveProductOptionDto ToDto(ProductOption option) => new()
    {
        Id = option.Id,
        Name = _renamedOptions.GetValueOrDefault(option.Id) ?? option.Name ?? string.Empty,
        Alias = string.IsNullOrWhiteSpace(option.Alias) || ProductInputValidation.IsValidOptionAlias(option.Alias)
            ? option.Alias
            : ProductInputValidation.SlugifyOptionAlias(option.Name ?? string.Empty),
        SortOrder = option.SortOrder,
        OptionTypeAlias = option.OptionTypeAlias,
        OptionUiAlias = option.OptionUiAlias,
        IsVariant = option.IsVariant,
        IsMultiSelect = option.IsMultiSelect,
        IsRequired = option.IsRequired,
        InputType = option.InputType,
        MaxLength = option.MaxLength,
        ValidationRegex = option.ValidationRegex,
        AllowedFileExtensions = option.AllowedFileExtensions,
        MaxFileSizeBytes = option.MaxFileSizeBytes,
        Values = option.ProductOptionValues.OrderBy(v => v.SortOrder).Select(v => new SaveOptionValueDto
        {
            Id = v.Id,
            Name = _renamedValues.GetValueOrDefault(v.Id) ?? v.Name ?? string.Empty,
            FullName = _renamedValues.TryGetValue(v.Id, out var renamed) ? $"{option.Name}: {renamed}" : v.FullName,
            SortOrder = v.SortOrder,
            HexValue = v.HexValue,
            MediaKey = v.MediaKey,
            PriceAdjustment = v.PriceAdjustment,
            CostAdjustment = v.CostAdjustment,
            SkuSuffix = v.SkuSuffix,
            WeightKg = v.WeightKg
        }).ToList()
    };

    private void ReadFileOptions(IReadOnlyList<DataSyncMappedRow> rows)
    {
        var columns = ProductExportCells.OptionColumns(_root);
        List<(int Column, string? Name, List<string> Values)> found = [];
        for (var column = 1; column <= ProductExportCells.MaxOptions; column++)
        {
            var name = rows.Select(r => r.Get($"Option{column}Name")).FirstOrDefault(n => n != null);
            var values = rows.Select(r => r.Get($"Option{column}Value")).OfType<string>().ToList();
            if (values.Count > 0 && !values.All(v => DataSyncHelpers.IsDefaultPlaceholderOption(name ?? "Title", v)))
            {
                found.Add((column, name, values));
            }
        }

        var byName = found.ToDictionary(f => f.Column, f => f.Name == null
            ? null
            : _rootOptions.FirstOrDefault(o => DataSyncCellComparer.SameText(f.Name, o.Name)) ??
              _rootOptions.FirstOrDefault(o => string.Equals(f.Name, o.Name?.Trim(), StringComparison.OrdinalIgnoreCase)));
        foreach (var (column, name, values) in found)
        {
            // Renamed in the file, or a file without names: the position and the values say which option it is
            var option = byName[column];
            if (option == null && column <= columns.Count && !byName.ContainsValue(columns[column - 1]) &&
                (name == null || values.Any(v => FindValue(columns[column - 1], v) != null)))
            {
                option = columns[column - 1];
            }

            if (option == null && name == null)
            {
                continue;
            }

            _fileOptions.Add(new FileOption(column, option, name ?? option!.Name ?? string.Empty));
            if (option != null && name != null && !DataSyncCellComparer.SameText(name, option.Name))
            {
                _renamedOptions[option.Id] = name;
            }
        }
    }

    /// <summary>
    /// A corrected value ("Rde" to "Red") must not become a new variant: when every row with an unknown value belongs to
    /// variants that all had the same value, and no other row uses that one, it was renamed.
    /// </summary>
    private void ReadRenamedValues(IReadOnlyList<DataSyncMappedRow> variantRows)
    {
        foreach (var file in _fileOptions.Where(f => f.Existing != null))
        {
            var option = file.Existing!;
            var rowsByValue = variantRows.Where(r => Value(r, file) != null).GroupBy(r => Value(r, file)!, StringComparer.Ordinal).ToList();
            foreach (var rows in rowsByValue)
            {
                var existing = FindValue(option, rows.Key);
                if (existing != null && (_normalizeValue != null || DataSyncCellComparer.SameText(rows.Key, existing.Name)))
                {
                    continue;
                }

                var oldValues = rows
                    .Select(r => KnownVariant(r) is { } variant ? ProductExportCells.OptionValue(option, ProductExportCells.OptionValueIds(variant)) : null)
                    .Distinct()
                    .ToList();
                if (oldValues is [{ } old] &&
                    (existing == null || existing.Id == old.Id) &&
                    !rowsByValue.Any(other => other.Key != rows.Key && FindValue(option, other.Key)?.Id == old.Id))
                {
                    _renamedValues[old.Id] = rows.Key;
                }
            }
        }
    }

    private void MatchRows(IReadOnlyList<DataSyncMappedRow> variantRows)
    {
        MatchEach(row => ProductExportCells.VariantId(row) is { } id && _root.Products.FirstOrDefault(p => p.Id == id) is { } variant && Agrees(row, variant) ? variant : null);
        MatchEach(row => _rootOptions.Count > 0 && _rootOptions.All(o => _fileOptions.Any(f => f.Existing == o && Value(row, f) != null))
            ? Unmatched().FirstOrDefault(p => Agrees(row, p))
            : null);
        MatchEach(row => FindBySku(row, Unmatched()) is { } variant && Agrees(row, variant) ? variant : null);
        // A product can have more options than the file has columns
        MatchEach(row => _fileOptions.Any(f => f.Existing != null && Value(row, f) != null) &&
                         Unmatched().Where(p => Agrees(row, p)).Take(2).ToList() is [{ } only]
            ? only
            : null);
        MatchEach(_ => _root.Products.Count == 1 && _rootOptions.Count == 0 ? Unmatched().FirstOrDefault() : null);

        IEnumerable<Product> Unmatched() => _root.Products.Where(p => !_matchedIds.Contains(p.Id));

        void MatchEach(Func<DataSyncMappedRow, Product?> find)
        {
            foreach (var row in variantRows.Where(r => !_matches.ContainsKey(r)))
            {
                if (find(row) is { } variant && _matchedIds.Add(variant.Id))
                {
                    _matches[row] = variant;
                }
            }
        }
    }

    private Product? KnownVariant(DataSyncMappedRow row) =>
        ProductExportCells.VariantId(row) is { } id && _root.Products.FirstOrDefault(p => p.Id == id) is { } byId
            ? byId
            : FindBySku(row, _root.Products);

    private static Product? FindBySku(DataSyncMappedRow row, IEnumerable<Product> variants) =>
        row.Get("VariantSku") is { } sku &&
        variants.Where(p => string.Equals(p.Sku?.Trim(), sku, StringComparison.OrdinalIgnoreCase)).Take(2).ToList() is [{ } only]
            ? only
            : null;

    /// <summary>
    /// True when no option value in the row contradicts the variant.
    /// </summary>
    private bool Agrees(DataSyncMappedRow row, Product variant)
    {
        var valueIds = ProductExportCells.OptionValueIds(variant);
        return _fileOptions.Where(f => f.Existing != null).All(f =>
            Value(row, f) is not { } value || (FindValue(f.Existing!, value) is { } known && valueIds.Contains(known.Id)));
    }

    private string? Value(DataSyncMappedRow row, FileOption option) =>
        row.Get($"Option{option.Column}Value") is { } value ? _normalizeValue?.Invoke(value) ?? value : null;

    private ProductOptionValue? FindValue(ProductOption option, string value) =>
        option.ProductOptionValues.FirstOrDefault(v => _renamedValues.GetValueOrDefault(v.Id) == value) ??
        option.ProductOptionValues.FirstOrDefault(v => DataSyncCellComparer.SameText(value, v.Name)) ??
        option.ProductOptionValues.FirstOrDefault(v => IsSame(v.Name, value));

    private bool IsSame(string? name, string value) =>
        string.Equals(name?.Trim(), value, StringComparison.OrdinalIgnoreCase) ||
        (_normalizeValue != null && string.Equals(_normalizeValue(name ?? string.Empty), _normalizeValue(value), StringComparison.OrdinalIgnoreCase));

    private sealed record FileOption(int Column, ProductOption? Existing, string Name);
}
