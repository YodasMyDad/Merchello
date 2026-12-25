using Merchello.Core.DataSync.Models;
using Merchello.Core.Products.Models;

namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// Finds products whose cells have a name that several tax groups, product types or collections share. Such a cell does
/// not say which one it means, so the product is skipped instead of getting the first one.
/// </summary>
internal sealed class ProductNameTies(
    IEnumerable<string?> taxGroupNames,
    IEnumerable<string?> productTypeNames,
    IEnumerable<string?> collectionNames)
{
    private readonly HashSet<string> _taxGroups = FindShared(taxGroupNames);
    private readonly HashSet<string> _productTypes = FindShared(productTypeNames);
    private readonly HashSet<string> _collections = FindShared(collectionNames);

    /// <param name="root">The product as it is now, or null when the import creates it. A name it already has is not a question.</param>
    public ProductImportProblem? Find(ProductRoot? root, IReadOnlyList<DataSyncMappedRow> rows)
    {
        if (FirstRow("VariantTaxCode") is { } taxRow && taxRow.Get("VariantTaxCode") is { } taxCode &&
            _taxGroups.Contains(taxCode) && !DataSyncCellComparer.SameText(taxCode, root?.TaxGroup?.Name))
        {
            return Tie("tax groups", taxCode, taxRow, "VariantTaxCode");
        }

        if (FirstRow("Type") is { } typeRow && typeRow.Get("Type") is { } type &&
            _productTypes.Contains(type) && !DataSyncCellComparer.SameText(type, root?.ProductType?.Name))
        {
            return Tie("product types", type, typeRow, "Type");
        }

        var current = root == null ? [] : ProductExportCells.CollectionNames(root);
        return FirstRow("Collection") is { } collectionRow &&
               DataSyncNameList.Parse(collectionRow.Get("Collection"), _collections)
                   .Except(current.Select(c => c.Trim()), StringComparer.OrdinalIgnoreCase)
                   .FirstOrDefault(_collections.Contains) is { } collection
            ? Tie("collections", collection, collectionRow, "Collection")
            : null;

        DataSyncMappedRow? FirstRow(string field) => rows.FirstOrDefault(r => r.Get(field) != null);
    }

    private static ProductImportProblem Tie(string kind, string name, DataSyncMappedRow row, string field) =>
        new("product_name_ambiguous",
            $"Row {row.RowNumber}: several {kind} are named '{name}', so the product was skipped. Give each of them its own name and import the file again.",
            row.RowNumber, field, IsError: true);

    private static HashSet<string> FindShared(IEnumerable<string?> names) =>
        names.Where(n => !string.IsNullOrWhiteSpace(n))
            .GroupBy(n => n!.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
}
