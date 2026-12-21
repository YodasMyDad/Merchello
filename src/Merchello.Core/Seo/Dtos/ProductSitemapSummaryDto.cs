namespace Merchello.Core.Seo.Dtos;

public class ProductSitemapSummaryDto
{
    public string SitemapUrl { get; set; } = "/sitemap-products.xml";
    public string StorePathPrefix { get; set; } = string.Empty;
    public int IndexedProductCount { get; set; }
    public int TotalUrlCount { get; set; }
    public int ExcludedDraftOrArchivedCount { get; set; }
    public int ExcludedNoIndexCount { get; set; }
    public int ExcludedScheduledCount { get; set; }
    public int ExcludedMissingUrlCount { get; set; }
    public int PageCount { get; set; } = 1;
    public int MaxUrlsPerSitemap { get; set; } = 50_000;
    public bool IsIndexPaginated { get; set; }
    public DateTime? LastModifiedUtc { get; set; }
}
