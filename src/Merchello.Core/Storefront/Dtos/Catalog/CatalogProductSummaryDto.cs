namespace Merchello.Core.Storefront.Dtos.Catalog;

/// <summary>
/// Summary product card DTO returned by the Headless Storefront Catalog API (P5.4).
/// </summary>
public class CatalogProductSummaryDto
{
    public Guid Id { get; set; }
    public Guid? DefaultVariantId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? RootUrl { get; set; }
    public string? Sku { get; set; }
    public string? ImageUrl { get; set; }
    public decimal MinPrice { get; set; }
    public decimal MaxPrice { get; set; }
    public string FormattedMinPrice { get; set; } = string.Empty;
    public string FormattedMaxPrice { get; set; } = string.Empty;
    public decimal? CompareAtPrice { get; set; }
    public string? FormattedCompareAtPrice { get; set; }
    public bool OnSale { get; set; }
    public int? DiscountPercentage { get; set; }
    public string CurrencyCode { get; set; } = string.Empty;
    public string CurrencySymbol { get; set; } = string.Empty;
    public bool PricesIncludeTax { get; set; }
    public bool InStock { get; set; }
    public bool AllowsBackorder { get; set; }
    public bool IsBackorderAvailable { get; set; }
    public bool IsPreOrder { get; set; }
    public DateTime? EarliestExpectedReleaseDateUtc { get; set; }
    public bool IsDigitalProduct { get; set; }
    public bool IsSubscriptionProduct { get; set; }
    public bool HasSellingPlans { get; set; }
    public bool RequiresSellingPlan { get; set; }
    public decimal? MaxSellingPlanDiscountPercentage { get; set; }
    public bool IsBundle { get; set; }
    public string? ProductTypeName { get; set; }
    public string? Vendor { get; set; }
    public List<string> Tags { get; set; } = [];
    public List<string> CollectionNames { get; set; } = [];
    public int VariantCount { get; set; }

    /// <summary>
    /// True when the product defines required add-ons or non-select personalization inputs (Text/TextArea/Date/Number/FileUpload)
    /// that require visiting the product detail page rather than quick-adding directly from a grid card.
    /// </summary>
    public bool HasRequiredOptions { get; set; }
}
