namespace Merchello.Search;

/// <summary>
/// Canonical constants for the <c>Umbraco.Community.Merchello.Search</c> companion package.
/// </summary>
public static class MerchelloSearchConstants
{
    /// <summary>
    /// Search provider key registered in Merchello's <c>ISearchProviderManager</c>.
    /// </summary>
    public const string ProviderKey = "umbraco-search";

    /// <summary>
    /// Default Umbraco Search content index alias registered in <c>IndexOptions</c> and shown in Settings &gt; Search.
    /// </summary>
    public const string DefaultIndexAlias = "Merchello_Products";

    /// <summary>
    /// Configuration setting key for overriding the target Umbraco Search index alias from Backoffice provider settings.
    /// </summary>
    public const string IndexAliasSettingKey = "IndexAlias";

    /// <summary>
    /// Sentinel keyword written to <see cref="MerchelloSearchFieldNames.InStockWarehouses"/> when a product
    /// is available for purchase (unrestricted store scope).
    /// </summary>
    public const string InStockAnySentinel = "__in_stock__";

    /// <summary>
    /// Sentinel keyword written to <see cref="MerchelloSearchFieldNames.InStockWarehouses"/> when a product
    /// is digital or a digital-only exploded bundle (always in stock regardless of warehouse allow-list).
    /// </summary>
    public const string DigitalSentinel = "__digital__";

    /// <summary>
    /// Sentinel keyword written to facetable keyword fields when a product has no assigned values,
    /// ensuring Lucene/Examine <c>SortedSetDocValues</c> facet dimensions are always initialized even in stores
    /// without collections or filters configured. Filtered out when mapping GUID facet buckets.
    /// </summary>
    public const string EmptyFacetSentinel = "__none__";
}
