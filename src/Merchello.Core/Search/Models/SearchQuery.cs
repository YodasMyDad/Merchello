namespace Merchello.Core.Search.Models;

/// <summary>
/// Structured product search query submitted to <see cref="Providers.Interfaces.ISearchProvider"/> (P5.4).
/// </summary>
public class SearchQuery
{
    public string? Query { get; set; }
    public Guid? StoreId { get; set; }
    public string? Culture { get; set; }
    public string? CurrencyCode { get; set; }
    public List<Guid>? CollectionIds { get; set; }
    public List<Guid>? ProductTypeIds { get; set; }
    public List<Guid>? FilterIds { get; set; }
    public decimal? MinPrice { get; set; }
    public decimal? MaxPrice { get; set; }
    public bool? InStockOnly { get; set; }
    public string SortBy { get; set; } = "relevance";
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 24;
    public bool IncludeFacets { get; set; } = true;
}
