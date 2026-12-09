namespace Merchello.Core.Search.Models;

/// <summary>
/// Search result page returned by <see cref="Providers.Interfaces.ISearchProvider"/> (P5.4).
/// </summary>
public class SearchResult
{
    public string ProviderKey { get; set; } = string.Empty;
    public int TotalCount { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 24;
    public int TotalPages => PageSize > 0 ? (int)Math.Ceiling((double)TotalCount / PageSize) : 0;
    public long DurationMs { get; set; }
    public List<SearchHit> Hits { get; set; } = [];
    public List<SearchFacetGroup> Facets { get; set; } = [];
}
