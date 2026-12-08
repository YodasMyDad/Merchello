namespace Merchello.Core.Storefront.Services.Parameters;

/// <summary>
/// RORO query parameters for the Headless Storefront Catalog API (P5.4).
/// </summary>
public class CatalogQueryParameters
{
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 24;
    public string? Query { get; set; }
    public Guid? CollectionId { get; set; }
    public string? CollectionSlug { get; set; }
    public Guid? ProductTypeId { get; set; }
    public string? ProductTypeAlias { get; set; }
    public List<Guid>? FilterIds { get; set; }
    public decimal? MinPrice { get; set; }
    public decimal? MaxPrice { get; set; }
    public bool? InStockOnly { get; set; }
    public string SortBy { get; set; } = "relevance";
    public string? Culture { get; set; }
    public string? CurrencyCode { get; set; }
    public string? CountryCode { get; set; }
}
