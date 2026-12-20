namespace Merchello.Core.Seo.Models;

/// <summary>
/// Rendered virtual product XML sitemap (either a <c>&lt;urlset&gt;</c> or a paginated <c>&lt;sitemapindex&gt;</c>).
/// </summary>
public sealed class ProductSitemapResult
{
    public required string Xml { get; init; }
    public required string ETag { get; init; }
    public DateTime LastModifiedUtc { get; init; }
    public bool IsSitemapIndex { get; init; }
    public int UrlCount { get; init; }
    public int TotalPages { get; init; }
    public bool IsTrustedOrigin { get; init; } = true;
}
