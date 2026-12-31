using Merchello.Core.Accounting.Models;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;

namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// What <see cref="ProductImportReader"/> needs to know about the shop. Everything is loaded before the first product.
/// </summary>
internal sealed record ProductImportSettings
{
    public required DataSyncImportOptionsDto Options { get; init; }
    public required DataSyncImportPlan Plan { get; init; }
    public required IReadOnlyList<TaxGroup> TaxGroups { get; init; }
    public required IReadOnlyCollection<string> CollectionNames { get; init; }
    public required IReadOnlySet<Guid>? AllowedWarehouseIds { get; init; }

    /// <summary>
    /// The stock on hand when the import started, by variant and warehouse.
    /// </summary>
    public required IReadOnlyDictionary<(Guid VariantId, Guid WarehouseId), int> OnHandAtStart { get; init; }
    public required IReadOnlyList<ProductMarketPriceColumn> MarketPriceColumns { get; init; }
    public required IReadOnlyDictionary<(Guid PriceListId, Guid VariantId), Markets.Models.PriceListEntry> MarketPrices { get; init; }

    /// <summary>
    /// Turns a picture reference into the URL an export writes for it.
    /// </summary>
    public required Func<string?, string?> ImageUrl { get; init; }

    /// <summary>
    /// Tells whether a stored picture (its URL) was downloaded from the URL in a cell.
    /// </summary>
    public Func<string?, string?, bool> IsImportedImage { get; init; } = DataSyncMediaService.IsImportedFrom;

    /// <summary>
    /// Gives the conversion of the prices of a product with this tax rate, see <see cref="DataSyncHelpers.GetPriceConversion"/>.
    /// </summary>
    public required Func<decimal, Func<decimal, decimal>?> PriceConversion { get; init; }
    public required Func<decimal, string?, decimal> Round { get; init; }
    public required Func<string, string>? NormalizeOptionValue { get; init; }
    public required bool TruncatesText { get; init; }
    public required bool IsOwnFile { get; init; }

    /// <summary>
    /// True for data whose rows only have the fields to change, so what is missing in it says nothing.
    /// </summary>
    public required bool IsPartialFile { get; init; }
    public DateTime UtcNow { get; init; } = DateTime.UtcNow;
}
