using Merchello.Core.Accounting.Models;
using Merchello.Core.DataSync.Models;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Products.Models;

namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// What the products of one import share while they are written.
/// </summary>
internal sealed class ProductImportRun
{
    public required DataSyncProcessingContext Context { get; init; }
    public required DataSyncProcessingResult Result { get; init; }
    public required ProductImportSettings Settings { get; init; }
    public required string StoreCurrency { get; init; }
    public required Guid? DefaultWarehouseId { get; init; }
    public required Dictionary<string, ProductType> ProductTypes { get; init; }
    public required Dictionary<string, ProductCollection> Collections { get; init; }
    public required List<TaxGroup> TaxGroups { get; init; }
    public required Dictionary<string, TaxGroup> TaxGroupByName { get; init; }
    public Dictionary<string, int> FolderCache { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, Guid?> MediaCache { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Price list entries, saved after the last product.
    /// </summary>
    public Dictionary<Guid, List<UpsertPriceListEntryDto>> MarketPrices { get; } = [];

    /// <summary>
    /// Variants that could not get their new SKU yet, because a product that is imported later may still have it.
    /// </summary>
    public List<(string Handle, ProductRoot Root, ProductVariantUpdate Update)> VariantsWaitingForSku { get; } = [];

    /// <summary>
    /// The products that had each SKU before the import.
    /// </summary>
    public required ILookup<string, Guid> SkuOwners { get; init; }

    /// <summary>
    /// New products and new variants with a SKU that another product had. They are made after the last product, because
    /// that product can give the SKU up.
    /// </summary>
    public List<(string Handle, int RowNumber, Func<Task<(int LocalizedImages, int VariantsSynced)>> Save)> WaitingForSku { get; } = [];

    public bool HasSkuOfAnotherProduct(IEnumerable<DataSyncMappedRow> rows, Guid? productRootId) =>
        rows.Select(r => r.Get("VariantSku")).OfType<string>().Any(sku => SkuOwners[sku.Trim()].Any(id => id != productRootId));

    public void AddMarketPrice(ProductMarketPriceUpdate price)
    {
        if (!MarketPrices.TryGetValue(price.PriceListId, out var entries))
        {
            MarketPrices[price.PriceListId] = entries = [];
        }

        entries.Add(price.Entry);
    }
}
