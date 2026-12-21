namespace Merchello.Core.Storefront.Dtos.Catalog;

/// <summary>
/// Quantity-break volume pricing tier exposed on <see cref="CatalogProductDetailDto"/> and <see cref="CatalogProductVariantDto"/>.
/// </summary>
public class CatalogProductPriceTierDto
{
    public int MinQuantity { get; set; }

    public int? MaxQuantity { get; set; }

    public decimal UnitPrice { get; set; }

    public string FormattedUnitPrice { get; set; } = string.Empty;

    public decimal? CompareAtPrice { get; set; }

    public string? FormattedCompareAtPrice { get; set; }

    public int? SavingsPercentage { get; set; }
}
