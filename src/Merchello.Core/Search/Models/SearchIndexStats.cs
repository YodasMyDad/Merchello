namespace Merchello.Core.Search.Models;

/// <summary>
/// Operational statistics for the active <see cref="Providers.Interfaces.ISearchProvider"/> index (P5.4).
/// </summary>
public class SearchIndexStats
{
    public string ProviderKey { get; set; } = string.Empty;
    public int IndexedDocumentCount { get; set; }
    public DateTime? LastRebuiltUtc { get; set; }
    public DateTime? LastUpdatedUtc { get; set; }
    public bool IsHealthy { get; set; } = true;
    public string? StatusMessage { get; set; }
}
