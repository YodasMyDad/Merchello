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

    public void AddMarketPrice(ProductMarketPriceUpdate price)
    {
        if (!MarketPrices.TryGetValue(price.PriceListId, out var entries))
        {
            MarketPrices[price.PriceListId] = entries = [];
        }

        entries.Add(price.Entry);
    }
}
