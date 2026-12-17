namespace Merchello.Core.Storefront.Dtos.Catalog;

/// <summary>
/// Included bundle component summary exposed on <see cref="CatalogProductVariantDto"/> for bundle products.
/// Never exposes server-only cost-of-goods.
/// </summary>
public class CatalogBundleComponentDto
{
    public Guid ComponentProductId { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? ProductRootName { get; set; }

    public string? Sku { get; set; }

    public string? ProductUrl { get; set; }

    public string? ImageUrl { get; set; }

    public bool AvailableForPurchase { get; set; } = true;

    public bool InStock { get; set; } = true;

    public int Quantity { get; set; } = 1;

    public bool IsOptional { get; set; }

    public int SortOrder { get; set; }
}
