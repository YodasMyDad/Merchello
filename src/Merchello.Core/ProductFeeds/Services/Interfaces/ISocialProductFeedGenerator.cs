using Merchello.Core.ProductFeeds.Models;

namespace Merchello.Core.ProductFeeds.Services.Interfaces;

/// <summary>
/// Generates spec-compliant social commerce catalog feeds for Meta (Facebook/Instagram),
/// TikTok Catalog, and Pinterest Catalog in CSV, TSV, and RSS 2.0 XML formats.
/// </summary>
public interface ISocialProductFeedGenerator
{
    Task<ProductFeedGenerationResult> GenerateAsync(ProductFeed feed, CancellationToken cancellationToken = default);

    Task<ProductFeedGenerationResult> GenerateToStreamAsync(
        ProductFeed feed,
        Stream outputStream,
        CancellationToken cancellationToken = default);
}
