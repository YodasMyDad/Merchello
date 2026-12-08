namespace Merchello.Core.Search.Models;

/// <summary>
/// Metadata describing a discoverable <see cref="Providers.Interfaces.ISearchProvider"/> implementation (P5.4).
/// </summary>
public record SearchProviderMetadata(
    string Key,
    string DisplayName,
    string Description,
    string? Icon = null,
    bool SupportsFacets = true,
    bool SupportsSuggestions = true,
    bool SupportsIncrementalIndexing = true);
