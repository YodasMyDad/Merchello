using Merchello.Core.DataSync.Models;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;

namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// Everything the rows of a file change about a product that already exists. The import carries it out and the preview
/// counts it.
/// </summary>
internal sealed class ProductUpdate(ProductRoot root, ProductRowGroup group)
{
    public ProductRoot Root => root;
    public ProductRowGroup Group => group;

    /// <summary>
    /// The product fields to write, or null when none of them change.
    /// </summary>
    public UpdateProductRootDto? Fields { get; private set; }
    public string? TypeName { get; set; }
    public List<string>? CollectionNames { get; set; }
    public bool UsesNoTaxGroup { get; set; }
    public decimal TaxRatePercent { get; set; }

    /// <summary>
    /// The new HTML of the description, before pictures are copied and the HTML is made safe.
    /// </summary>
    public string? DescriptionHtml { get; set; }
    public List<ProductImageSource>? Images { get; set; }


    /// <summary>
    /// Extended data to set, or to remove when the value is null.
    /// </summary>
    public Dictionary<string, string?> ExtendedData { get; } = [];

    /// <summary>
    /// All options of the product with the changes of the file, or null when they stay as they are.
    /// </summary>
    public List<SaveProductOptionDto>? Options { get; set; }

    /// <summary>
    /// A new option makes the product service replace every variant.
    /// </summary>
    public bool RebuildsVariants { get; set; }
    public List<ProductVariantUpdate> Variants { get; } = [];
    public List<DataSyncMappedRow> NewVariantRows { get; } = [];
    public bool NewVariantsAreAvailable { get; set; }

    /// <summary>
    /// Variants that are for sale now, are not in the file and are made unavailable.
    /// </summary>
    public List<Product> UnlistedVariants { get; set; } = [];
    public List<ProductImportProblem> Problems { get; } = [];

    public UpdateProductRootDto Edit() => Fields ??= new UpdateProductRootDto();
}
