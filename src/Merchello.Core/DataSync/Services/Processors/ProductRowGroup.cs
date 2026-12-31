using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// The rows of one product. Two products can be exported with the same handle, so the product ID separates them.
/// </summary>
internal sealed record ProductRowGroup(string Handle, Guid? ProductId, List<DataSyncMappedRow> Rows)
{
    public static List<ProductRowGroup> Create(IReadOnlyList<DataSyncMappedRow> rows, ProductRootIndex index)
    {
        var isOwnFile = ProductExportCells.IsOwnFile(rows);
        List<ProductRowGroup> groups = [];
        foreach (var handleRows in rows
                     .Where(r => !string.IsNullOrWhiteSpace(r.Get("Handle")))
                     .GroupBy(r => r.Get("Handle")!, StringComparer.OrdinalIgnoreCase))
        {
            List<ProductRowGroup> sameHandle = [];
            foreach (var row in handleRows)
            {
                var id = index.ProductIdOf(row);
                // Rows a merchant added by hand have no ID and belong to the product above them
                var group = id == null ? sameHandle.LastOrDefault() : sameHandle.Find(g => g.ProductId == id);
                if (group == null && id != null && sameHandle is [{ ProductId: null } first])
                {
                    // The first ID also claims the rows before it
                    group = first with { ProductId = id };
                    sameHandle[0] = group;
                }
                else if (group == null || (id == null && isOwnFile && StartsAnotherProduct(group, row)))
                {
                    group = new ProductRowGroup(handleRows.Key, id, []);
                    sameHandle.Add(group);
                }

                // The last group is the product above the next row
                sameHandle.Remove(group);
                sameHandle.Add(group);
                group.Rows.Add(row);
            }

            groups.AddRange(sameHandle.OrderBy(g => g.Rows[0].RowNumber));
        }

        return groups;
    }

    /// <summary>
    /// Our exports write the title once per product. In a file with product IDs a repeated title is a row that was added by hand.
    /// </summary>
    private static bool StartsAnotherProduct(ProductRowGroup group, DataSyncMappedRow row) =>
        row.Get("Title") is { } title &&
        (!row.HasRawColumn(ProductExportCells.ProductIdHeader) ||
         group.Rows.Select(r => r.Get("Title")).OfType<string>().Any(t => !DataSyncCellComparer.SameText(t, title)));
}
