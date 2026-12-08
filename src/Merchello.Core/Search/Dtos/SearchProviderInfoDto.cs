namespace Merchello.Core.Search.Dtos;

/// <summary>
/// Backoffice view of a discovered search provider and its active/configuration state (P5.4).
/// </summary>
public class SearchProviderInfoDto
{
    public string Key { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string? Icon { get; set; }
    public bool IsActive { get; set; }
    public bool SupportsFacets { get; set; }
    public bool SupportsSuggestions { get; set; }
    public bool SupportsIncrementalIndexing { get; set; }
    public List<SearchProviderConfigFieldDto> ConfigurationFields { get; set; } = [];
    public Dictionary<string, string?> Configuration { get; set; } = [];
}
