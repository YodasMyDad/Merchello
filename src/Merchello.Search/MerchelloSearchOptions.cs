namespace Merchello.Search;

/// <summary>
/// Configuration options for <c>Umbraco.Community.Merchello.Search</c>.
/// </summary>
public class MerchelloSearchOptions
{
    /// <summary>
    /// Target Umbraco Search index alias (default: <c>Merchello_Products</c>).
    /// Can also be overridden per deployment from Merchello Backoffice &gt; Configuration &amp; Developer &gt; Providers &gt; Search.
    /// </summary>
    public string IndexAlias { get; set; } = MerchelloSearchConstants.DefaultIndexAlias;

    /// <summary>
    /// When <c>true</c> (default), registers <see cref="IndexAlias"/> in Umbraco's <c>IndexOptions</c>
    /// with <see cref="MerchelloProductContentChangeStrategy"/> so it appears in Umbraco's Settings &gt; Search
    /// dashboard and supports one-click rebuilds alongside CMS indexes.
    /// </summary>
    public bool AutoRegisterContentIndex { get; set; } = true;
}
