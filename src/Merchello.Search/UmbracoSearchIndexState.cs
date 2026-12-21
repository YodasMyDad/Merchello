using System.Collections.Concurrent;

namespace Merchello.Search;

/// <summary>
/// Process-wide timestamp tracker for Umbraco Search index aliases so rebuilds triggered from
/// Umbraco's Settings &gt; Search dashboard (<see cref="MerchelloProductContentChangeStrategy"/>)
/// stay visible to <see cref="UmbracoSearchProvider.GetStatsAsync"/>.
/// </summary>
internal static class UmbracoSearchIndexState
{
    private sealed record Timestamps(DateTime? LastRebuiltUtc, DateTime? LastUpdatedUtc);

    private static readonly ConcurrentDictionary<string, Timestamps> StateByAlias =
        new(StringComparer.OrdinalIgnoreCase);

    internal static void RecordRebuild(string indexAlias, DateTime utcNow)
    {
        StateByAlias[indexAlias] = new Timestamps(utcNow, utcNow);
    }

    internal static void RecordUpdate(string indexAlias, DateTime utcNow)
    {
        StateByAlias.AddOrUpdate(
            indexAlias,
            _ => new Timestamps(null, utcNow),
            (_, existing) => existing with { LastUpdatedUtc = utcNow });
    }

    internal static (DateTime? LastRebuiltUtc, DateTime? LastUpdatedUtc) Get(string indexAlias) =>
        StateByAlias.TryGetValue(indexAlias, out var ts)
            ? (ts.LastRebuiltUtc, ts.LastUpdatedUtc)
            : (null, null);
}
