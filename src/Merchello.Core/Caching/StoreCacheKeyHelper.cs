namespace Merchello.Core.Caching;

/// <summary>
/// Builds store-partitioned cache keys and tags that preserve the leading <c>merchello:</c> prefix
/// required by <see cref="Refreshers.MerchelloCacheRefresher"/> across single-node and load-balanced deployments.
/// </summary>
public static class StoreCacheKeyHelper
{
    public const string StorePrefixSegment = "merchello:s:";

    /// <summary>
    /// Builds a store-scoped cache key: <c>merchello:s:{storeId:N}:{domain}:{key}</c>.
    /// </summary>
    public static string BuildKey(Guid storeId, string domain, string key)
    {
        var normalizedDomain = domain.Trim().ToLowerInvariant();
        return $"{StorePrefixSegment}{storeId:N}:{normalizedDomain}:{key}";
    }

    /// <summary>
    /// Builds a store-scoped cache tag: <c>merchello:s:{storeId:N}:{domain}</c>.
    /// </summary>
    public static string BuildTag(Guid storeId, string domain)
    {
        var normalizedDomain = domain.Trim().ToLowerInvariant();
        return $"{StorePrefixSegment}{storeId:N}:{normalizedDomain}";
    }

    /// <summary>
    /// Builds a tag covering all cached entries for a specific store: <c>merchello:s:{storeId:N}</c>.
    /// </summary>
    public static string BuildStoreTag(Guid storeId) => $"{StorePrefixSegment}{storeId:N}";
}
