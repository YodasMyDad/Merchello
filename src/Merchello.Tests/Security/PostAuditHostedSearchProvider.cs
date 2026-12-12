using Merchello.Core.Search.Dtos;
using Merchello.Core.Search.Models;
using Merchello.Core.Search.Providers;
using Merchello.Core.Shared.Reflection;

namespace Merchello.Tests.Security;

/// <summary>
/// Hosted (endpoint + API key) search provider for <see cref="PostAuditProviderSecretRedirectionTests"/>. It is only
/// discovered while the test assembly is registered with <see cref="AssemblyManager"/>, which that test does temporarily.
/// </summary>
public class PostAuditHostedSearchProvider : SearchProviderBase
{
    public const string ProviderKey = "post-audit-hosted";

    public override SearchProviderMetadata Metadata { get; } = new(
        Key: ProviderKey,
        DisplayName: "Post-audit hosted search",
        Description: "Test-only provider with a configurable endpoint.",
        Icon: null,
        SupportsFacets: false,
        SupportsSuggestions: false,
        SupportsIncrementalIndexing: false);

    public override IReadOnlyList<SearchProviderConfigFieldDto> GetConfigurationFields() =>
    [
        new() { Key = "endpoint", Label = "Endpoint", FieldType = "text" },
        new() { Key = "apiKey", Label = "API Key", FieldType = "password", IsSensitive = true }
    ];

    public override Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken ct = default) =>
        Task.FromResult(new SearchResult());
}
