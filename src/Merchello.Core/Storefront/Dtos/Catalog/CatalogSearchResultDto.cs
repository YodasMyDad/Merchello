using Merchello.Core.Search.Models;

namespace Merchello.Core.Storefront.Dtos.Catalog;

/// <summary>
/// Headless Storefront search result DTO combining ranked search hits, facets, and display currency formatting (P5.4).
/// </summary>
public class CatalogSearchResultDto
{
    public string ProviderKey { get; set; } = string.Empty;
    public int TotalCount { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 24;
    public int TotalPages { get; set; }
    public long DurationMs { get; set; }
    public string CurrencyCode { get; set; } = string.Empty;
    public string CurrencySymbol { get; set; } = string.Empty;
    public List<CatalogProductSummaryDto> Items { get; set; } = [];
    public List<SearchFacetGroup> Facets { get; set; } = [];
}
