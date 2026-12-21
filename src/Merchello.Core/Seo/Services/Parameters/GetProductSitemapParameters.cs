namespace Merchello.Core.Seo.Services.Parameters;

public class GetProductSitemapParameters
{
    /// <summary>
    /// Optional 1-based sitemap page number. Null requests the root <c>/sitemap-products.xml</c>
    /// (which returns either a direct <c>&lt;urlset&gt;</c> or a <c>&lt;sitemapindex&gt;</c> when total URLs exceed <see cref="MaxUrlsPerSitemap"/>).
    /// </summary>
    public int? Page { get; init; }

    /// <summary>
    /// Fallback absolute base URL (scheme + host + optional store path prefix) used when the active
    /// store has no configured <c>StoreWebsiteUrl</c>.
    /// </summary>
    public string? RequestBaseUrl { get; init; }

    /// <summary>
    /// Optional maximum URLs per sitemap page (defaults to the 50,000 sitemaps.org protocol limit).
    /// </summary>
    public int MaxUrlsPerSitemap { get; init; } = 50_000;
}
