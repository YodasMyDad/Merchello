namespace Merchello.Core.Storefront.Dtos.Catalog;

/// <summary>
/// Headless Storefront Catalog variant detail DTO with market/price-list resolved pricing (P5.4).
/// Never exposes server-only protected metadata or cost-of-goods.
/// </summary>
public class CatalogProductVariantDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Sku { get; set; }
    public string? Url { get; set; }
    public bool IsDefault { get; set; }
    public decimal Price { get; set; }
    public string FormattedPrice { get; set; } = string.Empty;
    public decimal? CompareAtPrice { get; set; }
    public string? FormattedCompareAtPrice { get; set; }
    public bool OnSale { get; set; }
    public bool AvailableForPurchase { get; set; }
    public bool InStock { get; set; }
    public int? AvailableStock { get; set; }
    public bool AllowBackorder { get; set; }
    public bool IsBackorderAvailable { get; set; }
    public bool IsPreOrder { get; set; }
    public DateTime? ExpectedReleaseDateUtc { get; set; }
    public bool IsBundle { get; set; }
    public List<string> Images { get; set; } = [];
    public string? VariantOptionsKey { get; set; }
    public List<CatalogProductPriceTierDto> PriceTiers { get; set; } = [];
    public List<CatalogBundleComponentDto> BundleComponents { get; set; } = [];
    public List<CatalogVariantSellingPlanPriceDto> SellingPlanPrices { get; set; } = [];
}
