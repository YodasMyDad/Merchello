using Merchello.Core.Search.Dtos;
using Merchello.Core.Search.Models;
using Merchello.Core.Search.Providers;

namespace Merchello.Tests.Search;

/// <summary>
/// Controllable <see cref="SearchProviderBase"/> for <see cref="SearchProviderInvalidationAndConcurrencyTests"/>.
/// Inert unless <see cref="ConfigureGate"/> is set in the current async flow.
/// </summary>
public sealed class DelayedConfigureSearchProvider : SearchProviderBase, IDisposable
{
    public const string ProviderKey = "test-delayed-configure";

    public static AsyncLocal<Func<DelayedConfigureSearchProvider, Task>?> ConfigureGate { get; } = new();

    private int _disposed;

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public override SearchProviderMetadata Metadata { get; } = new(
        Key: ProviderKey,
        DisplayName: "Delayed Configure Test Provider",
        Description: "Test-only search provider with controllable async ConfigureAsync hook.",
        Icon: null,
        SupportsFacets: false,
        SupportsSuggestions: false,
        SupportsIncrementalIndexing: false);

    public override IReadOnlyList<SearchProviderConfigFieldDto> GetConfigurationFields() => [];

    public override Task ConfigureAsync(Dictionary<string, string?>? settings, CancellationToken ct = default)
    {
        var gate = ConfigureGate.Value;
        return gate != null ? gate(this) : Task.CompletedTask;
    }

    public override Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken ct = default) =>
        Task.FromResult(new SearchResult());

    public void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
    }
}
