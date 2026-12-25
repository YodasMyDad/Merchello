using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// The existing products an import file can mean, and the product every existing variant belongs to.
/// </summary>
internal sealed record ProductRootIndex(IReadOnlyCollection<ProductRootIndexEntry> Products, IReadOnlyDictionary<Guid, Guid> RootIdByVariantId)
{
    private readonly ILookup<string, ProductRootIndexEntry> _byExportedHandle =
        Products.ToLookup(p => p.ExportedHandle.Trim(), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The product a row names. When its product ID is blank, its variant ID tells which product it is, and then its SKU,
    /// because two products can have the same handle.
    /// </summary>
    public Guid? ProductIdOf(DataSyncMappedRow row)
    {
        if (ProductExportCells.ProductId(row) is { } id)
        {
            return id;
        }

        if (!row.HasRawColumn(ProductExportCells.ProductIdHeader))
        {
            return null;
        }

        var sameHandle = _byExportedHandle[row.Get("Handle")?.Trim() ?? string.Empty].ToList();
        if (ProductExportCells.VariantId(row) is { } variantId &&
            RootIdByVariantId.TryGetValue(variantId, out var rootId) &&
            sameHandle.Any(p => p.Id == rootId))
        {
            return rootId;
        }

        var bySku = row.Get("VariantSku") is { } sku ? sameHandle.Where(p => p.Skus.Contains(sku)).ToList() : [];
        return bySku.Count == 1 ? bySku[0].Id : null;
    }
}
