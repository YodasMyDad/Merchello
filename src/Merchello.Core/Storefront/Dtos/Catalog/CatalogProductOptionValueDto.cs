namespace Merchello.Core.Storefront.Dtos.Catalog;

/// <summary>
/// Option value DTO exposed on the Headless Storefront Catalog API (P5.4).
/// </summary>
public class CatalogProductOptionValueDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? FullName { get; set; }
    public int SortOrder { get; set; }
    public string? HexValue { get; set; }
    public Guid? MediaKey { get; set; }
    public decimal PriceAdjustment { get; set; }
    public string? PriceAdjustmentCurrencyCode { get; set; }
    public decimal? StoreCurrencyPriceAdjustment { get; set; }
    public bool IsPriceAdjustmentFxUnavailable { get; set; }
    public string? SkuSuffix { get; set; }
}
