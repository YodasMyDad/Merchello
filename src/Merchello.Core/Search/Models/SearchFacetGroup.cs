namespace Merchello.Core.Search.Models;

/// <summary>
/// Facet group containing bucket values and counts returned by <see cref="Providers.Interfaces.ISearchProvider"/> (P5.4).
/// </summary>
public class SearchFacetGroup
{
    public string Key { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public List<SearchFacetValue> Values { get; set; } = [];
}
