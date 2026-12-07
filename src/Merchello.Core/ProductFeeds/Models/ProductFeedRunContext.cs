using System.Collections.Concurrent;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.ProductFeeds.Models;

/// <summary>
/// Run-scoped context shared across all products during a single feed generation pass.
/// Enables preloadable resolvers to query aggregated data once per run and perform O(1) lookups per product.
/// </summary>
public class ProductFeedRunContext
{
    public ProductFeed Feed { get; init; } = null!;
    public ProductFeedOptions Options { get; init; } = new();
    public MerchelloSettings StoreSettings { get; init; } = new();
    public string StoreCurrencyCode { get; init; } = "USD";
    public string FeedCurrencyCode { get; init; } = "USD";
    public decimal ConversionRate { get; init; } = 1m;
    public bool TaxInclusive { get; init; }
    public int LowStockThreshold { get; init; } = 5;
    public DateTime GeneratedAtUtc { get; init; } = DateTime.UtcNow;

    /// <summary>
    /// Shared dictionary for preloadable resolvers to cache per-run lookup tables (e.g. best-seller rankings).
    /// </summary>
    public ConcurrentDictionary<string, object?> State { get; } = new(StringComparer.OrdinalIgnoreCase);

    public T? GetState<T>(string key) =>
        State.TryGetValue(key, out var value) && value is T typed ? typed : default;

    public void SetState<T>(string key, T value) =>
        State[key] = value;
}
