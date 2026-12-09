namespace Merchello.Core.Search.Models;

/// <summary>
/// Single facet bucket value and hit count returned by <see cref="Providers.Interfaces.ISearchProvider"/> (P5.4).
/// </summary>
public class SearchFacetValue
{
    public string Key { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public int Count { get; set; }
}
