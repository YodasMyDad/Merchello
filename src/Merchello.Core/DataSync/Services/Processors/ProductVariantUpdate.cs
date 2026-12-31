using Merchello.Core.DataSync.Models;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;

namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// The changes one row makes to a variant that already exists.
/// </summary>
internal sealed class ProductVariantUpdate(DataSyncMappedRow row, Product variant)
{
    public DataSyncMappedRow Row => row;
    public Product Variant => variant;

    /// <summary>
    /// The fields to write, or null when none of them change.
    /// </summary>
    public UpdateVariantDto? Fields { get; private set; }

    /// <summary>
    /// The new first picture. The other pictures of the variant are not in the file and stay.
    /// </summary>
    public ProductImageSource? FirstImage { get; set; }

    /// <summary>
    /// Pictures that a blank cell clears.
    /// </summary>
    public List<string> RemovedImages { get; } = [];
    public ProductStockUpdate? Stock { get; set; }
    public List<ProductMarketPriceUpdate> MarketPrices { get; } = [];

    public bool HasVariantChanges => Fields != null || FirstImage != null || RemovedImages.Count > 0 || Stock != null;

    public UpdateVariantDto Edit() => Fields ??= new UpdateVariantDto();
}
