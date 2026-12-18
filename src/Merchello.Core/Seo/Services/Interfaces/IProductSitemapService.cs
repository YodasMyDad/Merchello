using Merchello.Core.Seo.Dtos;
using Merchello.Core.Seo.Models;
using Merchello.Core.Seo.Services.Parameters;

namespace Merchello.Core.Seo.Services.Interfaces;

/// <summary>
/// Generates multi-store, multi-language virtual product XML sitemaps (<c>/sitemap-products.xml</c>)
/// with 50,000-URL sitemap index pagination, <c>hreflang</c> alternates, and automatic exclusion of
/// Draft, Archived, scheduled/unpublished, and <c>NoIndex</c> products.
/// </summary>
public interface IProductSitemapService
{
    /// <summary>
    /// Generates or returns the cached virtual product XML sitemap (or sitemap index when URL count exceeds the per-file limit).
    /// Returns <see langword="null"/> when an explicit out-of-range page number is requested.
    /// </summary>
    Task<ProductSitemapResult?> GetSitemapAsync(
        GetProductSitemapParameters parameters,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns live sitemap coverage metrics and URL metadata for the active store in Backoffice.
    /// </summary>
    Task<ProductSitemapSummaryDto> GetSitemapSummaryAsync(
        string? requestBaseUrl = null,
        CancellationToken cancellationToken = default);
}
